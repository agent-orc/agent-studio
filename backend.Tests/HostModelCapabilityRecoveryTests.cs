using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

public sealed class HostModelCapabilityRecoveryTests
{
    [Fact]
    public void Capacity_and_unauthorized_marks_are_host_scoped()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 2, 15, 37, 0, TimeSpan.Zero));
        var registry = new V1ReviewExecutorRegistry(clock);
        foreach (var (id, host) in new[] { ("runner-a", "host-a"), ("runner-b", "host-b") })
            registry.Register(id, new Contract.RegisterRunnerRequest(
                id, host, id + "-instance", "test", Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor]));
        registry.MarkModelCapacity("runner-a", "codex", "gpt-6-sol");
        Assert.Equal(Contract.ModelAcceptanceAdmission.Unavailable,
            registry.ModelAdmission("runner-a", "runner-a-instance", "codex", "gpt-6-sol"));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Legacy,
            registry.ModelAdmission("runner-a", "runner-a-instance", "codex", "gpt-5.6-sol"));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Legacy,
            registry.ModelAdmission("runner-b", "runner-b-instance", "codex", "gpt-6-sol"));

        registry.ReportCapabilityFailure("runner-a", new Contract.CapabilityFailureRequest(
            "runner-a", "runner-a-instance", Contract.CapabilityProtocol.ProviderAuthentication("codex"),
            "ProviderUnauthorized", "Codex returned 401", clock.GetUtcNow().UtcDateTime,
            "unauthorized-a"));
        Assert.True(registry.IsProviderUnauthorized("runner-a", "codex"));
        Assert.False(registry.IsProviderUnauthorized("runner-b", "codex"));
        Assert.False(registry.IsProviderUnauthorized("runner-a", "claude"));
        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Legacy,
            registry.ModelAdmission("runner-a", "runner-a-instance", "codex", "gpt-6-sol"));
        Assert.True(registry.IsProviderUnauthorized("runner-a", "codex"));
    }

    [Fact]
    public void Legacy_host_can_claim_but_advertised_protocol_requires_a_verdict()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var registry = new V1ReviewExecutorRegistry(clock);
        registry.Register("runner-a", new Contract.RegisterRunnerRequest(
            "runner-a", "host-a", "instance-a", "0.9.4", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor]));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Legacy,
            registry.ModelAdmission("runner-a", "instance-a", "codex", "gpt-6-sol"));
        Assert.True(registry.AcceptsModel("runner-a", "instance-a", "codex", "gpt-6-sol"));

        // Keep provider evidence fresh beyond the model-verdict startup grace.
        registry.AdvertiseCapabilities("runner-a", new Contract.CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 900, 1,
            [.. ReadyProvider(), new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.ModelAcceptance("codex", "gpt-6-luna"),
                "model-acceptance", "unknown")]));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Pending,
            registry.ModelAdmission("runner-a", "instance-a", "codex", "gpt-6-sol"));
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Pending,
            registry.ModelAdmission("runner-a", "instance-a", "codex", "gpt-6-sol"));
        registry.Register("runner-a", new Contract.RegisterRunnerRequest(
            "runner-a", "host-a", "instance-a", "0.9.4", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor]));
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Refused,
            registry.ModelAdmission("runner-a", "instance-a", "codex", "gpt-6-sol"));
        registry.AdvertiseCapabilities("runner-a", new Contract.CapabilityAdvertisementRequest(
            "runner-a", "instance-a", 2, clock.GetUtcNow().UtcDateTime, 900, 2,
            [.. ReadyProvider(), new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.CodingExecutor, "executor", "ready")]));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Refused,
            registry.ModelAdmission("runner-a", "instance-a", "codex", "gpt-6-sol"));
        var key = Contract.CapabilityProtocol.ModelAcceptance("codex", "gpt-6-sol");
        Assert.Contains("Host capability missing on host-a: " + key,
            Contract.ModelAcceptanceAdmissionPolicy.Refusal("host-a", key,
                Contract.ModelAcceptanceAdmission.Refused));
    }

    [Fact]
    public void Advertised_unavailable_is_refused_during_startup_grace()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var now = clock.GetUtcNow().UtcDateTime;
        Assert.Equal(Contract.ModelAcceptanceAdmission.Unavailable,
            Contract.ModelAcceptanceAdmissionPolicy.Evaluate("gpt-6-sol", true,
                "unavailable", now.AddMinutes(3), false, now, now));
        Assert.Equal(Contract.ModelAcceptanceAdmission.Pending,
            Contract.ModelAcceptanceAdmissionPolicy.Evaluate("gpt-6-sol", true,
                "unknown", now.AddMinutes(3), false, now, now.AddMinutes(1)));
    }

    [Fact]
    public void Delayed_advertisement_with_runner_clock_ahead_cannot_clear_a_model_rejection()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var registry = new V1ReviewExecutorRegistry(clock);
        registry.Register("runner-a", new Contract.RegisterRunnerRequest(
            "runner-a", "host-a", "instance-a", "test", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor]));
        var runnerAhead = TimeSpan.FromMinutes(1);

        Advertise(1, "ready", 4);
        Assert.True(registry.AcceptsModel("runner-a", "instance-a", "codex", "gpt-6-sol"));

        clock.Advance(TimeSpan.FromSeconds(1));
        registry.MarkModelRejected("runner-a", "codex", "gpt-6-sol");

        // Built before the rejection, delivered after it. The runner clock is
        // ahead, so its observation time looks newer than the rejection.
        clock.Advance(TimeSpan.FromSeconds(1));
        var delayed = Advertise(2, "ready", 4);
        Assert.False(registry.AcceptsModel("runner-a", "instance-a", "codex", "gpt-6-sol"));
        Assert.Equal("unavailable", ModelVerdict(delayed).AdvertisedStatus);

        clock.Advance(TimeSpan.FromSeconds(1));
        Advertise(3, "unavailable", 5);
        clock.Advance(TimeSpan.FromSeconds(1));
        var replayed = Advertise(4, "ready", 5);
        Assert.Equal("unavailable", ModelVerdict(replayed).AdvertisedStatus);

        clock.Advance(TimeSpan.FromSeconds(1));
        var recovered = Advertise(5, "ready", 6);
        Assert.True(registry.AcceptsModel("runner-a", "instance-a", "codex", "gpt-6-sol"));
        Assert.Equal("ready", ModelVerdict(recovered).AdvertisedStatus);

        static Contract.CapabilityHealthDto ModelVerdict(Contract.RunnerCapabilitySnapshotDto snapshot)
            => Assert.Single(snapshot.Capabilities, capability => capability.Key ==
                Contract.CapabilityProtocol.ModelAcceptance("codex", "gpt-6-sol"));

        Contract.RunnerCapabilitySnapshotDto Advertise(long generation, string status, long sequence)
            => registry.AdvertiseCapabilities("runner-a", new Contract.CapabilityAdvertisementRequest(
                "runner-a", "instance-a", Contract.CapabilityProtocol.CurrentSchemaVersion,
                clock.GetUtcNow().UtcDateTime, 180, generation,
                [.. ReadyProvider(), new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance("codex", "gpt-6-sol"), "model-acceptance", status,
                    CredentialGeneration: "login-a",
                    CredentialObservedAt: clock.GetUtcNow().UtcDateTime + runnerAhead,
                    ProbeSequence: sequence)]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_ready_model_still_requires_cli_and_provider_readiness(bool cliReady, bool authReady)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
        var registry = new V1ReviewExecutorRegistry(clock);
        registry.Register("runner-a", new Contract.RegisterRunnerRequest(
            "runner-a", "host-a", "instance-a", "test", Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.CodingExecutor]));
        var capabilities = new List<Contract.AdvertisedCapabilityDto>
        {
            new(Contract.CapabilityProtocol.ModelAcceptance("codex", "gpt-6-sol"), "model-acceptance", "ready"),
        };
        var provider = ReadyProvider();
        if (cliReady) capabilities.Add(provider[0]);
        if (authReady) capabilities.Add(provider[1]);
        registry.AdvertiseCapabilities("runner-a", new Contract.CapabilityAdvertisementRequest(
            "runner-a", "instance-a", Contract.CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 180, 1, capabilities));

        Assert.Equal(cliReady && authReady
                ? Contract.ModelAcceptanceAdmission.Accepted : Contract.ModelAcceptanceAdmission.Pending,
            registry.ModelAdmission("runner-a", "instance-a", "codex", "gpt-6-sol"));
    }

    private static Contract.AdvertisedCapabilityDto[] ReadyProvider() =>
    [
        new(Contract.CapabilityProtocol.CliExecution("codex"), "cli", "ready"),
        new(Contract.CapabilityProtocol.ProviderAuthentication("codex"), "provider-auth", "ready"),
    ];

    [Theory]
    [InlineData(null, null, "instance-a", "ready", 9L, false, null, null)]
    [InlineData(null, null, "instance-a", "unavailable", 3L, false, "instance-a", 3L)]
    [InlineData(null, null, "instance-a", "unknown", null, false, null, null)]
    [InlineData("instance-a", 3L, "instance-a", "ready", 3L, false, "instance-a", 3L)]
    [InlineData("instance-a", 3L, "instance-a", "ready", 4L, true, "instance-a", 3L)]
    [InlineData("instance-a", 3L, "instance-b", "ready", 4L, false, "instance-a", 3L)]
    [InlineData("instance-a", 3L, "instance-b", "unknown", 1L, false, "instance-b", 1L)]
    [InlineData("instance-a", 3L, "instance-a", "ready", null, false, "instance-a", 3L)]
    public void Recovery_policy_requires_a_same_instance_sequence_after_a_non_ready_entry(
        string? ackInstance, long? ackSequence, string instance, string status, long? sequence,
        bool cleared, string? nextInstance, long? nextSequence)
    {
        var (actualCleared, next) = Contract.ModelAcceptanceRecovery.Evaluate(
            new Contract.ModelRejectionAcknowledgement(ackInstance, ackSequence), instance, status, sequence);

        Assert.Equal(cleared, actualCleared);
        Assert.Equal(new Contract.ModelRejectionAcknowledgement(nextInstance, nextSequence), next);
    }

    [Fact]
    public void Capability_response_names_operator_configured_primary_and_fallback_models()
    {
        var routes = V1ReviewPlaneEndpoints.ConfiguredModelRoutes(
        [
            new CliModelRouteProfile
            {
                CliType = "claude", PrimaryModel = "claude-opus-5-5",
                FallbackCliType = "codex", FallbackModel = "gpt-6.3-sol",
            },
            new CliModelRouteProfile { CliType = "codex" },
        ]);

        Assert.Equal(
            [
                new Contract.ConfiguredModelRouteDto("claude", "claude-opus-5-5"),
                new Contract.ConfiguredModelRouteDto("codex", "gpt-6.3-sol"),
            ],
            routes);
    }

    [Fact]
    public void Coding_routes_include_ready_card_pins_outside_the_builtin_catalogue()
    {
        var routes = V1ReviewPlaneEndpoints.CodingConfiguredModelRoutes(
            [],
            [new TaskInfo { State = TaskStates.Ready, CliType = "codex", Model = "gpt-6.3-sol" },
             new TaskInfo { State = TaskStates.Completed, CliType = "claude", Model = "claude-old" }]);

        Assert.Equal([new Contract.ConfiguredModelRouteDto("codex", "gpt-6.3-sol")], routes);
    }
}
