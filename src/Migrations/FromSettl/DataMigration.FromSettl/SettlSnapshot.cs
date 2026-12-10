using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataMigration.Domain.Supply;

namespace DataMigration.FromSettl;

/// <summary>One customer as read from Settl: the Settl responses whole, with the names the reader
/// resolved. The unit of a snapshot.</summary>
public sealed record SettlCustomerRead(JsonObject Raw)
{
    public SupplyCustomer ToDomain(SettlNameTable? names = null) => SettlCustomerMapper.Map(Raw, names);
}

/// <summary>What a snapshot holds and how it was taken. Written last, so a snapshot without it is incomplete.</summary>
public sealed record SettlSnapshotInfo
{
    public const int CurrentFormat = 1;

    public int Format { get; init; } = CurrentFormat;
    public string? Environment { get; init; }
    public string? SettlBaseUrl { get; init; }
    public DateTimeOffset TakenUtc { get; init; }

    /// <summary>"Today" for the read: which links counted as open and which as ended.</summary>
    public DateOnly ReferenceDate { get; init; }
    public string? Selection { get; init; }
    public bool Pseudonymised { get; init; }
    public int Customers { get; init; }
    public int CustomersWithReadErrors { get; init; }

    /// <summary>The payment agreement file the read used, if any (name and when it was written).</summary>
    public JsonObject? PaymentAgreements { get; init; }
}

/// <summary>
/// A saved Settl read: every customer as Settl returned it, so the projection can run again later
/// without Settl (replay), and the output of two rule versions can be compared on the same data.
///
/// <para>Layout of a snapshot folder: <c>settl-customers.jsonl.gz</c> (one customer per line,
/// gzip) and <c>snapshot.json</c> (<see cref="SettlSnapshotInfo"/>), written last. It holds personal
/// data like the export itself: keep it where the export is kept.</para>
/// </summary>
public static class SettlSnapshot
{
    public const string CustomersFile = "settl-customers.jsonl.gz";
    public const string InfoFile = "snapshot.json";

    /// <summary>Settl's reference lists as read with the customers (optional; older snapshots lack it).</summary>
    public const string ReferenceFile = "settl-reference.json";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool IsComplete(string directory) =>
        File.Exists(Path.Combine(directory, InfoFile)) && File.Exists(Path.Combine(directory, CustomersFile));

    public static SettlSnapshotInfo ReadInfo(string directory)
    {
        var path = Path.Combine(directory, InfoFile);
        if (!File.Exists(path))
            throw new InvalidOperationException($"{directory} is not a complete Settl snapshot: {InfoFile} is missing");
        var info = JsonSerializer.Deserialize<SettlSnapshotInfo>(File.ReadAllText(path), JsonOptions)
                   ?? throw new InvalidOperationException($"{path} is empty");
        if (info.Format != SettlSnapshotInfo.CurrentFormat)
            throw new InvalidOperationException($"{path} has format {info.Format}; this build reads format {SettlSnapshotInfo.CurrentFormat}");
        return info;
    }

    /// <summary>Every customer in the snapshot, in the order they were read.</summary>
    public static async IAsyncEnumerable<SettlCustomerRead> ReadCustomersAsync(string directory,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ReadInfo(directory);
        await using var file = File.OpenRead(Path.Combine(directory, CustomersFile));
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        var lineNumber = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            if (JsonNode.Parse(line) is not JsonObject raw)
                throw new InvalidOperationException($"{CustomersFile} line {lineNumber} is not a JSON object");
            yield return new SettlCustomerRead(raw);
        }
    }

    public static SettlSnapshotWriter Create(string directory) => new(directory);

    /// <summary>The reference lists saved with the snapshot, or null when it has none.</summary>
    public static System.Text.Json.Nodes.JsonObject? ReadReference(string directory) =>
        File.Exists(Path.Combine(directory, ReferenceFile))
            ? JsonNode.Parse(File.ReadAllText(Path.Combine(directory, ReferenceFile))) as JsonObject
            : null;

    /// <summary>Keeps the <paramref name="keep"/> newest snapshot folders under <paramref name="parent"/>
    /// (by name, so name them by time) and deletes the rest. Returns the names deleted.</summary>
    public static IReadOnlyList<string> Prune(string parent, int keep)
    {
        if (keep <= 0 || !Directory.Exists(parent)) return [];
        var deleted = new List<string>();
        foreach (var old in new DirectoryInfo(parent).GetDirectories()
                     .OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(keep))
        {
            old.Delete(recursive: true);
            deleted.Add(old.Name);
        }
        return deleted;
    }
}

/// <summary>Writes a snapshot. <see cref="CompleteAsync"/> writes <c>snapshot.json</c>; without it the
/// snapshot stays incomplete and a replay refuses it.</summary>
public sealed class SettlSnapshotWriter : IAsyncDisposable
{
    private static readonly JsonSerializerOptions LineOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _directory;
    private readonly FileStream _file;
    private readonly GZipStream _gzip;
    private readonly StreamWriter _writer;
    private bool _completed;

    internal SettlSnapshotWriter(string directory)
    {
        if (Directory.Exists(directory))
        {
            var entries = Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).ToList();
            // A read that stopped half-way leaves only the customers file: that is ours to replace.
            if (entries.Count > 0 && !entries.Contains(SettlSnapshot.InfoFile)
                && entries.All(e => e is SettlSnapshot.CustomersFile or SettlSnapshot.ReferenceFile))
                foreach (var e in entries) File.Delete(Path.Combine(directory, e!));
            else if (entries.Count > 0)
                throw new InvalidOperationException($"snapshot folder {directory} is not empty");
        }
        Directory.CreateDirectory(directory);
        _directory = directory;
        _file = File.Create(Path.Combine(directory, SettlSnapshot.CustomersFile));
        _gzip = new GZipStream(_file, CompressionLevel.Fastest);
        _writer = new StreamWriter(_gzip, new UTF8Encoding(false)) { NewLine = "\n" };
    }

    public string FolderPath => _directory;

    public int Count { get; private set; }

    public async Task WriteAsync(SettlCustomerRead customer, CancellationToken ct = default)
    {
        await _writer.WriteLineAsync(customer.Raw.ToJsonString(LineOptions).AsMemory(), ct);
        Count++;
    }

    /// <summary>Saves Settl's reference lists next to the customers. Call before <see cref="CompleteAsync"/>.</summary>
    public Task WriteReferenceAsync(JsonObject reference, CancellationToken ct = default) =>
        File.WriteAllTextAsync(Path.Combine(_directory, SettlSnapshot.ReferenceFile), reference.ToJsonString(LineOptions), ct);

    public async Task CompleteAsync(SettlSnapshotInfo info, CancellationToken ct = default)
    {
        await _writer.FlushAsync(ct);
        await _writer.DisposeAsync();
        _completed = true;
        await File.WriteAllTextAsync(Path.Combine(_directory, SettlSnapshot.InfoFile),
            JsonSerializer.Serialize(info with { Customers = Count }, SettlSnapshot.JsonOptions), ct);
    }

    /// <summary>Removes a snapshot that will not be completed (the read failed), so no half snapshot is left.</summary>
    public async Task AbandonAsync()
    {
        if (_completed) return;
        await _writer.DisposeAsync();
        _completed = true;
        File.Delete(Path.Combine(_directory, SettlSnapshot.CustomersFile));
        File.Delete(Path.Combine(_directory, SettlSnapshot.ReferenceFile));
        if (!Directory.EnumerateFileSystemEntries(_directory).Any()) Directory.Delete(_directory);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_completed) await _writer.DisposeAsync();
    }
}
