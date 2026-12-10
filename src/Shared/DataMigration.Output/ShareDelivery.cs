using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DataMigration.Output;

public sealed class ShareDeliveryOptions
{
    /// <summary>The share folder, e.g. <c>\\server\share\export</c>. Each environment gets its own folder below it.</summary>
    public string Root { get; set; } = string.Empty;

    public string Environment { get; set; } = string.Empty;

    /// <summary>Published runs to keep; older ones (and failed ones beyond this count) are deleted.</summary>
    public int Keep { get; set; } = 14;

    /// <summary>The run covers only some records (a trial); written to the manifest.</summary>
    public bool Trial { get; set; }

    /// <summary>The JSON Lines file the export writes in the run folder; the delta is taken on it.</summary>
    public string RecordsFile { get; set; } = "customers.jsonl";

    /// <summary>The field that identifies a record, first one present wins.</summary>
    public IReadOnlyList<string> KeyFields { get; set; } = ["customerNumber", "customerId"];

    /// <summary>The manifest's name for the record count (and the key in <c>delta.jsonl</c> lines).</summary>
    public string RecordName { get; set; } = "customer";

    /// <summary>More facts for the manifest (rules version, source, input files). Written after the counts.</summary>
    public JsonObject? ManifestExtras { get; set; }
}

/// <summary>The run being written: its name, its (temporary) folder and the environment folder.</summary>
public sealed record ShareRun(string Name, string Directory, string EnvironmentDirectory, DateTimeOffset Started);

/// <summary>
/// Delivers one export run to a share for another system to pick up.
///
/// <para>Layout under <c>Root/Environment</c>: one folder per run, named by its UTC start
/// (<c>yyyy-MM-ddTHHmmssZ</c>), holding the records (<see cref="ShareDeliveryOptions.RecordsFile"/>,
/// one per line), <c>delta.jsonl</c> (added, changed and removed records against the previous
/// published run), any other files the export wrote, <c>manifest.json</c> (every file with its size
/// and checksum) and, written last, <c>_READY</c>. A reader takes only folders with <c>_READY</c>.
/// The previous run's line hashes are kept in <c>state/</c>.</para>
///
/// <para>The run is written to a <c>.tmp-</c> folder and renamed when complete. A failed export
/// (any exit code but 0) is renamed to <c>.failed</c> without <c>_READY</c> and leaves the state
/// alone, so the next delta is against the last published run. A <c>.lock</c> file stops two runs
/// overlapping; a run that crashed leaves it behind and the next run refuses to start until it is
/// removed by hand.</para>
/// </summary>
public sealed class ShareDelivery(Func<DateTimeOffset> clock, Action<string> log)
{
    public const string DeltaFile = "delta.jsonl";
    public const string ManifestFile = "manifest.json";
    public const string ReadyFile = "_READY";
    public const string LockFile = ".lock";
    public const string StateDirectory = "state";
    private const int SchemaVersion = 1;

    private static readonly Regex RunFolder = new(@"^\d{4}-\d{2}-\d{2}T\d{6}Z(\.failed)?$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string RunName(DateTimeOffset started) => started.UtcDateTime.ToString("yyyy-MM-dd'T'HHmmss'Z'");

    /// <summary>
    /// Runs <paramref name="export"/> into a new run folder and publishes it. The export writes its
    /// files into <see cref="ShareRun.Directory"/> and returns its exit code; anything but 0 is a
    /// failed run. Returns 0 when published, otherwise the export's code or 1.
    /// </summary>
    public async Task<int> RunAsync(ShareDeliveryOptions options,
        Func<ShareRun, CancellationToken, Task<int>> export, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.Root) || string.IsNullOrWhiteSpace(options.Environment))
        {
            log("ERROR: the share root and the environment are required");
            return 1;
        }
        var started = clock();
        var envDir = Path.Combine(options.Root, options.Environment);
        var stateDir = Path.Combine(envDir, StateDirectory);
        Directory.CreateDirectory(stateDir);

        FileStream lockStream;
        try
        {
            lockStream = new FileStream(Path.Combine(envDir, LockFile), FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            log($"ERROR: {Path.Combine(envDir, LockFile)} exists: another run is going, or one crashed. " +
                "Remove the file when no run is going.");
            return 1;
        }

        await using (lockStream)
        {
            await lockStream.WriteAsync(Encoding.UTF8.GetBytes($"{started:O} pid {System.Environment.ProcessId}\n"), ct);
            await lockStream.FlushAsync(ct);

            var name = RunName(started);
            var tmp = Path.Combine(envDir, ".tmp-" + name);
            var final = Path.Combine(envDir, name);
            if (Directory.Exists(final) || Directory.Exists(tmp))
            {
                log($"ERROR: run folder {name} already exists");
                return 1;
            }
            Directory.CreateDirectory(tmp);

            var exitCode = await export(new ShareRun(name, tmp, envDir, started), ct);
            if (exitCode != 0)
            {
                Directory.Move(tmp, final + ".failed");
                log($"Export failed (exit {exitCode}); kept as {name}.failed, nothing published");
                Prune(envDir, options.Keep);
                return exitCode;
            }

            var previous = await LoadStateAsync(stateDir, ct);
            var (current, counts, error) = await WriteDeltaAsync(tmp, options, previous?.Hashes, ct);
            if (error != null)
            {
                Directory.Move(tmp, final + ".failed");
                log($"ERROR: {error}; kept as {name}.failed, nothing published");
                Prune(envDir, options.Keep);
                return 1;
            }

            var manifest = new JsonObject
            {
                ["schemaVersion"] = SchemaVersion,
                ["environment"] = options.Environment,
                ["trial"] = options.Trial,
                ["run"] = name,
                ["previousRun"] = previous?.Run,
                ["startedUtc"] = started.ToString("O"),
                ["finishedUtc"] = clock().ToString("O"),
                [options.RecordName + "s"] = counts.Records,
                ["added"] = counts.Added,
                ["changed"] = counts.Changed,
                ["removed"] = counts.Removed,
            };
            foreach (var (key, value) in options.ManifestExtras ?? [])
                manifest[key] = value?.DeepClone();
            manifest["files"] = new JsonArray([.. RunFiles(tmp, options.RecordsFile).Select(f => (JsonNode)FileEntry(f))]);
            await File.WriteAllTextAsync(Path.Combine(tmp, ManifestFile), manifest.ToJsonString(Indented), ct);

            Directory.Move(tmp, final);
            await File.WriteAllTextAsync(Path.Combine(final, ReadyFile), name + "\n", ct);

            // After publishing: a crash between the two leaves the old state, so the next delta repeats
            // this run's changes rather than missing them.
            await SaveStateAsync(stateDir, name, current, ct);
            log($"Published {name}: {counts.Records} {options.RecordName}(s), {counts.Added} added, " +
                $"{counts.Changed} changed, {counts.Removed} removed");
            Prune(envDir, options.Keep);
            return 0;
        }
    }

    /// <summary>The records file, the delta, then every other file the export wrote, by name.</summary>
    private static IEnumerable<string> RunFiles(string runDir, string recordsFile)
    {
        var first = new[] { recordsFile, DeltaFile };
        var rest = Directory.GetFiles(runDir).Select(Path.GetFileName).OfType<string>()
            .Where(n => !first.Contains(n) && n != ManifestFile && n != ReadyFile)
            .Order(StringComparer.Ordinal);
        return first.Concat(rest).Select(n => Path.Combine(runDir, n)).Where(File.Exists);
    }

    private sealed record State(string Run, Dictionary<string, string> Hashes);

    private sealed record Counts(int Records, int Added, int Changed, int Removed);

    /// <summary>
    /// Hashes every line of the records file by key and writes delta.jsonl: the full line for an
    /// added or changed record, the key alone for a removed one.
    /// </summary>
    private static async Task<(Dictionary<string, string> Current, Counts Counts, string? Error)> WriteDeltaAsync(
        string runDir, ShareDeliveryOptions options, Dictionary<string, string>? previous, CancellationToken ct)
    {
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        var recordsPath = Path.Combine(runDir, options.RecordsFile);
        if (!File.Exists(recordsPath)) return (current, new Counts(0, 0, 0, 0), $"the export wrote no {options.RecordsFile}");
        var keyName = JsonSerializer.Serialize(options.RecordName + "Number");
        var recordName = JsonSerializer.Serialize(options.RecordName);
        int added = 0, changed = 0;
        await using var delta = new StreamWriter(Path.Combine(runDir, DeltaFile), false, new UTF8Encoding(false)) { NewLine = "\n" };
        using var reader = new StreamReader(recordsPath, Encoding.UTF8);
        var lineNumber = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            string? key;
            try
            {
                var node = JsonNode.Parse(line);
                key = options.KeyFields.Select(f => node?[f]?.ToString()).FirstOrDefault(k => !string.IsNullOrEmpty(k));
            }
            catch (JsonException ex)
            {
                return (current, new Counts(0, 0, 0, 0), $"{options.RecordsFile} line {lineNumber} is not JSON: {ex.Message}");
            }
            if (string.IsNullOrEmpty(key))
                return (current, new Counts(0, 0, 0, 0), $"{options.RecordsFile} line {lineNumber} has no {options.RecordName} number");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)));
            if (!current.TryAdd(key, hash))
                return (current, new Counts(0, 0, 0, 0), $"{options.RecordName} {key} appears twice in {options.RecordsFile}");

            string? op = previous == null || !previous.TryGetValue(key, out var before) ? "added"
                : before != hash ? "changed" : null;
            if (op == null) continue;
            if (op == "added") added++; else changed++;
            await delta.WriteLineAsync($"{{\"op\":\"{op}\",{keyName}:{JsonSerializer.Serialize(key)},{recordName}:{line}}}");
        }

        var removed = 0;
        foreach (var key in (previous?.Keys ?? Enumerable.Empty<string>()).Where(k => !current.ContainsKey(k)).Order(StringComparer.Ordinal))
        {
            removed++;
            await delta.WriteLineAsync($"{{\"op\":\"removed\",{keyName}:{JsonSerializer.Serialize(key)}}}");
        }
        return (current, new Counts(current.Count, added, changed, removed), null);
    }

    private static async Task<State?> LoadStateAsync(string stateDir, CancellationToken ct)
    {
        var path = Path.Combine(stateDir, "customers.json");
        if (!File.Exists(path)) return null;
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in node["customers"]!.AsObject()) hashes[key] = value!.GetValue<string>();
        return new State(node["run"]!.GetValue<string>(), hashes);
    }

    private static async Task SaveStateAsync(string stateDir, string run, Dictionary<string, string> hashes, CancellationToken ct)
    {
        var records = new JsonObject();
        foreach (var (key, hash) in hashes.OrderBy(kv => kv.Key, StringComparer.Ordinal)) records[key] = hash;
        var path = Path.Combine(stateDir, "customers.json");
        await File.WriteAllTextAsync(path + ".tmp", new JsonObject { ["run"] = run, ["customers"] = records }.ToJsonString(), ct);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static JsonObject FileEntry(string path)
    {
        using var stream = File.OpenRead(path);
        return new JsonObject
        {
            ["name"] = Path.GetFileName(path),
            ["bytes"] = stream.Length,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(stream)),
        };
    }

    /// <summary>Keeps the newest <paramref name="keep"/> published runs and the newest
    /// <paramref name="keep"/> failed ones; older run folders are deleted.</summary>
    private void Prune(string envDir, int keep)
    {
        if (keep <= 0) return;
        var runs = new DirectoryInfo(envDir).GetDirectories().Where(d => RunFolder.IsMatch(d.Name)).ToList();
        foreach (var group in runs.GroupBy(d => d.Name.EndsWith(".failed", StringComparison.Ordinal)))
            foreach (var old in group.OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(keep))
            {
                try
                {
                    old.Delete(recursive: true);
                }
                catch (IOException ex)
                {
                    log($"WARNING: could not delete old run {old.Name}: {ex.Message}");
                }
            }
    }
}
