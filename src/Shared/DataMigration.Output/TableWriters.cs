using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;

namespace DataMigration.Output;

/// <summary>
/// Records as CSV: one file per table (<see cref="TableFlattener"/>), named
/// <c>&lt;baseName&gt;-&lt;table&gt;.csv</c> in <paramref name="directory"/>, or <c>&lt;table&gt;.csv</c>
/// with no base name. UTF-8 with BOM, so Excel
/// reads the Danish letters; fields quoted when they need it (RFC 4180). Holds every record until
/// <see cref="CompleteAsync"/>, because a table's columns are known only at the end.
/// </summary>
public sealed class CsvTableWriter(string directory, string baseName, string rootTable, string keyField, char delimiter = ',')
    : IRecordSink
{
    private readonly TableFlattener _tables = new(rootTable, keyField);

    /// <summary>The files written, after <see cref="CompleteAsync"/>.</summary>
    public List<string> Files { get; } = [];

    public Task WriteAsync(JsonObject record, CancellationToken ct = default)
    {
        _tables.Add(record);
        return Task.CompletedTask;
    }

    public async Task CompleteAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(directory);
        foreach (var table in _tables.Tables)
        {
            var file = baseName.Length == 0 ? FileSafe(table.Name) : $"{baseName}-{FileSafe(table.Name)}";
            var path = Path.Combine(directory, file + ".csv");
            await using var writer = new StreamWriter(path, false, new UTF8Encoding(true)) { NewLine = "\r\n" };
            await writer.WriteLineAsync(string.Join(delimiter, table.Columns.Select(Quote)));
            foreach (var row in table.Rows)
            {
                ct.ThrowIfCancellationRequested();
                await writer.WriteLineAsync(string.Join(delimiter, table.Columns.Select(c =>
                    Quote(row.TryGetValue(c, out var v) && v != null ? TableFlattener.Text(v) : ""))));
            }
            Files.Add(path);
        }
    }

    private string Quote(string value) => CsvFile.Quote(value, delimiter);

    internal static string FileSafe(string name) => name.Replace('.', '-');

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A plain CSV file with the same conventions as <see cref="CsvTableWriter"/>: UTF-8 with BOM,
/// CRLF, fields quoted when they need it. Streams the rows.</summary>
public static class CsvFile
{
    public static async Task WriteAsync(string path, IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<string?>> rows,
        char delimiter = ',', CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await using var writer = new StreamWriter(path, false, new UTF8Encoding(true)) { NewLine = "\r\n" };
        await writer.WriteLineAsync(string.Join(delimiter, columns.Select(c => Quote(c, delimiter))));
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(string.Join(delimiter, row.Select(v => Quote(v ?? "", delimiter))));
        }
    }

    internal static string Quote(string value, char delimiter) =>
        value.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
}

/// <summary>
/// Records as one Excel workbook: a sheet per table (<see cref="TableFlattener"/>). Numbers and flags
/// keep their type; text stays text, so an 18-digit identification is not turned into a number.
/// Holds every record until <see cref="CompleteAsync"/>.
/// </summary>
public sealed class ExcelTableWriter(string path, string rootTable, string keyField) : IRecordSink
{
    private const int MaxSheetName = 31;
    private readonly TableFlattener _tables = new(rootTable, keyField);

    public Task WriteAsync(JsonObject record, CancellationToken ct = default)
    {
        _tables.Add(record);
        return Task.CompletedTask;
    }

    public Task CompleteAsync(CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var workbook = new XLWorkbook();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in _tables.Tables)
        {
            var sheet = workbook.Worksheets.Add(SheetName(table.Name, used));
            for (var c = 0; c < table.Columns.Count; c++)
                sheet.Cell(1, c + 1).SetValue(table.Columns[c]);
            var r = 2;
            foreach (var row in table.Rows)
            {
                ct.ThrowIfCancellationRequested();
                for (var c = 0; c < table.Columns.Count; c++)
                    if (row.TryGetValue(table.Columns[c], out var value) && value != null)
                        SetCell(sheet.Cell(r, c + 1), value);
                r++;
            }
            sheet.SheetView.FreezeRows(1);
        }
        if (_tables.Tables.Count == 0) workbook.Worksheets.Add(SheetName("empty", used));
        workbook.SaveAs(path);
        return Task.CompletedTask;
    }

    private static void SetCell(IXLCell cell, JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.Number when double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d):
                cell.SetValue(d);
                break;
            case JsonValueKind.True:
                cell.SetValue(true);
                break;
            case JsonValueKind.False:
                cell.SetValue(false);
                break;
            default:
                cell.SetValue(TableFlattener.Text(value));
                break;
        }
    }

    /// <summary>Excel allows 31 characters and no <c>[]:*?/\</c>; long names keep their end, which says most.</summary>
    internal static string SheetName(string table, HashSet<string> used)
    {
        var name = new string(table.Select(ch => "[]:*?/\\".Contains(ch) ? '_' : ch).ToArray());
        if (name.Length > MaxSheetName) name = name[^MaxSheetName..];
        var candidate = name;
        for (var n = 2; !used.Add(candidate); n++)
        {
            var suffix = $"~{n}";
            candidate = (name.Length + suffix.Length > MaxSheetName ? name[..(MaxSheetName - suffix.Length)] : name) + suffix;
        }
        return candidate;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
