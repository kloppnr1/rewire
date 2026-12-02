using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataMigration.Output;

/// <summary>A table built from nested records: column names in first-seen order, and rows of cells.</summary>
public sealed class OutputTable(string name)
{
    private readonly List<string> _columns = [];
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);

    public string Name { get; } = name;
    public IReadOnlyList<string> Columns => _columns;
    public List<Dictionary<string, JsonValue?>> Rows { get; } = [];

    internal void Add(Dictionary<string, JsonValue?> row)
    {
        foreach (var column in row.Keys)
            if (_known.Add(column)) _columns.Add(column);
        Rows.Add(row);
    }
}

/// <summary>
/// Turns nested JSON records into flat tables, for CSV and Excel:
/// <list type="bullet">
/// <item>Each record is a row of the root table. A nested object becomes columns named by path
/// (<c>address.city</c>).</item>
/// <item>A list of objects becomes its own table, named by its path (<c>meteringPoints</c>,
/// <c>meteringPoints.contracts</c>). Each of its rows starts with the record's key and, for every list
/// above it, the 1-based position in that list (<c>meteringPoints#</c>), so rows join back up.</item>
/// <item>A list of plain values becomes one cell, joined with <c>"; "</c>.</item>
/// </list>
/// Generic: it knows nothing of the model it flattens.
/// </summary>
public sealed class TableFlattener(string rootTable, string keyField)
{
    private readonly Dictionary<string, OutputTable> _tables = new(StringComparer.Ordinal);
    private readonly List<OutputTable> _order = [];

    /// <summary>The tables in the order they first appeared, root first.</summary>
    public IReadOnlyList<OutputTable> Tables => _order;

    public void Add(JsonObject record)
    {
        var key = record[keyField] is JsonValue v ? Scalar(v) : null;
        var parents = new List<(string Column, JsonValue? Value)> { (keyField, key) };
        AddRow(rootTable, "", record, parents, includeParents: false);
    }

    private void AddRow(string table, string tablePath, JsonObject obj, List<(string Column, JsonValue? Value)> parents,
        bool includeParents)
    {
        var target = Table(table); // registered before its children, so tables come out parent first
        var row = new Dictionary<string, JsonValue?>(StringComparer.Ordinal);
        if (includeParents)
            foreach (var (column, value) in parents) row[column] = value;
        Flatten(obj, "", row, tablePath, parents);
        target.Add(row);
    }

    private void Flatten(JsonObject obj, string prefix, Dictionary<string, JsonValue?> row, string tablePath,
        List<(string Column, JsonValue? Value)> parents)
    {
        foreach (var (name, child) in obj)
        {
            var column = prefix + name;
            switch (child)
            {
                case JsonObject nested:
                    Flatten(nested, column + ".", row, tablePath, parents);
                    break;
                case JsonArray array when array.Any(i => i is JsonObject):
                    var childPath = tablePath.Length == 0 ? column : $"{tablePath}.{column}";
                    var position = 0;
                    foreach (var item in array)
                    {
                        position++;
                        if (item is not JsonObject itemObject) continue;
                        var childParents = new List<(string, JsonValue?)>(parents) { ($"{childPath}#", JsonValue.Create(position)) };
                        AddRow(childPath, childPath, itemObject, childParents, includeParents: true);
                    }
                    break;
                case JsonArray array:
                    row[column] = JsonValue.Create(string.Join("; ", array.Select(i => i is JsonValue iv ? Text(iv) : i?.ToJsonString())));
                    break;
                case JsonValue value:
                    row[column] = Scalar(value);
                    break;
            }
        }
    }

    private OutputTable Table(string name)
    {
        if (_tables.TryGetValue(name, out var table)) return table;
        table = new OutputTable(name);
        _tables[name] = table;
        _order.Add(table);
        return table;
    }

    private static JsonValue? Scalar(JsonValue value) => (JsonValue)value.DeepClone();

    /// <summary>A cell as text: strings as they are, numbers and flags as JSON writes them.</summary>
    public static string Text(JsonValue value) =>
        value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
}
