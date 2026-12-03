using System.Text.Json.Nodes;
using DataMigration.FromSettl;
using DataMigration.OpsCli.IntegrationTests.Fixtures;
using DataMigration.OpsCli.Runners;
using DataMigration.OpsCli.Services;
using DataMigration.Output;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.IntegrationTests;

/// <summary>
/// <c>export-sonwin</c> (FromSettl → domain → ToSonWin → Output) against a fake Settl tenant filled
/// by the real <c>create</c>: same lines as <c>export-active-customers</c>, a snapshot that replays to
/// the same lines without Settl, and a share delivery that carries the rules version.
/// </summary>
public sealed class ExportSonWinFlowTests : IAsyncLifetime
{
    private readonly ProvisioningFixture _tenant = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sonwin-{Guid.NewGuid():N}");

    public async Task InitializeAsync()
    {
        await _tenant.InitializeAsync();
        foreach (var mp in _tenant.Settl.Api.MeteringPoints.Values)
            if (mp.Market["DeliveryStatus"] is JsonObject status) status["InDelivery"] = true;
        _tenant.Settl.Api.Customers.Values.First()["CreditInfo"] = new JsonObject { ["ManualApprovalRequired"] = "Yes" };
    }

    public async Task DisposeAsync()
    {
        await _tenant.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private SettlActiveCustomerReader Reader() => new(_tenant.Settl.RawReader, _tenant.Settl.MeteringPointClient,
        _tenant.Settl.CustomerLinkLookup, _tenant.Settl.CustomerClient, _ => { });

    private ExportSonWinRunner Runner(Func<SettlActiveCustomerReader>? reader = null) => new(reader ?? Reader, _ => { });

    [Fact]
    public async Task Live_read_matches_the_old_export_and_the_snapshot_replays_to_the_same_lines()
    {
        var oldPath = Path.Combine(_dir, "old.jsonl");
        var old = new ExportActiveCustomersRunner(_tenant.Settl.RawReader, _tenant.Settl.MeteringPointClient,
            _tenant.Settl.CustomerLinkLookup, _tenant.Settl.CustomerClient, _ => { });
        Assert.Equal(0, await old.RunAsync(new ExportActiveCustomersRunOptions { OutputPath = oldPath, JsonLines = true, Parallelism = 2 }));

        var live = await Runner().RunAsync(new ExportSonWinRunOptions
        {
            OutputDirectory = Path.Combine(_dir, "live"),
            SnapshotDirectory = Path.Combine(_dir, "snapshot"),
            Formats = SonWinFormats.JsonLines | SonWinFormats.Csv | SonWinFormats.Excel,
            Environment = "featuretest",
            Parallelism = 2,
        });
        Assert.Equal(0, live.ExitCode);
        Assert.Equal(1, live.Customers);
        Assert.Empty(_tenant.Settl.Api.UnknownRoutes.Distinct());

        var liveLines = Path.Combine(_dir, "live", ExportSonWinRunner.JsonLinesFile);
        Assert.Equal(File.ReadAllText(oldPath), File.ReadAllText(liveLines));
        Assert.True(File.Exists(Path.Combine(_dir, "live", ExportSonWinRunner.ExcelFile)));
        Assert.True(File.Exists(Path.Combine(_dir, "live", ExportSonWinRunner.CsvFile)));
        var header = File.ReadLines(Path.Combine(_dir, "live", ExportSonWinRunner.CsvFile)).First().TrimStart('\uFEFF');
        Assert.Equal(string.Join(';', DataMigration.ToSonWin.SonWinExchangeFile.Columns), header);

        Assert.True(SettlSnapshot.IsComplete(Path.Combine(_dir, "snapshot")));
        var info = SettlSnapshot.ReadInfo(Path.Combine(_dir, "snapshot"));
        Assert.Equal(1, info.Customers);
        Assert.Equal("featuretest", info.Environment);

        // Replay: no Settl at all.
        var replay = await Runner(() => throw new InvalidOperationException("a replay must not read Settl")).RunAsync(new ExportSonWinRunOptions
        {
            OutputDirectory = Path.Combine(_dir, "replay"),
            FromSnapshot = Path.Combine(_dir, "snapshot"),
        });
        Assert.Equal(0, replay.ExitCode);
        var replayLines = Path.Combine(_dir, "replay", ExportSonWinRunner.JsonLinesFile);
        Assert.Equal(File.ReadAllText(liveLines), File.ReadAllText(replayLines));
        Assert.True((await JsonLinesDiff.CompareAsync(liveLines, replayLines, ["customerNumber"])).Identical);
    }

    [Fact]
    public async Task Share_delivery_carries_the_rules_version_and_passes_the_check()
    {
        var now = new DateTimeOffset(2026, 12, 7, 1, 30, 0, TimeSpan.Zero);
        var root = Path.Combine(_dir, "share");
        var snapshots = Path.Combine(root, "featuretest", "snapshots");
        var extras = new JsonObject();
        var runner = Runner();
        var code = await new ExportShareDelivery(() => now, _ => { }).RunInFolderAsync(new ExportShareDeliveryOptions
        {
            Root = root,
            Environment = "featuretest",
            Shape = "test",
            ManifestExtras = extras,
        }, async (run, ct) =>
        {
            var result = await runner.RunAsync(new ExportSonWinRunOptions
            {
                OutputDirectory = run.Directory,
                SnapshotDirectory = Path.Combine(snapshots, run.Name),
                Formats = SonWinFormats.JsonLines | SonWinFormats.Csv,
                Environment = "featuretest",
                Parallelism = 2,
            }, ct);
            foreach (var (key, value) in ExportSonWinRunner.ManifestExtras(result, $"snapshots/{run.Name}"))
                extras[key] = value?.DeepClone();
            return result.ExitCode;
        });
        Assert.Equal(0, code);

        var runDir = Path.Combine(root, "featuretest", ShareDelivery.RunName(now));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(runDir, ShareDelivery.ManifestFile)))!;
        Assert.Equal(SonWinCustomerModel.RulesVersion, (int?)manifest["rulesVersion"]);
        Assert.Equal(SonWinCustomerModel.Name, (string?)manifest["model"]);
        Assert.Equal("Settl", (string?)manifest["source"]?["system"]);
        Assert.Equal($"snapshots/{ShareDelivery.RunName(now)}", (string?)manifest["snapshot"]);
        var files = manifest["files"]!.AsArray().Select(f => (string)f!["name"]!).ToList();
        Assert.Equal(["customers.jsonl", "delta.jsonl"], files.Take(2));
        Assert.Contains(ExportSonWinRunner.CsvFile, files);
        Assert.True(SettlSnapshot.IsComplete(Path.Combine(snapshots, ShareDelivery.RunName(now))));

        Assert.Equal(0, new ShareDeliveryCheck(() => now, _ => { }).Run(root, "featuretest", TimeSpan.FromHours(26)));
    }

    [Fact]
    public async Task Without_settls_lists_the_name_table_names_segment_and_schedule_and_the_snapshot_keeps_the_reference()
    {
        var api = _tenant.Settl.Api;
        var customerId = api.Customers.Keys.Single();
        var segment = Guid.NewGuid();
        var schedule = Guid.NewGuid();
        api.Customers[customerId]["CustomerSegmentId"] = segment.ToString();
        api.ElectricitySettlementScheduleByCustomer[customerId] = schedule;
        api.CustomerSegmentsNotFound = true;
        api.SettlementSchedulesNotFound = true;

        var log = new List<string>();
        Task<ExportSonWinResult> Run(string name, SettlNameTable table) => new ExportSonWinRunner(Reader, log.Add).RunAsync(new ExportSonWinRunOptions
        {
            OutputDirectory = Path.Combine(_dir, name),
            SnapshotDirectory = Path.Combine(_dir, name + "-snap"),
            Formats = SonWinFormats.JsonLines | SonWinFormats.Csv,
            NameTable = table,
            Parallelism = 2,
        });

        // Without a table: empty, and the log names the ids to look up.
        Assert.Equal(0, (await Run("bare", SettlNameTable.Empty)).ExitCode);
        Assert.Contains(log, l => l.Contains($"customer segment id(s) without a name") && l.Contains(segment.ToString()));
        Assert.Contains(log, l => l.Contains($"settlement schedule id(s) without a name") && l.Contains(schedule.ToString()));
        var reference = SettlSnapshot.ReadReference(Path.Combine(_dir, "bare-snap"))!;
        Assert.Null(reference["customerSegments"]);
        Assert.StartsWith("HTTP 404", (string?)reference["errors"]!["customerSegments"]);
        Assert.NotNull(reference["priceLists"]);

        // With a table: named.
        var table = new SettlNameTable
        {
            CustomerSegments = new Dictionary<string, string> { [segment.ToString()] = "Erhverv" },
            SettlementSchedules = new Dictionary<string, SettlScheduleName>
            {
                [schedule.ToString()] = new() { Name = "KvartalAC", FinalSettlementPeriodType = "Quarterly" },
            },
        };
        Assert.Equal(0, (await Run("named", table)).ExitCode);
        var line = JsonNode.Parse(File.ReadLines(Path.Combine(_dir, "named", ExportSonWinRunner.JsonLinesFile)).Single())!;
        Assert.Equal("Erhverv", (string?)line["customerSegment"]);
        Assert.Equal("KvartalAC", (string?)line["settlementSchedule"]?["name"]);
        var rows = File.ReadAllLines(Path.Combine(_dir, "named", ExportSonWinRunner.CsvFile));
        var header = rows[0].TrimStart('\uFEFF').Split(';').ToList();
        Assert.All(rows.Skip(1), r =>
        {
            var cells = r.Split(';');
            Assert.Equal("Erhverv", cells[header.IndexOf("Kunde_Segment")]);
            Assert.Equal("Quarterly", cells[header.IndexOf("Mp_Afregningsfrekvens")]);
        });
    }
}
