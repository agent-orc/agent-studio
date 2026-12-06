using AgentStudio.OrchestrationDecisions;
using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

/// <summary>H9 (AGT-4405, D4 A): resumable drain and removal of one coding role.</summary>
public sealed class CodingRoleRemovalTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] Coding = [CapabilityProtocol.CodingExecutor];

    [Fact]
    public void Policy_requires_a_settled_drain_for_graceful_and_fences_for_emergency()
    {
        var busy = new CodingRoleRemovalFacts(1, 0, 0);
        var unknown = new CodingRoleRemovalFacts(0, 1, 0);
        var unsettled = new CodingRoleRemovalFacts(0, 0, 1);
        var settled = new CodingRoleRemovalFacts(0, 0, 0);

        Assert.Equal("coding-role-drain-required",
            CodingRoleRemovalPolicy.DecideRevocation(null, CodingRoleRemovalModes.Graceful, settled).Code);
        foreach (var facts in new[] { busy, unknown, unsettled })
            Assert.Equal("coding-role-not-settled", CodingRoleRemovalPolicy.DecideRevocation(
                CodingRoleRemovalStates.Draining, CodingRoleRemovalModes.Graceful, facts).Code);
        Assert.Equal(CodingRoleRevocationAction.Revoke, CodingRoleRemovalPolicy.DecideRevocation(
            CodingRoleRemovalStates.Draining, CodingRoleRemovalModes.Graceful, settled).Action);
        Assert.Equal(CodingRoleRevocationAction.FenceAndRevoke, CodingRoleRemovalPolicy.DecideRevocation(
            null, CodingRoleRemovalModes.Emergency, busy).Action);
        Assert.Equal(CodingRoleRevocationAction.AlreadyRevoked, CodingRoleRemovalPolicy.DecideRevocation(
            CodingRoleRemovalStates.CleanupPending, CodingRoleRemovalModes.Emergency, busy).Action);
        Assert.False(CodingRoleRemovalPolicy.DrainDeadlinePassed(Start.UtcDateTime.AddMinutes(30), Start.UtcDateTime));
        Assert.True(CodingRoleRemovalPolicy.DrainDeadlinePassed(Start.UtcDateTime, Start.UtcDateTime));
    }

    [Fact]
    public void Policy_keeps_cleanup_pending_until_every_receipt_is_terminal()
    {
        const string pending = CodingRoleRemovalStates.CleanupPending;
        Assert.Equal("coding-role-not-revoked", CodingRoleRemovalPolicy.ValidateReceipt(
            CodingRoleRemovalStates.Draining, CodingRoleRemovalReceiptKinds.ProviderSignOut,
            CodingRoleRemovalReceiptOutcomes.Recorded, null, 0)?.Code);
        Assert.Equal("host-deletion-required", CodingRoleRemovalPolicy.ValidateReceipt(
            pending, CodingRoleRemovalReceiptKinds.HostFileDeletion,
            CodingRoleRemovalReceiptOutcomes.NotApplicable, null, 0)?.Code);
        Assert.Equal("attempt-credentials-outstanding", CodingRoleRemovalPolicy.ValidateReceipt(
            pending, CodingRoleRemovalReceiptKinds.UpstreamCredential,
            CodingRoleRemovalReceiptOutcomes.Recorded, null, 2)?.Code);
        Assert.Equal("invalid-receipt-kind", CodingRoleRemovalPolicy.ValidateReceipt(
            pending, CodingRoleRemovalReceiptKinds.TaskServerRevocation,
            CodingRoleRemovalReceiptOutcomes.Recorded, null, 0)?.Code);
        Assert.Equal("receipt-already-recorded", CodingRoleRemovalPolicy.ValidateReceipt(
            pending, CodingRoleRemovalReceiptKinds.ProviderSignOut,
            CodingRoleRemovalReceiptOutcomes.Unreachable, CodingRoleRemovalReceiptOutcomes.Recorded, 0)?.Code);
        Assert.Null(CodingRoleRemovalPolicy.ValidateReceipt(
            pending, CodingRoleRemovalReceiptKinds.HostFileDeletion,
            CodingRoleRemovalReceiptOutcomes.Recorded, CodingRoleRemovalReceiptOutcomes.Unreachable, 0));

        var outcomes = new Dictionary<string, string>
        {
            [CodingRoleRemovalReceiptKinds.UpstreamCredential] = CodingRoleRemovalReceiptOutcomes.NotApplicable,
            [CodingRoleRemovalReceiptKinds.ProviderSignOut] = CodingRoleRemovalReceiptOutcomes.Recorded,
            [CodingRoleRemovalReceiptKinds.HostFileDeletion] = CodingRoleRemovalReceiptOutcomes.Unreachable,
        };
        Assert.Equal(pending, CodingRoleRemovalPolicy.StateAfterReceipts(outcomes));
        outcomes[CodingRoleRemovalReceiptKinds.HostFileDeletion] = CodingRoleRemovalReceiptOutcomes.Recorded;
        Assert.Equal(CodingRoleRemovalStates.Completed, CodingRoleRemovalPolicy.StateAfterReceipts(outcomes));
    }

    [Fact]
    public async Task Graceful_removal_waits_for_settled_attempts_and_preserves_the_review_sibling()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        await SeedTasksAsync(store, 2);
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(store, clock.GetUtcNow().UtcDateTime);
        await EnrolAsync(store, clock, owner);
        await CreatePrincipalsAsync(store, clock, owner);
        await RegisterAndAdvertiseAsync(store, clock, "coding-b", "b-1", "host-b");
        var live = await ClaimAsync(store, "coding-b", "b-1");
        Assert.Equal("claimed", live.Status);
        var session = await owner.VerifyAsync(store, clock);

        var notDrained = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.RevokeCodingRoleAsync(
            "host-b", new RevokeCodingRoleRequest(CodingRoleRemovalModes.Graceful, "retire"), "admin", default, session));
        Assert.Equal("coding-role-drain-required", notDrained.Code);

        // A delegated management principal may drain; a repeat returns the same operation.
        var drainAt = clock.GetUtcNow().UtcDateTime;
        var drain = await store.StartCodingRoleDrainAsync("host-b", new StartCodingRoleDrainRequest("move coding"), "ops", default);
        var repeat = await store.StartCodingRoleDrainAsync("host-b", new StartCodingRoleDrainRequest("again", 10), "ops", default);
        Assert.Equal(drain.OperationId, repeat.OperationId);
        Assert.Equal(drain.DrainDeadlineAt, repeat.DrainDeadlineAt);
        Assert.Equal(CodingRoleRemovalStates.Draining, drain.State);
        Assert.Equal(drainAt.AddMinutes(30), drain.DrainDeadlineAt);
        Assert.Equal(1, drain.LiveAttempts);

        var refused = await ClaimAsync(store, "coding-b", "b-1");
        Assert.Null(refused.Lease);
        Assert.Equal(HostAdmissionReasons.CodingRoleDraining, refused.PlacementReason);

        var waiting = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.RevokeCodingRoleAsync(
            "host-b", new RevokeCodingRoleRequest(CodingRoleRemovalModes.Graceful, "retire"), "admin", default, session));
        Assert.Equal("coding-role-not-settled", waiting.Code);
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.True((await store.GetCodingRoleRemovalAsync("host-b", default))!.DrainDeadlinePassed);
        Assert.Equal(CodingRoleRemovalStates.Draining, (await store.GetCodingRoleRemovalAsync("host-b", default))!.State);

        // Renewal and reporting continue during the drain: the live run settles normally.
        await store.CompleteRunAsync(live.Run!.RunId, new CompleteRunRequest(
            "coding-b", "b-1", live.Lease!.LeaseId, live.Lease.Fence, "blocked", "Settled.",
            IdempotencyKey: $"completion:{live.Run.RunId}", Sequence: 1), "coding-b", default);
        var before = Assert.Single(await store.ListHostEnrolmentsAsync(default));

        var revoked = await store.RevokeCodingRoleAsync(
            "host-b", new RevokeCodingRoleRequest(CodingRoleRemovalModes.Graceful, "retire"), "admin", default, session);
        Assert.Equal(CodingRoleRemovalStates.CleanupPending, revoked.State);
        Assert.Empty(revoked.FencedRuns);
        Assert.Equal(CodingRoleRemovalReceiptOutcomes.Recorded,
            revoked.Receipts.Single(r => r.Kind == CodingRoleRemovalReceiptKinds.TaskServerRevocation).Outcome);
        Assert.All(CodingRoleRemovalReceiptKinds.Cleanup, kind => Assert.Equal(CodingRoleRemovalReceiptOutcomes.Pending,
            revoked.Receipts.Single(r => r.Kind == kind).Outcome));

        var after = Assert.Single(await store.ListHostEnrolmentsAsync(default));
        Assert.Equal(before.Generation + 1, after.Generation);
        Assert.Equal([new HostRolePrincipalDto(HostRoles.Review, "review-b")], after.Roles);
        Assert.Equal(before.Envelope with { CodingSlots = 0 }, after.Envelope);
        var principals = await store.ListPrincipalsAsync(default);
        Assert.NotNull(principals.Single(p => p.PrincipalId == "runner:coding-b").RevokedAt);
        Assert.Null(principals.Single(p => p.PrincipalId == "runner:review-b").RevokedAt);

        // Retry after the revoke is a no-op.
        var retried = await store.RevokeCodingRoleAsync(
            "host-b", new RevokeCodingRoleRequest(CodingRoleRemovalModes.Emergency, "retry"), "admin", default, session);
        Assert.Equal(revoked.RevokedAt, retried.RevokedAt);
        Assert.Equal(CodingRoleRemovalModes.Graceful, retried.Mode);
        Assert.Equal(after.Generation, Assert.Single(await store.ListHostEnrolmentsAsync(default)).Generation);
        Assert.Equal(HostAdmissionReasons.CodingRoleRemoved, (await ClaimAsync(store, "coding-b", "b-1")).PlacementReason);

        // Unreachable host: cleanup stays pending until the host confirms deletion.
        await Receipt(store, session, CodingRoleRemovalReceiptKinds.UpstreamCredential, CodingRoleRemovalReceiptOutcomes.NotApplicable);
        await Receipt(store, session, CodingRoleRemovalReceiptKinds.ProviderSignOut, CodingRoleRemovalReceiptOutcomes.Recorded);
        var offline = await Receipt(store, session, CodingRoleRemovalReceiptKinds.HostFileDeletion,
            CodingRoleRemovalReceiptOutcomes.Unreachable);
        Assert.Equal(CodingRoleRemovalStates.CleanupPending, offline.State);
        var done = await Receipt(store, session, CodingRoleRemovalReceiptKinds.HostFileDeletion,
            CodingRoleRemovalReceiptOutcomes.Recorded);
        Assert.Equal(CodingRoleRemovalStates.Completed, done.State);
        Assert.NotNull(done.CompletedAt);
        Assert.Equal(done.CompletedAt, (await Receipt(store, session, CodingRoleRemovalReceiptKinds.HostFileDeletion,
            CodingRoleRemovalReceiptOutcomes.Recorded)).CompletedAt);
        Assert.Equal("receipt-already-recorded", (await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            Receipt(store, session, CodingRoleRemovalReceiptKinds.ProviderSignOut,
                CodingRoleRemovalReceiptOutcomes.Unreachable))).Code);

        // The removed identity never returns; the tombstone survives a restart.
        var reenrol = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            EnrolAsync(store, clock, owner, after.Generation));
        Assert.Equal("coding-role-removed", reenrol.Code);
        var restarted = Store(temp.Path, clock);
        await restarted.InitializeAsync();
        var tombstone = (await restarted.GetCodingRoleRemovalAsync("host-b", default))!;
        Assert.Equal(CodingRoleRemovalStates.Completed, tombstone.State);
        Assert.Equal(drain.OperationId, tombstone.OperationId);
    }

    [Fact]
    public async Task Emergency_revoke_fences_live_attempts_immediately()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var project = await SeedTasksAsync(store, 1);
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(store, clock.GetUtcNow().UtcDateTime);
        await EnrolAsync(store, clock, owner);
        await CreatePrincipalsAsync(store, clock, owner);
        await RegisterAndAdvertiseAsync(store, clock, "coding-b", "b-1", "host-b");
        var live = await ClaimAsync(store, "coding-b", "b-1");
        Assert.Equal("claimed", live.Status);
        var session = await owner.VerifyAsync(store, clock);

        var revoked = await store.RevokeCodingRoleAsync(
            "host-b", new RevokeCodingRoleRequest(CodingRoleRemovalModes.Emergency, "host lost"), "admin", default, session);

        Assert.Equal(CodingRoleRemovalModes.Emergency, revoked.Mode);
        Assert.Equal(CodingRoleRemovalStates.CleanupPending, revoked.State);
        Assert.Equal([live.Run!.RunId], revoked.FencedRuns);
        Assert.Equal(0, revoked.LiveAttempts);
        Assert.Equal("2-ready", (await store.GetTaskAsync(project.ProjectId, live.Task!.TaskId, default))!.State);
        await Assert.ThrowsAnyAsync<Exception>(() => store.CompleteRunAsync(live.Run.RunId, new CompleteRunRequest(
            "coding-b", "b-1", live.Lease!.LeaseId, live.Lease.Fence, "blocked", "Late.",
            IdempotencyKey: $"completion:{live.Run.RunId}", Sequence: 1), "coding-b", default));
        Assert.NotNull((await store.ListPrincipalsAsync(default)).Single(p => p.PrincipalId == "runner:coding-b").RevokedAt);
        Assert.Null((await store.ListPrincipalsAsync(default)).Single(p => p.PrincipalId == "runner:review-b").RevokedAt);
    }

    [Fact]
    public async Task Operator_drains_within_delegated_authority_but_cannot_revoke_or_record_cleanup()
    {
        using var temp = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(store, clock.GetUtcNow().UtcDateTime);
        await EnrolAsync(store, clock, owner);
        await CreatePrincipalsAsync(store, clock, owner);
        var ownerSession = await owner.VerifyAsync(store, clock);
        var operatorSession = await OperatorSessionAsync(store, clock, ownerSession);

        var drain = await store.StartCodingRoleDrainAsync("host-b",
            new StartCodingRoleDrainRequest("rebalance", 5), "edge", default, operatorSession);
        Assert.NotEqual("edge", drain.DrainRequestedBy);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(5), drain.DrainDeadlineAt);

        foreach (var mode in new[] { CodingRoleRemovalModes.Graceful, CodingRoleRemovalModes.Emergency })
            Assert.Equal("owner-role-required", (await Assert.ThrowsAsync<StudioAuthorizationException>(() =>
                store.RevokeCodingRoleAsync("host-b", new RevokeCodingRoleRequest(mode, "operator"), "edge", default,
                    operatorSession))).Code);
        await Assert.ThrowsAsync<StudioAuthenticationException>(() => store.RevokeCodingRoleAsync(
            "host-b", new RevokeCodingRoleRequest(CodingRoleRemovalModes.Emergency, "machine"), "ops", default));

        await store.RevokeCodingRoleAsync("host-b",
            new RevokeCodingRoleRequest(CodingRoleRemovalModes.Graceful, "retire"), "admin", default, ownerSession);
        Assert.Equal("owner-role-required", (await Assert.ThrowsAsync<StudioAuthorizationException>(() =>
            store.RecordCodingRoleRemovalReceiptAsync("host-b", new RecordCodingRoleRemovalReceiptRequest(
                CodingRoleRemovalReceiptKinds.HostFileDeletion, CodingRoleRemovalReceiptOutcomes.Recorded),
                "edge", default, operatorSession))).Code);
        Assert.Null((await store.ListPrincipalsAsync(default)).Single(p => p.PrincipalId == "runner:review-b").RevokedAt);
    }

    private static Task<CodingRoleRemovalDto> Receipt(TaskServerStore store, string session, string kind, string outcome)
        => store.RecordCodingRoleRemovalReceiptAsync("host-b",
            new RecordCodingRoleRemovalReceiptRequest(kind, outcome, "adapter receipt"), "admin", default, session);

    private static async Task<HostEnrolmentDto> EnrolAsync(TaskServerStore store, ManualTimeProvider clock,
        StudioFactorTestHelper.OwnerStepUp owner, long expectedGeneration = 0)
        => await store.EnrolHostAsync("host-b",
            new EnrolHostRequest("linux",
                [
                    new HostRolePrincipalDto(HostRoles.Coding, "coding-b"),
                    new HostRolePrincipalDto(HostRoles.Review, "review-b"),
                ],
                new HostEnvelopeDto(3, 2, 1), expectedGeneration),
            "admin", default, await owner.VerifyAsync(store, clock));

    private static async Task CreatePrincipalsAsync(TaskServerStore store, ManualTimeProvider clock,
        StudioFactorTestHelper.OwnerStepUp owner)
    {
        await store.CreatePrincipalAsync(
            new CreatePrincipalRequest("runner:coding-b", TaskServerPrincipalKinds.Runner, RunnerId: "coding-b", HostId: "host-b"),
            "admin", default, await owner.VerifyAsync(store, clock));
        await store.CreatePrincipalAsync(
            new CreatePrincipalRequest("runner:review-b", TaskServerPrincipalKinds.Runner,
                [TaskServerScopes.TasksRead, TaskServerScopes.ReviewsClaim, TaskServerScopes.ReviewsWrite], "review-b"),
            "admin", default);
    }

    private static async Task<string> OperatorSessionAsync(TaskServerStore store, ManualTimeProvider clock, string ownerSession)
    {
        var ownerId = (await store.GetStudioAuthStatusAsync(ownerSession, default)).User!.UserId;
        await store.CreateStudioUserAsync(
            new StudioCreateUserRequest("alex", "operator password 1", StudioUserRoles.Operator), ownerId, default);
        var login = await store.LoginStudioAsync(new StudioLoginRequest("alex", "operator password 1"), default);
        await store.ChangeStudioPasswordAsync(login.SessionToken,
            new StudioChangePasswordRequest("operator password 1", "operator password 2"), default);
        var secret = await store.BeginStudioTotpAsync(login.SessionToken, default);
        await store.ConfirmStudioTotpAsync(login.SessionToken,
            SecondFactorCodes.CurrentTotp(secret, clock.GetUtcNow().UtcDateTime), default);
        return login.SessionToken;
    }

    private static Task<ClaimResponse> ClaimAsync(TaskServerStore store, string runner, string instance)
        => store.ClaimAsync(new ClaimRequest(runner, instance, RequiredCapabilities: Coding), runner, default);

    private static TaskServerStore Store(string path, TimeProvider clock)
        => new(Options.Create(new TaskServerOptions { DataDirectory = path }), clock);

    private static async Task<ProjectDto> SeedTasksAsync(TaskServerStore store, int count)
    {
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Project", "CRR"), "test", default);
        for (var index = 0; index < count; index++)
            await store.CreateTaskAsync(project.ProjectId,
                new CreateTaskRequest($"Task {index + 1}", "Do the work", "2-ready"), "test", default);
        return project;
    }

    private static async Task RegisterAndAdvertiseAsync(
        TaskServerStore store, ManualTimeProvider clock, string runner, string instance, string host)
    {
        await store.RegisterRunnerAsync(runner,
            new RegisterRunnerRequest(runner, host, instance, "1.0", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor]),
            runner, default);
        await store.AdvertiseCapabilitiesAsync(
            new CapabilityAdvertisementRequest(runner, instance, CapabilityProtocol.CurrentSchemaVersion,
                clock.GetUtcNow().UtcDateTime, 300, clock.GetUtcNow().ToUnixTimeSeconds(),
                [new AdvertisedCapabilityDto(CapabilityProtocol.CodingExecutor, "executor")]),
            runner, default);
    }
}
