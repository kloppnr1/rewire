using System.Globalization;
using DataMigration.Domain.Supply;
using DataMigration.Domain.TimeSeries;

namespace DataMigration.ToSonWin;

/// <summary>One row of a consumption file: the interval start in UTC, the quantity and its quality.</summary>
public sealed record SonWinConsumptionRow(string TimeUtc, decimal Quantity, string Quality);

/// <summary>
/// What the export holds for one metering point's consumption: which file, which window, how many
/// points and the total. <see cref="PeriodTo"/> is the last full day. <see cref="Error"/> is set when
/// the series could not be read; then there is no file.
/// </summary>
public sealed record SonWinConsumptionSummary
{
    public string? CustomerNumber { get; init; }
    public string? MeteringPointId { get; init; }
    public string? File { get; init; }
    public string? Resolution { get; init; }
    public string? Unit { get; init; }
    public DateOnly? PeriodFrom { get; init; }
    public DateOnly? PeriodTo { get; init; }
    public int Points { get; init; }
    public decimal Total { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Domain time series → SonWin consumption files. Draft rules (version 0) until EWII confirms the
/// scope: the metering points of the customer export; three years back from the run date, bounded
/// by the consumer's supply start; ending at Danish midnight at the start of the run date; points
/// as stored (UTC interval start, the series' own resolution, never converted to Danish time).
/// </summary>
public static class SonWinConsumptionModel
{
    public const string Name = "sonwin-consumption";

    /// <summary>0 = draft. Raise with every change to the files, as for the customer model.</summary>
    public const int RulesVersion = 0;

    public const int YearsBack = 3;

    /// <summary>The window to read: from (inclusive) and to (exclusive), as Danish calendar dates.</summary>
    public static (DateOnly From, DateOnly To) Window(DateOnly runDate, SupplyMeteringPoint meteringPoint)
    {
        var from = runDate.AddYears(-YearsBack);
        if (meteringPoint.Consumer?.SupplyStart is { } supplyStart && supplyStart > from) from = supplyStart;
        return (from > runDate ? runDate : from, runDate);
    }

    public static string FileName(string customerNumber, string meteringPointId) =>
        $"Consumption_{customerNumber}_{meteringPointId}.csv";

    public static IReadOnlyList<string> Columns { get; } = ["timeUtc", "quantity", "quality"];

    public static IEnumerable<SonWinConsumptionRow> Rows(MeteringPointTimeSeries series) =>
        series.Points.Select(p => new SonWinConsumptionRow(
            DateTime.SpecifyKind(p.Time, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            p.Value,
            p.Quality.ToString()));

    public static SonWinConsumptionSummary Summary(string customerNumber, string meteringPointId, MeteringPointTimeSeries series) => new()
    {
        CustomerNumber = customerNumber,
        MeteringPointId = meteringPointId,
        File = series.Points.Count > 0 ? FileName(customerNumber, meteringPointId) : null,
        Resolution = series.Resolution == TimeResolution.None ? null : series.Resolution.ToString(),
        Unit = series.QuantityCode.Length > 0 ? series.QuantityCode : null,
        PeriodFrom = series.Period.From,
        PeriodTo = series.Period.To?.AddDays(-1),
        Points = series.Points.Count,
        Total = series.Points.Sum(p => p.Value),
    };

    public static SonWinConsumptionSummary Failed(string customerNumber, string? meteringPointId, string error) => new()
    {
        CustomerNumber = customerNumber,
        MeteringPointId = meteringPointId,
        Error = error,
    };
}
