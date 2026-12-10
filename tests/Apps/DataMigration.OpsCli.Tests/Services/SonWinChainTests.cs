using System.Text.Json.Nodes;
using DataMigration.FromSettl;
using DataMigration.OpsCli.Services;
using DataMigration.Output;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.Tests.Services;

/// <summary>
/// The new chain (FromSettl → domain → ToSonWin) on a synthetic Settl read: it must give the same
/// lines as <c>export-active-customers</c>' projection, byte for byte, and its output is locked
/// against a golden JSON Lines file.
/// </summary>
public class SonWinChainTests
{
    private static string Source(params string[] parts) =>
        Path.GetFullPath(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", .. parts]));

    private static List<JsonObject> Fixture() =>
        JsonNode.Parse(File.ReadAllText(Source("Fixtures", "SonWin", "settl-customers.json")))!.AsArray()
            .Select(n => (JsonObject)n!).ToList();

    private static string Chain(JsonObject raw) =>
        JsonLinesWriter.ToLine(SonWinCustomerModel.ToJson(SonWinCustomerModel.Map(new SettlCustomerRead(raw).ToDomain())));

    /// <summary>
    /// Where the chain deliberately differs from the old projection. The old projection looks up a
    /// payer's metering point identification in billing only; without a billing record the point is
    /// dropped from the payer. The chain falls back to the market identification, as the metering
    /// point itself does. Each contract also lists its metering points with their periods (rules
    /// version 7), so a reader of the chain's lines can tie a metering point to the right contract's lines.
    /// </summary>
    private static readonly string[] KnownFixes =
    [
        "contracts[].meteringPoints[].from", "contracts[].meteringPoints[].meteringPointId",
        "contracts[].meteringPoints[].to", "payers[].meteringPoints[]",
    ];

    [Fact]
    public void Chain_gives_the_same_lines_as_the_old_projection_except_known_fixes()
    {
        var differences = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in Fixture())
        {
            var old = CustomerExportProjection.Project((JsonObject)raw.DeepClone());
            var chain = JsonNode.Parse(Chain(raw));
            var paths = new SortedSet<string>(StringComparer.Ordinal);
            JsonLinesDiff.Compare(old, chain, "", paths);
            differences.UnionWith(paths);
            if (paths.Count == 0) Assert.Equal(JsonLinesWriter.ToLine(old), Chain(raw));
        }
        Assert.Equal(KnownFixes, differences);
    }

    [Fact]
    public void Json_lines_match_the_golden_file()
    {
        var lines = string.Concat(Fixture().Select(r => Chain(r) + "\n"));
        CsvGoldenAsserter.AssertMatchesGolden(lines, Source("Goldens", "sonwin", "customers.jsonl"));
    }

    /// <summary>The names file template that ships next to the exe loads the way OpsCli loads it.</summary>
    [Fact]
    public void Shipped_names_file_loads()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "tools", "settl-names.json"));
        var table = System.Text.Json.JsonSerializer.Deserialize<SettlNameTable>(File.ReadAllText(path),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(table);
        Assert.NotNull(table.CustomerSegments);
        Assert.NotNull(table.SettlementSchedules);
    }

    [Fact]
    public void Rules_version_is_set()
    {
        Assert.True(SonWinCustomerModel.RulesVersion >= 1);
        Assert.Equal("sonwin-customer", SonWinCustomerModel.Name);
    }
}
