using DataMigration.Domain.Supply;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.Tests.Services;

/// <summary>The rules of EWII's exchange file that need more than copying a value.</summary>
public class SonWinExchangeFileTests
{
    private static readonly DateOnly Today = new(2026, 12, 3);
    private const string Mp = "571313100000000017";

    private static string? Cell(IReadOnlyList<string?> row, string column) =>
        row[SonWinExchangeFile.Columns.ToList().IndexOf(column)];

    private static IReadOnlyList<string?> Row(SupplyCustomer customer, SonWinProductCodes? codes = null) =>
        SonWinExchangeFile.Rows(customer, Today, codes ?? SonWinProductCodes.Default).Single();

    private static SupplyCustomer Customer(params SupplyContract[] contracts) => new()
    {
        CustomerNumber = "100",
        MeteringPoints = [new SupplyMeteringPoint { Identification = Mp, Billing = new MeteringPointBilling() }],
        Contracts = contracts,
    };

    private static SupplyContract Contract(string name, DateOnly? from, DateOnly? to, params ContractLine[] lines) => new()
    {
        Name = name,
        MeteringPoints = [new ContractMeteringPoint(Mp, from, to)],
        Lines = lines,
        FinalSettlement = new SettlementTerms { PaymentTermsOffset = "CurrentMonth", PaymentTerms = 30 },
    };

    [Fact]
    public void Has_the_108_columns_in_ewiis_order()
    {
        Assert.Equal(108, SonWinExchangeFile.Columns.Count);
        Assert.Equal("Kunde_Nummer", SonWinExchangeFile.Columns[0]);
        Assert.Equal("Betaler_InvoiceChannel", SonWinExchangeFile.Columns[^1]);
        Assert.Equal(SonWinExchangeFile.Columns.Count, SonWinExchangeFile.Columns.Distinct().Count());
    }

    [Theory]
    [InlineData("30A", "30", "A")]
    [InlineData("12 b", "12", "B")]
    [InlineData("7", "7", null)]
    [InlineData("12-14", "12-14", null)]
    public void House_number_and_letter_are_split(string houseNumber, string number, string? letter) =>
        Assert.Equal((number, letter), SonWinExchangeFile.SplitHouseNumber(houseNumber));

    [Fact]
    public void Open_product_ends_2099_and_a_closed_one_on_its_last_day()
    {
        var open = Row(Customer(Contract("V Variabel", new(2026, 7, 1), null)));
        Assert.Equal("V Variabel", Cell(open, "Produkt_CurrentContract"));
        Assert.Equal("2026-07-01", Cell(open, "Produkt_Startdato"));
        Assert.Equal("2099-12-31", Cell(open, "Produkt_Slutdato"));
        Assert.Equal("CurrentMonth + 30", Cell(open, "Produkt_Betalingsbetingelser"));

        var closed = Row(Customer(Contract("V Kvartal", new(2026, 1, 1), new(2027, 1, 1))));
        Assert.Equal("2026-12-31", Cell(closed, "Produkt_Slutdato"));
    }

    [Fact]
    public void A_campaign_before_the_product_is_its_campaign_and_moves_the_products_start()
    {
        var row = Row(Customer(
            Contract("V Variabel UA", new(2026, 7, 1), new(2027, 7, 1)),
            Contract("V Variabel", new(2027, 7, 1), null)));

        Assert.Equal("V Variabel", Cell(row, "Produkt_CurrentContract"));
        Assert.Equal("2026-07-01", Cell(row, "Produkt_ContractOnMeteringPointFrom"));
        Assert.Equal("V Variabel UA", Cell(row, "Produkt_Kampagne_Type"));
        Assert.Equal("2026-07-01", Cell(row, "Produkt_Kampagne_Startdato"));
        Assert.Equal("2027-06-30", Cell(row, "Produkt_Kampagne_Slutdato"));
    }

    [Fact]
    public void Named_campaigns_are_never_the_product()
    {
        var row = Row(Customer(
            Contract("V AboRabat", new(2026, 1, 1), null),
            Contract("LadeAbo_Eje0kr_KvartalUA", new(2026, 1, 1), null),
            Contract("V Kvartal", new(2026, 1, 1), null)));

        Assert.Equal("V Kvartal", Cell(row, "Produkt_CurrentContract"));
        Assert.NotNull(Cell(row, "Produkt_Kampagne_Type"));
    }

    [Fact]
    public void Prices_come_from_the_lines_the_codes_name_and_set_the_shares()
    {
        var codes = SonWinProductCodes.Default with { FixedPrice = ["E_Fast"], TradingCost = ["E_Handel"] };
        var row = Row(Customer(Contract("V Fast", new(2026, 1, 1), null,
            new ContractLine { ProductElement = "E_Fast", UnitPrice = 1.20294m, Start = new(2026, 1, 1) },
            new ContractLine { ProductElement = "E_Handel", UnitPrice = 0.001112m, Start = new(2026, 1, 1) },
            new ContractLine { ProductElement = "P_El_Abonnement", UnitPrice = 23.2m, Start = new(2026, 1, 1) },
            new ContractLine { ProductElement = "E_Fast", UnitPrice = 9m, Start = new(2025, 1, 1), End = new(2026, 1, 1) })), codes);

        Assert.Equal("1.20294", Cell(row, "Produkt_Fast_Pris"));
        Assert.Equal("0.001112", Cell(row, "Produkt_Handelsomkostning"));
        Assert.Equal("23.2", Cell(row, "Produkt_Abonnement_Pris"));
        Assert.Equal("2099-12-31", Cell(row, "Produkt_Abonnement_Slutdato"));
        Assert.Equal("0", Cell(row, "Produkt_Spot_Andel"));
        Assert.Equal("100", Cell(row, "Produkt_Fast_Andel"));
        Assert.Null(Cell(row, "Produkt_Tillæg_Spot"));
    }

    [Fact]
    public void Payer_follows_the_metering_point_and_exemptions_are_blank_when_present()
    {
        var customer = Customer() with
        {
            MeteringPoints = [new SupplyMeteringPoint
            {
                Identification = Mp,
                Billing = new MeteringPointBilling { Exemptions = [new Exemption("x", 100)], JointInvoice = true, JointInvoiceNumber = "J-1" },
            }],
            Payers =
            [
                new SupplyPayer { PayerNumber = "100", Primary = true },
                new SupplyPayer { PayerNumber = "100-2", Ean = "5790000000001", MeteringPoints = [Mp] },
            ],
        };
        var row = Row(customer);

        Assert.Equal("100-2", Cell(row, "Betaler_Nummer"));
        Assert.Equal("5790000000001", Cell(row, "Afregning_EANNR"));
        Assert.Equal("J-1", Cell(row, "Afregning_SAMLENR"));
        Assert.Null(Cell(row, "Afregning_BetalingsgebyrFritagelse"));
        Assert.Equal("0", Cell(Row(Customer()), "Afregning_FlyttegebyrFritagelse"));
    }

    /// <summary>The codes file that ships next to the exe loads the way OpsCli loads it, and sorts lines.</summary>
    [Fact]
    public void Shipped_product_codes_file_loads_and_classifies()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "tools", "sonwin-product-codes.json"));
        var codes = System.Text.Json.JsonSerializer.Deserialize<SonWinProductCodes>(File.ReadAllText(path),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.Contains("E_ErhKvt", codes.FixedPrice);
        Assert.Contains("P_Variabel_Tillæg", codes.SpotAddition);
        Assert.Contains("E_El_Abonnement", codes.Subscription);
        Assert.DoesNotContain("P_LadeEje_Abonnement", codes.Subscription);

        var row = Row(Customer(Contract("E Erhverv Kvartal", new(2026, 10, 1), null,
            new ContractLine { ProductElement = "E_ErhKvt", UnitPrice = 1.20294m, Start = new(2026, 10, 1) },
            new ContractLine { ProductElement = "E_VE_Mix", UnitPrice = 0.025m, Start = new(2026, 10, 1) },
            new ContractLine { ProductElement = "E_Handelsomkostning", UnitPrice = 0.01112m, Start = new(2026, 10, 1) },
            new ContractLine { ProductElement = "E_El_Abonnement", UnitPrice = 10m, Start = new(2026, 10, 1) })), codes);
        Assert.Equal("1.20294", Cell(row, "Produkt_Fast_Pris"));
        Assert.Equal("0.025", Cell(row, "Produkt_Tillæg_VE"));
        Assert.Equal("0.01112", Cell(row, "Produkt_Handelsomkostning"));
        Assert.Equal("10", Cell(row, "Produkt_Abonnement_Pris"));
        Assert.Equal("100", Cell(row, "Produkt_Fast_Andel"));
    }

    [Fact]
    public void Shipped_names_file_loads()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "tools", "settl-names.json"));
        var table = System.Text.Json.JsonSerializer.Deserialize<DataMigration.FromSettl.SettlNameTable>(File.ReadAllText(path),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(table);
        Assert.NotNull(table.CustomerSegments);
        Assert.NotNull(table.SettlementSchedules);
    }
}
