namespace DataMigration.ToSonWin;

/// <summary>
/// The changes file next to the full exchange file: the same columns with <c>Ændring</c> first, one row per
/// metering point that differs from the run EWII got last, compared on <c>Mp_Nummer</c>.
/// <c>Ny</c>: not in the last run. <c>Ændret</c>: a column differs. <c>Fjernet</c>: no longer in the run; only
/// <c>Kunde_Nummer</c> and <c>Mp_Nummer</c> are filled in. With no last run every row is <c>Ny</c>.
/// </summary>
public static class SonWinExchangeChanges
{
    public const string FileBaseName = SonWinExchangeFile.FileBaseName + "_Ændringer";
    public const string SheetName = "Ændringer";
    public const string ChangeColumn = "Ændring";
    public const string New = "Ny";
    public const string Changed = "Ændret";
    public const string Removed = "Fjernet";
    private const string Key = "Mp_Nummer";

    public sealed record Result(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows)
    {
        public int Count(string change) => Rows.Count(r => r[0] == change);
    }

    public static Result Compare(
        (IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows)? previous,
        (IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows) current)
    {
        var header = current.Header;
        var columns = new[] { ChangeColumn }.Concat(header).ToList();
        var key = IndexOf(header, Key);
        var rows = new List<IReadOnlyList<string?>>();

        Dictionary<string, Dictionary<string, string>>? before = null;
        if (previous is { } p)
        {
            var pKey = IndexOf(p.Header, Key);
            before = new(StringComparer.Ordinal);
            foreach (var row in p.Rows)
                before[row[pKey]] = p.Header.Select((name, i) => (name, value: i < row.Count ? row[i] : ""))
                    .ToDictionary(x => x.name, x => x.value, StringComparer.Ordinal);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in current.Rows)
        {
            var id = row[key];
            seen.Add(id);
            string? change;
            if (before == null || !before.TryGetValue(id, out var old)) change = New;
            else change = header.Where((name, i) => (old.GetValueOrDefault(name) ?? "") != (i < row.Count ? row[i] : "")).Any()
                ? Changed : null;
            if (change != null) rows.Add([change, .. row]);
        }

        if (previous is { } q && before != null)
        {
            var qKey = IndexOf(q.Header, Key);
            foreach (var row in q.Rows.Where(r => !seen.Contains(r[qKey])))
            {
                var values = new string?[columns.Count];
                values[0] = Removed;
                values[1 + key] = row[qKey];
                var customer = header.ToList().IndexOf("Kunde_Nummer");
                var oldCustomer = q.Header.ToList().IndexOf("Kunde_Nummer");
                if (customer >= 0 && oldCustomer >= 0) values[1 + customer] = row[oldCustomer];
                rows.Add(values);
            }
        }
        return new Result(columns, rows);
    }

    private static int IndexOf(IReadOnlyList<string> header, string name) =>
        header.ToList().IndexOf(name) is var i and >= 0 ? i : throw new InvalidOperationException($"the exchange file has no {name} column");
}
