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

    /// <summary>Reads a whole CSV file written by <see cref="CsvRowWriter"/> or <see cref="WriteAsync"/>:
    /// the header and the rows, quoted fields with doubled quotes and line breaks allowed.</summary>
    public static (IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows) Read(string path, char delimiter = ',')
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        var records = new List<IReadOnlyList<string>>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == delimiter) { fields.Add(field.ToString()); field.Clear(); }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                fields.Add(field.ToString()); field.Clear();
                records.Add(fields); fields = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || fields.Count > 0) { fields.Add(field.ToString()); records.Add(fields); }
        if (records.Count == 0) throw new InvalidOperationException($"{path} is empty: no header row");
        return (records[0], records.Skip(1).ToList());
    }

    internal static string Quote(string value, char delimiter) =>
        value.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
}
