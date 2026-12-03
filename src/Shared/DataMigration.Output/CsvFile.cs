using System.Text;

namespace DataMigration.Output;

/// <summary>A plain CSV file: UTF-8 with BOM, CRLF, fields quoted when they need it (RFC 4180). Streams the rows.</summary>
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
