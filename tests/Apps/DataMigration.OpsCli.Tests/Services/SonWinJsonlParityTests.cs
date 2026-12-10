using System.Text.Json;
using System.Text.Json.Nodes;
using DataMigration.Domain.Supply;
using DataMigration.FromSettl;
using DataMigration.Output;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.Tests.Services;

/// <summary>
/// customers.jsonl is complete: a reader that has only the file gets back every field, and the
/// fields a consumer builds its own formats from (rules version 7) are on the line where it looks.
/// </summary>
public class SonWinJsonlParityTests
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static string Source(params string[] parts) =>
        Path.GetFullPath(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", .. parts]));

    private static IEnumerable<SupplyCustomer> GoldenCustomers() =>
        JsonNode.Parse(File.ReadAllText(Source("Fixtures", "SonWin", "settl-customers.json")))!.AsArray()
            .Select(n => new SettlCustomerRead((JsonObject)n!).ToDomain());

    private static string Line(SonWinCustomer c) => JsonLinesWriter.ToLine(SonWinCustomerModel.ToJson(c));

    /// <summary>Read back into the model and written again, a line comes out the same: nothing is lost on the way.</summary>
    [Fact]
    public void Every_line_reads_back_into_the_model_without_loss()
    {
        var customers = GoldenCustomers().Append(Full()).ToList();
        Assert.Equal(3, customers.Count);
        foreach (var customer in customers)
        {
            var line = Line(SonWinCustomerModel.Map(customer));
            var read = JsonSerializer.Deserialize<SonWinCustomer>(line, ReadOptions)!;
            Assert.Equal(line, Line(read));
        }
    }

    [Fact]
    public void The_line_carries_the_fields_added_in_rules_version_7()
    {
        var json = JsonNode.Parse(Line(SonWinCustomerModel.Map(Full())))!;
        string? At(JsonNode? node) => node?.GetValue<string>();

        Assert.Equal(7, SonWinCustomerModel.RulesVersion);
        Assert.Equal("Att. Indkøb", At(json["attention"]));
        Assert.Equal("Øby", At(json["address"]!["citySubDivision"]));

        var mp = json["meteringPoints"]![0]!;
        Assert.Equal("Nørreby", At(mp["installationAddress"]!["citySubDivision"]));
        Assert.Equal("BS-TEST", At(mp["balanceSupplier"]));
        Assert.Equal("GroupSix", At(mp["netSettlementGroup"]));

        var payer = json["payers"]![1]!;
        Assert.Equal("Att. Bogholderi", At(payer["attention"]));
        Assert.Equal("Søby", At(payer["address"]!["citySubDivision"]));
        Assert.Equal("+4500000009", At(payer["cellphone"]));
        Assert.Equal("en", At(payer["invoiceLanguage"]));

        var financial = json["contracts"]![3]!["lines"]![1]!;
        Assert.Equal(2_800_000m, financial["fixedNumber"]!.GetValue<decimal>());
        Assert.Equal("KWh", At(financial["fixedNumberUnit"]));
    }

    /// <summary>Two contracts share a name. Each lists its own metering point and period next to its own
    /// lines and terms, so a reader never has to match contracts by name.</summary>
    [Fact]
    public void Each_contract_lists_its_metering_points_even_when_names_repeat()
    {
        var contracts = JsonNode.Parse(Line(SonWinCustomerModel.Map(Full())))!["contracts"]!.AsArray()
            .Where(k => (string?)k!["name"] == "E Erhverv Kvartal").ToList();
        Assert.Equal(2, contracts.Count);

        var first = contracts[0]!;
        Assert.Single(first["meteringPoints"]!.AsArray());
        Assert.Equal(Mp1, (string?)first["meteringPoints"]![0]!["meteringPointId"]);
        Assert.Equal("2026-10-01", (string?)first["meteringPoints"]![0]!["from"]);
        Assert.Equal("2027-01-01", (string?)first["meteringPoints"]![0]!["to"]);
        Assert.Equal("CurrentMonth", (string?)first["finalSettlement"]!["paymentTermsOffset"]);
        Assert.Equal(1.1m, first["lines"]![0]!["unitPrice"]!.GetValue<decimal>());

        var second = contracts[1]!;
        Assert.Single(second["meteringPoints"]!.AsArray());
        Assert.Equal(Mp2, (string?)second["meteringPoints"]![0]!["meteringPointId"]);
        Assert.Equal("2026-07-01", (string?)second["meteringPoints"]![0]!["from"]);
        Assert.Null(second["meteringPoints"]![0]!["to"]);
        Assert.Equal("Days", (string?)second["finalSettlement"]!["paymentTermsOffset"]);
        Assert.Equal(2.2m, second["lines"]![0]!["unitPrice"]!.GetValue<decimal>());
    }

    private const string Mp1 = "571313100000000017";
    private const string Mp2 = "571313100000000024";

    private static SupplyAddress Address(string street, string sted) => new()
    {
        Street = street, HouseNumber = "12B", Floor = "1", Room = "th", CitySubDivision = sted, PostalCode = "8900",
        City = "Randers C", CountryCode = "DK", MunicipalityCode = "0730", StreetCode = "1234",
        DarId = "0a3f50a0-0000-0000-0000-000000000009",
    };

    private static SupplyContract Contract(string name, string meteringPoint, DateOnly from, DateOnly? to,
        SettlementTerms? terms, params ContractLine[] lines) => new()
    {
        Name = name,
        FinalSettlement = terms,
        Lines = lines,
        MeteringPoints = [new ContractMeteringPoint(meteringPoint, from, to)],
    };

    /// <summary>A made-up company customer with every field set that rules version 7 added.</summary>
    private static SupplyCustomer Full() => new()
    {
        CustomerNumber = "800064",
        CustomerType = "Company",
        Cvr = "10000003",
        Name = "Testfirma ApS",
        SupplementaryName = "Afdeling Syd",
        Attention = "Att. Indkøb",
        Phone = "+4500000003",
        Cellphone = "+4500000004",
        Email = "test@eksempel.invalid",
        CustomerGroup = "Storkunder",
        Segment = "Partner",
        OwnerCustomerNumber = "800002",
        SettlementSchedule = new SettlementSchedule { FinalSettlementPeriodType = "Quarterly" },
        Address = Address("Prøvevej", "Øby"),
        MeteringPoints =
        [
            new SupplyMeteringPoint
            {
                Identification = Mp1,
                InstallationAddress = Address("Målervej", "Nørreby"),
                Consumer = new Consumer { SupplyStart = new(2024, 1, 1), ElectricalHeating = true },
                Delivery = new DeliveryPeriod { InDelivery = true },
                ConnectionStatus = "Connected",
                SettlementMethod = "FlexSettled",
                Type = "Consumption",
                GridArea = "131",
                PriceArea = "DK1",
                BalanceSupplier = "BS-TEST",
                NetSettlementGroup = "GroupSix",
                Meters = [new MeterInfo { MeterNumber = "M-1", ReadingOccurrence = "Hourly" }],
                EstimatedAnnualConsumption = new Quantity(125000.4m, "KWh"),
                Billing = new MeteringPointBilling { Currency = "DKK", JointInvoice = true, JointInvoiceNumber = "J-9" },
            },
            new SupplyMeteringPoint
            {
                Identification = Mp2,
                Consumer = new Consumer { SecondCpr = "1111110000" },
                Billing = new MeteringPointBilling { Exemptions = [new Exemption("ElectricityTax", 62.5m)] },
            },
        ],
        Payers =
        [
            new SupplyPayer { PayerNumber = "800064", Primary = true, PayerType = "Company", InvoiceChannel = "EInvoice", Ean = "5790000000001" },
            new SupplyPayer
            {
                PayerNumber = "800064-2", PayerType = "Company", Name = "Testfirma ApS", SupplementaryName = "Regnskab",
                Attention = "Att. Bogholderi", Address = Address("Betalervej", "Søby"), Email = "betaler@eksempel.invalid",
                Cellphone = "+4500000009", InvoiceLanguage = "en", InvoiceChannel = "Email", PaymentChannel = "DirectDebit",
                MeteringPoints = [Mp2],
            },
        ],
        Contracts =
        [
            Contract("V AboRabat", Mp1, new(2026, 1, 1), null, null),
            Contract("E_VE_VindDansk", Mp1, new(2026, 1, 1), null, null,
                new ContractLine { ProductElement = "E_VE_VindDK", UnitPrice = 0.02m, Start = new(2026, 1, 1) }),
            // Same name twice, different lines and terms, on different metering points.
            Contract("E Erhverv Kvartal", Mp1, new(2026, 10, 1), new(2027, 1, 1),
                new SettlementTerms { PaymentTermsOffset = "CurrentMonth", PaymentTerms = 30 },
                new ContractLine { ProductElement = "E_ErhKvt", UnitPrice = 1.1m, Start = new(2026, 10, 1) },
                new ContractLine { ProductElement = "E_Handelsomkostning", UnitPrice = 0.0111m, Start = new(2026, 10, 1) }),
            Contract("E Erhverv Kvartal", Mp2, new(2026, 7, 1), null,
                new SettlementTerms { PaymentTermsOffset = "Days", PaymentTerms = 14 },
                new ContractLine { ProductElement = "E_ErhKvt", UnitPrice = 2.2m, Start = new(2026, 7, 1) },
                new ContractLine { ProductElement = "E_FinansielMængde_Individuel", Text = "SYS+DK1 Salg", UnitPrice = 0.6332m,
                    FixedNumber = 2_800_000m, FixedNumberUnit = "KWh", Start = new(2026, 1, 1), End = new(2027, 1, 1) }),
        ],
    };
}
