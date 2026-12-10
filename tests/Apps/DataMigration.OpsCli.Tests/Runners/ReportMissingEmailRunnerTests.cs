using DataMigration.OpsCli.Runners;
using DataMigration.SettlApi.Clients;
using DataMigration.SettlApi.Models;
using DataMigration.XellentData;
using DataMigration.XellentData.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataMigration.OpsCli.Tests.Runners;

public class ReportMissingEmailRunnerTests
{
    private const string Area = "hol";

    [Fact]
    public async Task Xellent_email_facts_cover_CustTable_DirECommunication_invalid_and_missing()
    {
        var dbName = Guid.NewGuid().ToString();
        Seed(dbName);
        await using var context = NewContext(dbName);

        var facts = await ReportMissingEmailRunner.LoadXellentEmailFactsAsync(
            context, ["100", "200", "300", "400", "999"], Area, default);

        Assert.Equal(new ReportMissingEmailRunner.XellentEmailFacts(true, false, XellentEmailStatus.HasValidEmail), facts["100"]);
        Assert.Equal(new ReportMissingEmailRunner.XellentEmailFacts(false, true, XellentEmailStatus.HasValidEmail), facts["200"]);
        Assert.Equal(new ReportMissingEmailRunner.XellentEmailFacts(true, false, XellentEmailStatus.HasInvalidEmail), facts["300"]);
        Assert.Equal(new ReportMissingEmailRunner.XellentEmailFacts(false, false, XellentEmailStatus.NoEmail), facts["400"]);
        Assert.False(facts.ContainsKey("999"));
    }

    [Fact]
    public async Task Only_customers_and_payers_without_email_are_listed_and_traced_to_Xellent()
    {
        var dbName = Guid.NewGuid().ToString();
        Seed(dbName);
        var c100 = Guid.NewGuid();
        var c200 = Guid.NewGuid();
        var c400 = Guid.NewGuid();
        var native = Guid.NewGuid();
        var customers = new FakeCustomerClient
        {
            Customers =
            {
                new CustomerInfoDto { Id = c100, CustomerNumber = "100", Email = "" },
                new CustomerInfoDto { Id = c200, CustomerNumber = "200", Email = "x@example.dk" },
                new CustomerInfoDto { Id = c400, CustomerNumber = "400", Email = null },
                new CustomerInfoDto { Id = native, CustomerNumber = "777", Email = " " },
            },
        };
        var payers = new FakePayerClient
        {
            Payers =
            {
                new PayerInfoDto { Id = Guid.NewGuid(), CustomerId = c200, PayerIdentification = "200-2", Email = "" },
                new PayerInfoDto { Id = Guid.NewGuid(), CustomerId = c100, PayerIdentification = "Målernr. 1", Email = "" },
                new PayerInfoDto { Id = Guid.NewGuid(), CustomerId = c400, PayerIdentification = "400", Email = "y@example.dk" },
            },
        };
        var runner = new ReportMissingEmailRunner(() => NewContext(dbName), customers, payers);

        var rows = await runner.CheckAsync(new ReportMissingEmailRunOptions { Environment = "featuretest", DataAreaId = Area });

        Assert.NotNull(rows);
        var customerRows = rows!.Where(r => r.EntityType == "Customer").ToList();
        Assert.Equal(new[] { "100", "400", "777" }, customerRows.Select(r => r.SettlNumber!).ToArray());
        Assert.Equal(XellentEmailStatus.HasValidEmail, customerRows[0].Status);
        Assert.Equal(XellentEmailStatus.NoEmail, customerRows[1].Status);
        Assert.Equal(XellentEmailStatus.NotInXellent, customerRows[2].Status);
        Assert.Null(customerRows[2].XellentAccount);

        var payerRows = rows.Where(r => r.EntityType == "Payer").ToList();
        Assert.Equal(2, payerRows.Count);
        var fanOut = payerRows.Single(r => r.SettlNumber == "200-2");
        Assert.Equal("200", fanOut.XellentAccount);
        Assert.Equal("200", fanOut.CustomerNumber);
        Assert.True(fanOut.CustomerHasEmail);
        Assert.True(fanOut.ECommunicationEmail);
        var freeText = payerRows.Single(r => r.SettlNumber == "Målernr. 1");
        Assert.Equal("100", freeText.XellentAccount);   // falls back to the customer's number
        Assert.False(freeText.CustomerHasEmail);
    }

    [Fact]
    public async Task Production_unpads_the_Settl_number_to_find_the_Xellent_account()
    {
        var dbName = Guid.NewGuid().ToString();
        Seed(dbName);
        var customers = new FakeCustomerClient
        {
            Customers = { new CustomerInfoDto { Id = Guid.NewGuid(), CustomerNumber = "999100", Email = "" } },
        };
        var runner = new ReportMissingEmailRunner(() => NewContext(dbName), customers, new FakePayerClient());

        var rows = await runner.CheckAsync(new ReportMissingEmailRunOptions
        {
            Environment = "production", DataAreaId = Area, IncludePayers = false,
        });

        var row = Assert.Single(rows!);
        Assert.Equal("100", row.XellentAccount);
        Assert.Equal(XellentEmailStatus.HasValidEmail, row.Status);
    }

    [Fact]
    public async Task A_Settl_read_error_stops_the_run()
    {
        var runner = new ReportMissingEmailRunner(
            () => throw new InvalidOperationException(),
            new FakeCustomerClient { FailWith = "HTTP 500" },
            new FakePayerClient());

        Assert.Equal(1, await runner.RunToFileAsync(new ReportMissingEmailRunOptions(), Path.GetTempFileName()));
    }

    [Fact]
    public async Task Excel_has_summary_customers_and_payers_and_no_email_values()
    {
        var dbName = Guid.NewGuid().ToString();
        Seed(dbName);
        var c100 = Guid.NewGuid();
        var customers = new FakeCustomerClient
        {
            Customers = { new CustomerInfoDto { Id = c100, CustomerNumber = "100", Email = "" } },
        };
        var payers = new FakePayerClient
        {
            Payers = { new PayerInfoDto { Id = Guid.NewGuid(), CustomerId = c100, PayerIdentification = "100", Email = "" } },
        };
        var runner = new ReportMissingEmailRunner(() => NewContext(dbName), customers, payers);
        var path = Path.Combine(Path.GetTempPath(), $"missing-email-{Guid.NewGuid():N}.xlsx");
        try
        {
            Assert.Equal(0, await runner.RunToFileAsync(new ReportMissingEmailRunOptions { DataAreaId = Area }, path));

            using var book = new ClosedXML.Excel.XLWorkbook(path);
            var summary = book.Worksheet("Summary");
            Assert.Equal("HasValidEmail", summary.Cell(6, 1).GetString());
            Assert.Equal(1, summary.Cell(6, 2).GetValue<int>());
            Assert.Equal(1, summary.Cell(6, 3).GetValue<int>());
            Assert.Equal("100", book.Worksheet("Customers").Cell(2, 3).GetString());
            Assert.Equal(ClosedXML.Excel.XLDataType.Text, book.Worksheet("Customers").Cell(2, 3).DataType);
            Assert.Equal("100", book.Worksheet("Payers").Cell(2, 5).GetString());

            foreach (var sheet in book.Worksheets)
                Assert.DoesNotContain(sheet.CellsUsed(), c => c.GetString().Contains('@'));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static XellentDbContext NewContext(string name) =>
        new(new DbContextOptionsBuilder<XellentDbContext>()
            .UseInMemoryDatabase(name, o => o.EnableNullChecks(false)).Options);

    // 100: CustTable email. 200: only a DirECommunication email. 300: invalid CustTable email.
    // 400: none (its DirECommunication row is a phone).
    private static void Seed(string name)
    {
        using var ctx = NewContext(name);
        ctx.CustTables.AddRange(
            Cust("100", "a@example.dk", "P100"),
            Cust("200", "", "P200"),
            Cust("300", "not-an-email", "P300"),
            Cust("400", "", "P400"));
        AddECommunication(ctx, "P200", 1, "Email", "b@example.dk");
        AddECommunication(ctx, "P400", 2, "Phone", "");
        ctx.SaveChanges();
    }

    private static void AddECommunication(XellentDbContext ctx, string partyId, long recid, string type, string email)
    {
        ctx.DirPartyECommunicationRela2608s.Add(new DirPartyECommunicationRela2608
        {
            Recid = recid, Dataareaid = Area, Partyid = partyId, Valuesrecid = recid, Priority = 1,
        });
        ctx.DirECommunicationAddresses.Add(new DirECommunicationAddress
        {
            Recid = recid, Dataareaid = Area, Ecommunicationtypeid = type, Email = email, Url = "", Phone = "",
        });
    }

    private static CustTable Cust(string account, string email, string partyId) => new()
    {
        Accountnum = account, Dataareaid = Area, Name = "", Address = "", Street = "", City = "", Zipcode = "",
        Countryregionid = "", Phone = "", Cellularphone = "", Telefax = "", Email = email, Companyregnum = "",
        Identificationnumber = "", Namealias = "", ExuCprDisponent1 = "", Exualternativecustomernumber = "",
        ExuAdditionalname = "", ExuCprDisponent2 = "", ExuCvrDisponent1 = "", ExuCvrDisponent2 = "",
        Recid = long.Parse(account), Partyid = partyId, ExuTechnicgroup4 = "NORM",
    };

    private sealed class FakeCustomerClient : ISettlCustomerClient
    {
        public List<CustomerInfoDto> Customers { get; } = [];
        public string? FailWith { get; init; }

        public Task<(List<CustomerInfoDto> Items, int TotalCount, string? Error)> FindCustomersAsync(int limit = 1000, int skip = 0, CancellationToken cancellationToken = default) =>
            Task.FromResult(FailWith != null
                ? (new List<CustomerInfoDto>(), 0, (string?)FailWith)
                : (Customers.Skip(skip).Take(limit).ToList(), Customers.Count, (string?)null));

        public Task<(CustomerInfoDto? Customer, string? Error)> SearchByCustomerNumberAsync(string customerNumber, string countryCode = "DK", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> CreateAsync(CreateCustomersRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> AddMeteringPointsAsync(Guid customerId, AddCustomerMeteringPointsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(CustomerResponse? Customer, string? Error)> GetByIdAsync(Guid customerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(string? Json, string? Error)> GetRawByIdV3Async(Guid customerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> UpdateV3RawAsync(Guid customerId, string updateRequestJson, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> UpdateNationalIdentificationNumberV3Async(Guid customerId, string nationalIdentificationNumber, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(List<CustomerMeteringPointDto>? Items, string? Error)> GetMeteringPointsAsync(Guid customerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(List<CustomerInfoDto> Items, int TotalCount, string? Error)> SearchCustomersAsync(string? fullText = null, string? name = null, string? vatIdentificationNumber = null, int limit = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(List<CustomerOrganisationMeteringPointDto>? Items, string? Error)> GetOrganisationMeteringPointsAsync(Guid customerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(CustomerHistoryResponse? History, string? Error)> GetHistoryAsync(Guid customerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(List<CustomerSegmentDto>? Segments, string? Error)> FindCustomerSegmentsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(SearchCustomerPriceListResponse? Result, string? Error)> SearchPriceListsAsync(Guid customerId, SearchCustomerPriceListRequest? request = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(List<ExtraInvoiceLineDto> Items, int TotalCount, string? Error)> GetExtraInvoiceLinesAsync(Guid customerId, int limit = 50, int skip = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakePayerClient : ISettlPayerClient
    {
        public List<PayerInfoDto> Payers { get; } = [];

        public Task<(List<PayerInfoDto> Items, int TotalCount, string? Error)> FindPayersAsync(int limit = 100, int skip = 0, CancellationToken ct = default) =>
            Task.FromResult((Payers.Skip(skip).Take(limit).ToList(), Payers.Count, (string?)null));

        public Task<(string? Json, string? Error)> GetRawByIdAsync(Guid payerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> CreateAsync(CreatePayersRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(PayerInfoDto? Payer, string? Error)> SearchByPayerIdentificationAsync(string payerIdentification, string countryCode = "DK", CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> AddMeteringPointsAsync(Guid payerId, AddPayerMeteringPointsRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(PayerResponse? Payer, string? Error)> GetByIdAsync(Guid payerId, DateTime? effectiveDate = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(PayerHistoryResponse? History, string? Error)> GetHistoryAsync(Guid payerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(List<PayerMeteringPointDto>? Items, string? Error)> GetMeteringPointsAsync(Guid payerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> UpdateRawAsync(Guid payerId, string updateRequestJson, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> UpdatePayerBillingAsync(Guid payerId, IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?> billingPatches, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> DeleteAsync(Guid payerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(List<PayerInfoDto>? Items, string? Error)> FindPayersByCustomerAsync(Guid customerId, string countryCode = "DK", CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(List<PayerForMeteringPointsDto>? Items, string? Error)> FindPayersForMeteringPointsAsync(IReadOnlyList<Guid> meteringPointIds, DateTime? searchDate = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
