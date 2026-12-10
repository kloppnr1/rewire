using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataMigration.Output;

/// <summary>Where records go: a file format, or several at once (<see cref="RecordSinks"/>).</summary>
public interface IRecordSink : IAsyncDisposable
{
    Task WriteAsync(JsonObject record, CancellationToken ct = default);

    /// <summary>Finishes the output (tables are written here). Call once, after the last record.</summary>
    Task CompleteAsync(CancellationToken ct = default);
}

/// <summary>
/// JSON Lines: one record per line, UTF-8 without BOM, <c>\n</c> line ends, non-ASCII letters as
/// they are (files are read by people too). Streams: holds one record at a time.
/// </summary>
public sealed class JsonLinesWriter : IRecordSink
{
    public static readonly JsonSerializerOptions LineOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly StreamWriter _writer;

    public JsonLinesWriter(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        _writer = new StreamWriter(path, false, new UTF8Encoding(false)) { NewLine = "\n" };
        FilePath = path;
    }

    public string FilePath { get; }

    public int Count { get; private set; }

    public static string ToLine(JsonObject record) => record.ToJsonString(LineOptions);

    public async Task WriteAsync(JsonObject record, CancellationToken ct = default)
    {
        await _writer.WriteLineAsync(ToLine(record).AsMemory(), ct);
        Count++;
    }

    public Task CompleteAsync(CancellationToken ct = default) => _writer.FlushAsync(ct);

    public ValueTask DisposeAsync() => _writer.DisposeAsync();

    public override string ToString() => FilePath;
}

/// <summary>Writes each record to every sink.</summary>
public sealed class RecordSinks(IReadOnlyList<IRecordSink> sinks) : IRecordSink
{
    public async Task WriteAsync(JsonObject record, CancellationToken ct = default)
    {
        foreach (var sink in sinks) await sink.WriteAsync(record, ct);
    }

    public async Task CompleteAsync(CancellationToken ct = default)
    {
        foreach (var sink in sinks) await sink.CompleteAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sink in sinks) await sink.DisposeAsync();
    }
}
