namespace DataMigration.Domain.Supply;

/// <summary>
/// A customer as it stands today in an electricity supplier's books: the customer, the metering
/// points it is supplied on, its payers, the contracts on those metering points, its price lists,
/// payment agreements and extra invoice lines. Current state only: what has ended is not here.
///
/// <para>Source-neutral. A <c>From</c> side builds it from a system (FromSettl from Settl); a
/// <c>To</c> side reads only this (ToSonWin). Codes and enumerations keep the source's vocabulary
/// as strings (for example <c>"Quarterly"</c>), so nothing is lost or reinterpreted on the way.</para>
///
/// <para>Dates are calendar dates already resolved by the source side; an open end is null.
/// Metering points are identified by their 18-digit identification, never by a source GUID.</para>
/// </summary>
public sealed record SupplyCustomer
{
    public required string CustomerNumber { get; init; }
    public string? CustomerType { get; init; }
    public string? Cpr { get; init; }
    public string? Cvr { get; init; }
    public string? Name { get; init; }
    public string? SupplementaryName { get; init; }

    /// <summary>The attention line (Att.) for letters to the customer.</summary>
    public string? Attention { get; init; }
    public string? Phone { get; init; }
    public string? Cellphone { get; init; }
    public string? Email { get; init; }
    public string? CustomerGroup { get; init; }
    public string? Segment { get; init; }

    /// <summary>The customer number of the customer this one is placed under, if any.</summary>
    public string? OwnerCustomerNumber { get; init; }

    public SettlementSchedule? SettlementSchedule { get; init; }
    public string? ManualApprovalRequired { get; init; }
    public SupplyAddress? Address { get; init; }
    public IReadOnlyList<SupplyMeteringPoint> MeteringPoints { get; init; } = [];
    public IReadOnlyList<SupplyPayer> Payers { get; init; } = [];
    public IReadOnlyList<SupplyContract> Contracts { get; init; } = [];
    public IReadOnlyList<CustomerPriceList> PriceLists { get; init; } = [];
    public IReadOnlyList<PaymentAgreement> PaymentAgreements { get; init; } = [];
    public IReadOnlyList<ExtraInvoiceLine> ExtraInvoiceLines { get; init; } = [];

    /// <summary>Parts the source could not read for this customer. Empty on a clean read.</summary>
    public IReadOnlyList<SourceReadError> ReadErrors { get; init; } = [];
}

/// <summary>A part of a customer the source side could not read: where, and the error.</summary>
public sealed record SourceReadError(string Section, string Error);

/// <summary>An address; every part optional. <see cref="DarId"/> is the Danish address register id.</summary>
public sealed record SupplyAddress
{
    public string? Street { get; init; }
    public string? HouseNumber { get; init; }
    public string? Floor { get; init; }
    public string? Room { get; init; }

    /// <summary>The supplementary town name (Danish "supplerende bynavn").</summary>
    public string? CitySubDivision { get; init; }
    public string? PostalCode { get; init; }
    public string? City { get; init; }
    public string? CountryCode { get; init; }
    public string? MunicipalityCode { get; init; }
    public string? StreetCode { get; init; }
    public string? DarId { get; init; }
}

/// <summary>How often the customer is settled: the schedule's name and its period types.</summary>
public sealed record SettlementSchedule
{
    public string? Name { get; init; }
    public string? ExternalName { get; init; }
    public string? FinalSettlementPeriodType { get; init; }
    public string? OnAccountPeriodType { get; init; }
}
