using DataMigration.Migration.Services;

namespace DataMigration.Migration.Tests.Extraction;

/// <summary>
/// The scope-wide clustering a batched run leans on. It has to land on the same clusters the
/// single-pass path lands on — otherwise a batched run and a profile run would disagree about who
/// belongs under which owner.
/// </summary>
public class OwnerClusterSelectorTests
{
    private static (string, string, string?) Row(string account, string tg4, string? groupName = "Eksempel Administration") =>
        (account, tg4, groupName);

    [Fact]
    public void Accounts_sharing_a_group_become_one_cluster_named_after_the_group()
    {
        var clusters = OwnerClusterSelector.BuildClusters(
            [Row("800082", "EksAdmin"), Row("800081", "EksAdmin")], null);

        var cluster = Assert.Single(clusters);
        Assert.Equal("EksAdmin", cluster.ClusterKey);
        Assert.Equal("Eksempel Administration", cluster.OwnerName);
        Assert.Equal(["800081", "800082"], cluster.MemberAccountnums);
        Assert.Equal("800081", cluster.LowestAccountnum);
    }

    /// <summary>
    /// The whole point: members that a batched run would have met in four separate batches are
    /// one cluster here, because the clustering sees the scope.
    /// </summary>
    [Fact]
    public void Members_are_gathered_regardless_of_which_batch_they_would_have_fallen_in()
    {
        var clusters = OwnerClusterSelector.BuildClusters(
            [Row("800081", "EksAdmin"), Row("800085", "TestGrp", "Fiktiv Personh A/S"),
             Row("800083", "EksAdmin"), Row("800086", "TestGrp", "Fiktiv Personh A/S"),
             Row("800087", "EksAdmin")], null);

        Assert.Equal(["EksAdmin", "TestGrp"], clusters.Select(c => c.ClusterKey));
        Assert.Equal(3, clusters[0].MemberAccountnums.Count);
    }

    [Fact]
    public void A_group_with_one_account_is_not_a_cluster()
    {
        var clusters = OwnerClusterSelector.BuildClusters([Row("800081", "EksAdmin")], null);

        Assert.Empty(clusters);
    }

    [Fact]
    public void An_ignored_group_never_clusters()
    {
        var clusters = OwnerClusterSelector.BuildClusters(
            [Row("100", "Medarbej"), Row("101", "Medarbej"), Row("200", "EksAdmin"), Row("201", "EksAdmin")],
            ["medarbej"]);

        Assert.Equal(["EksAdmin"], clusters.Select(c => c.ClusterKey));
    }

    /// <summary>Group values are compared case-insensitively, as everywhere else in the pipeline.</summary>
    [Fact]
    public void Group_values_that_differ_only_in_case_are_the_same_cluster()
    {
        var clusters = OwnerClusterSelector.BuildClusters(
            [Row("100", "EksAdmin"), Row("101", "eksadmin")], null);

        Assert.Single(clusters);
        Assert.Equal(2, clusters[0].MemberAccountnums.Count);
    }

    [Fact]
    public void A_group_without_a_name_falls_back_to_the_group_value()
    {
        var clusters = OwnerClusterSelector.BuildClusters(
            [Row("100", "EksAdmin", null), Row("101", "EksAdmin", null)], null);

        Assert.Equal("EksAdmin", Assert.Single(clusters).OwnerName);
    }

    /// <summary>The same account can come back on more than one row; it is still one member.</summary>
    [Fact]
    public void A_repeated_account_counts_once()
    {
        var clusters = OwnerClusterSelector.BuildClusters(
            [Row("100", "EksAdmin"), Row("100", "EksAdmin")], null);

        Assert.Empty(clusters);
    }
}
