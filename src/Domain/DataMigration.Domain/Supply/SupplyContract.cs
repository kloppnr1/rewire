namespace DataMigration.Domain.Supply;

/// <summary>
/// A contract (the product) on one or more of the customer's metering points, with its settlement
/// terms and the lines that have not ended. <see cref="MeteringPoints"/> holds only links to the
/// customer's metering points that have not ended.
/// </summary>
public sealed record SupplyContract
{
    public string? Name { get; init; }
    public string? OrderNumber { get; init; }
    public string? Category { get; init; }
    public string? Country { get; init; }
    public string? TypeOfContractElements { get; init; }
    public string? CommodityType { get; init; }
    public string? Description { get; init; }
    public string? QuantityDistributionType { get; init; }
    public SettlementTerms? FinalSettlement { get; init; }
    public SettlementTerms? OnAccountSettlement { get; init; }
    public IReadOnlyList<ContractLine> Lines { get; init; } = [];
    public IReadOnlyList<ContractMeteringPoint> MeteringPoints { get; init; } = [];
}

public sealed record SettlementTerms
{
    public string? Frequency { get; init; }
    public int? PaymentTerms { get; init; }
    public string? PaymentTermsOffset { get; init; }
}

/// <summary>The contract on one metering point from <see cref="From"/> to <see cref="To"/>, the first day
/// it no longer applies (null: open end).</summary>
public sealed record ContractMeteringPoint(string Identification, DateOnly? From, DateOnly? To);

public sealed record ContractLine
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

/// <summary>A price list on the customer, by its code, optionally bound to one of its contracts.</summary>
public sealed record CustomerPriceList
{
    public string? PriceList { get; init; }
    public string? ProductElement { get; init; }

    /// <summary>The name of the contract it belongs to, when that contract is one of the customer's.</summary>
    public string? ContractName { get; init; }
    public string? PriceArea { get; init; }
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
}

/// <summary>
/// A payment agreement (direct debit or similar), bound either to a metering point or to a joint
/// invoice number. <see cref="LastUpdated"/> is the source's local time in ISO form, as given.
/// </summary>
public sealed record PaymentAgreement
{
    public string? MeteringPoint { get; init; }
    public string? JointInvoiceNumber { get; init; }
    public string? ExternalCustomerNumber { get; init; }
    public string? PaymentMethod { get; init; }
    public string? AgreementNumber { get; init; }
    public string? AgreementType { get; init; }
    public string? LastUpdated { get; init; }
}

/// <summary>A one-off line to put on the customer's next invoice.</summary>
public sealed record ExtraInvoiceLine
{
    public DateOnly? Start { get; init; }
    public DateOnly? End { get; init; }
    public string? Text { get; init; }
    public string? ProductElement { get; init; }
    public decimal? Quantity { get; init; }
    public string? Unit { get; init; }
    public decimal? Price { get; init; }
    public decimal? VatPercentage { get; init; }
    public string? Status { get; init; }
    public string? Origin { get; init; }
}

/// <summary>A party that pays for some of the customer's metering points.</summary>
public sealed record SupplyPayer
{
    public string? PayerNumber { get; init; }
    public string? PayerType { get; init; }
    public bool? Primary { get; init; }
    public bool? AutomaticallyApproveInvoices { get; init; }
    public string? Cpr { get; init; }
    public string? Cvr { get; init; }
    public string? Name { get; init; }
    public string? SupplementaryName { get; init; }
    public string? Attention { get; init; }
    public SupplyAddress? Address { get; init; }
    public string? Email { get; init; }
    public string? Cellphone { get; init; }

    /// <summary>The language of the payer's invoices (da, en, ...).</summary>
    public string? InvoiceLanguage { get; init; }
    public string? InvoiceChannel { get; init; }
    public string? PaymentChannel { get; init; }
    public string? PaymentAgreement { get; init; }

    /// <summary>The 13-digit EAN for e-invoicing.</summary>
    public string? Ean { get; init; }
    public string? RegNumber { get; init; }
    public string? AccountNumber { get; init; }

    /// <summary>Identifications of the metering points this payer pays for.</summary>
    public IReadOnlyList<string> MeteringPoints { get; init; } = [];
}
