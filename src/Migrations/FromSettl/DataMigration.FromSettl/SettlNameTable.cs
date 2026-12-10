namespace DataMigration.FromSettl;

/// <summary>A settlement schedule as the name table gives it: the fields Settl's schedule list would.</summary>
public sealed record SettlScheduleName
{
    public string? Name { get; init; }
    public string? ExternalName { get; init; }
    public string? FinalSettlementPeriodType { get; init; }
    public string? OnAccountPeriodType { get; init; }
}

/// <summary>
/// Names for Settl ids that Settl itself cannot name on a gateway (the customer segment and settlement
/// schedule lists answer 404 in production since 2026-11-17). Kept by hand in <c>settl-names.json</c>
/// next to the exe, from Settl's web interface. A name Settl gives in the read always wins; the table
/// only fills what is missing, so it falls out of use once Settl publishes the lists.
/// </summary>
public sealed record SettlNameTable
{
    /// <summary>Customer segment id → name.</summary>
    public IReadOnlyDictionary<string, string> CustomerSegments { get; init; } = new Dictionary<string, string>();

    /// <summary>Settlement schedule id → schedule.</summary>
    public IReadOnlyDictionary<string, SettlScheduleName> SettlementSchedules { get; init; } = new Dictionary<string, SettlScheduleName>();

    public static readonly SettlNameTable Empty = new();

    public string? Segment(Guid? id) => id is { } g ? Find(CustomerSegments, g) : null;

    public SettlScheduleName? Schedule(Guid? id) => id is { } g ? Find(SettlementSchedules, g) : null;

    private static T? Find<T>(IReadOnlyDictionary<string, T> table, Guid id) where T : class =>
        table.FirstOrDefault(kv => Guid.TryParse(kv.Key, out var key) && key == id).Value;
}
