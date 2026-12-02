using System.Text.Json.Nodes;
using DataMigration.FromSettl;
using DataMigration.OpsCli.Services;
using DataMigration.Output;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.Tests.Services;

/// <summary>
/// The new chain (FromSettl → domain → ToSonWin) on a synthetic Settl read: it must give the same
/// lines as <c>export-active-customers</c>' projection, byte for byte, and its output is locked
/// against golden files (JSON Lines and the CSV tables).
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
    /// point itself does.
    /// </summary>
    private static readonly string[] KnownFixes = ["payers[].meteringPoints[]"];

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

    [Fact]
    public async Task Csv_tables_match_the_golden_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sonwin-csv-{Guid.NewGuid():N}");
        try
        {
            var writer = new CsvTableWriter(dir, "", "customers", "customerNumber");
            foreach (var raw in Fixture())
                await writer.WriteAsync(SonWinCustomerModel.ToJson(SonWinCustomerModel.Map(new SettlCustomerRead(raw).ToDomain())));
            await writer.CompleteAsync();
            // Every table is checked before the first drift is reported, so all proposals land in new/.
            var drift = new List<Exception>();
            foreach (var file in writer.Files)
            {
                try
                {
                    CsvGoldenAsserter.AssertMatchesGolden(File.ReadAllText(file), Source("Goldens", "sonwin", "csv", Path.GetFileName(file)));
                }
                catch (Xunit.Sdk.XunitException ex)
                {
                    drift.Add(ex);
                }
            }
            if (drift.Count > 0) throw drift[0];
            var goldens = Directory.GetFiles(Source("Goldens", "sonwin", "csv"), "*.csv").Select(Path.GetFileName).Order();
            Assert.Equal(goldens, writer.Files.Select(Path.GetFileName).Order());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rules_version_is_set()
    {
        Assert.True(SonWinCustomerModel.RulesVersion >= 1);
        Assert.Equal("sonwin-customer", SonWinCustomerModel.Name);
    }
}
