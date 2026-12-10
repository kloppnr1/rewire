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
    public void Has_the_113_columns_in_ewiis_order()
    {
        Assert.Equal(113, SonWinExchangeFile.Columns.Count);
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

    [Theory]
    [InlineData("E_VE_Mix", "Mix")]
    [InlineData("P_VE_Mix_Lade", "Mix")]
    [InlineData("E_VE_Biomasse_Kd.Pl.", "Biomasse")]
    [InlineData("E_VE_VindDK", "Dansk Vind")]
    [InlineData("E_VE_VindNord.Kd.Pl.", "Nordisk Vind")]
    [InlineData("E_VE_VandNord", "Hydro")]
    public void Ve_type_comes_from_the_ve_lines_code(string code, string type)
    {
        var codes = SonWinProductCodes.Default with { Ve = [code] };
        var row = Row(Customer(Contract("V Variabel", new(2026, 1, 1), null,
            new ContractLine { ProductElement = "P_El_Abonnement", UnitPrice = 23.2m, Start = new(2026, 1, 1) },
            new ContractLine { ProductElement = code, UnitPrice = 0.025m, Start = new(2026, 1, 1) })), codes);

        Assert.Equal(type, Cell(row, "Produkt_Tillæg_VE_Type"));
    }

    [Fact]
    public void No_ve_line_leaves_the_ve_type_empty() =>
        Assert.Null(Cell(Row(Customer(Contract("V Variabel", new(2026, 1, 1), null))), "Produkt_Tillæg_VE_Type"));

    [Fact]
    public void A_ve_contract_on_its_own_gives_the_ve_and_is_never_the_product()
    {
        var codes = SonWinProductCodes.Default with { Ve = ["E_VE_VindDK_Kd.Pl."] };
        var row = Row(Customer(
            Contract("E_VE_VindDansk", new(2026, 9, 1), null,
                new ContractLine { ProductElement = "E_VE_VindDK_Kd.Pl.", Start = new(2026, 1, 1) }),
            Contract("E_VGGSpot0H_Lb+1d", new(2026, 9, 1), null,
                new ContractLine { ProductElement = "P_El_Abonnement", UnitPrice = 10m, Start = new(2026, 1, 1) })), codes);

        Assert.Equal("E_VGGSpot0H_Lb+1d", Cell(row, "Produkt_CurrentContract"));
        Assert.Equal("Dansk Vind", Cell(row, "Produkt_Tillæg_VE_Type"));
        Assert.Null(Cell(row, "Produkt_Kampagne_Type"));
    }

    [Fact]
    public void Ve_on_both_the_product_and_a_ve_contract_stops_the_export()
    {
        var codes = SonWinProductCodes.Default with { Ve = ["E_VE_Mix", "E_VE_VindDK_Kd.Pl."] };
        var customer = Customer(
            Contract("E_VE_VindDansk", new(2026, 9, 1), null,
                new ContractLine { ProductElement = "E_VE_VindDK_Kd.Pl.", Start = new(2026, 1, 1) }),
            Contract("V Variabel", new(2026, 1, 1), null,
                new ContractLine { ProductElement = "P_El_Abonnement", UnitPrice = 23.2m, Start = new(2026, 1, 1) },
                new ContractLine { ProductElement = "E_VE_Mix", UnitPrice = 0.025m, Start = new(2026, 1, 1) }));

        Assert.Throws<InvalidOperationException>(() => Row(customer, codes));
    }

    [Fact]
    public void Financial_fixed_price_comes_from_the_salg_line()
    {
        var row = Row(Customer(Contract("E_Finansiel_Individuel_DK1", new(2026, 1, 1), null,
            new ContractLine { ProductElement = "E_KAM_Spot", Start = new(2026, 1, 1) },
            new ContractLine { ProductElement = "E_FinansielMængde_Individuel", Text = "SYS+DK1 Salg", UnitPrice = 0.6332m,
                FixedNumber = 2_800_000m, Start = new(2026, 1, 1), End = new(2027, 1, 1) },
            new ContractLine { ProductElement = "E_FinansielMængde_Individuel", Text = "SYS+DK1 Køb_1", UnitPrice = 0.6123m,
                FixedNumber = 2_800_000m, Start = new(2026, 1, 1), End = new(2027, 1, 1) })));

        Assert.Equal("FinansielFastpris", Cell(row, "Produkt_Finansiel_Type"));
        Assert.Equal("0.6332", Cell(row, "Produkt_Finansiel_Fastpris"));
        Assert.Equal("2800000", Cell(row, "Produkt_Finansiel_Mængde"));
        Assert.Equal("2026-01-01", Cell(row, "Produkt_Finansiel_Start"));
        Assert.Equal("2026-12-31", Cell(row, "Produkt_Finansiel_Slut"));
    }

    [Fact]
    public void No_financial_line_leaves_the_financial_columns_empty() =>
        Assert.Null(Cell(Row(Customer(Contract("V Variabel", new(2026, 1, 1), null,
            new ContractLine { ProductElement = "P_El_Abonnement", UnitPrice = 23.2m, Start = new(2026, 1, 1) }))), "Produkt_Finansiel_Type"));

    [Theory]
    [InlineData("Person", "E_KAM_Spot", "Privat")]
    [InlineData("Company", "E_Erh_Spot", "Erhverv_Spot")]
    [InlineData("Company", "E_ErhKvt", "Erhverv_Fastpris")]
    [InlineData("Company", "E_SME_Spot", "Erhverv_KAM_SME")]
    [InlineData("Company", "E_Prod_Spot", "Erhverv_Produktion")]
    [InlineData("Company", "E_PPA_Fastpris", "Erhverv_PPA_Finansiel")]
    [InlineData("Company", "P_Variabel_Spot", "Erhverv_Øvrige")]
    public void Rows_are_grouped_by_customer_type_and_product(string type, string element, string group)
    {
        var customer = Customer(Contract("Produkt", new(2026, 1, 1), null,
            new ContractLine { ProductElement = element, Start = new(2026, 1, 1) })) with { CustomerType = type };
        Assert.Equal(group, SonWinExchangeFile.Group(customer, customer.MeteringPoints[0], Today, SonWinProductCodes.Default));
    }

    [Fact]
    public void Payer_follows_the_metering_point()
    {
        var customer = Customer() with
        {
            MeteringPoints = [new SupplyMeteringPoint
            {
                Identification = Mp,
                Billing = new MeteringPointBilling { JointInvoice = true, JointInvoiceNumber = "J-1" },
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
    }

    [Theory]
    [InlineData("Partner", "1")]
    [InlineData("Erhverv_UG", "1")]
    [InlineData("Fordel", "1")]
    [InlineData("SME", "0")]
    [InlineData(null, null)]
    public void Fee_exemption_follows_the_segment(string? segment, string? expected)
    {
        var row = Row(Customer() with { Segment = segment });
        Assert.Equal(expected, Cell(row, "Afregning_BetalingsgebyrFritagelse"));
        Assert.Equal(expected, Cell(row, "Afregning_FlyttegebyrFritagelse"));
    }

    [Fact]
    public void A_billing_exemption_wins_over_the_segment_and_leaves_the_fees_empty()
    {
        var row = Row(Customer() with
        {
            Segment = "SME",
            MeteringPoints = [new SupplyMeteringPoint
            {
                Identification = Mp,
                Billing = new MeteringPointBilling { Exemptions = [new Exemption("x", 100)] },
            }],
        });
        Assert.Null(Cell(row, "Afregning_BetalingsgebyrFritagelse"));
        Assert.Null(Cell(row, "Afregning_FlyttegebyrFritagelse"));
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
        Assert.Contains("E_Prod_Fradrag", codes.SpotAddition);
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
