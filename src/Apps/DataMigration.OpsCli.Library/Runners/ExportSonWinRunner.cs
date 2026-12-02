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
}

/// <summary>What a run did, for the manifest and the log.</summary>
public sealed record ExportSonWinResult(int ExitCode, int Customers, int CustomersWithReadErrors, JsonObject? Source);

/// <summary>
/// The customer export to SonWin as a chain: Settl → <see cref="SettlCustomerRead"/> (FromSettl) →
/// domain <c>SupplyCustomer</c> → <see cref="SonWinCustomer"/> (ToSonWin) → JSON Lines, CSV or Excel
/// (Output). The Settl read is saved as a snapshot, so the same data can be mapped again later
/// without Settl (<see cref="ExportSonWinRunOptions.FromSnapshot"/>), e.g. to compare two rules
/// versions.
///
/// <para>Files in <see cref="ExportSonWinRunOptions.OutputDirectory"/>: <c>customers.jsonl</c>,
/// <c>customers.csv</c> plus one CSV per list (<c>meteringPoints.csv</c>, ...), <c>customers.xlsx</c>.
/// Exit code 0, or 2 when a customer carries read errors, or 1 when the run could not go on.</para>
/// </summary>
public sealed class ExportSonWinRunner(Func<SettlActiveCustomerReader> settl, Action<string>? log = null)
{
    public const string JsonLinesFile = "customers.jsonl";
    public const string ExcelFile = "customers.xlsx";
    public const string RootTable = "customers";
    public const string KeyField = "customerNumber";

    private readonly Action<string> _log = log ?? Console.Error.WriteLine;

    public async Task<ExportSonWinResult> RunAsync(ExportSonWinRunOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            _log("ERROR: an output folder is required");
            return Failed();
        }
        if (options.Formats == SonWinFormats.None)
        {
            _log("ERROR: no output format chosen");
            return Failed();
        }
        if (options.FromSnapshot != null
            && (options.SnapshotDirectory != null || options.CustomerNumbers.Length > 0 || options.Limit > 0 || options.PaymentAgreementsCsv != null))
        {
            _log("ERROR: a replay maps the snapshot as it was read: no snapshot, customer, limit or payment agreement options with it");
            return Failed();
        }

        Directory.CreateDirectory(options.OutputDirectory);
        await using var sinks = new RecordSinks(Sinks(options));
        var pseudonymiser = options.Pseudonymise ? new ExportPseudonymiser() : null;
        var customers = 0;
        var withErrors = 0;

        async Task Emit(SettlCustomerRead read, CancellationToken token)
        {
            var model = SonWinCustomerModel.Map(read.ToDomain());
            if (model.Errors.Count > 0) withErrors++;
            await sinks.WriteAsync(SonWinCustomerModel.ToJson(model), token);
            customers++;
        }

        JsonObject source;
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
                await snapshot.CompleteAsync(info, ct);
                _log($"Snapshot saved to {snapshot.FolderPath}");
            }
            source = SourceOf(info with { Customers = summary.Customers }, replayedFrom: null);
            foreach (var (section, count) in summary.ReadErrorsBySection)
                _log($"  read errors in {section}: {count} customer(s)");
        }

        await sinks.CompleteAsync(ct);
        _log($"Wrote {customers} customer(s) to {options.OutputDirectory} ({withErrors} with read errors; " +
             $"{SonWinCustomerModel.Name} rules version {SonWinCustomerModel.RulesVersion})");
        if (pseudonymiser != null) _log($"Pseudonymised: {pseudonymiser.Replaced} value(s) replaced");
        return new ExportSonWinResult(withErrors > 0 ? 2 : 0, customers, withErrors, source);
    }

    /// <summary>The manifest facts about this run's model and data: rules version and where the data came from.</summary>
    public static JsonObject ManifestExtras(ExportSonWinResult result, string? snapshotPath) => new()
    {
        ["model"] = SonWinCustomerModel.Name,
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

    private static List<IRecordSink> Sinks(ExportSonWinRunOptions options)
    {
        var sinks = new List<IRecordSink>();
        if (options.Formats.HasFlag(SonWinFormats.JsonLines))
            sinks.Add(new JsonLinesWriter(Path.Combine(options.OutputDirectory, JsonLinesFile)));
        if (options.Formats.HasFlag(SonWinFormats.Csv))
            sinks.Add(new CsvTableWriter(options.OutputDirectory, "", RootTable, KeyField));
        if (options.Formats.HasFlag(SonWinFormats.Excel))
            sinks.Add(new ExcelTableWriter(Path.Combine(options.OutputDirectory, ExcelFile), RootTable, KeyField));
        return sinks;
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
                _ => throw new ArgumentException($"unknown format '{value}' (jsonl, csv, xlsx)"),
            };
        return formats;
    }
}
