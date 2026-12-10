using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataMigration.Domain.Supply;

namespace DataMigration.ToSonWin;

/// <summary>
/// Domain → SonWin customer data model, and the model as JSON.
///
/// <para>On the wire every null, empty list and empty object is left out, so an absent field means
/// the source had no value for it. Dates are <c>yyyy-MM-dd</c>.</para>
/// </summary>
public static class SonWinCustomerModel
{
    /// <summary>Name of the model, for manifests.</summary>
    public const string Name = "sonwin-customer";

    /// <summary>
    /// The version of the rules that produce the model: which customers, which fields and how each is
    /// derived, in customers.jsonl. Raise it
    /// with every change to the output, and record the change with the new version in the project's
    /// rules for the customer export.
    /// </summary>
    public const int RulesVersion = 7;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static SonWinCustomer Map(SupplyCustomer customer) => new()
    {
        CustomerNumber = customer.CustomerNumber,
        CustomerType = customer.CustomerType,
        Cpr = customer.Cpr,
        Cvr = customer.Cvr,
        Name = customer.Name,
        SupplementaryName = customer.SupplementaryName,
        Attention = customer.Attention,
        Phone = customer.Phone,
        Cellphone = customer.Cellphone,
        Email = customer.Email,
        CustomerGroup = customer.CustomerGroup,
        CustomerSegment = customer.Segment,
        OwnerCustomerNumber = customer.OwnerCustomerNumber,
        SettlementSchedule = customer.SettlementSchedule is { } s
            ? new SonWinSettlementSchedule
            {
                Name = s.Name,
                ExternalName = s.ExternalName,
                FinalSettlementPeriodType = s.FinalSettlementPeriodType,
                OnAccountPeriodType = s.OnAccountPeriodType,
            }
            : null,
        ManualApprovalRequired = customer.ManualApprovalRequired,
        Address = Address(customer.Address),
        MeteringPoints = [.. customer.MeteringPoints.Select(mp => MeteringPoint(mp, customer.Contracts))],
        Payers = [.. customer.Payers.Select(Payer)],
        Contracts = [.. customer.Contracts.Select(Contract)],
        PriceLists = [.. customer.PriceLists.Select(p => new SonWinPriceList
        {
            PriceList = p.PriceList,
            ProductElement = p.ProductElement,
            Contract = p.ContractName,
            PriceArea = p.PriceArea,
            Start = p.Start,
            End = p.End,
        })],
        PaymentAgreements = [.. customer.PaymentAgreements.Select(a => new SonWinPaymentAgreement
        {
            MeteringPoint = a.MeteringPoint,
            JointInvoiceNumber = a.JointInvoiceNumber,
            ExternalCustomerNumber = a.ExternalCustomerNumber,
            PaymentMethod = a.PaymentMethod,
            AgreementNumber = a.AgreementNumber,
            AgreementType = a.AgreementType,
            LastUpdated = a.LastUpdated,
        })],
        ExtraInvoiceLines = [.. customer.ExtraInvoiceLines.Select(l => new SonWinExtraInvoiceLine
        {
            Start = l.Start,
            End = l.End,
            Text = l.Text,
            ProductElement = l.ProductElement,
            Quantity = l.Quantity,
            Unit = l.Unit,
            Price = l.Price,
            Vat = l.VatPercentage,
            Status = l.Status,
            Origin = l.Origin,
        })],
        Errors = [.. customer.ReadErrors.Select(e => new SonWinReadError { Section = e.Section, Error = e.Error })],
    };

    /// <summary>The customer as one JSON object, nulls and empties left out.</summary>
    public static JsonObject ToJson(SonWinCustomer customer) =>
        (JsonObject)Prune(JsonSerializer.SerializeToNode(customer, JsonOptions))!;

    private static SonWinMeteringPoint MeteringPoint(SupplyMeteringPoint mp, IReadOnlyList<SupplyContract> contracts) => new()
    {
        MeteringPointId = mp.Identification,
        InstallationNumber = mp.InstallationNumber,
        InstallationAddress = Address(mp.InstallationAddress),
        Consumer = mp.Consumer is { } c
            ? new SonWinConsumer
            {
                Name = c.Name,
                Cpr = c.Cpr,
                Cvr = c.Cvr,
                SecondName = c.SecondName,
                SecondCpr = c.SecondCpr,
                SupplyStart = c.SupplyStart,
                Category = c.Category,
                ElectricalHeating = c.ElectricalHeating,
            }
            : null,
        DeliveryStatus = mp.Delivery is { } d
            ? new SonWinDeliveryStatus
            {
                InDelivery = d.InDelivery,
                Start = d.Start,
                Stop = d.Stop,
                StartReason = d.StartReason,
                StopReason = d.StopReason,
            }
            : null,
        ConnectionStatus = mp.ConnectionStatus,
        Remark = mp.Remark,
        PriceArea = mp.PriceArea,
        GridArea = mp.GridArea,
        BalanceSupplier = mp.BalanceSupplier,
        NetSettlementGroup = mp.NetSettlementGroup,
        SettlementMethod = mp.SettlementMethod,
        Type = mp.Type,
        SubType = mp.SubType,
        Meters = [.. mp.Meters.Select(m => new SonWinMeter
        {
            MeterNumber = m.MeterNumber,
            MeterType = m.MeterType,
            Reading = m.ReadingOccurrence,
        })],
        EstimatedAnnualConsumption = mp.EstimatedAnnualConsumption is { } q
            ? new SonWinQuantity { Value = q.Value, Unit = q.Unit }
            : null,
        // Each contract's periods on this metering point, in contract order.
        Contracts = [.. contracts.SelectMany(k => k.MeteringPoints
            .Where(l => mp.Identification != null && l.Identification == mp.Identification)
            .Select(l => new SonWinMeteringPointContract
            {
                Name = k.Name,
                Description = k.Description,
                OnMeteringPointFrom = l.From,
                OnMeteringPointTo = l.To,
                SettlementFrequency = k.FinalSettlement?.Frequency,
                OnAccountFrequency = k.OnAccountSettlement?.Frequency,
            }))],
        MarketPriceLists = [.. mp.MarketCharges.Select(x => new SonWinMarketPriceList
        {
            PriceListId = x.ChargeId,
            Type = x.Type,
            ChargeOwner = x.ChargeOwner,
            Start = x.Start,
            End = x.End,
            ChargeOccurrences = x.Occurrences,
            Name = x.Name,
            Description = x.Description,
        })],
        SettlementGroups = mp.SettlementGroups,
        Billing = mp.Billing is { } b
            ? new SonWinMeteringPointBilling
            {
                Currency = b.Currency,
                JointInvoice = b.JointInvoice,
                JointInvoiceNumber = b.JointInvoiceNumber,
                IgnoreInBilling = b.IgnoreInBilling,
                ExemptFromVat = b.ExemptFromVat,
                Exemptions = [.. b.Exemptions.Select(e => new SonWinExemption { Type = e.Type, Percentage = e.Percentage })],
            }
            : null,
    };

    private static SonWinPayer Payer(SupplyPayer p) => new()
    {
        PayerId = p.PayerNumber,
        PayerType = p.PayerType,
        Primary = p.Primary,
        AutomaticallyApproveInvoices = p.AutomaticallyApproveInvoices,
        Cpr = p.Cpr,
        Cvr = p.Cvr,
        Name = p.Name,
        SupplementaryName = p.SupplementaryName,
        Attention = p.Attention,
        Address = Address(p.Address),
        Email = p.Email,
        Cellphone = p.Cellphone,
        InvoiceLanguage = p.InvoiceLanguage,
        InvoiceChannel = p.InvoiceChannel,
        PaymentChannel = p.PaymentChannel,
        PaymentAgreement = p.PaymentAgreement,
        Ean = p.Ean,
        RegNumber = p.RegNumber,
        AccountNumber = p.AccountNumber,
        MeteringPoints = p.MeteringPoints,
    };

    private static SonWinContract Contract(SupplyContract c) => new()
    {
        Name = c.Name,
        OrderNumber = c.OrderNumber,
        Category = c.Category,
        Country = c.Country,
        TypeOfContractElements = c.TypeOfContractElements,
        CommodityType = c.CommodityType,
        Description = c.Description,
        QuantityDistributionType = c.QuantityDistributionType,
        FinalSettlement = Settlement(c.FinalSettlement),
        OnAccountSettlement = Settlement(c.OnAccountSettlement),
        Lines = [.. c.Lines.Select(l => new SonWinContractLine
        {
            Start = l.Start,
            End = l.End,
            Text = l.Text,
            ProductElement = l.ProductElement,
            Product = l.Product,
            UnitPrice = l.UnitPrice,
            UnitPriceCurrency = l.UnitPriceCurrency,
            UnitPriceQuantityUnit = l.UnitPriceQuantityUnit,
            FixedNumber = l.FixedNumber,
            FixedNumberUnit = l.FixedNumberUnit,
            Coverage = l.Coverage,
            Category = l.Category,
            ProfitSplit = l.ProfitSplit,
            VolumeFlexibility = l.VolumeFlexibility,
            LastUpdated = l.LastUpdated,
        })],
        MeteringPoints = [.. c.MeteringPoints.Select(l => new SonWinContractMeteringPoint
        {
            MeteringPointId = l.Identification,
            From = l.From,
            To = l.To,
        })],
    };

    private static SonWinSettlement? Settlement(SettlementTerms? t) => t == null ? null : new SonWinSettlement
    {
        Frequency = t.Frequency,
        PaymentTerms = t.PaymentTerms,
        PaymentTermsOffset = t.PaymentTermsOffset,
    };

    private static SonWinAddress? Address(SupplyAddress? a) => a == null ? null : new SonWinAddress
    {
        Street = a.Street,
        HouseNumber = a.HouseNumber,
        Floor = a.Floor,
        Room = a.Room,
        CitySubDivision = a.CitySubDivision,
        PostalCode = a.PostalCode,
        City = a.City,
        CountryCode = a.CountryCode,
        MunicipalityCode = a.MunicipalityCode,
        StreetCode = a.StreetCode,
        DarId = a.DarId,
    };

    /// <summary>Drops nulls, empty lists and objects left empty, all the way down.</summary>
    private static JsonNode? Prune(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var kept = new JsonObject();
                foreach (var (name, child) in obj.ToList())
                {
                    obj.Remove(name);
                    var pruned = Prune(child);
                    if (pruned is null or JsonArray { Count: 0 } or JsonObject { Count: 0 }) continue;
                    kept[name] = pruned;
                }
                return kept;
            case JsonArray array:
                var items = array.ToList();
                array.Clear();
                return new JsonArray(items.Select(Prune).Where(i => i is not (null or JsonObject { Count: 0 })).ToArray());
            default:
                return node;
        }
    }
}
