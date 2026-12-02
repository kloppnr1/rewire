using System.Text.Json.Nodes;

namespace DataMigration.Output.Tests;

public sealed class OutputTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"output-{Guid.NewGuid():N}");

    public OutputTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Lines(string name, params string[] lines)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, string.Concat(lines.Select(l => l + "\n")));
        return path;
    }

    [Fact]
    public async Task Diff_counts_records_per_field_with_example_keys_and_compares_numbers_by_value()
    {
        var old = Lines("old.jsonl",
            """{"customerNumber":"1","price":100,"mps":[{"remark":"a"}]}""",
            """{"customerNumber":"2","price":1.5,"mps":[{"remark":"b"}]}""",
            """{"customerNumber":"3","price":1}""");
        var @new = Lines("new.jsonl",
            """{"customerNumber":"1","price":100.0,"mps":[{"remark":"a"}]}""",
            """{"customerNumber":"2","price":1.5,"mps":[{"remark":"B"},{"remark":"c"}]}""",
            """{"customerNumber":"4","price":1}""");

        var result = await JsonLinesDiff.CompareAsync(old, @new, ["customerNumber"]);

        Assert.False(result.Identical);
        Assert.Equal(1, result.Unchanged);
        Assert.Equal(["2"], result.Changed);
        Assert.Equal(["4"], result.Added);
        Assert.Equal(["3"], result.Removed);
        var field = Assert.Single(result.Fields);
        Assert.Equal("mps[].remark", field.Path);
        Assert.Equal(["2"], field.Examples);
        Assert.DoesNotContain("\"B\"", result.ToJson().ToJsonString());
    }

    [Fact]
    public void Flattener_puts_lists_of_objects_in_their_own_tables_keyed_back_to_the_record()
    {
        var flattener = new TableFlattener("customers", "customerNumber");
        flattener.Add(JsonNode.Parse("""
            {"customerNumber":"1","address":{"city":"Aarhus"},"tags":["a","b"],
             "mps":[{"id":"x","meters":[{"no":"m1"}]},{"id":"y"}]}
            """)!.AsObject());

        Assert.Equal(["customers", "mps", "mps.meters"], flattener.Tables.Select(t => t.Name));
        var root = flattener.Tables[0];
        Assert.Equal(["customerNumber", "address.city", "tags"], root.Columns);
        Assert.Equal("a; b", (string?)root.Rows[0]["tags"]);
        var meters = flattener.Tables[2];
        Assert.Equal(["customerNumber", "mps#", "mps.meters#", "no"], meters.Columns);
        Assert.Equal(1, (int?)meters.Rows[0]["mps#"]);
    }

    [Fact]
    public async Task Csv_quotes_fields_that_need_it_and_keeps_danish_letters()
    {
        var writer = new CsvTableWriter(_dir, "", "customers", "customerNumber");
        await writer.WriteAsync(JsonNode.Parse("""{"customerNumber":"1","name":"Ærø, \"A/S\""}""")!.AsObject());
        await writer.CompleteAsync();

        var text = File.ReadAllText(Path.Combine(_dir, "customers.csv"));
        Assert.Equal("customerNumber,name\r\n1,\"Ærø, \"\"A/S\"\"\"\r\n", text);
    }

    [Fact]
    public void Sheet_names_fit_excel_and_stay_unique()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var a = ExcelTableWriter.SheetName("meteringPoints.billing.exemptions", used);
        var b = ExcelTableWriter.SheetName("meteringPoints.billing.exemptions", used);
        Assert.True(a.Length <= 31);
        Assert.True(b.Length <= 31);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task Delivery_lists_every_file_the_export_wrote()
    {
        var now = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero);
        var code = await new ShareDelivery(() => now, _ => { }).RunAsync(
            new ShareDeliveryOptions { Root = _dir, Environment = "test", ManifestExtras = new JsonObject { ["rulesVersion"] = 3 } },
            async (run, ct) =>
            {
                await File.WriteAllTextAsync(Path.Combine(run.Directory, "customers.jsonl"), "{\"customerNumber\":\"1\"}\n", ct);
                await File.WriteAllTextAsync(Path.Combine(run.Directory, "customers.csv"), "customerNumber\r\n1\r\n", ct);
                return 0;
            });

        Assert.Equal(0, code);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "test", ShareDelivery.RunName(now), ShareDelivery.ManifestFile)))!;
        Assert.Equal(3, (int?)manifest["rulesVersion"]);
        Assert.Equal(1, (int?)manifest["customers"]);
        Assert.Equal(["customers.jsonl", "delta.jsonl", "customers.csv"],
            manifest["files"]!.AsArray().Select(f => (string)f!["name"]!));
    }
}
