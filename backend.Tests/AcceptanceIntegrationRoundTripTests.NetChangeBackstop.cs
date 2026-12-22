using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3758 - a Completed card whose delivery develop carries as a verified
/// net-change publication is integrated: the backstop starts no recovery
/// merge after a tip change, and a failed recovery keeps the card Completed.
/// A delivery that develop truly lacks still returns to Human Review.
/// </summary>
public sealed partial class AcceptanceIntegrationRoundTripTests
{
    private (Deps Deps, TaskInfo Card, CountingBuildTestGateRunner Gate) CompletedNetChangeCard(string name)
    {
        var deliverySha = PublishDelivery($"{name}-source.txt", "source\n");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, gateRunner: gate, initialState: TaskStates.Completed);
        var netChange = PublishLaterCommit($"{name}-net.txt", deliverySha);
        PublishLaterCommit($"{name}-later.txt");
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = netChange,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            DeliveryShas = [netChange],
        });
        deps.Scanner.InvalidateCache();
        return (deps, deps.Scanner.FindJob(Slug, _watchPath)!, gate);
    }

    [Fact]
    public void Backstop_CompletedNetChangeCardAfterTipChange_StartsNoRecoveryMerge()
    {
        var (deps, card, gate) = CompletedNetChangeCard("net-backstop");
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.True(AcceptedIntegrationPublishedDeliveryGuard.CarriesNetChangePublication(card, "develop", git));

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);

        Assert.Equal(0, backstop.RunOnce());
        Assert.Equal(0, gate.Invocations);
        var kept = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, kept.State);
        Assert.DoesNotContain(deps.Timeline.ReadAll(kept.FolderPath), item => item.Kind == "lane_changed");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Backstop_DamagedCheckoutDoesNotReopenCompletedCard()
    {
        var delivery = PublishDelivery("damage-delivery.txt", "delivery");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(delivery, gateRunner: gate, initialState: TaskStates.Completed);
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var unpublished = PublishLaterCommit("unpublished-damage.txt");
        // Remove the published ref from origin before damaging the local tip.
        RunGit(_repo, "push", "--force", "origin", $"{delivery}:develop");
        var file = Path.Combine(_repo, ".git", "objects", unpublished[..2], unpublished[2..]);
        File.Delete(file);
        File.WriteAllBytes(file, []);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git);
        Assert.True(AcceptedIntegrationPublishedDeliveryGuard.KeepCompleted(
            deps.Scanner.FindJob(Slug, _watchPath)!, "develop",
            AcceptedIntegrationFailureCodes.ServerCheckoutDamaged, git, null, NullLogger.Instance));
        Assert.Equal(0, backstop.RunOnce());
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Backstop_RestoresOriginalAcceptanceOfCheckoutIncidentCard()
    {
        const string project = "Coding Agent Runner";
        var delivery = PublishDelivery("incident-delivery.txt", "accepted");
        RunGit(_repo, "push", "origin", $"{delivery}:develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(delivery, gateRunner: gate, writeReviewSubject: false);
        deps.Configuration["WatchPaths:0:Name"] = project;
        deps.Settings.SetIntegrationBranch(project, "develop");
        deps.Scanner.InvalidateCache();
        var job = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(project, job.ProjectName);
        var acceptedAt = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        deps.Timeline.Append(job.FolderPath, new TimelineEvent
        {
            Ts = acceptedAt, Kind = TimelineEventKinds.LaneChanged, Actor = "human:owner",
            Details = new() { ["from"] = TaskStates.HumanReview, ["to"] = TaskStates.Completed }
        });
        deps.Timeline.Append(job.FolderPath, new TimelineEvent
        {
            Ts = new DateTime(2026, 12, 22, 12, 34, 0, DateTimeKind.Utc),
            Kind = TimelineEventKinds.LaneChanged, Actor = TimelineActors.System,
            Details = new()
            {
                ["from"] = TaskStates.Completed, ["to"] = TaskStates.HumanReview,
                [LaneChangeCauses.DetailKey] = LaneChangeCauses.AcceptanceIntegrationFailed,
                ["reason"] = "Integration branch 'main' diverged from origin. The integration lane still carries unpublished commits: a645c0e."
            }
        });
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var states = new TaskStateMachine(deps.Scanner, NullLogger<TaskStateMachine>.Instance,
            timeline: deps.Timeline, mutations: deps.Mutations, integrationStatus: deps.Integration);
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, VerifyingRunner(deps, gate), deps.Integration,
            deps.Mutations, deps.Configuration, NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions, deps.Timeline, deps.Pipeline, git: git, states: states);
        Assert.Equal(0, backstop.RunOnce());
        var restored = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, restored.State);
        Assert.Equal("human:owner", restored.CompletionClaim?.Actor);
        Assert.Equal(acceptedAt, restored.CompletionClaim?.RecordedAtUtc);
        Assert.Equal(delivery, restored.CompletionClaim?.ResultSha);
        Assert.Contains(deps.Timeline.ReadAll(restored.FolderPath), item =>
            item.Details?.GetValueOrDefault(LaneChangeCauses.DetailQualifierKey) == "server-checkout-damage-repair-2026-12-22");
        Assert.Equal(0, backstop.RunOnce());
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public void Guard_FailedRecoveryForNetChangeCard_KeepsCompleted()
    {
        var (deps, card, _) = CompletedNetChangeCard("net-guard");
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);

        Assert.True(AcceptedIntegrationPublishedDeliveryGuard.KeepCompleted(
            card, "develop", AcceptedIntegrationFailureCodes.StaleAttempt, git, null, NullLogger.Instance,
            recoveryMerge: true));
    }

    [Fact]
    public void Guard_CompletedCardWithTrulyMissingDelivery_DoesNotKeepCompleted()
    {
        var deliverySha = PublishDelivery("missing-delivery.txt", "never published\n");
        var deps = Build(deliverySha, initialState: TaskStates.Completed);
        PublishLaterCommit("missing-later.txt");
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);

        Assert.False(AcceptedIntegrationPublishedDeliveryGuard.CarriesNetChangePublication(card, "develop", git));
        Assert.False(AcceptedIntegrationPublishedDeliveryGuard.KeepCompleted(
            card, "develop", AcceptedIntegrationFailureCodes.StaleAttempt, git, null, NullLogger.Instance,
            recoveryMerge: true));
    }
}
