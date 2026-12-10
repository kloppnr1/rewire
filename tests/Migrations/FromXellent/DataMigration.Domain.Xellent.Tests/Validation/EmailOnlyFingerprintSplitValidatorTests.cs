using DataMigration.Domain.Xellent.Validation;

namespace DataMigration.Domain.Xellent.Tests.Validation;

public class EmailOnlyFingerprintSplitValidatorTests
{
    private readonly EmailOnlyFingerprintSplitValidator _validator = new();

    [Fact]
    public void Same_cvr_name_address_some_with_email_some_without_names_only_the_minority()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "800005", cvr: "10000104", name: "Fiktiv Personk"),
            TestCustomer.Build(accountNumber: "800006", cvr: "10000104", name: "Fiktiv Personk"),
            TestCustomer.Build(accountNumber: "800007", cvr: "10000104", name: "Fiktiv Personk", email: "ubh@ds.example.dk"),
        };

        var entries = _validator.Validate(customers).ToList();

        Assert.Single(entries);
        Assert.Equal("Warning", entries[0].Severity);

        // The two without email are the majority — they are counted, not listed. Only the one
        // that deviates is named, because that is the account someone has to open in Xellent.
        Assert.Equal("800007", entries[0].EntityId);
        Assert.Contains("ubh@ds.example.dk", entries[0].XellentValue);

        // The whole group is still visible in the pattern, as counts per email value.
        Assert.Contains("3 konti med samme navn/adresse", entries[0].Pattern);
        Assert.Contains("(ingen email) — 2 konti (flertal)", entries[0].Pattern);
        Assert.Contains("ubh@ds.example.dk — 1 konto: 800007", entries[0].Pattern);
    }

    [Fact]
    public void Majority_email_is_counted_and_the_deviating_accounts_are_named()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "800040", cvr: "10000101", name: "Eksempel Administration", email: "ubi@dt.example.dk"),
            TestCustomer.Build(accountNumber: "800041", cvr: "10000101", name: "Eksempel Administration", email: "ubi@dt.example.dk"),
            TestCustomer.Build(accountNumber: "800042", cvr: "10000101", name: "Eksempel Administration", email: "ubi@dt.example.dk"),
            TestCustomer.Build(accountNumber: "800039", cvr: "10000101", name: "Eksempel Administration", email: "ubj@dt.example.dk"),
            TestCustomer.Build(accountNumber: "800043", cvr: "10000101", name: "Eksempel Administration"),
        };

        var entries = _validator.Validate(customers).ToList();

        var entry = Assert.Single(entries);
        Assert.Contains("800039", entry.EntityId);
        Assert.Contains("800043", entry.EntityId);
        Assert.DoesNotContain("800040", entry.EntityId);

        Assert.Contains("5 konti med samme navn/adresse fordelt på 3 email-værdier", entry.Pattern);
        Assert.Contains("ubi@dt.example.dk — 3 konti (flertal)", entry.Pattern);
        Assert.Contains("ubj@dt.example.dk — 1 konto: 800039", entry.Pattern);
        Assert.Contains("(ingen email) — 1 konto: 800043", entry.Pattern);
    }

    [Fact]
    public void Finding_is_structured_only_so_it_does_not_repeat_as_a_log_line()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "800005", cvr: "10000104"),
            TestCustomer.Build(accountNumber: "800007", cvr: "10000104", email: "ubh@ds.example.dk"),
        };

        Assert.False(Assert.Single(_validator.Validate(customers)).LogAsMessage);
    }

    [Fact]
    public void All_without_email_emits_no_warning()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "800005", cvr: "10000104"),
            TestCustomer.Build(accountNumber: "800006", cvr: "10000104"),
        };

        Assert.Empty(_validator.Validate(customers));
    }

    [Fact]
    public void All_with_same_email_emits_no_warning()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "800005", cvr: "10000104", email: "ubk@du.example.dk"),
            TestCustomer.Build(accountNumber: "800006", cvr: "10000104", email: "ubk@du.example.dk"),
        };

        Assert.Empty(_validator.Validate(customers));
    }

    [Fact]
    public void Different_address_within_same_cvr_does_not_trigger()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "1", cvr: "10000104", streetName: "Gade A"),
            TestCustomer.Build(accountNumber: "2", cvr: "10000104", streetName: "Gade B", email: "ubl@dv.example.dk"),
        };

        Assert.Empty(_validator.Validate(customers));
    }

    [Fact]
    public void Single_customer_emits_no_warning()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "800007", cvr: "10000104", email: "ubh@ds.example.dk"),
        };

        Assert.Empty(_validator.Validate(customers));
    }

    [Fact]
    public void Null_cvr_accounts_are_ignored()
    {
        var customers = new[]
        {
            TestCustomer.Build(accountNumber: "1", cvr: null),
            TestCustomer.Build(accountNumber: "2", cvr: null, email: "ubl@dv.example.dk"),
        };

        Assert.Empty(_validator.Validate(customers));
    }
}
