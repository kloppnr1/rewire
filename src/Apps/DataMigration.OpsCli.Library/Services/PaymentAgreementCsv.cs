using DataMigration.FromSettl;
using DataMigration.OpsCli.Reporting;

namespace DataMigration.OpsCli.Services;

/// <summary>Reads Settl's 'Payment Agreement' CSV export into the rows the Settl read attaches to customers.</summary>
public static class PaymentAgreementCsv
{
    /// <summary>The rows, or null when the file cannot be read (logged): that fails the run.</summary>
    public static IReadOnlyList<SettlPaymentAgreement>? TryRead(string path, Action<string> log)
    {
        try
        {
            var rows = new SettlCsvParser().Parse(path)
                .Select(r => new SettlPaymentAgreement(r.MeteringpointId, r.JointInvoiceNumber, r.ExternalCustomerNumber,
                    r.PaymentMethod, r.PaymentAgreementNumber, r.AgreementType, r.LastUpdated))
                .ToList();
            log($"Payment agreements: {rows.Count} row(s) read");
            return rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log($"ERROR: reading payment agreements {path} failed: {ex.Message}");
            return null;
        }
    }
}
