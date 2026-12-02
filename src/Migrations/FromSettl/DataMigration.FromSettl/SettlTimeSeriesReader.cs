using System.Text.Json.Nodes;
using DataMigration.Domain.Common;
using DataMigration.Domain.TimeSeries;
using DataMigration.SettlApi.Clients;
using static DataMigration.FromSettl.SettlJson;

namespace DataMigration.FromSettl;

/// <summary>A metering point as the Settl read knows it: its Settl GUID and its 18-digit identification.</summary>
public sealed record SettlMeteringPointRef(Guid SettlId, string? Identification);

/// <summary>The measured series of one metering point in a window, or why it could not be read.</summary>
public sealed record SettlTimeSeriesRead(SettlMeteringPointRef MeteringPoint, MeteringPointTimeSeries? Series, string? Error);

/// <summary>
/// Reads a metering point's measured consumption from Settl into the domain's
/// <see cref="MeteringPointTimeSeries"/>. Read-only (GET).
///
/// <para>Settl lists a metering point's series on the market API; the list holds profile series too,
/// so only the series marked <c>MeasuredTimeSeries</c> is read (a list without the mark counts as
/// measured when it has one series). Points come from the tenant API in chunks of
/// <see cref="ChunkMonths"/> months, as Settl stores them: UTC interval starts, the series' own
/// resolution, quantity and quality. Nothing is converted to Danish time.</para>
/// </summary>
public sealed class SettlTimeSeriesReader(ISettlRawReader reader)
{
    private static readonly TimeZoneInfo Danish = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    /// <summary>How many months one points request covers.</summary>
    public int ChunkMonths { get; set; } = 12;

    /// <summary>The metering points of one customer read, by Settl GUID and identification.</summary>
    public static IReadOnlyList<SettlMeteringPointRef> MeteringPointsOf(SettlCustomerRead customer) =>
        [.. Items(customer.Raw["meteringPoints"])
            .Select(m => Guid(m?["meteringPointId"]) is { } id
                ? new SettlMeteringPointRef(id, Str(m?["billing"]?["MeteringPointIdentification"])
                                                ?? Str(m?["market"]?["Identification"]?["MeteringPointIdentification"]))
                : null)
            .OfType<SettlMeteringPointRef>()];

    /// <summary>The measured series from Danish midnight at <paramref name="from"/> to Danish midnight at <paramref name="to"/> (exclusive).</summary>
    public async Task<SettlTimeSeriesRead> ReadAsync(SettlMeteringPointRef mp, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (mp.Identification == null) return Fail(mp, "metering point has no identification");
        if (to <= from) return new SettlTimeSeriesRead(mp, Empty(mp.Identification, from, to, TimeResolution.None), null);

        var (list, listError) = await reader.GetAsync($"{reader.Settings.MarketBaseUrl}/api/v3/meteringPoints/{mp.SettlId}/timeSeries", ct);
        if (listError != null) return Fail(mp, $"time series list: {listError}");
        var all = list as JsonArray ?? list?["Items"] as JsonArray ?? [];
        var measured = all.Where(s => Str(s?["AssociationType"]) == "MeasuredTimeSeries").ToList();
        if (measured.Count == 0 && all.Count == 1 && Str(all[0]?["AssociationType"]) == null) measured = [all[0]];
        if (measured.Count == 0) return new SettlTimeSeriesRead(mp, Empty(mp.Identification, from, to, TimeResolution.None), null);
        if (measured.Count > 1) return Fail(mp, $"{measured.Count} measured series");

        var series = measured[0];
        if (Guid(series?["Id"]) is not { } seriesId) return Fail(mp, "measured series has no id");
        var resolution = Resolution(series?["TimeResolution"]);
        if (resolution == null) return Fail(mp, $"unknown resolution {series?["TimeResolution"]?.ToJsonString()}");

        var points = new List<TimeSeriesPoint>();
        string? unit = null;
        for (var start = from; start < to; start = start.AddMonths(ChunkMonths))
        {
            var end = start.AddMonths(ChunkMonths) < to ? start.AddMonths(ChunkMonths) : to;
            var url = $"{reader.Settings.MarketTenantBaseUrl}/v1/time-series/{seriesId}/points"
                      + $"?Start={Uri.EscapeDataString(DanishMidnightUtc(start))}&End={Uri.EscapeDataString(DanishMidnightUtc(end))}";
            var (chunk, error) = await reader.GetAsync(url, ct);
            if (error != null) return Fail(mp, $"points {start:yyyy-MM-dd}..{end:yyyy-MM-dd}: {error}");
            unit ??= Str(chunk?["QuantityUnit"]);
            foreach (var p in Items(chunk?["Points"]))
            {
                if (Str(p?["Time"]) is not { } time
                    || !DateTimeOffset.TryParse(time, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var instant))
                    return Fail(mp, $"point without a time in {start:yyyy-MM-dd}..{end:yyyy-MM-dd}");
                if (Quality(Str(p?["Quality"])) is not { } quality)
                    return Fail(mp, $"unknown quality '{Str(p?["Quality"])}'");
                points.Add(new TimeSeriesPoint(instant.UtcDateTime, Decimal(p?["Quantity"]) ?? 0m, quality));
            }
        }

        var ordered = points.GroupBy(p => p.Time).Select(g => g.Last()).OrderBy(p => p.Time).ToList();
        return new SettlTimeSeriesRead(mp, new MeteringPointTimeSeries(mp.Identification, resolution.Value, unit ?? "",
            new Period(from, to), ordered), null);
    }

    private static MeteringPointTimeSeries Empty(string identification, DateOnly from, DateOnly to, TimeResolution resolution) =>
        new(identification, resolution, "", new Period(from, to), []);

    private static SettlTimeSeriesRead Fail(SettlMeteringPointRef mp, string error) => new(mp, null, error);

    /// <summary>Settl's resolution, <c>{ "Length": 15, "Unit": "Minute" }</c>, as a domain resolution.</summary>
    internal static TimeResolution? Resolution(JsonNode? node) => (Int(node?["Length"]), Str(node?["Unit"])?.ToLowerInvariant()) switch
    {
        (15, "minute" or "minutes") => TimeResolution.Quarter,
        (60, "minute" or "minutes") or (1, "hour" or "hours") => TimeResolution.Hour,
        (1, "day" or "days") => TimeResolution.Day,
        (1, "month" or "months") => TimeResolution.Month,
        _ => null,
    };

    internal static QualityOfValue? Quality(string? quality) => quality?.ToLowerInvariant() switch
    {
        "measured" => QualityOfValue.Measured,
        "estimated" => QualityOfValue.Estimated,
        "calculated" => QualityOfValue.Calculated,
        "notavailable" or "missing" => QualityOfValue.NotAvailable,
        _ => null,
    };

    /// <summary>Settl takes window bounds as Danish midnight in UTC with a Z.</summary>
    internal static string DanishMidnightUtc(DateOnly date) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), Danish)
            .ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
}
