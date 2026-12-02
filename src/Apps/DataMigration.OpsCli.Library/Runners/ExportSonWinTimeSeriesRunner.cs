using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataMigration.FromSettl;
using DataMigration.Output;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.Runners;

public sealed class ExportSonWinTimeSeriesRunOptions
{
    /// <summary>The customer snapshot (from <c>export-sonwin</c>) whose metering points get their consumption read.</summary>
    public string CustomerSnapshot { get; set; } = string.Empty;

    public string OutputDirectory { get; set; } = string.Empty;

    /// <summary>The run date: the window ends at Danish midnight at its start. Default: today in Denmark.</summary>
    public DateOnly? RunDate { get; set; }

    public string[] CustomerNumbers { get; set; } = [];
    public int Limit { get; set; }
    public int Parallelism { get; set; } = 8;
    public int ChunkMonths { get; set; } = 12;
}

/// <summary>
/// Consumption to SonWin, per metering point of a customer export: reads the customer snapshot
/// (FromSettl), takes each metering point's window from the SonWin rules (ToSonWin), reads the
/// measured series from Settl (FromSettl, GET only) and writes one CSV per customer and metering
/// point plus <c>consumption.jsonl</c>, one summary per metering point (file, window, points, total,
/// or the error). Exit 0, 2 when a metering point could not be read, 1 when the run could not start.
/// </summary>
public sealed class ExportSonWinTimeSeriesRunner(Func<SettlTimeSeriesReader> settl, Action<string>? log = null)
{
    public const string SummaryFile = "consumption.jsonl";
    private static readonly TimeZoneInfo Danish = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    private static readonly JsonSerializerOptions SummaryJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Action<string> _log = log ?? Console.Error.WriteLine;

    public async Task<int> RunAsync(ExportSonWinTimeSeriesRunOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.OutputDirectory) || string.IsNullOrWhiteSpace(options.CustomerSnapshot))
        {
            _log("ERROR: a customer snapshot and an output folder are required");
            return 1;
        }
        try
        {
            SettlSnapshot.ReadInfo(options.CustomerSnapshot);
        }
        catch (InvalidOperationException ex)
        {
            _log($"ERROR: {ex.Message}");
            return 1;
        }

        var runDate = options.RunDate ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTime.UtcNow, Danish));
        var wanted = options.CustomerNumbers.ToHashSet(StringComparer.Ordinal);
        var work = new List<(string Customer, SettlMeteringPointRef Ref, DateOnly From, DateOnly To)>();
        var customers = 0;
        await foreach (var read in SettlSnapshot.ReadCustomersAsync(options.CustomerSnapshot, ct))
        {
            var customer = read.ToDomain();
            if (wanted.Count > 0 && !wanted.Contains(customer.CustomerNumber)) continue;
            if (options.Limit > 0 && customers >= options.Limit) break;
            customers++;
            foreach (var mpRef in SettlTimeSeriesReader.MeteringPointsOf(read))
            {
                var mp = customer.MeteringPoints.FirstOrDefault(m => m.Identification == mpRef.Identification);
                if (mp == null) continue;
                var (from, to) = SonWinConsumptionModel.Window(runDate, mp);
                work.Add((customer.CustomerNumber, mpRef, from, to));
            }
        }
        _log($"Reading consumption for {work.Count} metering point(s) of {customers} customer(s), window ends {runDate:yyyy-MM-dd} " +
             $"({SonWinConsumptionModel.Name} rules version {SonWinConsumptionModel.RulesVersion})");

        Directory.CreateDirectory(options.OutputDirectory);
        var reader = settl();
        reader.ChunkMonths = Math.Max(1, options.ChunkMonths);
        var summaries = new SonWinConsumptionSummary?[work.Count];
        var done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, work.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Parallelism), CancellationToken = ct },
            async (i, token) =>
            {
                var (customer, mpRef, from, to) = work[i];
                var result = await reader.ReadAsync(mpRef, from, to, token);
                if (result.Series is not { } series)
                {
                    summaries[i] = SonWinConsumptionModel.Failed(customer, mpRef.Identification, result.Error ?? "not read");
                }
                else
                {
                    var summary = SonWinConsumptionModel.Summary(customer, series.MeteringPointId, series);
                    if (summary.File is { } file)
                        await CsvFile.WriteAsync(Path.Combine(options.OutputDirectory, file), SonWinConsumptionModel.Columns,
                            SonWinConsumptionModel.Rows(series).Select(r => (IReadOnlyList<string?>)
                                [r.TimeUtc, r.Quantity.ToString(CultureInfo.InvariantCulture), r.Quality]), ct: token);
                    summaries[i] = summary;
                }
                var n = Interlocked.Increment(ref done);
                if (n % 100 == 0 || n == work.Count) _log($"  {n}/{work.Count} metering point(s)");
            });

        await using (var lines = new JsonLinesWriter(Path.Combine(options.OutputDirectory, SummaryFile)))
        {
            foreach (var summary in summaries)
                await lines.WriteAsync((JsonObject)JsonSerializer.SerializeToNode(summary, SummaryJson)!, ct);
            await lines.CompleteAsync(ct);
        }

        var failed = summaries.Count(s => s?.Error != null);
        _log($"Wrote {summaries.Count(s => s?.File != null)} consumption file(s) to {options.OutputDirectory}; " +
             $"{summaries.Count(s => s is { Error: null, File: null })} metering point(s) without points; {failed} failed");
        return failed > 0 ? 2 : 0;
    }
}
