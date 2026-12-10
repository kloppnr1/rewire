using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataMigration.Output;

/// <summary>One field path that differs, how many records it differs in, and some of their keys.</summary>
public sealed record FieldChange(string Path, int Records, IReadOnlyList<string> Examples);

/// <summary>The difference between two JSON Lines files of the same kind of record.</summary>
public sealed record JsonLinesDiffResult(
    int OldRecords,
    int NewRecords,
    int Unchanged,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Changed,
    IReadOnlyList<FieldChange> Fields)
{
    public bool Identical => Added.Count == 0 && Removed.Count == 0 && Changed.Count == 0;

    /// <summary>The result as JSON: counts, then every field with its record count and examples.
    /// Keys only, no field values, so the report carries no personal data.</summary>
    public JsonObject ToJson(int maxKeys = 50) => new()
    {
        ["identical"] = Identical,
        ["oldRecords"] = OldRecords,
        ["newRecords"] = NewRecords,
        ["unchanged"] = Unchanged,
        ["added"] = Added.Count,
        ["removed"] = Removed.Count,
        ["changed"] = Changed.Count,
        ["addedExamples"] = new JsonArray([.. Added.Take(maxKeys).Select(k => (JsonNode)k)]),
        ["removedExamples"] = new JsonArray([.. Removed.Take(maxKeys).Select(k => (JsonNode)k)]),
        ["fields"] = new JsonArray([.. Fields.Select(f => (JsonNode)new JsonObject
        {
            ["path"] = f.Path,
            ["records"] = f.Records,
            ["examples"] = new JsonArray([.. f.Examples.Select(k => (JsonNode)k)]),
        })]),
    };

    /// <summary>A few lines for a person: counts, then the fields that changed, most records first.</summary>
    public string Summary()
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"old {OldRecords}, new {NewRecords}: {Unchanged} unchanged, {Changed.Count} changed, {Added.Count} added, {Removed.Count} removed");
        foreach (var f in Fields)
            text.AppendLine(CultureInfo.InvariantCulture, $"  {f.Path}: {f.Records} record(s), e.g. {string.Join(", ", f.Examples)}");
        return text.ToString();
    }
}

/// <summary>
/// Compares two JSON Lines files record by record, matched on a key field (the first of
/// <c>keyFields</c> a record has). For each field path that differs it counts the records and keeps
/// a few keys as examples. List positions are folded into the path (<c>meteringPoints[].remark</c>),
/// a value that appears or disappears counts as a change of that path, and numbers compare by value
/// (<c>100</c> equals <c>100.0</c>).
///
/// <para>Used to see what a rule change does before it reaches the share: replay one snapshot with
/// the old rules and with the new, then compare the two outputs.</para>
/// </summary>
public static class JsonLinesDiff
{
    public static async Task<JsonLinesDiffResult> CompareAsync(string oldPath, string newPath,
        IReadOnlyList<string> keyFields, int examples = 5, CancellationToken ct = default)
    {
        var old = await LoadAsync(oldPath, keyFields, ct);
        var unchanged = 0;
        var added = new List<string>();
        var changed = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var fields = new Dictionary<string, (int Count, List<string> Examples)>(StringComparer.Ordinal);
        var newCount = 0;

        await foreach (var (key, record) in ReadAsync(newPath, keyFields, ct))
        {
            newCount++;
            if (!seen.Add(key)) throw new InvalidOperationException($"{newPath}: key {key} appears twice");
            if (!old.TryGetValue(key, out var before))
            {
                added.Add(key);
                continue;
            }
            var paths = new SortedSet<string>(StringComparer.Ordinal);
            Compare(JsonNode.Parse(before), record, "", paths);
            if (paths.Count == 0)
            {
                unchanged++;
                continue;
            }
            changed.Add(key);
            foreach (var path in paths)
            {
                var entry = fields.TryGetValue(path, out var e) ? e : (0, new List<string>());
                if (entry.Item2.Count < examples) entry.Item2.Add(key);
                fields[path] = (entry.Item1 + 1, entry.Item2);
            }
        }

        var removed = old.Keys.Where(k => !seen.Contains(k)).Order(StringComparer.Ordinal).ToList();
        return new JsonLinesDiffResult(old.Count, newCount, unchanged, added, removed, changed,
            [.. fields.OrderByDescending(f => f.Value.Count).ThenBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => new FieldChange(f.Key, f.Value.Count, f.Value.Examples))]);
    }

    // The old file is held as lines, not parsed trees: a line is a fraction of the size of its tree.
    private static async Task<Dictionary<string, string>> LoadAsync(string path, IReadOnlyList<string> keyFields, CancellationToken ct)
    {
        var lines = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StreamReader(path, Encoding.UTF8);
        var lineNumber = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            var key = KeyOf(JsonNode.Parse(line), keyFields)
                      ?? throw new InvalidOperationException($"{path} line {lineNumber} has no {string.Join(" or ", keyFields)}");
            if (!lines.TryAdd(key, line)) throw new InvalidOperationException($"{path}: key {key} appears twice");
        }
        return lines;
    }

    private static async IAsyncEnumerable<(string Key, JsonNode? Record)> ReadAsync(string path, IReadOnlyList<string> keyFields,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(path, Encoding.UTF8);
        var lineNumber = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            var node = JsonNode.Parse(line);
            yield return (KeyOf(node, keyFields)
                          ?? throw new InvalidOperationException($"{path} line {lineNumber} has no {string.Join(" or ", keyFields)}"), node);
        }
    }

    private static string? KeyOf(JsonNode? node, IReadOnlyList<string> keyFields) =>
        keyFields.Select(f => node?[f] is JsonValue v ? Text(v) : null).FirstOrDefault(k => !string.IsNullOrEmpty(k));

    /// <summary>Adds to <paramref name="paths"/> every leaf path where the two trees differ.</summary>
    internal static void Compare(JsonNode? a, JsonNode? b, string path, ISet<string> paths)
    {
        switch (a, b)
        {
            case (null, null):
                return;
            case (JsonObject oa, JsonObject ob):
                foreach (var name in oa.Select(p => p.Key).Union(ob.Select(p => p.Key)))
                    Compare(oa[name], ob[name], Join(path, name), paths);
                return;
            case (JsonArray aa, JsonArray ab):
                for (var i = 0; i < Math.Max(aa.Count, ab.Count); i++)
                    Compare(i < aa.Count ? aa[i] : null, i < ab.Count ? ab[i] : null, path + "[]", paths);
                return;
            case (JsonValue va, JsonValue vb):
                if (!SameValue(va, vb)) paths.Add(path.Length == 0 ? "(value)" : path);
                return;
            case (JsonObject or JsonArray, null):
                foreach (var leaf in Leaves(a, path)) paths.Add(leaf);
                return;
            case (null, JsonObject or JsonArray):
                foreach (var leaf in Leaves(b, path)) paths.Add(leaf);
                return;
            default:
                paths.Add(path.Length == 0 ? "(value)" : path);
                return;
        }
    }

    private static IEnumerable<string> Leaves(JsonNode? node, string path) => node switch
    {
        JsonObject o => o.SelectMany(p => Leaves(p.Value, Join(path, p.Key))),
        JsonArray a => a.SelectMany(i => Leaves(i, path + "[]")),
        _ => [path],
    };

    private static string Text(JsonValue value) =>
        value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    private static bool SameValue(JsonValue a, JsonValue b)
    {
        var (ka, kb) = (a.GetValueKind(), b.GetValueKind());
        if (ka == JsonValueKind.Number && kb == JsonValueKind.Number
            && decimal.TryParse(a.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var da)
            && decimal.TryParse(b.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
            return da == db;
        return ka == kb && a.ToJsonString() == b.ToJsonString();
    }
}
