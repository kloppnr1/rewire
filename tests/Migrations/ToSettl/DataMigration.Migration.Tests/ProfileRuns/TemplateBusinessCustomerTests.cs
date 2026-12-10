// Template: a regression test on a made-up business customer (800002).
// All data in Fixtures/SeedData/800002 is made up. To test your own customers, copy this
// file and that folder, replace the seed data with an export of your customer (Xellent side in
// xellent.json, the expected Settl side in settl.json) and keep it in your own, private repo.
//
// What this tests:
//   SettlMappingService.ExtractCustomersAsync is the core migration extraction logic
//   that drives CreateRunner. These tests verify it produces the same output as when
//   the expected Settl data says, using the made-up seed data.
//   Tests use SQLite in-memory seeded with that data — no live DB
//   connections.
//
// ExpectedDiffs (ExtractionMatchesSettl_WithKnownDifferences):
//   Differences declared here are known manual changes made in Settl AFTER migration.
//   They are NOT bugs in the extraction logic.
//   A new unexpected diff signals potential regression in extraction logic or Settl data drift.
using DataMigration.Core;
using DataMigration.Domain.Customers;
using DataMigration.Domain.Xellent;
using DataMigration.Migration.Configuration;
using DataMigration.Migration.Services;
using DataMigration.Migration.Tests.Fixtures;
using DataMigration.SettlApi.Models;

namespace DataMigration.Migration.Tests.ProfileRuns;

public class TemplateBusinessCustomerTests : IDisposable
{
    private const string Account = "800002";

    // Known manual changes made in Settl after migration (not extraction logic bugs).
    private static readonly ExpectedDiff[] KnownSettlDiffs =
    [
    ];

    private readonly XellentDbSeeder _seeder;

    public TemplateBusinessCustomerTests()
    {
        _seeder = new XellentDbSeeder(Account);
    }

    public void Dispose() => _seeder.Dispose();

    // DeliveryCategory must match the canonical PascalCase from MigrationConstants —
    // NormalizeDeliveryCategory canonicalises seed values, and the NuGet
    // XellentDomainMapper compares case-sensitively against the same constant.
    // IncludeEndedCutoff: 2000-01-01 — the El-ekstern contract for this account ended
    // Oct 2025 (after migration). Without this, the account is excluded by the
    // active-contract filter.
    private async Task<SettlMappingService> CreateExtractionServiceAsync()
    {
        var warnings = new WarningCollector();
        var mapperOptions = new MapperOptions(
            ReferenceDate: new DateOnly(2026, 4, 16),
            Commodity: Commodity.Electricity,
            IncludeEndedCutoff: new DateOnly(2000, 1, 1));
        var mapper = new XellentDomainMapper(_seeder.Context, warnings, mapperOptions, MigrationConstants.DataAreaId);
        var loadResult = await mapper.LoadAsync([Account]);
        return new SettlMappingService(loadResult, warnings, new DateTime(2026, 4, 16),
            deliveryCategory: MigrationConstants.DeliveryCategoryElectricity);
    }

    [Fact]
    public async Task ExtractionMatchesSettl_WithKnownDifferences()
    {
        // Verifies that extraction output still matches what is in Settl, except for
        // known manual changes. A new unexpected diff signals regression or Settl drift.
        var service = await CreateExtractionServiceAsync();
        var customers = await service.ExtractCustomersAsync([Account]);
        Assert.Single(customers);
        var extracted = customers[0];

        var settlData = SettlSeedData.Load(Account);
        Assert.NotNull(settlData.Customer);

        var unexpected = CompareDiffs(extracted, settlData.Customer!, KnownSettlDiffs);
        Assert.True(unexpected.Count == 0,
            $"Unexpected diffs between extraction and Settl:\n" +
            string.Join("\n", unexpected.Select(d => $"  {d.Field}: extracted={d.Extracted ?? "(null)"}  settl={d.Settl ?? "(null)"}")));
    }

    private static List<(string Field, string? Extracted, string? Settl)> CompareDiffs(
        CreateCustomerDto extracted, CustomerInfoDto settl, ExpectedDiff[] knownDiffs)
    {
        var known = knownDiffs.ToDictionary(d => d.Field, d => d.ExpectedSettlValue);
        var unexpected = new List<(string, string?, string?)>();

        void Check(string field, string? a, string? b)
        {
            a = a?.Trim();
            b = b?.Trim();
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return;
            if (known.TryGetValue(field, out var expectedSettl) &&
                string.Equals(b, expectedSettl, StringComparison.OrdinalIgnoreCase)) return;
            unexpected.Add((field, a, b));
        }

        Check("CustomerType", extracted.CustomerType, settl.CustomerType);
        Check("VatIdentificationNumber", extracted.VatIdentificationNumber, settl.VatIdentificationNumber);
        Check("NationalIdentificationNumber", extracted.NationalIdentificationNumber, settl.NationalIdentificationNumber);
        Check("FullName", extracted.Address?.PostalAddress?.Name1?.FullName, settl.FullName);
        Check("Email", extracted.Address?.Email, settl.Email);
        Check("PostalCode", extracted.Address?.PostalAddress?.PhysicalAddress?.PostalCode, settl.PostalCode);
        Check("City", extracted.Address?.PostalAddress?.PhysicalAddress?.City, settl.City);

        return unexpected;
    }
}
