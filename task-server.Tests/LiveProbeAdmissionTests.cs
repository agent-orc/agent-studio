using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// AGT-5031 (AGT-4893 D7): DEV live-probe admission stops at the configured DEV
/// spend and concurrency cap; a PROD installation with the same numbers admits
/// every request.
/// </summary>
public sealed class LiveProbeAdmissionTests(InitializedStoreFixture fixture) : IClassFixture<InitializedStoreFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    private static DevLiveProbeCapOptions Cap(decimal spend, decimal cost, int concurrent) => new()
    {
        MeterLabel = "agt-dev",
        DailySpendCapUsd = spend,
        EstimatedProbeCostUsd = cost,
        MaxConcurrentProbes = concurrent,
        LeaseSeconds = 45,
    };

    [Fact]
    public async Task Dev_admission_stops_at_the_daily_spend_cap_until_the_next_utc_day_and_survives_a_restart()
    {
        using var temp = fixture.CreateDirectory();
        var clock = new ManualTimeProvider(Start);
        var options = new TaskServerOptions
        {
            DataDirectory = temp.Path,
            InstallationEnvironment = "dev",
            DevLiveProbeCap = Cap(spend: 0.25m, cost: 0.10m, concurrent: 10),
        };
        var store = await StoreAsync(options, clock);
        await RegisterAsync(store, "dev-runner", "instance");

        var first = await store.AdmitLiveProbeAsync("dev-runner", "instance", "claude", default);
        var second = await store.AdmitLiveProbeAsync("dev-runner", "instance", "codex", default);
        Assert.True(first.Allowed);
        Assert.Equal(LiveProbeAdmissionProtocol.Admitted, first.Reason);
        Assert.Equal("agt-dev", first.MeterLabel);
        Assert.True(second.Allowed);

        // 0.20 spent; a third probe of 0.10 would pass the 0.25 cap.
        var third = await store.AdmitLiveProbeAsync("dev-runner", "instance", "claude", default);
        Assert.False(third.Allowed);
        Assert.Equal(LiveProbeAdmissionProtocol.SpendCap, third.Reason);
        Assert.Equal(Start.UtcDateTime.Date.AddDays(1), third.NextRetryAt);

        // The spend is durable: a restarted Task Server still refuses.
        clock.Advance(TimeSpan.FromHours(1));
        var restarted = await StoreAsync(options, clock);
        Assert.Equal(LiveProbeAdmissionProtocol.SpendCap,
            (await restarted.AdmitLiveProbeAsync("dev-runner", "instance", "claude", default)).Reason);

        // A new UTC day opens a new spend window.
        clock.Advance(Start.UtcDateTime.Date.AddDays(1).AddMinutes(1) - clock.GetUtcNow().UtcDateTime);
        Assert.True((await restarted.AdmitLiveProbeAsync("dev-runner", "instance", "claude", default)).Allowed);
    }

    [Fact]
    public async Task Dev_admission_stops_at_the_concurrency_cap_until_a_slot_lease_ends()
    {
        using var temp = fixture.CreateDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(new TaskServerOptions
        {
            DataDirectory = temp.Path,
            InstallationEnvironment = "dev",
            DevLiveProbeCap = Cap(spend: 100m, cost: 0.01m, concurrent: 2),
        }, clock);
        await RegisterAsync(store, "runner-a", "instance-a");
        await RegisterAsync(store, "runner-b", "instance-b");

        Assert.True((await store.AdmitLiveProbeAsync("runner-a", "instance-a", "claude", default)).Allowed);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True((await store.AdmitLiveProbeAsync("runner-b", "instance-b", "codex", default)).Allowed);
        var refused = await store.AdmitLiveProbeAsync("runner-b", "instance-b", "claude", default);
        Assert.False(refused.Allowed);
        Assert.Equal(LiveProbeAdmissionProtocol.ConcurrencyCap, refused.Reason);
        // The earliest slot frees 45 seconds after the first admission.
        Assert.Equal(Start.UtcDateTime.AddSeconds(45), refused.NextRetryAt);

        clock.Advance(TimeSpan.FromSeconds(36));
        Assert.True((await store.AdmitLiveProbeAsync("runner-b", "instance-b", "claude", default)).Allowed);
    }

    [Fact]
    public async Task Prod_admission_is_unaffected_by_the_same_cap_values()
    {
        using var temp = fixture.CreateDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(new TaskServerOptions
        {
            DataDirectory = temp.Path,
            DevLiveProbeCap = Cap(spend: 0.25m, cost: 0.10m, concurrent: 1),
        }, clock);
        await RegisterAsync(store, "prod-runner", "instance");

        var answers = new List<LiveProbeAdmissionDto>();
        for (var index = 0; index < 20; index++)
            answers.Add(await store.AdmitLiveProbeAsync("prod-runner", "instance", "claude", default));
        Assert.All(answers, answer =>
        {
            Assert.True(answer.Allowed);
            Assert.Equal(LiveProbeAdmissionProtocol.Uncapped, answer.Reason);
            Assert.Null(answer.MeterLabel);
        });
        Assert.Contains(LiveProbeAdmissionProtocol.Capability, store.Status().Protocol.Capabilities!);
    }

    [Fact]
    public async Task Dev_admission_refuses_a_runner_instance_that_is_not_enrolled()
    {
        using var temp = fixture.CreateDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = await StoreAsync(new TaskServerOptions
        {
            DataDirectory = temp.Path,
            InstallationEnvironment = "dev",
            DevLiveProbeCap = Cap(spend: 1m, cost: 0.10m, concurrent: 1),
        }, clock);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.AdmitLiveProbeAsync("unknown-runner", "instance", "claude", default));
    }

    [Theory]
    [InlineData("staging", null)]
    [InlineData("dev", "MeterLabel")]
    [InlineData("dev-no-concurrency", "MaxConcurrentProbes")]
    [InlineData("dev-cap-below-cost", "DailySpendCapUsd")]
    public void Startup_validation_refuses_an_unknown_environment_or_an_incomplete_dev_cap(string scenario, string? names)
    {
        var options = scenario switch
        {
            "staging" => new TaskServerOptions { InstallationEnvironment = "staging" },
            "dev" => new TaskServerOptions { InstallationEnvironment = "dev" },
            "dev-no-concurrency" => new TaskServerOptions { InstallationEnvironment = "dev", DevLiveProbeCap = Cap(1m, 0.1m, 0) },
            _ => new TaskServerOptions { InstallationEnvironment = "dev", DevLiveProbeCap = Cap(0.05m, 0.1m, 1) },
        };
        var error = Assert.Throws<InvalidOperationException>(options.ValidateInstallationEnvironment);
        Assert.Contains(names ?? "InstallationEnvironment", error.Message);
    }

    [Fact]
    public void Startup_validation_accepts_prod_without_a_cap_and_a_complete_dev_cap()
    {
        new TaskServerOptions().ValidateInstallationEnvironment();
        new TaskServerOptions { InstallationEnvironment = "DEV", DevLiveProbeCap = Cap(1m, 0.1m, 1) }
            .ValidateInstallationEnvironment();
    }

    private static async Task<TaskServerStore> StoreAsync(TaskServerOptions options, ManualTimeProvider clock)
    {
        var store = new TaskServerStore(Options.Create(options), clock);
        await store.InitializeAsync();
        return store;
    }

    private static Task RegisterAsync(TaskServerStore store, string runner, string instance)
        => store.RegisterRunnerAsync(runner,
            new RegisterRunnerRequest(runner, "host-" + runner, instance, "1.0", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor]),
            runner, default);
}
