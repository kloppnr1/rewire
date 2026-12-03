using System.Globalization;
using System.Text.RegularExpressions;
using DataMigration.Domain.Supply;

namespace DataMigration.ToSonWin;

/// <summary>
/// Which contracts and contract lines mean what in the exchange file. Contract lines are recognised
/// by their product element code; campaigns by contract name. Codes not listed leave their field empty.
/// </summary>
public sealed record SonWinProductCodes
{
    public IReadOnlyList<string> FixedPrice { get; init; } = [];
    public IReadOnlyList<string> SpotAddition { get; init; } = [];
    public IReadOnlyList<string> Ve { get; init; } = [];
    public IReadOnlyList<string> TradingCost { get; init; } = [];
    public IReadOnlyList<string> Subscription { get; init; } = ["P_El_Abonnement", "P_El_Lade_Abonnement"];

    /// <summary>Contract names that are campaigns (rebates).</summary>
    public IReadOnlyList<string> CampaignNames { get; init; } = ["V AboRabat"];

    /// <summary>A contract whose name contains one of these is a campaign.</summary>
    public IReadOnlyList<string> CampaignNameContains { get; init; } = ["0kr"];

    public static readonly SonWinProductCodes Default = new();
}

/// <summary>
/// EWII's data exchange file (Dataudveksling, field description agreed 2026-12-03): one row per
/// metering point in delivery, customer and payer fields repeated, 108 columns in a fixed order.
/// Values as Settl has them, except: dates <c>yyyy-MM-dd</c> (an open end is <c>2099-12-31</c>),
/// flags <c>0</c>/<c>1</c>, the letter split off a house number, and the spot and fixed shares.
/// An empty cell means no value.
/// </summary>
public static class SonWinExchangeFile
{
    public const string Name = "sonwin-dataudveksling";
    public const string FileBaseName = "Dataudveksling";
    public const string SheetName = "Dataudveksling";
    private const string OpenEnd = "2099-12-31";

    public static IReadOnlyList<string> Columns { get; } =
    [
        "Kunde_Nummer", "Kunde_Navn1", "Kunde_Navn2", "Kunde_Type", "Kunde_Att", "Kunde_CPR1", "Kunde_CPR2", "Kunde_CVR", "Kunde_PNR",
        "Kunde_Mobilnr", "Kunde_Telefonnr", "Kunde_Email", "Kunde_Gruppe", "Kunde_Segment", "Kunde_Vejnavn", "Kunde_Husnummer",
        "Kunde_Bogstav", "Kunde_Sal", "Kunde_Sidedor", "Kunde_Sted", "Kunde_Postnr", "Kunde_By", "Kunde_Landekode", "Kunde_Kommunekode",
        "Kunde_Vejkode", "Kunde_DarId",
        "Mp_Nummer", "Mp_Vejnavn", "Mp_Husnummer", "Mp_Bogstav", "Mp_Sal", "Mp_Sidedor", "Mp_Sted", "Mp_Postnr", "Mp_By", "Mp_Vejkode",
        "Mp_Kommunekode", "Mp_DarId", "Mp_SupplyStart", "Mp_DeliveryStatus", "Mp_ConnectionStatus", "Mp_SettlementMethod", "Mp_Type",
        "Mp_GridArea", "Mp_PriceArea", "Mp_BalanceSupplier", "Mp_MeterNumber", "Mp_Elvarme", "Mp_ElvarmeFil1", "Mp_ElvarmeFil2",
        "Mp_Nettoafregningsgruppe", "Mp_MeterReading", "Mp_EstimatedAnnualConsumption", "Mp_Afregningsfrekvens",
        "Produkt_Kunde_Gruppe", "Produkt_CurrentContract", "Produkt_ContractOnMeteringPointFrom", "Produkt_Spot_Andel", "Produkt_Fast_Andel",
        "Produkt_Fast_Pris", "Produkt_Tillæg_Spot", "Produkt_Tillæg_VE", "Produkt_Tillæg_VE_Type", "Produkt_Tillæg_VE_Startdato",
        "Produkt_Tillæg_VE_Slutdato", "Produkt_Handelsomkostning", "Produkt_Startdato", "Produkt_Slutdato", "Produkt_Abonnement_Pris",
        "Produkt_Abonnement_Startdato", "Produkt_Abonnement_Slutdato", "Produkt_Betalingsbetingelser", "Produkt_Kampagne_Type",
        "Produkt_Kampagne_Startdato", "Produkt_Kampagne_Slutdato",
        "Afregning_SAMLENR", "Afregning_EANNR", "Afregning_Currency", "Afregning_InvoiceChannel", "Afregning_Betalingsmetode",
        "Afregning_BetalingsgebyrFritagelse", "Afregning_FlyttegebyrFritagelse", "Afregning_InvoiceLanguage",
        "Forbrug_Periode_Fra", "Forbrug_Periode_Til", "Forbrug_ConsumptionFile", "Forbrug_Historisk",
        "Betaler_Nummer", "Betaler_Type", "Betaler_Navn1", "Betaler_Navn2", "Betaler_Att", "Betaler_Vejnavn", "Betaler_Email",
        "Betaler_Husnummer", "Betaler_Bogstav", "Betaler_Sal", "Betaler_Sidedor", "Betaler_Sted", "Betaler_Postnr", "Betaler_By",
        "Betaler_Vejkode", "Betaler_Kommunekode", "Betaler_DarId", "Betaler_Landekode", "Betaler_Mobilnr", "Betaler_Telefonnr",
        "Betaler_InvoiceChannel",
    ];

    /// <summary>Columns written as numbers in Excel; everything else is text.</summary>
    public static IReadOnlySet<string> NumberColumns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "Mp_DeliveryStatus", "Mp_Elvarme", "Mp_EstimatedAnnualConsumption", "Produkt_Spot_Andel", "Produkt_Fast_Andel",
        "Produkt_Fast_Pris", "Produkt_Tillæg_Spot", "Produkt_Tillæg_VE", "Produkt_Handelsomkostning", "Produkt_Abonnement_Pris",
        "Afregning_BetalingsgebyrFritagelse", "Afregning_FlyttegebyrFritagelse", "Forbrug_Historisk",
    };

    /// <summary>The customer's rows, one per metering point. <paramref name="today"/> picks the
    /// current or next contract; <paramref name="consumption"/> gives a metering point's consumption summary, if any.</summary>
    public static IEnumerable<IReadOnlyList<string?>> Rows(SupplyCustomer c, DateOnly today, SonWinProductCodes codes,
        Func<string, SonWinConsumptionSummary?>? consumption = null)
    {
        var primaryPayer = c.Payers.FirstOrDefault(p => p.Primary == true) ?? c.Payers.FirstOrDefault();
        foreach (var mp in c.MeteringPoints)
        {
            var payer = c.Payers.FirstOrDefault(p => mp.Identification != null && p.MeteringPoints.Contains(mp.Identification)) ?? primaryPayer;
            var product = Product.For(c, mp, today, codes);
            var use = mp.Identification is { } id ? consumption?.Invoke(id) : null;
            var v = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Kunde_Nummer"] = c.CustomerNumber,
                ["Kunde_Navn1"] = c.Name,
                ["Kunde_Navn2"] = c.SupplementaryName,
                ["Kunde_Type"] = c.CustomerType,
                ["Kunde_Att"] = c.Attention,
                ["Kunde_CPR1"] = c.Cpr,
                ["Kunde_CPR2"] = mp.Consumer?.SecondCpr,
                ["Kunde_CVR"] = c.Cvr,
                ["Kunde_Mobilnr"] = c.Cellphone,
                ["Kunde_Telefonnr"] = c.Phone,
                ["Kunde_Email"] = c.Email,
                ["Kunde_Gruppe"] = c.CustomerGroup,
                ["Kunde_Segment"] = c.Segment,
                ["Mp_Nummer"] = mp.Identification,
                ["Mp_SupplyStart"] = Date(mp.Consumer?.SupplyStart),
                ["Mp_DeliveryStatus"] = Bit(mp.Delivery?.InDelivery),
                ["Mp_ConnectionStatus"] = mp.ConnectionStatus,
                ["Mp_SettlementMethod"] = mp.SettlementMethod,
                ["Mp_Type"] = mp.Type,
                ["Mp_GridArea"] = mp.GridArea,
                ["Mp_PriceArea"] = mp.PriceArea,
                ["Mp_BalanceSupplier"] = mp.BalanceSupplier,
                ["Mp_MeterNumber"] = mp.Meters.Select(m => m.MeterNumber).FirstOrDefault(n => n != null),
                ["Mp_Elvarme"] = Bit(mp.Consumer?.ElectricalHeating),
                ["Mp_Nettoafregningsgruppe"] = mp.NetSettlementGroup,
                ["Mp_MeterReading"] = mp.Meters.Select(m => m.ReadingOccurrence).FirstOrDefault(n => n != null),
                ["Mp_EstimatedAnnualConsumption"] = mp.EstimatedAnnualConsumption?.Value is { } kwh
                    ? Math.Round(kwh, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) : null,
                ["Mp_Afregningsfrekvens"] = c.SettlementSchedule?.FinalSettlementPeriodType,
                ["Produkt_Kunde_Gruppe"] = c.OwnerCustomerNumber,
                ["Produkt_CurrentContract"] = product.Name,
                ["Produkt_ContractOnMeteringPointFrom"] = Date(product.From),
                ["Produkt_Spot_Andel"] = product.Name == null ? null : product.FixedPrice != null ? "0" : "100",
                ["Produkt_Fast_Andel"] = product.Name == null ? null : product.FixedPrice != null ? "100" : "0",
                ["Produkt_Fast_Pris"] = Number(product.FixedPrice?.UnitPrice),
                ["Produkt_Tillæg_Spot"] = Number(product.SpotAddition?.UnitPrice),
                ["Produkt_Tillæg_VE"] = Number(product.Ve?.UnitPrice),
                ["Produkt_Handelsomkostning"] = Number(product.TradingCost?.UnitPrice),
                ["Produkt_Startdato"] = Date(product.From),
                ["Produkt_Slutdato"] = product.Name == null ? null : LastDay(product.To),
                ["Produkt_Abonnement_Pris"] = Number(product.Subscription?.UnitPrice),
                ["Produkt_Abonnement_Slutdato"] = product.Subscription == null ? null : LastDay(product.Subscription.End),
                ["Produkt_Betalingsbetingelser"] = product.PaymentTerms,
                ["Produkt_Kampagne_Type"] = product.Campaign?.Name,
                ["Produkt_Kampagne_Startdato"] = Date(product.Campaign?.From),
                ["Produkt_Kampagne_Slutdato"] = product.Campaign == null ? null : LastDay(product.Campaign.To),
                ["Afregning_SAMLENR"] = mp.Billing?.JointInvoice == true ? mp.Billing.JointInvoiceNumber : null,
                ["Afregning_EANNR"] = payer?.Ean,
                ["Afregning_Currency"] = mp.Billing?.Currency,
                ["Afregning_InvoiceChannel"] = payer?.InvoiceChannel,
                ["Afregning_Betalingsmetode"] = payer?.PaymentChannel,
                // Settl names an exemption by product element, not by fee: known only when there is none.
                ["Afregning_BetalingsgebyrFritagelse"] = mp.Billing?.Exemptions.Count > 0 ? null : "0",
                ["Afregning_FlyttegebyrFritagelse"] = mp.Billing?.Exemptions.Count > 0 ? null : "0",
                ["Afregning_InvoiceLanguage"] = payer?.InvoiceLanguage,
                ["Forbrug_Periode_Fra"] = Date(use?.PeriodFrom),
                ["Forbrug_Periode_Til"] = Date(use?.PeriodTo),
                ["Forbrug_ConsumptionFile"] = use?.File,
                ["Forbrug_Historisk"] = use is { Error: null } ? Number(use.Total) : null,
                ["Betaler_Nummer"] = payer?.PayerNumber,
                ["Betaler_Type"] = payer?.PayerType,
                ["Betaler_Navn1"] = payer?.Name,
                ["Betaler_Navn2"] = payer?.SupplementaryName,
                ["Betaler_Att"] = payer?.Attention,
                ["Betaler_Email"] = payer?.Email,
                ["Betaler_Mobilnr"] = payer?.Cellphone,
                ["Betaler_InvoiceChannel"] = payer?.InvoiceChannel,
            };
            Address(v, "Kunde_", c.Address, country: true);
            Address(v, "Mp_", mp.InstallationAddress, country: false);
            Address(v, "Betaler_", payer?.Address, country: true);
            yield return [.. Columns.Select(col => v.TryGetValue(col, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null)];
        }
    }

    private static void Address(Dictionary<string, string?> v, string prefix, SupplyAddress? a, bool country)
    {
        if (a == null) return;
        var (number, letter) = SplitHouseNumber(a.HouseNumber);
        v[prefix + "Vejnavn"] = a.Street;
        v[prefix + "Husnummer"] = number;
        v[prefix + "Bogstav"] = letter;
        v[prefix + "Sal"] = a.Floor;
        v[prefix + "Sidedor"] = a.Room;
        v[prefix + "Sted"] = a.CitySubDivision;
        v[prefix + "Postnr"] = a.PostalCode;
        v[prefix + "By"] = a.City;
        v[prefix + "Vejkode"] = a.StreetCode;
        v[prefix + "Kommunekode"] = a.MunicipalityCode;
        v[prefix + "DarId"] = a.DarId;
        if (country) v[prefix + "Landekode"] = a.CountryCode;
    }

    private static readonly Regex HouseNumber = new(@"^\s*(\d+)\s*([A-Za-zÆØÅæøå])?\s*$", RegexOptions.Compiled);

    /// <summary><c>30A</c> → <c>30</c> and <c>A</c>. A number that does not look like that stays whole.</summary>
    public static (string? Number, string? Letter) SplitHouseNumber(string? houseNumber) =>
        houseNumber is { } h && HouseNumber.Match(h) is { Success: true } m
            ? (m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value.ToUpperInvariant() : null)
            : (houseNumber, null);

    private static string? Date(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The last day something applies, from the first day it no longer does; open end → 2099-12-31.</summary>
    private static string LastDay(DateOnly? firstDayAfter) => firstDayAfter is { } d ? Date(d.AddDays(-1))! : OpenEnd;

    private static string? Bit(bool? b) => b switch { true => "1", false => "0", null => null };

    private static string? Number(decimal? d) => d?.ToString(CultureInfo.InvariantCulture);

    /// <summary>The product on one metering point: the contract that is not a campaign and applies today
    /// or next, the campaign beside it, and its priced lines.</summary>
    private sealed record Product(string? Name, DateOnly? From, DateOnly? To, string? PaymentTerms, Product.Link? Campaign,
        ContractLine? FixedPrice, ContractLine? SpotAddition, ContractLine? Ve, ContractLine? TradingCost, ContractLine? Subscription)
    {
        public sealed record Link(SupplyContract Contract, string? Name, DateOnly? From, DateOnly? To);

        private static readonly Product None = new(null, null, null, null, null, null, null, null, null, null);

        public static Product For(SupplyCustomer c, SupplyMeteringPoint mp, DateOnly today, SonWinProductCodes codes)
        {
            if (mp.Identification == null) return None;
            var links = c.Contracts
                .SelectMany(k => k.MeteringPoints.Where(l => l.Identification == mp.Identification)
                    .Select(l => new Link(k, k.Name, l.From, l.To)))
                .Where(l => l.To == null || l.To > today)
                .ToList();
            bool IsCampaign(Link l) =>
                (l.Name != null && (codes.CampaignNames.Contains(l.Name, StringComparer.OrdinalIgnoreCase)
                                    || codes.CampaignNameContains.Any(part => l.Name.Contains(part, StringComparison.OrdinalIgnoreCase))))
                || (l.To != null && links.Any(o => !ReferenceEquals(o, l) && o.From == l.To));
            var campaigns = links.Where(IsCampaign).ToList();
            var primary = CurrentOrNext(links.Where(l => !IsCampaign(l)), today);
            var campaign = CurrentOrNext(campaigns, today);
            if (primary == null) return None with { Campaign = campaign };

            // A campaign that runs up to the product's start counts as the product's start.
            var from = campaigns.FirstOrDefault(k => k.To != null && k.To == primary.From)?.From ?? primary.From;
            var lines = primary.Contract.Lines.Where(l => l.End == null || l.End > today).ToList();
            ContractLine? Line(IReadOnlyList<string> codeList) =>
                lines.Where(l => l.ProductElement != null && codeList.Contains(l.ProductElement, StringComparer.OrdinalIgnoreCase))
                    .OrderBy(l => l.Start is { } s && s <= today ? 0 : 1).ThenBy(l => l.Start).FirstOrDefault();
            var terms = primary.Contract.FinalSettlement is { PaymentTermsOffset: { } offset, PaymentTerms: { } days }
                ? $"{offset} + {days.ToString(CultureInfo.InvariantCulture)}" : null;
            return new Product(primary.Name, from, primary.To, terms, campaign,
                Line(codes.FixedPrice), Line(codes.SpotAddition), Line(codes.Ve), Line(codes.TradingCost), Line(codes.Subscription));
        }

        private static Link? CurrentOrNext(IEnumerable<Link> links, DateOnly today)
        {
            var list = links.ToList();
            return list.Where(l => l.From is not { } f || f <= today).OrderByDescending(l => l.From).FirstOrDefault()
                   ?? list.Where(l => l.From > today).OrderBy(l => l.From).FirstOrDefault();
        }
    }
}
