using DataMigration.Domain.Xellent;
using DataMigration.Migration.Services;
using DataMigration.SettlApi.Clients;
using DataMigration.SettlApi.Models;
using DataMigration.XellentData;
using Microsoft.EntityFrameworkCore;

namespace DataMigration.OpsCli.Runners;

public sealed class ReportMissingEmailRunOptions
{
    public string Environment { get; init; } = "featuretest";
    public string DataAreaId { get; init; } = "hol";
    public bool IncludeCustomers { get; init; } = true;
    public bool IncludePayers { get; init; } = true;
}

/// <summary>What Xellent holds for the account behind a Settl customer or payer with no email.</summary>
public enum XellentEmailStatus
{
    /// <summary>Xellent has an email that passes the migration's format check: it should be in Settl.</summary>
    HasValidEmail,
    /// <summary>Xellent has an email the migration drops as invalid format, so Settl got none.</summary>
    HasInvalidEmail,
    /// <summary>The account exists in Xellent with no email in CustTable or DirECommunication.</summary>
    NoEmail,
    /// <summary>No candidate account number is in CustTable for the data area (e.g. a Settl-native customer).</summary>
    NotInXellent,
}

public sealed record MissingEmailRow(
    string EntityType,
    Guid SettlId,
    string? SettlNumber,
    string? CustomerNumber,
    string? XellentAccount,
    bool CustTableEmail,
    bool ECommunicationEmail,
    XellentEmailStatus Status)
{
    /// <summary>Payer rows only: whether the payer's Settl customer has an email.</summary>
    public bool? CustomerHasEmail { get; init; }
}

/// <summary>
/// Read-only: lists every Settl customer and payer whose email is blank and says whether the
/// Xellent account behind it has an email.
///
/// <para>A customer is traced through its CustomerNumber; a payer through its PayerIdentification
/// without the <c>-n</c> fan-out suffix, or its customer's number when the identification is not
/// account-shaped. Production numbers may be '9'-padded, so each number is tried as written first
/// and then unpadded (<see cref="CustomerNumberPolicy.AccountCandidates"/>). The CustomerNumber is
/// the representative's Accountnum, the account whose email the migration used.</para>
///
/// <para>The Xellent email is read from the same places as the migration: CustTable.Email, else the
/// first DirECommunication Email by priority, trimmed, then checked with
/// <see cref="IdentifierHelpers.IsValidEmail"/>. The output holds identifiers and yes/no flags only,
/// never an email address.</para>
/// </summary>
public sealed class ReportMissingEmailRunner
{
    public static readonly string[] Header =
        ["EntityType", "SettlId", "SettlNumber", "CustomerNumber", "XellentAccount",
         "CustTableEmail", "ECommunicationEmail", "XellentStatus", "CustomerHasEmail"];

    private const int CustomerPageSize = 1000;
    private const int PayerPageSize = 100;
    private const int ChunkSize = 1000;

    private readonly Func<XellentDbContext> _contextFactory;
    private readonly ISettlCustomerClient _customerClient;
    private readonly ISettlPayerClient _payerClient;
    private readonly Action<string> _log;

    public ReportMissingEmailRunner(
        Func<XellentDbContext> contextFactory,
        ISettlCustomerClient customerClient,
        ISettlPayerClient payerClient,
        Action<string>? log = null)
    {
        _contextFactory = contextFactory;
        _customerClient = customerClient;
        _payerClient = payerClient;
        _log = log ?? (_ => { });
    }

    /// <summary>Runs the check and writes an Excel workbook. Exit 0 = done, 1 = a Settl read failed.</summary>
    public async Task<int> RunToFileAsync(ReportMissingEmailRunOptions options, string outputPath, CancellationToken ct = default)
    {
        var rows = await CheckAsync(options, ct);
        if (rows == null) return 1;
        WriteExcel(outputPath, rows, options);
        return 0;
    }

    /// <summary>Null when a Settl page could not be read.</summary>
    public async Task<List<MissingEmailRow>?> CheckAsync(ReportMissingEmailRunOptions options, CancellationToken ct = default)
    {
        _log($"=== report-missing-email: env={options.Environment} dataArea={options.DataAreaId} ===");

        // Customers are always loaded: payer rows need their customer's number and email.
        var customers = await LoadCustomersAsync(ct);
        if (customers == null) return null;
        var customerById = customers.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());

        List<PayerInfoDto> payers = [];
        if (options.IncludePayers)
        {
            var loaded = await LoadPayersAsync(ct);
            if (loaded == null) return null;
            payers = loaded;
        }

        var customersWithout = options.IncludeCustomers
            ? customers.Where(c => string.IsNullOrWhiteSpace(c.Email)).ToList()
            : [];
        var payersWithout = payers.Where(p => string.IsNullOrWhiteSpace(p.Email)).ToList();
        _log($"  Customers without email: {customersWithout.Count}/{customers.Count}");
        if (options.IncludePayers)
            _log($"  Payers without email:    {payersWithout.Count}/{payers.Count}");

        // Settl number → the number to trace in Xellent.
        var traceNumbers = new List<string>();
        foreach (var c in customersWithout)
            if (!string.IsNullOrWhiteSpace(c.CustomerNumber)) traceNumbers.Add(c.CustomerNumber.Trim());
        foreach (var p in payersWithout)
            if (PayerTraceNumber(p, customerById) is { } n) traceNumbers.Add(n);

        var candidatesByNumber = traceNumbers
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(n => n, n => CustomerNumberPolicy.AccountCandidates(n, options.Environment), StringComparer.Ordinal);

        Dictionary<string, XellentEmailFacts> facts;
        await using (var context = _contextFactory())
        {
            facts = await LoadXellentEmailFactsAsync(
                context, candidatesByNumber.Values.SelectMany(c => c).Distinct(StringComparer.Ordinal).ToArray(),
                options.DataAreaId, ct);
        }

        MissingEmailRow Row(string type, Guid id, string? settlNumber, string? customerNumber, string? traceNumber)
        {
            var account = traceNumber is null
                ? null
                : candidatesByNumber[traceNumber].FirstOrDefault(facts.ContainsKey);
            if (account is null)
                return new MissingEmailRow(type, id, settlNumber, customerNumber, null, false, false, XellentEmailStatus.NotInXellent);
            var f = facts[account];
            return new MissingEmailRow(type, id, settlNumber, customerNumber, account, f.CustTableEmail, f.ECommunicationEmail, f.Status);
        }

        var rows = new List<MissingEmailRow>();
        foreach (var c in customersWithout.OrderBy(c => c.CustomerNumber, StringComparer.Ordinal))
        {
            var number = string.IsNullOrWhiteSpace(c.CustomerNumber) ? null : c.CustomerNumber.Trim();
            rows.Add(Row("Customer", c.Id, number, number, number));
        }
        foreach (var p in payersWithout.OrderBy(p => p.PayerIdentification, StringComparer.Ordinal))
        {
            customerById.TryGetValue(p.CustomerId, out var customer);
            rows.Add(Row("Payer", p.Id, p.PayerIdentification, customer?.CustomerNumber, PayerTraceNumber(p, customerById))
                with { CustomerHasEmail = customer is null ? null : !string.IsNullOrWhiteSpace(customer.Email) });
        }

        foreach (var group in rows.GroupBy(r => (r.EntityType, r.Status)).OrderBy(g => g.Key.EntityType).ThenBy(g => g.Key.Status))
            _log($"  {group.Key.EntityType} {group.Key.Status}: {group.Count()}");

        return rows;
    }

    /// <summary>
    /// The number to trace a payer by: its identification without the fan-out suffix when it is
    /// account-shaped, else its customer's number. Null when neither is usable.
    /// </summary>
    public static string? PayerTraceNumber(PayerInfoDto payer, IReadOnlyDictionary<Guid, CustomerInfoDto> customerById)
    {
        var id = payer.PayerIdentification?.Trim();
        if (!string.IsNullOrEmpty(id) && ReportPayersRunner.IsValidPayerIdentification(id))
        {
            var dash = id.IndexOf('-');
            return dash < 0 ? id : id[..dash];
        }
        return customerById.TryGetValue(payer.CustomerId, out var c) && !string.IsNullOrWhiteSpace(c.CustomerNumber)
            ? c.CustomerNumber.Trim()
            : null;
    }

    public sealed record XellentEmailFacts(bool CustTableEmail, bool ECommunicationEmail, XellentEmailStatus Status);

    /// <summary>
    /// For each of <paramref name="accounts"/> found in CustTable: whether it has an email in
    /// CustTable and in DirECommunication, and the status of the email the migration would pick.
    /// Accounts not in CustTable are left out. The email values stay in this method.
    /// </summary>
    public static async Task<Dictionary<string, XellentEmailFacts>> LoadXellentEmailFactsAsync(
        XellentDbContext context, IReadOnlyList<string> accounts, string dataAreaId, CancellationToken ct)
    {
        var custEmail = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in accounts.Chunk(ChunkSize))
        {
            var batch = await context.CustTables.AsNoTracking()
                .Where(c => c.Dataareaid == dataAreaId && chunk.Contains(c.Accountnum))
                .Select(c => new { c.Accountnum, c.Email })
                .ToListAsync(ct);
            foreach (var c in batch)
                custEmail[c.Accountnum] = (c.Email ?? "").Trim();
        }

        // Same join and order as CustomerMapper.FetchFallbackEmailsAsync; asked for every found
        // account so the flag shows a second source even when CustTable has one.
        var ecomEmail = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in custEmail.Keys.Chunk(ChunkSize))
        {
            var batch = await (
                from cust in context.CustTables
                join rel in context.DirPartyECommunicationRela2608s
                    on new { cust.Partyid, cust.Dataareaid }
                    equals new { Partyid = rel.Partyid, Dataareaid = rel.Dataareaid }
                join addr in context.DirECommunicationAddresses
                    on new { Recid = rel.Valuesrecid, rel.Dataareaid }
                    equals new { addr.Recid, addr.Dataareaid }
                where cust.Dataareaid == dataAreaId
                    && chunk.Contains(cust.Accountnum)
                    && addr.Ecommunicationtypeid == "Email"
                    && addr.Email != ""
                orderby rel.Priority
                select new { cust.Accountnum, addr.Email }
            ).ToListAsync(ct);
            foreach (var r in batch)
                ecomEmail.TryAdd(r.Accountnum, r.Email);
        }

        var result = new Dictionary<string, XellentEmailFacts>(StringComparer.Ordinal);
        foreach (var (account, primary) in custEmail)
        {
            ecomEmail.TryGetValue(account, out var fallback);
            fallback = fallback?.Trim();
            var picked = primary.Length > 0 ? primary : fallback;
            var status = string.IsNullOrEmpty(picked)
                ? XellentEmailStatus.NoEmail
                : IdentifierHelpers.IsValidEmail(picked) ? XellentEmailStatus.HasValidEmail : XellentEmailStatus.HasInvalidEmail;
            result[account] = new XellentEmailFacts(primary.Length > 0, !string.IsNullOrWhiteSpace(fallback), status);
        }
        return result;
    }

    private async Task<List<CustomerInfoDto>?> LoadCustomersAsync(CancellationToken ct)
    {
        var all = new List<CustomerInfoDto>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (page, _, error) = await _customerClient.FindCustomersAsync(CustomerPageSize, all.Count, ct);
            if (error != null)
            {
                _log($"  ERROR loading customers at offset {all.Count}: {error}");
                return null;
            }
            all.AddRange(page);
            if (page.Count < CustomerPageSize) break;
        }
        _log($"  Loaded {all.Count} Settl customers");
        return all;
    }

    private async Task<List<PayerInfoDto>?> LoadPayersAsync(CancellationToken ct)
    {
        var all = new List<PayerInfoDto>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (page, _, error) = await _payerClient.FindPayersAsync(PayerPageSize, all.Count, ct);
            if (error != null)
            {
                _log($"  ERROR loading payers at offset {all.Count}: {error}");
                return null;
            }
            all.AddRange(page);
            if (all.Count % 10_000 == 0) _log($"  Payers loaded: {all.Count}");
            if (page.Count < PayerPageSize) break;
        }
        _log($"  Loaded {all.Count} Settl payers");
        return all;
    }

    private static string YesNo(bool value) => value ? "Yes" : "No";

    private static string[] Cells(MissingEmailRow row) =>
    [
        row.EntityType, row.SettlId.ToString(), row.SettlNumber ?? "", row.CustomerNumber ?? "",
        row.XellentAccount ?? "", YesNo(row.CustTableEmail), YesNo(row.ECommunicationEmail),
        row.Status.ToString(), row.CustomerHasEmail is { } h ? YesNo(h) : "",
    ];

    /// <summary>
    /// Writes "Customers" and "Payers" sheets (filterable tables, numbers as text) and a "Summary"
    /// sheet with counts per entity type and Xellent status.
    /// </summary>
    public static void WriteExcel(string path, IReadOnlyList<MissingEmailRow> rows, ReportMissingEmailRunOptions options)
    {
        using var book = new ClosedXML.Excel.XLWorkbook();

        var summary = book.AddWorksheet("Summary");
        summary.Cell(1, 1).Value = "Environment";
        summary.Cell(1, 2).Value = options.Environment;
        summary.Cell(2, 1).Value = "Data area";
        summary.Cell(2, 2).Value = options.DataAreaId;
        summary.Cell(3, 1).Value = "Run (UTC)";
        summary.Cell(3, 2).Value = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm");
        summary.Cell(5, 1).Value = "Xellent status";
        summary.Cell(5, 2).Value = "Customers";
        summary.Cell(5, 3).Value = "Payers";
        var s = 6;
        foreach (var status in Enum.GetValues<XellentEmailStatus>())
        {
            summary.Cell(s, 1).Value = status.ToString();
            summary.Cell(s, 2).Value = rows.Count(r => r.EntityType == "Customer" && r.Status == status);
            summary.Cell(s, 3).Value = rows.Count(r => r.EntityType == "Payer" && r.Status == status);
            s++;
        }
        summary.Cell(s, 1).Value = "Total without email";
        summary.Cell(s, 2).Value = rows.Count(r => r.EntityType == "Customer");
        summary.Cell(s, 3).Value = rows.Count(r => r.EntityType == "Payer");
        summary.Row(5).Style.Font.Bold = true;
        summary.Row(s).Style.Font.Bold = true;
        summary.Columns().AdjustToContents();

        foreach (var (type, sheetName) in new[] { ("Customer", "Customers"), ("Payer", "Payers") })
        {
            var sheetRows = rows.Where(r => r.EntityType == type).ToList();
            var sheet = book.AddWorksheet(sheetName);
            for (var c = 0; c < Header.Length; c++)
                sheet.Cell(1, c + 1).Value = Header[c];
            sheet.Range(2, 2, Math.Max(2, sheetRows.Count + 1), 5).Style.NumberFormat.Format = "@";
            var r = 2;
            foreach (var row in sheetRows)
            {
                var cells = Cells(row);
                for (var c = 0; c < cells.Length; c++)
                    sheet.Cell(r, c + 1).Value = cells[c];
                r++;
            }
            sheet.Range(1, 1, Math.Max(2, sheetRows.Count + 1), Header.Length).CreateTable(sheetName);
            sheet.SheetView.FreezeRows(1);
            sheet.Columns().AdjustToContents();
        }

        book.SaveAs(path);
    }
}
