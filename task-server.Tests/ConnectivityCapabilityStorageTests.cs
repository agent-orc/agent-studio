using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class ConnectivityCapabilityStorageTests
{
    [Theory]
    [InlineData(null, 3, "ok")]
    [InlineData(0, null, "ok")]
    [InlineData(0, 0, "busy")]
    [InlineData(0, 7, "ok")]
    [InlineData(-1, 3, "ok")]
    [InlineData(3, 3, "ok")]
    [InlineData(1, 3, "busy")]
    public void Invalid_sign_in_counts_are_rejected(int? used, int? limit, string signal)
    {
        var entry = new AdvertisedCapabilityDto("codex-sign-in:1", "codex-sign-in",
            Signal: signal, PlacesInUse: used, PlaceLimit: limit);
        Assert.Throws<ArgumentException>(entry.ValidateSignInPlaces);
    }

    // AGT-5789: a limit lowered on the host can leave more places in use than the new
    // limit allows for a while. That report is accepted and counts as full, not invalid.
    [Fact]
    public void A_report_with_more_places_in_use_than_the_limit_is_accepted_as_full()
    {
        var overLimit = new AdvertisedCapabilityDto("codex-sign-in:1", "codex-sign-in",
            Signal: "busy", PlacesInUse: 4, PlaceLimit: 3);
        overLimit.ValidateSignInPlaces();
        Assert.Throws<ArgumentException>((overLimit with { Signal = "ok" }).ValidateSignInPlaces);
    }

    [Fact]
    public void Counts_belong_only_to_codex_sign_ins()
    {
        var full = new AdvertisedCapabilityDto("codex-sign-in:1", "codex-sign-in",
            Signal: "busy", PlacesInUse: 6, PlaceLimit: 6);
        full.ValidateSignInPlaces();
        (full with { Signal = "ok", PlacesInUse = 0, PlaceLimit = 1 }).ValidateSignInPlaces();
        Assert.Throws<ArgumentException>((full with { Key = CapabilityProtocol.Disk }).ValidateSignInPlaces);
        Assert.Throws<ArgumentException>((full with { Category = "host" }).ValidateSignInPlaces);
    }

    [Fact]
    public async Task Polls_preserve_the_pool_until_sync_and_then_distinguish_an_override_from_a_reset()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        var cache = new CodexRunsPerSignInCache();
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }),
            clock, new ApplicationResultFinalizationSummaryGenerator(), null, null, codexRunsPerSignIn: cache);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync("runner-a", new RegisterRunnerRequest(
            "runner", "host-a", "instance-a", "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);

        async Task Poll(long generation, bool pending, int? limit)
        {
            var snapshot = await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
                "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
                clock.GetUtcNow().UtcDateTime, 300, generation,
                [new AdvertisedCapabilityDto("codex-sign-in:1", "codex-sign-in", "ready", Identity: "1", Signal: "ok")]), "test", default);
            var claim = await store.ClaimAsync(new ClaimRequest("runner-a", "instance-a", AvailableSlots: 0), "test", default);
            Assert.Equal((pending, limit), (snapshot.CodexRunsPerSignInPending, snapshot.CodexRunsPerSignIn));
            Assert.Equal((pending, limit), (claim.CodexRunsPerSignInPending, claim.CodexRunsPerSignIn));
        }

        await Poll(1, true, null);
        cache.Update(new(5, new Dictionary<string, int> { ["host-a"] = 2 }, 1));
        await Poll(2, false, 2);
        cache.Update(new(null, new Dictionary<string, int>(), 2));
        await Poll(3, false, null);
    }

    [Fact]
    public async Task Occupancy_round_trips_and_a_legacy_report_clears_the_counts()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync("runner-a", new RegisterRunnerRequest(
            "runner", "host-a", "instance-a", "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);
        var report = new AdvertisedCapabilityDto("codex-sign-in:1", "codex-sign-in", "ready",
            Identity: "1", Signal: "ok", PlacesInUse: 2, PlaceLimit: 3);
        async Task<CapabilityHealthDto> RoundTrip(long generation, AdvertisedCapabilityDto entry)
        {
            await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
                "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
                clock.GetUtcNow().UtcDateTime, 300, generation, [entry]), "test", default);
            return Assert.Single(Assert.Single(await store.ListRunnerCapabilitySnapshotsAsync(default))
                .Capabilities, item => item.Key == entry.Key);
        }

        var current = await RoundTrip(1, report);
        Assert.Equal(2, current.PlacesInUse);
        Assert.Equal(3, current.PlaceLimit);
        await Assert.ThrowsAsync<ArgumentException>(() => RoundTrip(2, report with { PlacesInUse = 4 }));
        var restarted = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await restarted.InitializeAsync();
        var retained = Assert.Single(Assert.Single(await restarted.ListRunnerCapabilitySnapshotsAsync(default))
            .Capabilities, item => item.Key == report.Key);
        Assert.Equal(2, retained.PlacesInUse);
        Assert.Equal(3, retained.PlaceLimit);
        var previous = await RoundTrip(2, report with { PlacesInUse = null, PlaceLimit = null, Signal = "busy" });
        Assert.Null(previous.PlacesInUse);
        Assert.Null(previous.PlaceLimit);
        Assert.Equal("busy", previous.Signal);
    }

    [Fact]
    public async Task Failure_fields_survive_capability_storage_and_recovery()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        await store.RegisterRunnerAsync("runner-a", new RegisterRunnerRequest(
            "runner", "host-a", "instance-a", "1.0.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);
        var since = clock.GetUtcNow().UtcDateTime.AddMinutes(-2);
        async Task Advertise(long generation, AdvertisedCapabilityDto capability)
            => await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
                "runner-a", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
                clock.GetUtcNow().UtcDateTime, 300, generation, [capability]), "test", default);

        await Advertise(1, new AdvertisedCapabilityDto(CapabilityProtocol.TaskServerConnectivity,
            "foundation", "unavailable", Detail: "3 consecutive request failures",
            Since: since, HttpStatus: 524, Request: "POST /api/runner/claim"));
        var failed = Assert.Single(Assert.Single(await store.ListRunnerCapabilitySnapshotsAsync(default))
            .Capabilities, item => item.Key == CapabilityProtocol.TaskServerConnectivity);
        Assert.Equal((since, 524, "POST /api/runner/claim"),
            (failed.Since, failed.HttpStatus, failed.Request));

        await Advertise(2, new AdvertisedCapabilityDto(CapabilityProtocol.TaskServerConnectivity, "foundation"));
        var recovered = Assert.Single(Assert.Single(await store.ListRunnerCapabilitySnapshotsAsync(default))
            .Capabilities, item => item.Key == CapabilityProtocol.TaskServerConnectivity);
        Assert.Null(recovered.Since);
        Assert.Null(recovered.HttpStatus);
        Assert.Null(recovered.Request);
    }
}
