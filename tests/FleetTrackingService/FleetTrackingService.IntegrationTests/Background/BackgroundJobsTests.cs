using LastMile.Tracking.IntegrationTests.Infrastructure;
using LastMile.Tracking.DTOs;
using LastMile.Tracking.Options;
using LastMile.Tracking.Services;
using LastMile.Tracking.Services.Background;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LastMile.Tracking.IntegrationTests.Background;

// =====================================================================================================================
// TESTING TIMER JOBS
// ---------------------------------------------------------------------------------------------------------------------
// In production the sampler runs every 2 minutes. The factory removed it from the app, and here we create our own copy with a
// 200 ms interval, start it, wait until it has done its work, and stop it. Everything else it uses (Redis, PostgreSQL,
// the lock) is the app's own.
// =====================================================================================================================

public class BackgroundJobsTests(TrackingApiFactory factory) : TrackingIntegrationTest(factory)
{
    private async Task WhileRunning<TJob>(TrackingOptions options, Func<Task> work) where TJob : BackgroundService
    {
        // CreateInstance takes the arguments we give (the options) and gets the rest from the app's container.
        using var job = ActivatorUtilities.CreateInstance<TJob>(Factory.Services, Microsoft.Extensions.Options.Options.Create(options));
        await job.StartAsync(default);
        try { await work(); }
        finally { await job.StopAsync(default); }
    }

    [Fact]
    public async Task Sampler_CopiesTheLivePositionIntoHistory_OncePerPing()
    {
        var (driver, shipment) = await GivenDelivery();
        await Ping(driver, 36.75, 3.05);

        // The sampler reads "everything since my previous run" and keeps that time in Redis. Pretend it last ran a minute ago.
        //
        // Without this line the test was FLAKY: it passed alone and failed about two times out of three in the full run. With no
        // previous run, the job looks back exactly one interval: 2 minutes in production, but only 200 ms here, and a timer that
        // fires 5 ms late is enough to miss the ping. Retrying or waiting longer would have hidden that. The cure for a
        // flaky test is to find the race and remove it.
        await Factory.Redis.StringSetAsync("tracking:sampler:cursor", DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds());

        await WhileRunning<PositionSampler>(new() { SampleInterval = TimeSpan.FromMilliseconds(200) }, async () =>
        {
            await Eventually.TrueAsync(() => Factory.WithDb(db => db.History.AnyAsync()), "the first sample is stored");
            await Task.Delay(500); // let it run again on purpose: the same ping must not be stored twice
        });

        // Read it through the API: one call checks the job, the table and the endpoint.
        var route = await AsAdmin().GetAsync($"{Api}/shipments/{shipment.ShipmentId}/route").ReadAsync<List<HistoryPointDto>>();
        var point = Assert.Single(route);
        Assert.Equal((36.75, 3.05, shipment.VehicleId), (point.Latitude, point.Longitude, point.VehicleId));
    }

    [Fact]
    public async Task Sweeper_RemovesOnlyDriversWhoStoppedPinging()
    {
        var (gone, active) = (await GivenDriver(), await GivenDriver());
        await Ping(gone);
        await Ping(active);
        // Make `gone` look silent for 11 minutes by rewriting the time Redis remembers.
        await Factory.Redis.SortedSetAddAsync(LivePositionStore.LastSeenKey, gone.DriverId.ToString(),
            DateTimeOffset.UtcNow.AddMinutes(-11).ToUnixTimeMilliseconds());

        await WhileRunning<LiveSweeper>(new() { SweepInterval = TimeSpan.FromMilliseconds(200) }, () =>
            Eventually.TrueAsync(async () => await Factory.Redis.SortedSetLengthAsync(LivePositionStore.LastSeenKey) == 1, "one driver swept"));

        var nearby = await AsAdmin().GetAsync($"{Api}/live/nearby?lat=36.75&lon=3.05").ReadAsync<List<NearbyPositionDto>>();
        Assert.Equal(active.DriverId, Assert.Single(nearby).Position.DriverId);
    }

    [Fact]
    public async Task Maintenance_CreatesPartitionsAhead_AndDropsThemAfter30Days()
    {
        // This job receives `now` as a parameter, so the test can travel in time: no timer, no waiting.
        // A date far from today, to stay away from the partitions the app created for itself at startup.
        var day = new DateTimeOffset(2031, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var options = new TrackingOptions { HistoryRetentionDays = 30, PartitionsAhead = 3 };

        try
        {
            var first = await Run(day);
            Assert.Equal(["p20301231", "p20310101", "p20310102", "p20310103", "p20310104"], first.Created.Select(Suffix));
            Assert.Empty((await Run(day)).Created); // again: nothing left to do

            // 1 January ends at midnight on the 2nd. Exactly 30 days later it may go, and not one second earlier.
            var midnight = new DateTimeOffset(2031, 2, 1, 0, 0, 0, TimeSpan.Zero);
            Assert.DoesNotContain("p20310101", (await Run(midnight.AddSeconds(-1))).Dropped.Select(Suffix));
            Assert.Contains("p20310101", (await Run(midnight)).Dropped.Select(Suffix));
        }
        finally
        {
            // From 2031, today's partitions look expired and were dropped. Put them back for the other tests. In a `finally`,
            // so that a failure here doesn't make unrelated tests fail too and send you looking in the wrong place.
            await Run(DateTimeOffset.UtcNow);
        }

        Task<HistoryMaintenance.Result> Run(DateTimeOffset now) =>
            Factory.WithDb(db => HistoryMaintenance.RunAsync(db, options, now, default));
        static string Suffix(string table) => table["location_history_".Length..];
    }
}
