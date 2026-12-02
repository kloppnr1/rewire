using System.Text.Json.Nodes;
using DataMigration.Output;

namespace DataMigration.OpsCli.Services;

public sealed class ExportShareDeliveryOptions
{
    /// <summary>The share folder, e.g. <c>\\server\share\settl-export</c>. Each environment gets its own folder below it.</summary>
    public string Root { get; set; } = string.Empty;

    public string Environment { get; set; } = string.Empty;

    /// <summary>Published runs to keep; older ones (and failed ones beyond this count) are deleted.</summary>
    public int Keep { get; set; } = 14;

    /// <summary>The Settl payment agreement CSV the export reads. It must exist and be younger than
    /// <see cref="PaymentAgreementsMaxAge"/>, so a run never publishes stale payment data.</summary>
    public string? PaymentAgreementsCsv { get; set; }

    public TimeSpan PaymentAgreementsMaxAge { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Written to the manifest: what one line in customers.jsonl is.</summary>
    public string Shape { get; set; } = string.Empty;

    /// <summary>The run covers only some customers (a trial); written to the manifest.</summary>
    public bool Trial { get; set; }

    /// <summary>More facts for the manifest (rules version, snapshot). Read after the export has run,
    /// so the export may fill it. Written after the counts.</summary>
    public JsonObject? ManifestExtras { get; set; }
}

/// <summary>
/// Delivers one customer export run to a share for another system to pick up (the SonWin
/// migration): <see cref="ShareDelivery"/> with <c>customers.jsonl</c> keyed by customer number, and
/// the Settl payment agreement file checked for freshness first. Layout, delta and publishing rules
/// are <see cref="ShareDelivery"/>'s.
/// </summary>
public sealed class ExportShareDelivery(Func<DateTimeOffset> clock, Action<string> log)
{
    public const string CustomersFile = "customers.jsonl";
    public const string DeltaFile = ShareDelivery.DeltaFile;
    public const string ManifestFile = ShareDelivery.ManifestFile;
    public const string ReadyFile = ShareDelivery.ReadyFile;
    public const string LockFile = ShareDelivery.LockFile;

    /// <summary>
    /// Runs <paramref name="export"/> into a new run folder and publishes it. The export writes JSON
    /// Lines to the path it is given and returns its exit code; anything but 0 is a failed run.
    /// Returns 0 when published, otherwise the export's code or 1.
    /// </summary>
    public Task<int> RunAsync(ExportShareDeliveryOptions options,
        Func<string, CancellationToken, Task<int>> export, CancellationToken ct = default) =>
        RunInFolderAsync(options, (run, token) => export(Path.Combine(run.Directory, CustomersFile), token), ct);

    /// <summary>As above; the export gets the whole run (folder, name) and may write more files.</summary>
    public async Task<int> RunInFolderAsync(ExportShareDeliveryOptions options,
        Func<ShareRun, CancellationToken, Task<int>> export, CancellationToken ct = default)
    {
        var paymentAgreements = CheckPaymentAgreements(options.PaymentAgreementsCsv, options.PaymentAgreementsMaxAge, clock(), log, out var ok);
        if (!ok) return 1;

        // Filled once the export has run: it may add facts it learns while running (ManifestExtras).
        var extras = new JsonObject { ["shape"] = options.Shape };
        async Task<int> Export(ShareRun run, CancellationToken token)
        {
            var code = await export(run, token);
            foreach (var (key, value) in options.ManifestExtras ?? []) extras[key] = value?.DeepClone();
            extras["paymentAgreements"] = paymentAgreements?.DeepClone();
            return code;
        }

        return await new ShareDelivery(clock, log).RunAsync(new ShareDeliveryOptions
        {
            Root = options.Root,
            Environment = options.Environment,
            Keep = options.Keep,
            Trial = options.Trial,
            RecordsFile = CustomersFile,
            KeyFields = ["customerNumber", "customerId"],
            RecordName = "customer",
            ManifestExtras = extras,
        }, Export, ct);
    }

    /// <summary>
    /// The Settl payment agreement file must exist and be younger than <paramref name="maxAge"/>, so
    /// a run never publishes stale payment data. Returns the manifest entry (file name and when it was
    /// written), or null when no file is given; <paramref name="ok"/> is false when the run must stop.
    /// </summary>
    public static JsonObject? CheckPaymentAgreements(string? csv, TimeSpan maxAge, DateTimeOffset now, Action<string> log, out bool ok)
    {
        ok = true;
        if (csv is not { Length: > 0 }) return null;
        if (!File.Exists(csv))
        {
            log($"ERROR: payment agreement file {csv} not found");
            ok = false;
            return null;
        }
        var written = new DateTimeOffset(File.GetLastWriteTimeUtc(csv), TimeSpan.Zero);
        if (now - written > maxAge)
        {
            log($"ERROR: payment agreement file {csv} was written {written:u}, more than " +
                $"{maxAge.TotalHours:0} hours ago; export a fresh one from Settl");
            ok = false;
            return null;
        }
        return new JsonObject { ["file"] = Path.GetFileName(csv), ["writtenUtc"] = written.ToString("O") };
    }
}
