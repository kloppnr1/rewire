using System.Text.Json.Nodes;

namespace DataMigration.FromSettl.Tests;

public sealed class FromSettlTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"snapshot-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData("2022-12-31T23:00:00Z", "2023-01-01")]
    [InlineData("2023-06-30T22:00:00Z", "2023-07-01")]
    [InlineData("2023-06-30T21:59:59+00:00", "2023-06-30")]
    [InlineData("2024-07-01", "2024-07-01")]
    public void Dates_are_danish_calendar_dates_of_the_instant(string settl, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), SettlJson.DanishDate(JsonValue.Create(settl)));

    [Fact]
    public void Year_9999_is_an_open_end() =>
        Assert.Null(SettlJson.DanishOpenEnd(JsonValue.Create("9999-12-31T23:59:58.999Z")));

    [Fact]
    public void Values_are_read_leniently_and_blank_text_is_no_value()
    {
        Assert.True(SettlJson.Bool(JsonValue.Create("true")));
        Assert.Equal(30, SettlJson.Int(JsonValue.Create("30")));
        Assert.Equal(100.0m, SettlJson.Decimal(JsonNode.Parse("100.0")));
        Assert.Equal(100, SettlJson.Decimal(JsonValue.Create(100)));
        Assert.Null(SettlJson.Str(JsonValue.Create("  ")));
    }

    [Fact]
    public void A_customer_that_could_not_be_read_keeps_its_errors_and_its_number()
    {
        var customer = SettlCustomerMapper.Map(JsonNode.Parse("""
            {"customerId":"c-1","customerNumber":"500","errors":[{"section":"customer","error":"HTTP 500"}]}
            """)!.AsObject());

        Assert.Equal("500", customer.CustomerNumber);
        var error = Assert.Single(customer.ReadErrors);
        Assert.Equal("customer", error.Section);
    }

    [Fact]
    public async Task A_snapshot_reads_back_what_was_written_and_is_refused_until_complete()
    {
        var reads = new[] { """{"customerId":"a","x":"Ærø"}""", """{"customerId":"b"}""" }
            .Select(l => new SettlCustomerRead(JsonNode.Parse(l)!.AsObject())).ToList();
        await using (var writer = SettlSnapshot.Create(_dir))
        {
            foreach (var read in reads) await writer.WriteAsync(read);
            Assert.False(SettlSnapshot.IsComplete(_dir));
            await writer.CompleteAsync(new SettlSnapshotInfo { Environment = "featuretest", ReferenceDate = new DateOnly(2026, 12, 2) });
        }

        Assert.True(SettlSnapshot.IsComplete(_dir));
        var info = SettlSnapshot.ReadInfo(_dir);
        Assert.Equal(2, info.Customers);
        Assert.Equal(new DateOnly(2026, 12, 2), info.ReferenceDate);
        var back = new List<string>();
        await foreach (var read in SettlSnapshot.ReadCustomersAsync(_dir)) back.Add(read.Raw.ToJsonString());
        Assert.Equal(reads.Select(r => r.Raw.ToJsonString()), back);

        Assert.Throws<InvalidOperationException>(() => SettlSnapshot.Create(_dir));
    }

    [Fact]
    public void Prune_keeps_the_newest_snapshots()
    {
        foreach (var name in new[] { "2026-12-01T013000Z", "2026-12-02T013000Z", "2026-12-03T013000Z" })
            Directory.CreateDirectory(Path.Combine(_dir, name));

        Assert.Equal(["2026-12-01T013000Z"], SettlSnapshot.Prune(_dir, 2));
        Assert.Equal(2, Directory.GetDirectories(_dir).Length);
    }

    [Theory]
    [InlineData(15, "Minute", DataMigration.Domain.TimeSeries.TimeResolution.Quarter)]
    [InlineData(1, "Hour", DataMigration.Domain.TimeSeries.TimeResolution.Hour)]
    [InlineData(60, "Minute", DataMigration.Domain.TimeSeries.TimeResolution.Hour)]
    public void Settl_resolution_maps_to_the_domain(int length, string unit, DataMigration.Domain.TimeSeries.TimeResolution expected) =>
        Assert.Equal(expected, SettlTimeSeriesReader.Resolution(new JsonObject { ["Length"] = length, ["Unit"] = unit }));

    [Fact]
    public void Unknown_resolution_and_quality_are_not_guessed()
    {
        Assert.Null(SettlTimeSeriesReader.Resolution(new JsonObject { ["Length"] = 5, ["Unit"] = "Minute" }));
        Assert.Null(SettlTimeSeriesReader.Quality("Revised"));
        Assert.Equal(DataMigration.Domain.TimeSeries.QualityOfValue.Estimated, SettlTimeSeriesReader.Quality("Estimated"));
    }

    [Theory]
    [InlineData("2026-01-01", "2025-12-31T23:00:00Z")]
    [InlineData("2026-07-01", "2026-06-30T22:00:00Z")]
    public void Window_bounds_are_danish_midnight_in_utc(string date, string expected) =>
        Assert.Equal(expected, SettlTimeSeriesReader.DanishMidnightUtc(DateOnly.Parse(date)));

    [Fact]
    public async Task An_abandoned_snapshot_leaves_nothing_and_a_half_one_is_replaced()
    {
        await using (var writer = SettlSnapshot.Create(_dir))
        {
            await writer.WriteAsync(new SettlCustomerRead(new JsonObject { ["customerId"] = "a" }));
            await writer.AbandonAsync();
        }
        Assert.False(Directory.Exists(_dir));

        // A run that crashed leaves the customers file alone; the next run may take the folder.
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, SettlSnapshot.CustomersFile), "half");
        await using (var writer = SettlSnapshot.Create(_dir))
            await writer.CompleteAsync(new SettlSnapshotInfo());
        Assert.True(SettlSnapshot.IsComplete(_dir));
    }

    [Theory]
    [InlineData("e7e95a93-4acb-41d2-9722-bb7ee375e3bb", null)]
    [InlineData("E7E95A93-4ACB-41D2-9722-BB7EE375E3BB", null)]
    [InlineData("11111111-2222-3333-4444-555555555555", "11111111-2222-3333-4444-555555555555")]
    public void Our_own_balance_supplier_id_is_no_value(string settl, string? expected)
    {
        var raw = new JsonObject
        {
            ["customer"] = new JsonObject { ["CustomerNumber"] = "1" },
            ["meteringPoints"] = new JsonArray(new JsonObject
            {
                ["meteringPointId"] = "22222222-0000-0000-0000-000000000001",
                ["market"] = new JsonObject { ["Grid"] = new JsonObject { ["BalanceSupplierId"] = settl } },
            }),
        };
        var customer = SettlCustomerMapper.Map(raw);
        Assert.Equal(expected, customer.MeteringPoints.Single().BalanceSupplier);
    }
}
