using System.Text.Json.Nodes;
using DataMigration.FromSettl;
using DataMigration.OpsCli.Services;
using DataMigration.Output;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.Runners;

[Flags]
public enum SonWinFormats
{
    None = 0,
    JsonLines = 1,
    Csv = 2,
    Excel = 4,
}

public sealed class ExportSonWinRunOptions
{
    /// <summary>Folder the files are written to.</summary>
    public string OutputDirectory { get; set; } = string.Empty;

    public SonWinFormats Formats { get; set; } = SonWinFormats.JsonLines;

    /// <summary>Save the Settl read here as a snapshot (an empty or new folder). Not with <see cref="FromSnapshot"/>.</summary>
    public string? SnapshotDirectory { get; set; }

    /// <summary>Replay: map this saved snapshot instead of reading Settl. No Settl calls.</summary>
    public string? FromSnapshot { get; set; }

    public string? Environment { get; set; }

    public string[] CustomerNumbers { get; set; } = [];
    public int Limit { get; set; }
    public int Parallelism { get; set; } = 8;

    /// <summary>Replace personal data with consistent fake values before anything is saved
    /// (<see cref="ExportPseudonymiser"/>).</summary>
    public bool Pseudonymise { get; set; }

    public string? PaymentAgreementsCsv { get; set; }

    /// <summary>Which product element codes and contract names mean what in the exchange file.</summary>
    public SonWinProductCodes ProductCodes { get; set; } = SonWinProductCodes.Default;

    /// <summary>Names for customer segment and settlement schedule ids Settl cannot name (settl-names.json).</summary>
    public SettlNameTable NameTable { get; set; } = SettlNameTable.Empty;

    /// <summary><c>consumption.jsonl</c> from <c>export-sonwin-timeseries</c>: fills the Forbrug_ columns.</summary>
    public string? ConsumptionSummary { get; set; }
}

/// <summary>What a run did, for the manifest and the log.</summary>
public sealed record ExportSonWinResult(int ExitCode, int Customers, int CustomersWithReadErrors, JsonObject? Source);

/// <summary>
/// The customer export to SonWin as a chain: Settl → <see cref="SettlCustomerRead"/> (FromSettl) →
/// domain <c>SupplyCustomer</c> → ToSonWin → files (Output). The Settl read is saved as a snapshot, so the same data can be mapped again later
/// without Settl (<see cref="ExportSonWinRunOptions.FromSnapshot"/>), e.g. to compare two rules
/// versions.
///
/// <para>Files in <see cref="ExportSonWinRunOptions.OutputDirectory"/>: <c>customers.jsonl</c> (the nested
/// customer model, one customer per line; the share delivery takes its delta on it), and EWII's exchange
/// file (<see cref="SonWinExchangeFile"/>, one row per metering point) as <c>Dataudveksling.xlsx</c>
/// and <c>Dataudveksling.csv</c> (semicolon). Exit code 0, or 2 when a customer carries read errors, or
/// 1 when the run could not go on.</para>
/// </summary>
public sealed class ExportSonWinRunner(Func<SettlActiveCustomerReader> settl, Action<string>? log = null)
{
    public const string JsonLinesFile = "customers.jsonl";
    public const string ExcelFile = SonWinExchangeFile.FileBaseName + ".xlsx";
    public const string CsvFile = SonWinExchangeFile.FileBaseName + ".csv";
    private static readonly TimeZoneInfo Danish = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    private readonly Action<string> _log = log ?? Console.Error.WriteLine;

    public async Task<ExportSonWinResult> RunAsync(ExportSonWinRunOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            _log("ERROR: an output folder is required");
            return Failed();
        }
        if (!options.Formats.HasFlag(SonWinFormats.JsonLines))
        {
            _log("ERROR: customers.jsonl is always written (the delivery's delta and check need it); add jsonl to the formats");
            return Failed();
        }
        if (options.FromSnapshot != null
            && (options.SnapshotDirectory != null || options.CustomerNumbers.Length > 0 || options.Limit > 0 || options.PaymentAgreementsCsv != null))
        {
            _log("ERROR: a replay maps the snapshot as it was read: no snapshot, customer, limit or payment agreement options with it");
            return Failed();
        }

        Dictionary<string, SonWinConsumptionSummary>? consumption = null;
        if (options.ConsumptionSummary is { } consumptionFile)
        {
            consumption = LoadConsumption(consumptionFile);
            if (consumption == null) return Failed();
        }

        Directory.CreateDirectory(options.OutputDirectory);
        await using var lines = new JsonLinesWriter(Path.Combine(options.OutputDirectory, JsonLinesFile));
        var rowSinks = RowSinks(options);
        // One more file per group (private, business by product), next to the full file.
        var groupSinks = rowSinks.Count == 0 ? new Dictionary<string, List<IRowSink>>()
            : SonWinExchangeFile.Groups.ToDictionary(g => g, g => RowSinks(options, g), StringComparer.Ordinal);
        var filled = new int[SonWinExchangeFile.Columns.Count];
        var pseudonymiser = options.Pseudonymise ? new ExportPseudonymiser() : null;
        var customers = 0;
        var withErrors = 0;
        // "Today" for picking the current or next contract: the day of the read (a replay uses the snapshot's).
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTime.UtcNow, Danish));

        // Segment and schedule ids that neither Settl nor the name table could name, with how many
        // customers carry each: what to look up in Settl and add to settl-names.json.
        var unnamedSegments = new Dictionary<Guid, int>();
        var unnamedSchedules = new Dictionary<Guid, int>();

        async Task Emit(SettlCustomerRead read, CancellationToken token)
        {
            var domain = read.ToDomain(options.NameTable);
            if (domain.Segment == null && SettlCustomerMapper.SegmentId(read.Raw) is { } segmentId && segmentId != Guid.Empty)
                unnamedSegments[segmentId] = unnamedSegments.GetValueOrDefault(segmentId) + 1;
            if (domain.SettlementSchedule == null && SettlCustomerMapper.ElectricityScheduleId(read.Raw) is { } scheduleId && scheduleId != Guid.Empty)
                unnamedSchedules[scheduleId] = unnamedSchedules.GetValueOrDefault(scheduleId) + 1;
            var model = SonWinCustomerModel.Map(domain);
            if (model.Errors.Count > 0) withErrors++;
            await lines.WriteAsync(SonWinCustomerModel.ToJson(model), token);
            if (rowSinks.Count > 0)
                foreach (var (row, mp) in SonWinExchangeFile.Rows(domain, today, options.ProductCodes,
                             mp => consumption != null && consumption.TryGetValue(mp, out var c) ? c : null)
                             .Zip(domain.MeteringPoints))
                {
                    for (var i = 0; i < row.Count; i++) if (row[i] != null) filled[i]++;
                    foreach (var sink in rowSinks) sink.WriteRow(row);
                    var group = SonWinExchangeFile.Group(domain, mp, today, options.ProductCodes);
                    foreach (var sink in groupSinks[group]) sink.WriteRow(row);
                }
            customers++;
        }

        JsonObject source;
        try
        {
            if (options.FromSnapshot is { } snapshotDir)
            {
                SettlSnapshotInfo info;
                try
                {
                    info = SettlSnapshot.ReadInfo(snapshotDir);
                }
                catch (InvalidOperationException ex)
                {
                    _log($"ERROR: {ex.Message}");
                    return Failed();
                }
                today = info.ReferenceDate;
                _log($"Replaying snapshot {snapshotDir}: {info.Customers} customer(s) read from {info.Environment} at {info.TakenUtc:u}");
                await foreach (var read in SettlSnapshot.ReadCustomersAsync(snapshotDir, ct))
                {
                    // The snapshot holds the data as it was read; pseudonymising here only changes the output.
                    pseudonymiser?.Apply(read.Raw);
                    await Emit(read, ct);
                }
                source = SourceOf(info, replayedFrom: snapshotDir);
            }
            else
            {
                IReadOnlyList<SettlPaymentAgreement>? agreements = null;
                JsonObject? agreementsFile = null;
                if (options.PaymentAgreementsCsv is { Length: > 0 } csv)
                {
                    agreements = PaymentAgreementCsv.TryRead(csv, _log);
                    if (agreements == null) return Failed();
                    agreementsFile = new JsonObject
                    {
                        ["file"] = Path.GetFileName(csv),
                        ["writtenUtc"] = new DateTimeOffset(File.GetLastWriteTimeUtc(csv), TimeSpan.Zero).ToString("O"),
                    };
                }

                var reader = settl();
                var taken = DateTimeOffset.UtcNow;
                await using var snapshot = options.SnapshotDirectory is { } dir ? SettlSnapshot.Create(dir) : null;
                SettlReadSummary? summary;
                try
                {
                    summary = await reader.ReadAsync(new SettlReadOptions
                    {
                        CustomerNumbers = options.CustomerNumbers,
                        Limit = options.Limit,
                        Parallelism = options.Parallelism,
                        PaymentAgreements = agreements,
                    }, async (read, token) =>
                    {
                        // Pseudonymise first, so neither the snapshot nor the output holds the real values.
                        pseudonymiser?.Apply(read.Raw);
                        if (snapshot != null) await snapshot.WriteAsync(read, token);
                        await Emit(read, token);
                    }, ct);
                }
                catch
                {
                    if (snapshot != null) await snapshot.AbandonAsync();
                    throw;
                }
                if (summary == null)
                {
                    if (snapshot != null) await snapshot.AbandonAsync();
                    return Failed();
                }

                var info = new SettlSnapshotInfo
                {
                    Environment = options.Environment,
                    SettlBaseUrl = reader.BaseUrl,
                    TakenUtc = taken,
                    ReferenceDate = summary.ReferenceDate,
                    Selection = summary.Selection,
                    Pseudonymised = options.Pseudonymise,
                    CustomersWithReadErrors = summary.CustomersWithReadErrors,
                    PaymentAgreements = agreementsFile,
                };
                if (snapshot != null)
                {
                    if (summary.Reference != null) await snapshot.WriteReferenceAsync(summary.Reference, ct);
                    await snapshot.CompleteAsync(info, ct);
                    _log($"Snapshot saved to {snapshot.FolderPath}");
                }
                source = SourceOf(info with { Customers = summary.Customers }, replayedFrom: null);
                foreach (var (section, count) in summary.ReadErrorsBySection)
                    _log($"  read errors in {section}: {count} customer(s)");
            }

            await lines.CompleteAsync(ct);
        }
        finally
        {
            foreach (var sink in rowSinks.Concat(groupSinks.Values.SelectMany(s => s))) sink.Dispose();
        }
        if (rowSinks.Count > 0)
        {
            var rows = rowSinks[0].Rows;
            _log($"Exchange file: {rows} metering point row(s), {SonWinExchangeFile.Name} rules version {SonWinCustomerModel.RulesVersion}");
            var empty = SonWinExchangeFile.Columns.Where((_, i) => filled[i] == 0).ToList();
            if (rows > 0 && empty.Count > 0) _log($"  always empty: {string.Join(", ", empty)}");
        }
        foreach (var (label, ids) in new[] { ("customer segment", unnamedSegments), ("settlement schedule", unnamedSchedules) })
            if (ids.Count > 0)
                _log($"  {label} id(s) without a name (add to settl-names.json): " +
                     string.Join(", ", ids.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} ({kv.Value} customer(s))")));
        _log($"Wrote {customers} customer(s) to {options.OutputDirectory} ({withErrors} with read errors; " +
             $"{SonWinCustomerModel.Name} rules version {SonWinCustomerModel.RulesVersion})");
        if (pseudonymiser != null) _log($"Pseudonymised: {pseudonymiser.Replaced} value(s) replaced");
        return new ExportSonWinResult(withErrors > 0 ? 2 : 0, customers, withErrors, source);
    }

    /// <summary>The manifest facts about this run's model and data: rules version and where the data came from.</summary>
    public static JsonObject ManifestExtras(ExportSonWinResult result, string? snapshotPath) => new()
    {
        ["model"] = SonWinCustomerModel.Name,
        ["exchangeFile"] = SonWinExchangeFile.Name,
        ["rulesVersion"] = SonWinCustomerModel.RulesVersion,
        ["source"] = result.Source?.DeepClone(),
        ["snapshot"] = snapshotPath,
    };

    private static JsonObject SourceOf(SettlSnapshotInfo info, string? replayedFrom) => new()
    {
        ["system"] = "Settl",
        ["environment"] = info.Environment,
        ["readUtc"] = info.TakenUtc.ToString("O"),
        ["referenceDate"] = info.ReferenceDate.ToString("yyyy-MM-dd"),
        ["selection"] = info.Selection,
        ["pseudonymised"] = info.Pseudonymised,
        ["replayedFrom"] = replayedFrom == null ? null : Path.GetFileName(Path.TrimEndingDirectorySeparator(replayedFrom)),
        ["paymentAgreements"] = info.PaymentAgreements?.DeepClone(),
    };

    private static List<IRowSink> RowSinks(ExportSonWinRunOptions options, string? group = null)
    {
        var name = group == null ? SonWinExchangeFile.FileBaseName : $"{SonWinExchangeFile.FileBaseName}_{group}";
        var sinks = new List<IRowSink>();
        if (options.Formats.HasFlag(SonWinFormats.Excel))
            sinks.Add(new XlsxRowWriter(Path.Combine(options.OutputDirectory, name + ".xlsx"), SonWinExchangeFile.SheetName,
                SonWinExchangeFile.Columns, SonWinExchangeFile.NumberColumns));
        if (options.Formats.HasFlag(SonWinFormats.Csv))
            sinks.Add(new CsvRowWriter(Path.Combine(options.OutputDirectory, name + ".csv"), SonWinExchangeFile.Columns, ';'));
        return sinks;
    }

    private Dictionary<string, SonWinConsumptionSummary>? LoadConsumption(string path)
    {
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
        try
        {
            var byMeteringPoint = new Dictionary<string, SonWinConsumptionSummary>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path).Where(l => l.Length > 0))
                if (System.Text.Json.JsonSerializer.Deserialize<SonWinConsumptionSummary>(line, options) is { MeteringPointId: { } mp } summary)
                    byMeteringPoint[mp] = summary;
            _log($"Consumption: {byMeteringPoint.Count} metering point(s) from {path}");
            return byMeteringPoint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log($"ERROR: reading consumption summary {path} failed: {ex.Message}");
            return null;
        }
    }

    private static ExportSonWinResult Failed() => new(1, 0, 0, null);

    /// <summary>Parses <c>jsonl,csv,xlsx</c>.</summary>
    public static SonWinFormats ParseFormats(IEnumerable<string> values)
    {
        var formats = SonWinFormats.None;
        foreach (var value in values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            formats |= value.ToLowerInvariant() switch
            {
                "jsonl" or "json" => SonWinFormats.JsonLines,
                "csv" => SonWinFormats.Csv,
                "xlsx" or "excel" => SonWinFormats.Excel,
                _ => throw new ArgumentException($"unknown format '{value}' (jsonl, xlsx, csv)"),
            };
        return formats;
    }
}
