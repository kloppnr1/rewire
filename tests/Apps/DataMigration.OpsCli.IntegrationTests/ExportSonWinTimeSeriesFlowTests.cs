using System.Text.Json.Nodes;
using DataMigration.FromSettl;
using DataMigration.OpsCli.IntegrationTests.Fixtures;
using DataMigration.OpsCli.Runners;

namespace DataMigration.OpsCli.IntegrationTests;

/// <summary>
/// <c>export-sonwin-timeseries</c> against a fake Settl: the customer snapshot names the metering
/// points, the window comes from the SonWin rules, only the measured series is read, and points come
/// out in UTC as stored.
/// </summary>
public sealed class ExportSonWinTimeSeriesFlowTests : IAsyncLifetime
{
    private readonly ProvisioningFixture _tenant = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sonwin-ts-{Guid.NewGuid():N}");

    public async Task InitializeAsync()
    {
        await _tenant.InitializeAsync();
        foreach (var mp in _tenant.Settl.Api.MeteringPoints.Values)
            if (mp.Market["DeliveryStatus"] is JsonObject status) status["InDelivery"] = true;
    }

    public async Task DisposeAsync()
    {
        await _tenant.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Measured_points_in_the_window_are_written_per_metering_point()
    {
        var api = _tenant.Settl.Api;
        var customerId = api.Customers.Keys.Single();
        var customerNumber = (string)api.Customers[customerId]["CustomerNumber"]!;
        var mp = api.CustomerMpLinks[customerId].Select(l => api.MeteringPoints[Guid.Parse((string)l["MeteringPointId"]!)]).First(m => m.InDelivery);
        mp.Market["Consumer"] = new JsonObject { ["SupplyStart"] = "2026-10-31T23:00:00Z" };

        var profile = Guid.NewGuid();
        var measured = Guid.NewGuid();
        api.MeteringPointTimeSeries[mp.Id] =
        [
            new JsonObject { ["Id"] = profile.ToString(), ["AssociationType"] = "ProfileTimeSeries", ["TimeResolution"] = new JsonObject { ["Length"] = 1, ["Unit"] = "Hour" } },
            new JsonObject { ["Id"] = measured.ToString(), ["AssociationType"] = "MeasuredTimeSeries", ["TimeResolution"] = new JsonObject { ["Length"] = 1, ["Unit"] = "Hour" } },
        ];
        api.TimeSeriesPoints[profile] = [Point("2026-11-15T00:00:00Z", 99m, "Estimated")];
        api.TimeSeriesPoints[measured] =
        [
            Point("2026-10-31T22:00:00Z", 5m, "Measured"),   // before supply start (Danish 1 Nov): left out
            Point("2026-10-31T23:00:00Z", 1.25m, "Measured"), // first hour of 1 November in Denmark
            Point("2026-11-30T22:00:00Z", 2m, "Estimated"),
            Point("2026-11-30T23:00:00Z", 7m, "Measured"),   // the run date itself: left out
        ];

        // Customer snapshot first, as export-sonwin saves it.
        var snapshot = Path.Combine(_dir, "snapshot");
        var customers = await new ExportSonWinRunner(() => new SettlActiveCustomerReader(_tenant.Settl.RawReader,
                _tenant.Settl.MeteringPointClient, _tenant.Settl.CustomerLinkLookup, _tenant.Settl.CustomerClient, _ => { }), _ => { })
            .RunAsync(new ExportSonWinRunOptions { OutputDirectory = Path.Combine(_dir, "customers"), SnapshotDirectory = snapshot, Parallelism = 2 });
        Assert.Equal(0, customers.ExitCode);

        var output = Path.Combine(_dir, "consumption");
        var code = await new ExportSonWinTimeSeriesRunner(() => new SettlTimeSeriesReader(_tenant.Settl.RawReader), _ => { })
            .RunAsync(new ExportSonWinTimeSeriesRunOptions
            {
                CustomerSnapshot = snapshot,
                OutputDirectory = output,
                RunDate = new DateOnly(2026, 12, 1),
                ChunkMonths = 1,
                Parallelism = 2,
            });

        Assert.Equal(0, code);
        Assert.Empty(api.UnknownRoutes.Distinct());
        var file = Path.Combine(output, $"Consumption_{customerNumber}_{mp.Identification}.csv");
        Assert.Equal(
            "timeUtc,quantity,quality\r\n2026-10-31T23:00:00Z,1.25,Measured\r\n2026-11-30T22:00:00Z,2,Estimated\r\n",
            File.ReadAllText(file).TrimStart('﻿'));

        var summary = File.ReadAllLines(Path.Combine(output, ExportSonWinTimeSeriesRunner.SummaryFile))
            .Select(l => JsonNode.Parse(l)!).Single(s => (string?)s["meteringPointId"] == mp.Identification);
        Assert.Equal("2026-11-01", (string?)summary["periodFrom"]);
        Assert.Equal("2026-11-30", (string?)summary["periodTo"]);
        Assert.Equal(2, (int?)summary["points"]);
        Assert.Equal(3.25m, (decimal?)summary["total"]);
        Assert.Equal("Hour", (string?)summary["resolution"]);
    }

    private static JsonObject Point(string time, decimal quantity, string quality) =>
        new() { ["Time"] = time, ["Quantity"] = quantity, ["Quality"] = quality };
}
