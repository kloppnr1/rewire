using System.Text.Json.Nodes;
using DataMigration.Domain.Supply;
using static DataMigration.FromSettl.SettlJson;

namespace DataMigration.FromSettl;

/// <summary>
/// Turns one customer read from Settl (<see cref="SettlCustomerRead"/>: the Settl responses as Settl
/// returned them, with the names the reader resolved) into the domain's <see cref="SupplyCustomer"/>.
///
/// <para>Pure: no Settl calls, so a saved snapshot maps the same way as a live read. Settl GUIDs stay
/// behind; where the reader resolved a name for one (under <c>names</c>), the name is used. Metering
/// points are identified by their 18-digit identification. Dates are Danish calendar dates of the
/// Settl instant; year 9999 is an open end.</para>
/// </summary>
public static class SettlCustomerMapper
{
    public static SupplyCustomer Map(JsonObject raw, SettlNameTable? names = null)
    {
        names ??= SettlNameTable.Empty;
        var customer = raw["customer"];
        var customerV2 = raw["customerV2"];
        var address = customer?["Address"];
        var postal = address?["PostalAddress"];
        var meteringPoints = raw["meteringPoints"] as JsonArray ?? [];
        var contracts = raw["contracts"] as JsonArray ?? [];

        // Settl GUID → 18-digit identification, for the links that name a metering point by GUID.
        var identificationBySettlId = meteringPoints
            .Select(m => (Id: Guid(m?["meteringPointId"]), Identification: Identification(m)))
            .Where(x => x.Id != null)
            .GroupBy(x => x.Id!.Value)
            .ToDictionary(g => g.Key, g => g.First().Identification);

        string? IdentificationOf(JsonNode? link) =>
            Guid(link?["MeteringPointId"]) is { } id && identificationBySettlId.TryGetValue(id, out var ident) ? ident : null;

        return new SupplyCustomer
        {
            CustomerNumber = Str(customer?["CustomerNumber"]) ?? Str(raw["customerNumber"]) ?? Str(raw["customerId"]) ?? "",
            CustomerType = Str(customer?["CustomerType"]),
            Cpr = Str(customerV2?["NationalIdentificationNumber"]),
            Cvr = Str(customer?["VatIdentificationNumber"]),
            Name = Str(postal?["Name1"]?["FullName"]),
            SupplementaryName = Str(postal?["Name2"]?["FullName"]),
            Attention = Str(customer?["CrmData"]?["Attention"]) ?? Str(postal?["AttentionOf"]) ?? Str(postal?["Attention"]),
            Phone = Str(address?["Phone"]),
            Cellphone = Str(address?["Cellphone"]),
            Email = Str(address?["Email"]),
            CustomerGroup = Str(customer?["CrmData"]?["CustomerGroupName"]),
            Segment = Str(raw["names"]?["customerSegment"]) ?? names.Segment(Guid(customer?["CustomerSegmentId"])),
            OwnerCustomerNumber = Str(raw["names"]?["ownerCustomerNumber"]),
            SettlementSchedule = raw["electricitySettlementSchedule"] is JsonObject schedule
                ? new SettlementSchedule
                {
                    Name = Str(schedule["Name"]),
                    ExternalName = Str(schedule["ExternalName"]),
                    FinalSettlementPeriodType = Str(schedule["FinalSettlementPeriodType"]),
                    OnAccountPeriodType = Str(schedule["OnAccountPeriodType"]),
                }
                : names.Schedule(ElectricityScheduleId(raw)) is { } named
                    ? new SettlementSchedule
                    {
                        Name = named.Name,
                        ExternalName = named.ExternalName,
                        FinalSettlementPeriodType = named.FinalSettlementPeriodType,
                        OnAccountPeriodType = named.OnAccountPeriodType,
                    }
                    : null,
            ManualApprovalRequired = Str(customer?["CreditInfo"]?["ManualApprovalRequired"]),
            Address = Address(postal?["PhysicalAddress"]),
            MeteringPoints = [.. meteringPoints.Select(MeteringPoint)],
            Payers = [.. Items(raw["payers"]).Select(p => Payer(p, IdentificationOf))],
            Contracts = [.. contracts.Select(c => Contract(c, IdentificationOf))],
            PriceLists = [.. Items(raw["priceLists"]?["CustomerPriceListAssociations"]).Select(a => PriceList(a, contracts))],
            PaymentAgreements = [.. Items(raw["paymentAgreements"]).Select(a => new PaymentAgreement
            {
                MeteringPoint = Str(a?["MeteringPointIdentification"]),
                JointInvoiceNumber = Str(a?["JointInvoiceNumber"]),
                ExternalCustomerNumber = Str(a?["ExternalCustomerNumber"]),
                PaymentMethod = Str(a?["PaymentMethod"]),
                AgreementNumber = Str(a?["PaymentAgreementNumber"]),
                AgreementType = Str(a?["AgreementType"]),
                LastUpdated = Str(a?["LastUpdated"]),
            })],
            ExtraInvoiceLines = [.. Items(raw["extraInvoiceLines"]).Select(ExtraInvoiceLine)],
            ReadErrors = [.. Items(raw["errors"]).Select(e => new SourceReadError(Str(e?["section"]) ?? "?", Str(e?["error"]) ?? ""))],
        };
    }

    /// <summary>The customer's segment id, as Settl has it on the customer.</summary>
    public static Guid? SegmentId(JsonObject raw) => Guid(raw["customer"]?["CustomerSegmentId"]);

    /// <summary>The customer's electricity settlement schedule id, from its schedule associations.</summary>
    public static Guid? ElectricityScheduleId(JsonObject raw) => Guid(raw["settlementScheduleAssociations"]?["ElectricitySettlementScheduleId"]);

    private static string? Identification(JsonNode? m) =>
        Str(m?["billing"]?["MeteringPointIdentification"]) ?? Str(m?["market"]?["Identification"]?["MeteringPointIdentification"]);

    private static SupplyMeteringPoint MeteringPoint(JsonNode? m)
    {
        var market = m?["market"];
        var billing = m?["billing"];
        var consumer = market?["Consumer"];
        var delivery = market?["DeliveryStatus"];
        var period = delivery?["CalculatedDeliveryPeriod"];
        var characteristics = market?["MeterCharacteristics"];
        var nationalIds = m?["consumerNationalIds"];
        var volume = characteristics?["EstimatedAnnualVolume"];

        return new SupplyMeteringPoint
        {
            Identification = Identification(m),
            InstallationNumber = Str(billing?["InstallationNumber"]) ?? Str(market?["Identification"]?["InstallationNumber"]),
            InstallationAddress = Address(market?["InstallationAddress"]?["Address"]),
            Consumer = new Consumer
            {
                Name = Str(consumer?["FirstConsumerParty"]?["Name"]?["FullName"]),
                Cpr = Str(nationalIds?["FirstConsumerPartyNationalIdentificationNumber"]),
                Cvr = Str(consumer?["FirstConsumerParty"]?["VatIdentificationNumber"]),
                SecondName = Str(consumer?["SecondConsumerParty"]?["Name"]?["FullName"]),
                SecondCpr = Str(nationalIds?["SecondConsumerPartyNationalIdentificationNumber"]),
                SupplyStart = DanishDate(consumer?["SupplyStart"]),
                Category = Str(consumer?["ConsumerCategory"]),
                ElectricalHeating = Bool(consumer?["ElectricalHeating"]),
            },
            Delivery = new DeliveryPeriod
            {
                InDelivery = Bool(delivery?["InDelivery"]),
                Start = DanishDate(period?["Start"]),
                Stop = DanishOpenEnd(period?["Stop"]),
                StartReason = Str(period?["StartReason"]),
                StopReason = Str(period?["StopReason"]),
            },
            ConnectionStatus = Str(market?["ConnectionInfo"]?["ConnectionStatus"]),
            Remark = Str(market?["Notes"]?["Remark"]),
            PriceArea = Str(m?["names"]?["priceArea"]),
            GridArea = Str(m?["names"]?["gridArea"]),
            BalanceSupplier = Str(market?["Grid"]?["BalanceSupplierId"]),
            NetSettlementGroup = NetSettlementGroup(market?["NetSettlementGroup"]),
            SettlementMethod = Str(market?["SettlementMethod"]?["SettlementMethod"]),
            Type = Str(characteristics?["MeteringPointType"]),
            SubType = Str(characteristics?["MeteringPointSubType"]),
            Meters = [.. Items(characteristics?["Meters"]).Select(x => new MeterInfo
            {
                MeterNumber = Str(x?["MeterIdentifier"]),
                MeterType = Str(x?["MeterType"]),
                ReadingOccurrence = Str(x?["MeterReadingOccurrence"]),
            })],
            EstimatedAnnualConsumption = volume == null ? null : new Quantity(Decimal(volume["Value"]), Str(volume["Unit"])),
            MarketCharges = [.. Items(m?["marketPriceLists"]).Select(MarketCharge)],
            SettlementGroups = [.. Items(m?["settlementGroups"]).Select(g => Str(g?["GroupName"])).OfType<string>()],
            Billing = new MeteringPointBilling
            {
                Currency = Str(billing?["BillingConfiguration"]?["Currency"]),
                JointInvoice = Bool(billing?["BillingConfiguration"]?["JointInvoice"]),
                JointInvoiceNumber = Str(billing?["BillingConfiguration"]?["JointInvoiceNumber"]),
                IgnoreInBilling = Bool(billing?["SettlementInfo"]?["IgnoreInBilling"]),
                ExemptFromVat = Bool(billing?["SettlementInfo"]?["ExemptFromVat"]),
                Exemptions = [.. Items(billing?["Exemptions"])
                    .Select(e => new Exemption(Str(e?["ExemptionType"]), Decimal(e?["ExemptionPercentage"])))],
            },
        };
    }

    /// <summary>A market price list on a metering point: the charge (id, type, charge owner GLN), its
    /// period on the metering point, and the price list's name and description.</summary>
    private static MarketCharge MarketCharge(JsonNode? x)
    {
        var association = x?["MeteringPointMarketPriceListAssociation"];
        var info = x?["marketPriceList"]?["PriceInformation"];
        return new MarketCharge
        {
            ChargeId = Str(x?["PriceIdentification"]),
            Type = Str(x?["MarketPriceListType"]),
            ChargeOwner = Str(x?["PriceChargeOwner"]?["Identification"]),
            Start = DanishDate(association?["Start"]),
            End = DanishOpenEnd(association?["End"]),
            Occurrences = Int(association?["ChargeOccurrences"]),
            Name = Str(info?["Name"]),
            Description = Str(info?["Description"]),
        };
    }

    private static SupplyPayer Payer(JsonNode? p, Func<JsonNode?, string?> identificationOf)
    {
        var payer = p?["payer"];
        var billing = payer?["PayerBilling"];
        var info = payer?["PayerInformation"];
        var postal = info?["PostalAddress"];

        return new SupplyPayer
        {
            PayerNumber = Str(info?["PayerIdentifier"]),
            PayerType = Str(billing?["PayerType"]),
            Primary = Bool(payer?["IsPrimaryCustomerPayer"]),
            AutomaticallyApproveInvoices = Bool(payer?["AutomaticallyApproveInvoices"]),
            Cpr = Str(billing?["NationalIdentificationNumber"]),
            Cvr = Str(billing?["VatIdentificationNumber"]) ?? Str(billing?["OrganizationIdentifier"]),
            Name = Str(postal?["Name1"]?["FullName"]),
            SupplementaryName = Str(postal?["Name2"]?["FullName"]),
            Attention = Str(postal?["AttentionOf"]) ?? Str(postal?["Attention"]),
            Address = Address(postal?["PhysicalAddress"]),
            Email = Str(billing?["Email"]),
            Cellphone = Str(billing?["Cellphone"]) ?? Str(info?["Cellphone"]),
            InvoiceLanguage = Str(billing?["InvoiceLanguage"]) ?? Str(info?["InvoiceLanguage"]),
            InvoiceChannel = Str(billing?["InvoiceChannel"]),
            PaymentChannel = Str(billing?["PaymentChannel"]),
            PaymentAgreement = Str(billing?["AgreementIdentifier"]),
            Ean = Str(billing?["ElectronicNumber"]),
            RegNumber = Str(billing?["RegNumber"]),
            AccountNumber = Str(billing?["AccountNumber"]),
            MeteringPoints = [.. Items(p?["meteringPointLinks"]).Select(identificationOf).OfType<string>()],
        };
    }

    /// <summary>
    /// A contract on the customer's metering points: the contract read on its own (<c>contract</c>)
    /// where there is one, else the fields of the metering point contract list; the lines that have
    /// not ended; and its links to the customer's metering points.
    /// </summary>
    private static SupplyContract Contract(JsonNode? c, Func<JsonNode?, string?> identificationOf)
    {
        var detail = c?["contract"];
        return new SupplyContract
        {
            Name = Str(detail?["ContractName"]) ?? Str(c?["ContractName"]),
            OrderNumber = Str(detail?["OrderNumber"]),
            Category = Str(detail?["ContractCategory"]),
            Country = Str(detail?["CountryCode"]),
            TypeOfContractElements = Str(detail?["TypeOfContractElements"]),
            CommodityType = Str(detail?["CommodityType"]),
            Description = Str(detail?["Description"]) ?? Str(c?["ContractDescription"]),
            QuantityDistributionType = Str(detail?["QuantityDistributionType"]),
            FinalSettlement = Settlement(detail?["FinalSettlementInfo"] ?? c?["FinalSettlementInfo"]),
            OnAccountSettlement = Settlement(detail?["OnAccountSettlementInfo"] ?? c?["OnAccountSettlementInfo"]),
            Lines = [.. Items(c?["contractLines"]).Select(l => new ContractLine
            {
                Start = DanishDate(l?["Start"]),
                End = DanishOpenEnd(l?["End"]),
                Text = Str(l?["Text"]),
                ProductElement = Str(l?["ProductElementCode"]),
                Product = Str(l?["ProductName"]),
                UnitPrice = Decimal(l?["UnitPrice"]?["Value"]),
                UnitPriceCurrency = Str(l?["UnitPrice"]?["CurrencyUnit"]),
                UnitPriceQuantityUnit = Str(l?["UnitPrice"]?["QuantityUnit"]),
                FixedNumber = Decimal(l?["FixedNumber"]?["Value"]),
                FixedNumberUnit = Str(l?["FixedNumber"]?["QuantityUnit"]),
                Coverage = Decimal(l?["Coverage"]),
                Category = Str(l?["Category"]),
                ProfitSplit = Decimal(l?["ProfitSplit"]),
                VolumeFlexibility = Decimal(l?["VolumeFlexibility"]),
                LastUpdated = DanishDate(l?["LastUpdated"]),
            })],
            MeteringPoints = [.. Items(c?["MeteringPoints"])
                .Select(l => identificationOf(l) is { } ident
                    ? new ContractMeteringPoint(ident, DanishDate(l?["Start"]), DanishOpenEnd(l?["End"]))
                    : null)
                .OfType<ContractMeteringPoint>()],
        };
    }

    private static SettlementTerms? Settlement(JsonNode? info) => info == null ? null : new SettlementTerms
    {
        Frequency = Str(info["SettlementFrequency"]),
        PaymentTerms = Int(info["PaymentTerms"]),
        PaymentTermsOffset = Str(info["PaymentTermsOffset"]),
    };

    /// <summary>A customer price list association: price list and product element by their codes, the
    /// contract by name when it is one of the exported contracts, and the period.</summary>
    private static CustomerPriceList PriceList(JsonNode? a, JsonArray contracts)
    {
        var contractId = Guid(a?["ContractId"]);
        var contract = contractId == null ? null : contracts.FirstOrDefault(c => Guid(c?["Id"]) == contractId);
        return new CustomerPriceList
        {
            PriceList = Str(a?["names"]?["priceList"]),
            ProductElement = Str(a?["names"]?["productElement"]),
            ContractName = Str(contract?["ContractName"]),
            PriceArea = Str(a?["names"]?["priceArea"]),
            Start = DanishDate(a?["AssociationPeriod"]?["Start"]),
            End = DanishOpenEnd(a?["AssociationPeriod"]?["End"]),
        };
    }

    private static ExtraInvoiceLine ExtraInvoiceLine(JsonNode? l)
    {
        var data = l?["Data"];
        return new ExtraInvoiceLine
        {
            Start = DanishDate(data?["InvoicePeriod"]?["Start"]),
            End = DanishDate(data?["InvoicePeriod"]?["End"]),
            Text = Str(data?["Text"]),
            ProductElement = Str(data?["ProductElementCode"]),
            Quantity = Decimal(data?["Quantity"]?["Value"]),
            Unit = Str(data?["Quantity"]?["Unit"]),
            Price = Decimal(data?["Price"]?["Value"]),
            VatPercentage = Decimal(data?["VatPercentage"]),
            Status = Str(l?["Status"]),
            Origin = Str(data?["Origin"]),
        };
    }

    /// <summary>Settl's net settlement group section: the group is its one value besides the period
    /// fields; a plain string is taken as it is.</summary>
    private static string? NetSettlementGroup(JsonNode? node) => node switch
    {
        JsonValue => Str(node),
        JsonObject o => o.Where(p => p.Key is not ("Start" or "End" or "MarketUpdate"))
            .Select(p => Str(p.Value)).FirstOrDefault(v => v != null),
        _ => null,
    };

    private static SupplyAddress? Address(JsonNode? a) => a == null ? null : new SupplyAddress
    {
        Street = Str(a["StreetName"]),
        HouseNumber = Str(a["BuildingNumber"]),
        Floor = Str(a["BuildingFloor"]),
        Room = Str(a["RoomIdentification"]),
        CitySubDivision = Str(a["CitySubDivisionName"]),
        PostalCode = Str(a["PostalCode"]),
        City = Str(a["City"]),
        CountryCode = Str(a["CountryCode"]),
        MunicipalityCode = Str(a["MunicipalityCode"]),
        StreetCode = Str(a["StreetCode"]),
        DarId = Str(a["AddressIdentifier"]?["Identification"]),
    };
}
