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
    public void Csv_rows_use_semicolons_quote_when_needed_and_keep_danish_letters()
    {
        var path = Path.Combine(_dir, "rows.csv");
        using (var writer = new CsvRowWriter(path, ["Nr", "Navn", "Pris"]))
        {
            writer.WriteRow(["1", "Ærø; \"A/S\"", "1.25"]);
            writer.WriteRow(["2", null, ""]);
        }

        Assert.Equal("Nr;Navn;Pris\r\n1;\"Ærø; \"\"A/S\"\"\";1.25\r\n2;;\r\n", File.ReadAllText(path));
        Assert.Equal(0xEF, File.ReadAllBytes(path)[0]);
    }

    [Fact]
    public void Xlsx_rows_keep_identifiers_as_text_and_numbers_as_numbers()
    {
        var path = Path.Combine(_dir, "rows.xlsx");
        using (var writer = new XlsxRowWriter(path, "Ark", ["Mp", "Pris", "Navn"], new HashSet<string> { "Pris" }))
        {
            writer.WriteRow(["571313100000000017", "1.20294", "Prøve"]);
            writer.WriteRow(["0621", null, "x\u0001y"]);
            Assert.Equal(2, writer.Rows);
        }

        using var doc = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Open(path, false);
        var sheet = doc.WorkbookPart!.WorksheetParts.Single().Worksheet;
        var cells = sheet.Descendants<DocumentFormat.OpenXml.Spreadsheet.Cell>().ToDictionary(c => c.CellReference!.Value!);
        Assert.Equal("Ark", doc.WorkbookPart.Workbook.Descendants<DocumentFormat.OpenXml.Spreadsheet.Sheet>().Single().Name!.Value);
        Assert.Equal("571313100000000017", cells["A2"].InnerText);
        Assert.Equal(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString, cells["A2"].DataType!.Value);
        Assert.Equal(DocumentFormat.OpenXml.Spreadsheet.CellValues.Number, cells["B2"].DataType!.Value);
        Assert.Equal("1.20294", cells["B2"].InnerText);
        Assert.Equal("0621", cells["A3"].InnerText);
        Assert.False(cells.ContainsKey("B3"));
        Assert.Equal("xy", cells["C3"].InnerText);
    }

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(107, "DD")]
    public void Excel_column_letters(int index, string letters) => Assert.Equal(letters, XlsxRowWriter.ColumnLetters(index));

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
