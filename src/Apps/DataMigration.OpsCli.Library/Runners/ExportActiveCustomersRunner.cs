using System.Text.Json;
using DataMigration.OpsCli.Reporting;
using DataMigration.OpsCli.Services;
using DataMigration.FromSettl;
using DataMigration.SettlApi.Clients;

namespace DataMigration.OpsCli.Runners;

public class ExportActiveCustomersRunOptions
{
    public string OutputPath { get; set; } = string.Empty;

    /// <summary>Only these Settl customer numbers (skips the env-wide metering point scan). For testing.</summary>
    public string[] CustomerNumbers { get; set; } = [];

    /// <summary>Stop after this many customers. 0 = all.</summary>
    public int Limit { get; set; }

    public int Parallelism { get; set; } = 8;

    public bool Pretty { get; set; }

    /// <summary>Replace personal data with consistent fake values (sample files for outside parties).
    /// See <see cref="ExportPseudonymiser"/>.</summary>
    public bool Pseudonymise { get; set; }

    /// <summary>Write the Settl responses whole instead of the approved customer shape
    /// (<see cref="CustomerExportProjection"/>).</summary>
    public bool Raw { get; set; }

    /// <summary>Settl 'Payment Agreement' CSV export (no API endpoint for payment agreements). When set,
    /// each customer gets the agreements on its exported metering points and joint invoice numbers;
    /// a file that cannot be read fails the run.</summary>
    public string? PaymentAgreementsCsv { get; set; }

    /// <summary>Write JSON Lines: one customer object per line, no envelope. The form the share
    /// delivery writes and diffs (<see cref="ExportShareDelivery"/>).</summary>
    public bool JsonLines { get; set; }
}

/// <summary>
/// Read-only carve-out of every active Settl customer as JSON, one object per customer in the
/// approved customer shape (<see cref="CustomerExportProjection"/>). <c>--raw</c> writes the Settl
/// responses whole instead. The read (which customers, which Settl calls) is
/// <see cref="SettlActiveCustomerReader"/>'s; each customer is written as soon as it is read.
///
/// <para>Superseded by <c>export-sonwin</c> (FromSettl → ToSonWin), which gives the same lines and
/// saves the read as a snapshot. This command keeps running until the two match on a saved
/// featuretest snapshot.</para>
/// </summary>
public class ExportActiveCustomersRunner
{
    private readonly SettlActiveCustomerReader _reader;
    private readonly Action<string> _log;

    public ExportActiveCustomersRunner(
        ISettlRawReader reader,
        ISettlMeteringPointClient meteringPointClient,
        ISettlCustomerLinkLookup linkLookup,
        ISettlCustomerClient customerClient,
        Action<string>? log = null)
    {
        _log = log ?? Console.Error.WriteLine;
        _reader = new SettlActiveCustomerReader(reader, meteringPointClient, linkLookup, customerClient, _log);
    }

    public async Task<int> RunAsync(ExportActiveCustomersRunOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.OutputPath))
        {
            _log("ERROR: --output is required");
            return 1;
        }

        IReadOnlyList<SettlPaymentAgreement>? agreements = null;
        if (!string.IsNullOrWhiteSpace(options.PaymentAgreementsCsv))
        {
            agreements = PaymentAgreementCsv.TryRead(options.PaymentAgreementsCsv, _log);
            if (agreements == null) return 1;
        }

        var readOptions = new SettlReadOptions
        {
            CustomerNumbers = options.CustomerNumbers,
            Limit = options.Limit,
            Parallelism = options.Parallelism,
            PaymentAgreements = agreements,
        };

        var directory = Path.GetDirectoryName(Path.GetFullPath(options.OutputPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var writeOptions = new JsonWriterOptions { Indented = options.Pretty, Encoder = JsonOutput.HumanReadable };
        await using var stream = File.Create(options.OutputPath);
        await using var writer = new Utf8JsonWriter(stream, writeOptions);

        var lineOptions = new JsonSerializerOptions { Encoder = JsonOutput.HumanReadable };
        if (!options.JsonLines)
        {
            writer.WriteStartObject();
            writer.WriteString("generatedAt", DateTime.UtcNow);
            writer.WriteString("settlBaseUrl", _reader.BaseUrl);
            writer.WriteString("selection", SettlActiveCustomerReader.SelectionText(readOptions));
            writer.WriteBoolean("pseudonymised", options.Pseudonymise);
            writer.WriteString("shape", options.Raw ? "raw Settl responses" : "customer examples (Customer_800041, Customer_800071)");
            writer.WritePropertyName("customers");
            writer.WriteStartArray();
        }

        var done = 0;
        var pseudonymiser = options.Pseudonymise ? new ExportPseudonymiser() : null;
        var summary = await _reader.ReadAsync(readOptions, async (read, token) =>
        {
            // Pseudonymise the raw responses (the scrambler knows Settl's field names), then cut down
            // to the approved shape. The reader never overlaps these calls: the scrambler is not
            // thread-safe.
            var customer = read.Raw;
            pseudonymiser?.Apply(customer);
            var output = options.Raw ? customer : CustomerExportProjection.Project(customer);
            if (options.JsonLines)
            {
                await writer.FlushAsync(token);
                var bytes = System.Text.Encoding.UTF8.GetBytes(output.ToJsonString(lineOptions) + "\n");
                await stream.WriteAsync(bytes, token);
            }
            else
            {
                output.WriteTo(writer);
            }
            if (++done % 100 == 0) await writer.FlushAsync(token);
        }, ct);
        if (summary == null) return 1;

        if (!options.JsonLines)
        {
            writer.WriteEndArray();
            writer.WriteNumber("customerCount", summary.Customers);
            writer.WriteNumber("customersWithReadErrors", summary.CustomersWithReadErrors);
            writer.WriteEndObject();
        }
        await writer.FlushAsync(ct);
        await stream.FlushAsync(ct);

        _log($"Wrote {summary.Customers} customer(s) to {options.OutputPath} ({summary.CustomersWithReadErrors} with read errors)");
        if (pseudonymiser != null)
            _log($"Pseudonymised: {pseudonymiser.Replaced} value(s) replaced");
        foreach (var (section, count) in summary.ReadErrorsBySection)
            _log($"  read errors in {section}: {count} customer(s)");
        return summary.CustomersWithReadErrors > 0 ? 2 : 0;
    }
}
