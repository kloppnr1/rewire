namespace DataMigration.ToSonWin;

// The SonWin customer data model: EWII's exchange format for one customer, as delivered to their
// tools. Property order is the order on the wire. Saving it (JSON Lines, CSV, Excel) and delivering
// it are not part of this model; see DataMigration.Output.
//
// A change to a field, its meaning or its derivation is a new rules version
// (SonWinCustomerModel.RulesVersion), so a reader can tell which rules produced a file.

public sealed record SonWinCustomer
{
    public string? CustomerNumber { get; init; }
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
    public string? CustomerSegment { get; init; }
    public string? OwnerCustomerNumber { get; init; }
    public SonWinSettlementSchedule? SettlementSchedule { get; init; }
    public string? ManualApprovalRequired { get; init; }
    public SonWinAddress? Address { get; init; }
    public IReadOnlyList<SonWinMeteringPoint> MeteringPoints { get; init; } = [];
    public IReadOnlyList<SonWinPayer> Payers { get; init; } = [];
    public IReadOnlyList<SonWinContract> Contracts { get; init; } = [];
    public IReadOnlyList<SonWinPriceList> PriceLists { get; init; } = [];
    public IReadOnlyList<SonWinPaymentAgreement> PaymentAgreements { get; init; } = [];
    public IReadOnlyList<SonWinExtraInvoiceLine> ExtraInvoiceLines { get; init; } = [];
    public IReadOnlyList<SonWinReadError> Errors { get; init; } = [];
}

public sealed record SonWinSettlementSchedule
{
    public string? Name { get; init; }
    public string? ExternalName { get; init; }
    public string? FinalSettlementPeriodType { get; init; }
    public string? OnAccountPeriodType { get; init; }
}

public sealed record SonWinAddress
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

public sealed record SonWinMeteringPoint
{
    /// <summary>The 18-digit metering point identification.</summary>
    public string? MeteringPointId { get; init; }
    public string? InstallationNumber { get; init; }
    public SonWinAddress? InstallationAddress { get; init; }
    public SonWinConsumer? Consumer { get; init; }
    public SonWinDeliveryStatus? DeliveryStatus { get; init; }
    public string? ConnectionStatus { get; init; }
    public string? Remark { get; init; }
    public string? PriceArea { get; init; }
    public string? GridArea { get; init; }

    /// <summary>The balance supplier as the source identifies it.</summary>
    public string? BalanceSupplier { get; init; }

    /// <summary>The net settlement group (e.g. GroupSix); absent when the metering point is in none.</summary>
    public string? NetSettlementGroup { get; init; }
    public string? SettlementMethod { get; init; }
    public string? Type { get; init; }
    public string? SubType { get; init; }
    public IReadOnlyList<SonWinMeter> Meters { get; init; } = [];
    public SonWinQuantity? EstimatedAnnualConsumption { get; init; }
    public IReadOnlyList<SonWinMeteringPointContract> Contracts { get; init; } = [];
    public IReadOnlyList<SonWinMarketPriceList> MarketPriceLists { get; init; } = [];
    public IReadOnlyList<string> SettlementGroups { get; init; } = [];
    public SonWinMeteringPointBilling? Billing { get; init; }
}

public sealed record SonWinConsumer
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

public sealed record SonWinDeliveryStatus
{
    public bool? InDelivery { get; init; }
    public DateOnly? Start { get; init; }
    public DateOnly? Stop { get; init; }
    public string? StartReason { get; init; }
    public string? StopReason { get; init; }
}

public sealed record SonWinMeter
{
    public string? MeterNumber { get; init; }
    public string? MeterType { get; init; }
    public string? Reading { get; init; }
}

public sealed record SonWinQuantity
{
    public decimal? Value { get; init; }
    public string? Unit { get; init; }
}

/// <summary>A contract as it applies to one metering point: which contract, and from when to when.</summary>
public sealed record SonWinMeteringPointContract
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public DateOnly? OnMeteringPointFrom { get; init; }
    public DateOnly? OnMeteringPointTo { get; init; }
    public string? SettlementFrequency { get; init; }
    public string? OnAccountFrequency { get; init; }
}

public sealed record SonWinMarketPriceList
{
    public string? PriceListId { get; init; }
    public string? Type { get; init; }
    public string? ChargeOwner { get; init; }
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
    public int? ChargeOccurrences { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
}

public sealed record SonWinMeteringPointBilling
{
    public string? Currency { get; init; }
    public bool? JointInvoice { get; init; }
    public string? JointInvoiceNumber { get; init; }
    public bool? IgnoreInBilling { get; init; }
    public bool? ExemptFromVat { get; init; }
    public IReadOnlyList<SonWinExemption> Exemptions { get; init; } = [];
}

public sealed record SonWinExemption
{
    public string? Type { get; init; }
    public decimal? Percentage { get; init; }
}

public sealed record SonWinPayer
{
    public string? PayerId { get; init; }
    public string? PayerType { get; init; }
    public bool? Primary { get; init; }
    public bool? AutomaticallyApproveInvoices { get; init; }
    public string? Cpr { get; init; }
    public string? Cvr { get; init; }
    public string? Name { get; init; }
    public string? SupplementaryName { get; init; }
    public string? Attention { get; init; }
    public SonWinAddress? Address { get; init; }
    public string? Email { get; init; }
    public string? Cellphone { get; init; }

    /// <summary>The language of the payer's invoices (da, en, ...).</summary>
    public string? InvoiceLanguage { get; init; }
    public string? InvoiceChannel { get; init; }
    public string? PaymentChannel { get; init; }
    public string? PaymentAgreement { get; init; }
    public string? Ean { get; init; }
    public string? RegNumber { get; init; }
    public string? AccountNumber { get; init; }

    /// <summary>Identifications of the metering points this payer pays for.</summary>
    public IReadOnlyList<string> MeteringPoints { get; init; } = [];
}

public sealed record SonWinContract
{
    public string? Name { get; init; }
    public string? OrderNumber { get; init; }
    public string? Category { get; init; }
    public string? Country { get; init; }
    public string? TypeOfContractElements { get; init; }
    public string? CommodityType { get; init; }
    public string? Description { get; init; }
    public string? QuantityDistributionType { get; init; }
    public SonWinSettlement? FinalSettlement { get; init; }
    public SonWinSettlement? OnAccountSettlement { get; init; }
    public IReadOnlyList<SonWinContractLine> Lines { get; init; } = [];

    /// <summary>The metering points this contract is on, each with its period there. This is the
    /// link from a metering point to the contract's lines and settlement terms; the copy under
    /// <see cref="SonWinMeteringPoint.Contracts"/> names the contract only, and names can repeat.</summary>
    public IReadOnlyList<SonWinContractMeteringPoint> MeteringPoints { get; init; } = [];
}

/// <summary>A contract on one metering point from <see cref="From"/> to <see cref="To"/>, the first day
/// it no longer applies (absent: open end).</summary>
public sealed record SonWinContractMeteringPoint
{
    /// <summary>The 18-digit metering point identification.</summary>
    public string? MeteringPointId { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
}

public sealed record SonWinSettlement
{
    public string? Frequency { get; init; }
    public int? PaymentTerms { get; init; }
    public string? PaymentTermsOffset { get; init; }
}

public sealed record SonWinContractLine
{
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
    public string? Text { get; init; }
    public string? ProductElement { get; init; }
    public string? Product { get; init; }
    public decimal? UnitPrice { get; init; }
    public string? UnitPriceCurrency { get; init; }
    public string? UnitPriceQuantityUnit { get; init; }

    /// <summary>A fixed quantity on the line (Settl FixedNumber), e.g. the kWh of a financial fixed price.</summary>
    public decimal? FixedNumber { get; init; }
    public string? FixedNumberUnit { get; init; }
    public decimal? Coverage { get; init; }
    public string? Category { get; init; }
    public decimal? ProfitSplit { get; init; }
    public decimal? VolumeFlexibility { get; init; }
    public DateOnly? LastUpdated { get; init; }
}

public sealed record SonWinPriceList
{
    public string? PriceList { get; init; }
    public string? ProductElement { get; init; }
    public string? Contract { get; init; }
    public string? PriceArea { get; init; }
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
}

public sealed record SonWinPaymentAgreement
{
    public string? MeteringPoint { get; init; }
    public string? JointInvoiceNumber { get; init; }
    public string? ExternalCustomerNumber { get; init; }
    public string? PaymentMethod { get; init; }
    public string? AgreementNumber { get; init; }
    public string? AgreementType { get; init; }
    public string? LastUpdated { get; init; }
}

public sealed record SonWinExtraInvoiceLine
{
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
    public string? Text { get; init; }
    public string? ProductElement { get; init; }
    public decimal? Quantity { get; init; }
    public string? Unit { get; init; }
    public decimal? Price { get; init; }
    public decimal? Vat { get; init; }
    public string? Status { get; init; }
    public string? Origin { get; init; }
}

/// <summary>A part of the customer the source could not read. A customer with errors fails a delivery.</summary>
public sealed record SonWinReadError
{
    public string? Section { get; init; }
    public string? Error { get; init; }
}
