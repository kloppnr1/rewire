using DataMigration.Core;
using DataMigration.Domain.Customers;
using DataMigration.Domain.Xellent.Internal;

namespace DataMigration.Domain.Xellent.Tests.Internal;

/// <summary>
/// MobilePay agreements sit wherever the customer signed up — there is no rule. These cases are
/// the real shapes found in Xellent (prod, 2026-07); the account numbers name the customer each
/// case was taken from so the expectation can be re-checked against the database.
/// </summary>
public class MobilePayResolverTests
{
    private static readonly DateTime NotCancelled = MigrationConstants.EndDateNull;

    // ── The case that motivated the change ────────────────────────────────────────────────────

    [Fact]
    public void Agreement_on_sub_contract_is_found()
    {
        // Acct 800014: EV-charging sub-contract 10000231 carries the agreement; the main
        // contract has none. The old main-contract-only lookup dropped this customer entirely.
        var rows = new[]
        {
            Row("800014", contract: "10000231", mainRef: "10000230", agreement: "agr_fake01"),
            Row("800014", contract: "10000230", mainRef: null, agreement: null),
        };

        var pick = MobilePayResolver.Resolve(rows)["800014"];

        Assert.Equal("agr_fake01", pick.Winner.AgreementId);
        Assert.Equal("10000231", pick.Winner.ContractNumber);
        Assert.Equal(MobilePayOrigin.SubContract, pick.Winner.Origin);
        Assert.Equal(1, pick.CandidateCount);
    }

    [Fact]
    public void Agreement_on_main_contract_of_another_commodity_is_found()
    {
        // Acct 800088: agreement on the water/heat main contract, while the electricity and
        // EV-charging contracts hang under it.
        var rows = new[]
        {
            Row("800088", contract: "10000205", mainRef: null, agreement: "agr_fake02"),
            Row("800088", contract: "10000232", mainRef: "10000205", agreement: null,
                mainAgreement: "agr_fake02"),
        };

        var pick = MobilePayResolver.Resolve(rows)["800088"];

        Assert.Equal("agr_fake02", pick.Winner.AgreementId);
        Assert.Equal("10000205", pick.Winner.ContractNumber);
        Assert.Equal(MobilePayOrigin.MainContract, pick.Winner.Origin);
        Assert.Equal(1, pick.CandidateCount);   // same agreement seen twice — one agreement
    }

    // ── Competing agreements ──────────────────────────────────────────────────────────────────

    [Fact]
    public void Two_agreements_on_separate_main_contracts_are_counted_as_competing()
    {
        // Acct 800089: water/heat main contract and EV-charging main contract each carry their
        // own active agreement. Lowest contract number wins; the count exposes the other one.
        var rows = new[]
        {
            Row("800089", contract: "10000204", mainRef: null, agreement: "agr_fake03"),
            Row("800089", contract: "10000227", mainRef: null, agreement: "agr_fake04"),
        };

        var pick = MobilePayResolver.Resolve(rows)["800089"];

        Assert.Equal("agr_fake03", pick.Winner.AgreementId);
        Assert.Equal(2, pick.CandidateCount);
    }

    [Fact]
    public void Main_contract_wins_over_sub_contract()
    {
        var rows = new[]
        {
            Row("800090", contract: "10000237", mainRef: "10000207", agreement: "agr_fake05"),
            Row("800090", contract: "10000207", mainRef: null, agreement: "agr_fake06"),
        };

        var pick = MobilePayResolver.Resolve(rows)["800090"];

        Assert.Equal("agr_fake06", pick.Winner.AgreementId);
        Assert.Equal(MobilePayOrigin.MainContract, pick.Winner.Origin);
        Assert.Equal(2, pick.CandidateCount);
    }

    [Fact]
    public void Two_agreements_both_on_sub_contracts_still_pick_lowest_contract_number()
    {
        // Acct 800091: both agreements sit on sub-contracts.
        var rows = new[]
        {
            Row("800091", contract: "10000244", mainRef: "10000225", agreement: "agr_fake07"),
            Row("800091", contract: "10000226", mainRef: "10000225", agreement: "agr_fake08"),
        };

        var pick = MobilePayResolver.Resolve(rows)["800091"];

        Assert.Equal("agr_fake08", pick.Winner.AgreementId);
        Assert.Equal(MobilePayOrigin.SubContract, pick.Winner.Origin);
        Assert.Equal(2, pick.CandidateCount);
    }

    // ── Not-an-agreement ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Cancelled_agreement_is_ignored()
    {
        // Acct 800092: agreement on the main contract, cancelled 2024-10-09.
        var rows = new[]
        {
            Row("800092", contract: "10000203", mainRef: null, agreement: "agr_fake09",
                cancelDate: new DateTime(2024, 10, 9)),
            Row("800092", contract: "10000211", mainRef: "10000203", agreement: null,
                mainAgreement: "agr_fake09", mainCancelDate: new DateTime(2024, 10, 9)),
        };

        Assert.Empty(MobilePayResolver.Resolve(rows));
    }

    [Fact]
    public void Empty_agreement_id_is_ignored()
    {
        var rows = new[] { Row("800025", contract: "10000001", mainRef: null, agreement: "   ") };

        Assert.Empty(MobilePayResolver.Resolve(rows));
    }

    // ── Regression guards ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Agreement_on_ended_main_contract_is_still_found_via_active_sub_contract()
    {
        // Acct 800093: the main contract carrying the agreement has ended, but an active
        // sub-contract still hangs under it. This customer was migrated with MobilePay before
        // the cross-contract scan existed and must not lose it.
        var rows = new[]
        {
            Row("800093", contract: "10000235", mainRef: "10000234", agreement: null,
                mainContract: "10000234", mainAgreement: "agr_fake10"),
        };

        var pick = MobilePayResolver.Resolve(rows)["800093"];

        Assert.Equal("agr_fake10", pick.Winner.AgreementId);
        Assert.Equal("10000234", pick.Winner.ContractNumber);
        Assert.Equal(MobilePayOrigin.MainContract, pick.Winner.Origin);
    }

    [Fact]
    public void Same_main_contract_reached_from_many_sub_contracts_counts_once()
    {
        var rows = new[]
        {
            Row("800030", contract: "10000010", mainRef: "10000001", agreement: null,
                mainContract: "10000001", mainAgreement: "agr_one"),
            Row("800030", contract: "10000011", mainRef: "10000001", agreement: null,
                mainContract: "10000001", mainAgreement: "agr_one"),
            Row("800030", contract: "10000001", mainRef: null, agreement: "agr_one"),
        };

        var pick = MobilePayResolver.Resolve(rows)["800030"];

        Assert.Equal(1, pick.CandidateCount);
        Assert.Equal("10000001", pick.Winner.ContractNumber);
    }

    [Fact]
    public void Accounts_without_any_agreement_are_absent_from_the_result()
    {
        var rows = new[]
        {
            Row("800034", contract: "10000020", mainRef: null, agreement: null),
            Row("800046", contract: "10000021", mainRef: null, agreement: "agr_x"),
        };

        var result = MobilePayResolver.Resolve(rows);

        Assert.False(result.ContainsKey("800034"));
        Assert.True(result.ContainsKey("800046"));
    }

    [Fact]
    public void Account_and_contract_numbers_are_trimmed()
    {
        var rows = new[] { Row("  800058 ", contract: " 10000030 ", mainRef: null, agreement: " agr_y ") };

        var pick = MobilePayResolver.Resolve(rows)["800058"];

        Assert.Equal("agr_y", pick.Winner.AgreementId);
        Assert.Equal("10000030", pick.Winner.ContractNumber);
    }

    // ── Helper ────────────────────────────────────────────────────────────────────────────────

    private static MobilePayScanRow Row(
        string account,
        string contract,
        string? mainRef,
        string? agreement,
        DateTime? cancelDate = null,
        string? mainContract = null,
        string? mainAgreement = null,
        DateTime? mainCancelDate = null)
        => new(
            Account: account,
            OwnContract: contract,
            OwnReference: mainRef,
            OwnAgreement: agreement,
            OwnCancelDate: cancelDate ?? NotCancelled,
            // The query's self-join resolves to the contract itself when it has no main reference.
            MainContract: mainContract ?? mainRef ?? contract,
            MainAgreement: mainAgreement,
            MainCancelDate: mainCancelDate ?? NotCancelled);
}
