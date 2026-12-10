namespace DataMigration.Domain.Supply;

/// <summary>
/// An electricity metering point the customer is supplied on today. Contracts on it are on
/// <see cref="SupplyContract.MeteringPoints"/>, by <see cref="Identification"/>.
/// </summary>
public sealed record SupplyMeteringPoint
{
    /// <summary>The 18-digit metering point identification. Null only when the source has none.</summary>
    public string? Identification { get; init; }
    public string? InstallationNumber { get; init; }
    public SupplyAddress? InstallationAddress { get; init; }
    public Consumer? Consumer { get; init; }
    public DeliveryPeriod? Delivery { get; init; }
    public string? ConnectionStatus { get; init; }
    public string? Remark { get; init; }
    public string? PriceArea { get; init; }
    public string? GridArea { get; init; }

    /// <summary>The balance supplier as the source identifies it (Settl has no name or GLN for it).</summary>
    public string? BalanceSupplier { get; init; }

    /// <summary>The net settlement group (e.g. GroupSix); null when the metering point is in none.</summary>
    public string? NetSettlementGroup { get; init; }
    public string? SettlementMethod { get; init; }
    public string? Type { get; init; }
    public string? SubType { get; init; }
    public IReadOnlyList<MeterInfo> Meters { get; init; } = [];
    public Quantity? EstimatedAnnualConsumption { get; init; }

    /// <summary>Charges on the metering point from the market: grid tariffs, subscriptions, fees.</summary>
    public IReadOnlyList<MarketCharge> MarketCharges { get; init; } = [];

    /// <summary>Names of the settlement groups the metering point is in.</summary>
    public IReadOnlyList<string> SettlementGroups { get; init; } = [];
    public MeteringPointBilling? Billing { get; init; }
}

/// <summary>Who consumes on the metering point, as registered in the market.</summary>
public sealed record Consumer
{
    public string? Name { get; init; }
    public string? Cpr { get; init; }
    public string? Cvr { get; init; }
    public string? SecondName { get; init; }
    public string? SecondCpr { get; init; }
    public DateOnly? SupplyStart { get; init; }
    public string? Category { get; init; }
    public bool? ElectricalHeating { get; init; }
}

/// <summary>The supplier's delivery on the metering point: in delivery or not, and its period.</summary>
public sealed record DeliveryPeriod
{
    public bool? InDelivery { get; init; }
    public DateOnly? Start { get; init; }
    public DateOnly? Stop { get; init; }
    public string? StartReason { get; init; }
    public string? StopReason { get; init; }
}

public sealed record MeterInfo
{
    public string? MeterNumber { get; init; }
    public string? MeterType { get; init; }
    public string? ReadingOccurrence { get; init; }
}

/// <summary>A value with its unit, as the source states it.</summary>
public sealed record Quantity(decimal? Value, string? Unit);

/// <summary>A market charge on a metering point and its period there.</summary>
public sealed record MarketCharge
{
    /// <summary>The charge's own id in the market (e.g. <c>40000</c>), not a source GUID.</summary>
    public string? ChargeId { get; init; }
    public string? Type { get; init; }

    /// <summary>The charge owner's GLN.</summary>
    public string? ChargeOwner { get; init; }
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
    public int? Occurrences { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
}

/// <summary>How the supplier bills the metering point.</summary>
public sealed record MeteringPointBilling
{
    public string? Currency { get; init; }
    public bool? JointInvoice { get; init; }
    public string? JointInvoiceNumber { get; init; }
    public bool? IgnoreInBilling { get; init; }
    public bool? ExemptFromVat { get; init; }
    public IReadOnlyList<Exemption> Exemptions { get; init; } = [];
}

public sealed record Exemption(string? Type, decimal? Percentage);
