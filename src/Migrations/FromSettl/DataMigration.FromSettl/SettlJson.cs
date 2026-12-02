using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataMigration.FromSettl;

/// <summary>
/// Reads scalar values out of Settl's untyped JSON. Lenient on kind: Settl is not consistent about
/// whether a flag is <c>true</c> or <c>"true"</c>, or a number is <c>30</c> or <c>"30"</c>.
/// Blank strings count as no value.
/// </summary>
internal static class SettlJson
{
    private static readonly TimeZoneInfo Danish = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    public static string? Str(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>() is { } s && !string.IsNullOrWhiteSpace(s) ? s : null,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.ToJsonString(),
            _ => null,
        }
        : null;

    public static bool? Bool(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(v.GetValue<string>(), out var b) => b,
            _ => null,
        }
        : null;

    public static decimal? Decimal(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            // From the JSON text, so 100.0 stays 100.0 and a value built in memory reads like a parsed one.
            JsonValueKind.Number when decimal.TryParse(v.ToJsonString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var d) => d,
            JsonValueKind.String when decimal.TryParse(v.GetValue<string>(), NumberStyles.Number,
                CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        }
        : null;

    public static int? Int(JsonNode? node) =>
        Decimal(node) is { } d && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;

    public static Guid? Guid(JsonNode? node) =>
        Str(node) is { } s && System.Guid.TryParse(s, out var g) ? g : null;

    /// <summary>
    /// The Danish calendar date of a Settl instant: <c>2022-12-31T23:00:00Z</c> is 2023-01-01.
    /// A value without zone or offset keeps its own date.
    /// </summary>
    public static DateOnly? DanishDate(JsonNode? node)
    {
        if (Str(node) is not { Length: >= 10 } s) return null;
        var hasZone = s.Length > 10 && (s.EndsWith('Z') || s.LastIndexOfAny(['+', '-']) > 10);
        if (hasZone && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Danish).DateTime);
        return DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    /// <summary>Like <see cref="DanishDate"/>; Settl writes "no end" as year 9999, which is no value.</summary>
    public static DateOnly? DanishOpenEnd(JsonNode? node) =>
        Str(node) is { } s && s.StartsWith("9999", StringComparison.Ordinal) ? null : DanishDate(node);

    public static IEnumerable<JsonNode?> Items(JsonNode? node) => node as JsonArray ?? [];
}
