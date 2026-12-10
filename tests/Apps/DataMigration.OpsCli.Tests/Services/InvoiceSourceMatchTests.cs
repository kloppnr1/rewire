using DataMigration.OpsCli.Services;

namespace DataMigration.OpsCli.Tests.Services;

public class InvoiceSourceMatchTests
{
    [Fact]
    public void Direct_match_keeps_a_customer_separate_from_its_possible_representative()
    {
        var kind = InvoiceSourceMatch.Match("800042", "800042", "800055", "production");
        Assert.Equal(InvoiceSourceMatch.Kind.Direct, kind);
        Assert.Equal(["800042"], InvoiceSourceMatch.ApprovedSources(kind, "800042", "800055",
            new Dictionary<string, string[]> { ["800055"] = ["800042", "477383", "800055"] }));
    }

    [Fact]
    public void Representative_match_accepts_an_actual_merged_source()
    {
        var kind = InvoiceSourceMatch.Match("800055", "800042", "800055", "production");
        Assert.Equal(InvoiceSourceMatch.Kind.Representative, kind);
        Assert.Equal(["800042", "800055"], InvoiceSourceMatch.ApprovedSources(kind, "800042", "800055",
            new Dictionary<string, string[]> { ["800055"] = ["800042", "800055"] }));
    }

    [Fact]
    public void Neither_match_is_rejected_and_five_digit_account_is_padded()
    {
        Assert.Equal(InvoiceSourceMatch.Kind.None,
            InvoiceSourceMatch.Match("800055", "800042", "477383", "production"));
        Assert.Equal(InvoiceSourceMatch.Kind.Direct,
            InvoiceSourceMatch.Match("980041", "80041", "80041", "production"));
    }
}
