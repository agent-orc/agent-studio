using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class OperatorAdmissionTests
{
    [Fact]
    public async Task CapacityTrial_replays_confirm_and_restore_across_identity_store_restart()
    {
        using var f = new Fixture();
        f.SetUpCapacity();
        var permit = await f.CapacityPermitAsync();
        Assert.Equal(10, permit.Frozen!.Capacity!.Configured.MaxParallelism);
        Assert.Equal(8, permit.Frozen.Capacity.Observed.EffectiveHostCeiling);
        Assert.Equal(1, permit.Frozen.Capacity.Observed.Ready);
        var confirmation = new CapacityTrialConfirmation(permit.ApprovalDigest);
        var missingStepUp = await Assert.ThrowsAsync<SecurityOperationException>(() =>
            f.Capacity!.ApplyAsync(f.Scope, permit.Id, confirmation, f.Owner, default));
        Assert.Equal("step-up-required", missingStepUp.Code);
        var applied = await f.Capacity!.ApplyAsync(f.Scope, permit.Id, confirmation, f.StepUp(StepUpActions.RunnerCapacityChange), default);
        Assert.Equal(12, applied.After.MaxParallelism);
        Assert.Equal(80, applied.After.TargetLoadPercent);
        Assert.Equal("balanced", applied.After.Profile);
        Assert.Equal(12, f.CapacityClients.Find(applied.Plan.Host)!.RunnerDesiredMaxParallelism);
        Assert.Equal(8, f.CapacityClients.Find(applied.Plan.Host)!.RunnerEffectiveMaxParallelism);

        f.RecordCapacityClaim(applied, f.Scope.Project);
        f.RecordCapacityClaim(applied, f.Scope.Project);
        f.RecordCapacityClaim(applied, "another-project", "lease-2");
        f.ReloadCapacityStore();
        var replay = await f.Capacity!.ApplyAsync(f.Scope, permit.Id, confirmation, f.Owner, default);
        Assert.Equal(applied.After, replay.After);
        Assert.Single(replay.Claims);

        f.AdvertiseCapacity(1.5);
        f.Capacity.ObserveActive();
        var stopped = f.Capacity.Find(f.Scope, permit.Id);
        Assert.Equal("trial-pressure-threshold", stopped.StopReason);
        // A lease acquired inside the window whose update arrives after the stop still counts.
        f.RecordCapacityClaim(applied, f.Scope.Project, "lease-late");
        stopped = f.Capacity.Find(f.Scope, permit.Id);
        Assert.Equal(2, stopped.Claims.Count);
        Assert.Equal(12, f.CapacityClients.Find(applied.Plan.Host)!.RunnerDesiredMaxParallelism);
        using var receipt = JsonDocument.Parse(JsonSerializer.Serialize(f.Capacity.Receipt(stopped), OperatorAdmissionJournal.Json));
        Assert.Equal(2, receipt.RootElement.GetProperty("actualClaims").GetInt32());
        Assert.Equal(12, receipt.RootElement.GetProperty("unattainedTarget").GetInt32());
        Assert.Equal("confirm-local-limit-and-reload", receipt.RootElement.GetProperty("localOperatorStep").GetString());
        var restore = new CapacityTrialConfirmation(receipt.RootElement.GetProperty("restoreRequest").GetProperty("digest").GetString()!);
        var restored = await f.Capacity.RestoreAsync(f.Scope, permit.Id, restore, f.StepUp(StepUpActions.RunnerCapacityChange), default);
        Assert.Equal(10, restored.Restored!.MaxParallelism);
        Assert.Equal(10, f.CapacityClients.Find(applied.Plan.Host)!.RunnerDesiredMaxParallelism);
        f.RecordCapacityClaim(applied, f.Scope.Project, "lease-late");
        Assert.Equal(2, f.Capacity.Find(f.Scope, permit.Id).Claims.Count);

        f.ReloadCapacityStore();
        Assert.Equal(restored.Restored, (await f.Capacity!.RestoreAsync(f.Scope, permit.Id, restore, f.Owner, default)).Restored);
    }

    [Theory]
    [InlineData("central-change", "target-revision-changed")]
    [InlineData("instance-change", "target-revision-changed")]
    [InlineData("pressure-missing", "host-pressure-unavailable")]
    [InlineData("local-limit", "local-pressure-limit")]
    public async Task CapacityTrial_rechecks_host_at_confirmation(string change, string expected)
    {
        using var f = new Fixture();
        f.SetUpCapacity();
        var permit = await f.CapacityPermitAsync();
        var owner = f.StepUp(StepUpActions.RunnerCapacityChange);
        switch (change)
        {
            case "central-change": f.CapacityClients.SetRunnerCapacity(f.TrialPlan().Host, 10, null, null); break;
            case "instance-change": f.AdvertiseCapacity(0.7, restart: true); break;
            case "pressure-missing": f.AdvertiseCapacity(null); break;
            case "local-limit": f.AdvertiseCapacity(2.1); break;
        }
        var error = await Assert.ThrowsAsync<OperatorAdmissionException>(() =>
            f.Capacity!.ApplyAsync(f.Scope, permit.Id, new(permit.ApprovalDigest), owner, default));
        Assert.Equal(expected, error.Code);
        Assert.Equal(10, f.CapacityClients.Find(f.TrialPlan().Host)!.RunnerDesiredMaxParallelism);
    }

    [Fact]
    public async Task CapacityTrial_fences_two_previews_and_refuses_restore_after_intervening_edit()
    {
        using var f = new Fixture();
        f.SetUpCapacity();
        var permit = await f.CapacityPermitAsync();
        var competing = await f.CapacityPermitAsync(f.TrialPlan() with { Field = "target-load", Target = new(88, null),
            ApprovedMin = 80, ApprovedMax = 90 });
        var trial = await f.Capacity!.ApplyAsync(f.Scope, permit.Id, new(permit.ApprovalDigest), f.StepUp(StepUpActions.RunnerCapacityChange), default);

        var busy = await f.PreviewAsync(f.CapacityFamily, f.NewRequest(f.CapacityFamily, capacityArguments: f.TrialPlan() with
        {
            Target = new(13, null),
        }));
        Assert.Equal("capacity-trial-conflict", busy.Decision.Reason);
        var conflict = await Assert.ThrowsAsync<OperatorAdmissionException>(() => f.Capacity.ApplyAsync(
            f.Scope, competing.Id, new(competing.ApprovalDigest), f.StepUp(StepUpActions.RunnerCapacityChange), default));
        Assert.Equal("target-revision-changed", conflict.Code);

        var receipt = JsonSerializer.SerializeToElement(f.Capacity.Receipt(trial), OperatorAdmissionJournal.Json);
        var restore = new CapacityTrialConfirmation(receipt.GetProperty("restoreDigest").GetString()!);
        f.CapacityClients.SetRunnerCapacity(trial.Plan.Host, 14, null, null);
        var refusal = await Assert.ThrowsAsync<OperatorAdmissionException>(() =>
            f.Capacity.RestoreAsync(f.Scope, trial.Id, restore, f.StepUp(StepUpActions.RunnerCapacityChange), default));
        Assert.Equal("restore-target-revision-changed", refusal.Code);
        Assert.Equal(14, f.CapacityClients.Find(trial.Plan.Host)!.RunnerDesiredMaxParallelism);

        f.AdvertiseCapacity(0.7);
        var replacement = await f.CapacityPermitAsync(f.TrialPlan() with { Target = new(13, null) });
        Assert.Equal(14, replacement.Frozen!.Capacity!.Configured.MaxParallelism);
        var replacementTrial = await f.Capacity.ApplyAsync(f.Scope, replacement.Id, new(replacement.ApprovalDigest),
            f.StepUp(StepUpActions.RunnerCapacityChange), default);
        f.RecordCapacityClaim(replacementTrial, f.Scope.Project);
        Assert.Single(f.Capacity.Find(f.Scope, replacement.Id).Claims);
        Assert.Empty(f.Capacity.Find(f.Scope, trial.Id).Claims);
    }

    [Theory]
    [InlineData(23, 21, 22, "inconclusive")]
    [InlineData(24, 19, 22, "inconclusive")]
    [InlineData(24, 20, 19, "inconclusive")]
    [InlineData(24, 20, 22, "higher-throughput")]
    public void CapacityTrial_requires_full_equal_cycles_and_twenty_publications_in_each_arm(
        int hours, int baselineCount, int trialCount, string expected)
    {
        var started = DateTimeOffset.UnixEpoch.AddDays(2);
        var elapsed = TimeSpan.FromHours(hours);
        var comparison = new CapacityTrialComparison(new(started - elapsed, started, baselineCount, "mixed", "baseline:evidence"),
            new(started, started + elapsed, trialCount, "mixed", "trial:evidence"));
        Assert.Equal(expected, CapacityTrialPolicy.Assess(comparison, "mixed", started, started + elapsed));
    }

    private sealed partial class Fixture
    {
        private V1ReviewExecutorRegistry _capacityRegistry = null!;
        private CapacityTrialEvidence _capacityEvidence = null!;
        private long _capacityGeneration;
        private string _capacityInstance = "capacity-instance-1";
        internal CapacityTrialAdapter? Capacity { get; private set; }
        internal ClientIdentityStore CapacityClients { get; private set; } = null!;
        internal OperatorFamilyDefinition CapacityFamily => OperatorFamilyCatalog.Find(OperatorFamilyCatalog.Capacity)!;

        internal CapacityTrialPlan TrialPlan() => new(Host, "max-parallelism", new(12, null), 10, 14, null,
            Clock.GetUtcNow().AddDays(2), "mixed", 1.5, "fresh-settings-owner-confirmation", null);

        internal async Task<OperatorAdmissionPermit> CapacityPermitAsync(CapacityTrialPlan? plan = null)
        {
            var preview = await PreviewAsync(CapacityFamily, NewRequest(CapacityFamily, capacityArguments: plan));
            Assert.Equal(OperatorAdmissionOutcome.HumanRequired, preview.Decision.Outcome);
            return Assert.IsType<OperatorAdmissionPermit>(preview.Permit);
        }

        internal void SetUpCapacity()
        {
            var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _config);
            settings.SetExecutionSettings(Scope.Project, null, Host, remoteExecutionEnabled: true);
            var index = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config,
                () => [Card with { State = TaskStates.Ready }], timeProvider: Clock);
            _scanner.SetIndexCache(index);
            index.GetSnapshot();
            _capacityRegistry = new V1ReviewExecutorRegistry(Clock);
            _capacityEvidence = new(_config, _capacityRegistry, _projects, settings, _scanner, _gateway);
            ReloadCapacityStore();
            Assert.Equal(Host, CapacityClients.Register(new() { DisplayName = Host }).Id);
            CapacityClients.SetRunnerCapacity(Host, 10, 80, "balanced");
            CapacityClients.RecordRunnerActivity(Host, 0, 8, claimed: false, effectiveMaxParallelism: 8);
            RegisterCapacityRunner();
            AdvertiseCapacity(0.6);
            Restart();
        }

        internal void ReloadCapacityStore()
        {
            CapacityClients = new(_config, NullLogger<ClientIdentityStore>.Instance);
            Capacity = new(CapacityClients, Journal, _cases, _authority, _capacityEvidence, _gateway, Clock);
        }

        internal void RecordCapacityClaim(CapacityTrialRecord applied, string project, string lease = "lease-1") =>
            CapacityClients.RecordRunnerActivity(Host, 3, 5, claimed: true, claimProject: project,
                claimTask: Card.TaskKey, claimLease: lease, claimAcquiredAt: applied.StartedAt.UtcDateTime);

        internal void AdvertiseCapacity(double? load, bool restart = false)
        {
            if (restart)
            {
                _capacityInstance = "capacity-instance-2";
                RegisterCapacityRunner();
            }
            var now = Clock.GetUtcNow().UtcDateTime;
            _capacityRegistry.AdvertiseCapabilities(Host, new(Host, _capacityInstance, 2, now, 180, ++_capacityGeneration,
                [new AdvertisedCapabilityDto(CapabilityProtocol.CodingExecutor, "executor")],
                Telemetry: new(now, 45, load * 8, null, null, 2, 8, null, null, null, null, 8, 3,
                    ClaimLoadGate: new("open", load ?? 0, 2, 0, null, 3))));
        }

        private void RegisterCapacityRunner() => _capacityRegistry.Register(Host,
            new(Host, "physical-host", _capacityInstance, "1", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor], BootstrapMaxParallelism: 8));
    }
}
