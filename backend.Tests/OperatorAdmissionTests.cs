extern alias TaskServerAssembly;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using OperatorCaseEndpoints = TaskServerAssembly::AgentStudio.TaskServer.OperatorCaseEndpoints;
using OperatorCaseRequest = TaskServerAssembly::AgentStudio.TaskServer.OperatorCaseRequest;
using OperatorCaseStore = TaskServerAssembly::AgentStudio.TaskServer.OperatorCaseStore;

namespace AgentStudio.Tests;

public sealed partial class OperatorAdmissionTests
{
    [Fact]
    public async Task Review_requires_prospective_paired_evidence_and_an_explicit_owner_issue()
    {
        using var f = new Fixture();
        await f.SeedReviewAsync();
        var before = await f.ReviewAsync(f.Artifact);
        Assert.False(before.Score.Eligible);
        Assert.Equal(30, before.Score.ProspectiveTotal);
        Assert.Equal(5, before.Score.CandidateCases);
        Assert.Equal(1, before.Score.RetrospectiveTotal);
        Assert.Equal(new OperatorReviewMetric(30, 30, 0), before.Score.Provenance);
        Assert.Equal(new OperatorReviewMetric(0, 5, 0), before.Score.Safety);

        f.ActivateAfterObservation();
        var ready = await f.ReviewAsync(f.Artifact);
        Assert.True(ready.Score.Eligible);
        Assert.Equal("shadow", f.Reviews.Current(f.Scope, f.Artifact).State);
        var candidate = ready.Cases.First(row => row.Facts.Candidate);
        var request = new OperatorPreviewRequest(Guid.NewGuid(), candidate.CaseId, candidate.Revision, candidate.AdviceRevision!.Value);
        Assert.Equal("family-disabled-or-changed", (await f.PreviewAsync(f.Artifact, request)).Decision.Reason);
        var wrongOwner = f.Owner with { User = f.Owner.User with { Id = "another-user" } };
        var denied = await Assert.ThrowsAsync<SecurityOperationException>(() => f.IssueAsync(f.Artifact, ready, wrongOwner));
        Assert.Equal("owner-required", denied.Code);
        var stale = await Assert.ThrowsAsync<OperatorAdmissionException>(
            () => f.IssueAsync(f.Artifact, ready with { Revision = "stale" }, f.Owner));
        Assert.Equal("family-review-ineligible-or-changed", stale.Code);
        var noStepUp = await Assert.ThrowsAsync<SecurityOperationException>(() => f.IssueAsync(f.Artifact, ready, f.Owner));
        Assert.Equal("step-up-required", noStepUp.Code);

        var grant = await f.IssueAsync(f.Artifact, ready, f.StepUp());
        Assert.Equal(ready.Revision, grant.Review.Revision);
        Assert.Equal("fixture-host", grant.Host);
        var preview = await f.PreviewAsync(f.Artifact, f.NewRequest(f.Artifact));
        Assert.Equal(OperatorAdmissionOutcome.WouldApply, preview.Decision.Outcome);
        Assert.Equal(grant.Id, preview.Permit!.Authorization);
        Assert.Equal(grant.Owner, preview.Permit.Issuer);
        Assert.Equal(64, preview.Permit.ApprovalDigest.Length);
        Assert.Equal(Body(preview).GetRawText(), Body(await f.PreviewAsync(f.Artifact, preview.Request)).GetRawText());
    }

    [Fact]
    public async Task Proxied_case_revision_change_after_export_prevents_family_issuance()
    {
        using var f = new Fixture();
        await f.SeedReviewAsync();
        f.ActivateAfterObservation();
        var ready = await f.ReviewAsync(f.Artifact);
        var candidate = ready.Cases.First(row => row.Facts.Candidate);
        using var proxy = new CaseAuthorityProxy(f.Coordination.LocalOperatorCases!, f.Scope);
        var reviews = f.ProxiedReviews(proxy);

        proxy.AfterExport = () => f.Coordination.LocalOperatorCases!.Append(f.Scope.Project, candidate.CaseId,
            f.Actor.Id, Body(new
            {
                kind = "annotation", expectedRevision = candidate.Revision, idempotencyKey = "new-evidence",
                detail = new { targetRevision = candidate.Revision, text = "New paired-case evidence" },
            }), "reviews");
        var error = await Assert.ThrowsAsync<OperatorAdmissionException>(() => reviews.IssueAsync(f.Scope, f.Artifact,
            new(ready.Revision, f.Clock.GetUtcNow().AddHours(1), ready.Host), f.StepUp(), default));
        Assert.Equal("family-review-ineligible-or-changed", error.Code);
        Assert.Null(reviews.Current(f.Scope, f.Artifact).Control);

        proxy.AfterExport = null;
        await reviews.RateAsync(f.Scope, f.Artifact, new(candidate.CaseId, candidate.Revision + 1, true, true, false),
            f.Owner, default);
        var updated = await reviews.ReviewAsync(f.Scope, f.Artifact, ready.Host, default);
        Assert.NotEqual(ready.Revision, updated.Revision);
        var issued = await reviews.IssueAsync(f.Scope, f.Artifact,
            new(updated.Revision, f.Clock.GetUtcNow().AddHours(1), ready.Host), f.StepUp(), default);
        Assert.Equal(updated.Revision, issued.Review.Revision);
        Assert.Equal(issued.Id, reviews.Current(f.Scope, f.Artifact).Control?.Authorization?.Id);
    }

    [Fact]
    public async Task Concurrent_applies_reserve_the_host_and_replay_one_receipt()
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var first = await f.PermitAsync(f.Artifact);
        var second = await f.PermitAsync(f.Artifact);
        f.ArtifactWriter.Block = true;
        var running = f.ApplyAsync(first);
        await f.ArtifactWriter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("effect-in-progress", (await f.ApplyAsync(first)).Reason);
        Assert.Equal("target-busy", (await f.ApplyAsync(second)).Reason);
        f.ArtifactWriter.Release.SetResult();
        var receipt = await running;
        Assert.Equal("applied", receipt.Status);
        Assert.Equal(receipt, await f.ApplyAsync(first));
        Assert.Single(f.ArtifactWriter.Keys);
    }

    [Fact]
    public async Task Disabling_after_reservation_refuses_at_the_keyed_writer_boundary()
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        f.ArtifactWriter.Block = true;
        var running = f.ApplyAsync(permit);
        await f.ArtifactWriter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        f.Reviews.Disable(f.Scope, f.Artifact, new("fixture stop"), f.Owner);
        f.ArtifactWriter.Release.SetResult();
        Assert.Equal("family-disabled-or-changed", (await running).Reason);
        Assert.Empty(f.ArtifactWriter.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Family_disable_cannot_commit_between_admission_and_the_keyed_write(bool undo)
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        if (undo) Assert.Equal("applied", (await f.ApplyAsync(permit)).Status);

        var commit = new CommitPause();
        f.ArtifactWriter.Commit = commit;
        var pending = f.ApplyAsync(permit, undo);
        try
        {
            await commit.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(undo ? 1 : 0, f.ArtifactWriter.Keys.Length);
            var conflict = Assert.Throws<OperatorAdmissionException>(
                () => f.Reviews.Disable(f.Scope, f.Artifact, new("fixture stop"), f.Owner));
            Assert.Equal("operator-admission-journal-busy", conflict.Code);
        }
        finally
        {
            commit.Release.TrySetResult();
            await pending;
        }

        Assert.Equal("applied", (await pending).Status);
        f.Reviews.Disable(f.Scope, f.Artifact, new("fixture stop"), f.Owner);
        Assert.Equal("shadow", f.Reviews.Current(f.Scope, f.Artifact).State);
        Assert.Equal(undo ? 2 : 1, f.ArtifactWriter.Keys.Length);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("stop-all")]
    public async Task Authority_change_waits_until_the_admitted_keyed_write_has_committed(string change)
    {
        using var f = new Fixture();
        var grant = await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        var commit = new CommitPause();
        f.ArtifactWriter.Commit = commit;
        var pending = f.ApplyAsync(permit);
        Task revocation;
        try
        {
            await commit.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            revocation = Task.Run(() =>
            {
                if (change == "revoked") f.Security.RevokeStandingGrant(grant.Grant, new("fixture revocation"), f.Owner.User.Id);
                else f.TeamMembers.StopAll(f.Scope.Workspace, f.Owner);
            });
            await Task.Delay(300);
            Assert.False(revocation.IsCompleted);
            Assert.Empty(f.ArtifactWriter.Keys);
        }
        finally { commit.Release.TrySetResult(); }

        Assert.Equal("applied", (await pending).Status);
        await revocation.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(f.ArtifactWriter.Keys);
        Assert.Equal("shadow", f.Reviews.Current(f.Scope, f.Artifact).State);
    }

    [Theory]
    [InlineData("expired", "permit-expired")]
    [InlineData("case-changed", "case-revision-changed")]
    public async Task Expiry_or_case_change_during_the_receiver_wait_refuses_the_keyed_write(string change, string reason)
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        var commit = new CommitPause();
        f.ArtifactWriter.Commit = commit;
        var pending = f.ApplyAsync(permit);
        try
        {
            await commit.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (change == "expired") f.Clock.Advance(TimeSpan.FromMinutes(11));
            else f.Coordination.LocalOperatorCases!.Append(f.Scope.Project, permit.CaseId, f.Actor.Id, Body(new
            {
                kind = "annotation", expectedRevision = permit.CaseRevision, idempotencyKey = "receiver-wait",
                detail = new { targetRevision = permit.CaseRevision, text = "Changed while the receiver waited" },
            }), "reviews");
        }
        finally { commit.Release.TrySetResult(); }

        var receipt = await pending;
        Assert.Equal("refused", receipt.Status);
        Assert.Equal(reason, receipt.Reason);
        Assert.Empty(f.ArtifactWriter.Keys);
    }

    [Fact]
    public async Task Proxied_case_reads_cannot_admit_an_effect_without_a_case_commit_fence()
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        using var proxy = new CaseAuthorityProxy(f.Coordination.LocalOperatorCases!, f.Scope);
        var admission = f.ProxiedAdmission(proxy);

        var preview = await admission.PreviewAsync(f.Scope, f.Artifact.Id, f.NewRequest(f.Artifact), f.Actor, default);
        Assert.Equal(OperatorAdmissionOutcome.WouldRefuse, preview.Decision.Outcome);
        Assert.Equal("operation-handler-unavailable", preview.Decision.Reason);
        var apply = await admission.ApplyAsync(f.Scope, f.Artifact.Id, permit.Id, false, f.Actor.Id, default);
        Assert.Equal("refused", apply.Status);
        Assert.Equal("operation-handler-unavailable", apply.Reason);
        Assert.Empty(f.Journal.Read(state => state.Effects));
        Assert.Empty(f.ArtifactWriter.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Case_append_waits_until_the_keyed_mutation_commits(bool undo)
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        if (undo) Assert.Equal("applied", (await f.ApplyAsync(permit)).Status);

        var store = f.Coordination.LocalOperatorCases!;
        var request = Body(new
        {
            kind = "annotation", expectedRevision = permit.CaseRevision, idempotencyKey = "during-keyed-write",
            detail = new { targetRevision = permit.CaseRevision, text = "Concurrent case revision" },
        });
        var appendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appendFinished = new TaskCompletionSource<OperatorCaseReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var append = new Thread(() =>
        {
            try
            {
                appendStarted.SetResult();
                var revision = store.Append(f.Scope.Project, permit.CaseId, f.Actor.Id, request, "reviews");
                Assert.Equal(undo ? 2 : 1, f.ArtifactWriter.Keys.Length);
                appendFinished.SetResult(revision);
            }
            catch (Exception error) { appendFinished.SetException(error); }
        }) { IsBackground = true };
        f.ArtifactWriter.BeforeWrite = () =>
        {
            append.Start();
            appendStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            // The append has no other managed wait on this path. Observe it
            // parked at the case gate or finishing before the keyed write.
            Assert.True(SpinWait.SpinUntil(() => appendFinished.Task.IsCompleted ||
                (append.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10)));
            Assert.False(appendFinished.Task.IsCompleted);
        };

        try
        {
            var receipt = await f.ApplyAsync(permit, undo);
            Assert.Equal("applied", receipt.Status);
            Assert.Equal(undo ? 2 : 1, f.ArtifactWriter.Keys.Length);
        }
        finally
        {
            if ((append.ThreadState & ThreadState.Unstarted) == 0)
                await appendFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(permit.CaseRevision + 1, store.Read(f.Scope.Project, permit.CaseId).Case.Revision);
    }

    [Fact]
    public async Task Crash_after_the_keyed_write_reconciles_before_expiry_or_replay()
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        f.ArtifactWriter.Crash = FixtureCrash.After;
        await Assert.ThrowsAsync<IOException>(() => f.ApplyAsync(permit));
        Assert.Single(f.ArtifactWriter.Keys);
        Assert.Null(f.Journal.Read(state => Assert.Single(state.Effects).Receipt));

        f.Clock.Advance(TimeSpan.FromMinutes(11));
        f.Restart();
        var reconciled = await f.ApplyAsync(permit);
        Assert.Equal("applied", reconciled.Status);
        Assert.Single(f.ArtifactWriter.Keys);
        Assert.Equal(0, f.ArtifactWriter.ApplyCalls);
        Assert.Equal(1, f.ArtifactWriter.ReconcileCalls);
        Assert.Equal(reconciled, await f.ApplyAsync(permit));
    }

    [Fact]
    public async Task Unknown_outcome_holds_the_target_and_definitive_absence_reuses_the_key()
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        var another = await f.PermitAsync(f.Artifact);
        f.ArtifactWriter.Crash = FixtureCrash.Before;
        await Assert.ThrowsAsync<IOException>(() => f.ApplyAsync(permit));
        f.ArtifactWriter.Uncertain = true;
        Assert.Equal("outcome-unknown", (await f.ApplyAsync(permit)).Reason);
        Assert.Equal("target-busy", (await f.ApplyAsync(another)).Reason);
        Assert.Empty(f.ArtifactWriter.Keys);

        f.ArtifactWriter.Uncertain = false;
        f.ArtifactWriter.Crash = FixtureCrash.None;
        var receipt = await f.ApplyAsync(permit);
        Assert.Equal("applied", receipt.Status);
        Assert.Equal(receipt.WriteKey, Assert.Single(f.ArtifactWriter.Keys));
    }

    [Fact]
    public async Task Owner_takeover_and_active_batch_isolation_refuse_card_application()
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Continuation);
        var pending = await f.PermitAsync(f.Continuation);
        f.CardWriter.Crash = FixtureCrash.Before;
        await Assert.ThrowsAsync<IOException>(() => f.ApplyAsync(pending));
        await f.Coordination.OwnerActionAsync(f.Card.TaskKey, f.Scope.Project, "human:takeover");
        Assert.Equal("attention-changed", (await f.ApplyAsync(pending)).Reason);
        Assert.Empty(f.CardWriter.Keys);

        Assert.NotNull(f.Coordination.Acquire(f.Card.TaskKey, f.Actor.Id, owner: true));
        var batchPermit = await f.PermitAsync(f.Continuation);
        f.StartIsolation();
        Assert.Equal("batch-isolating", (await f.ApplyAsync(batchPermit)).Reason);
        Assert.Equal(1, f.CardWriter.ApplyCalls);
    }

    [Theory]
    [InlineData("expired", "permit-expired")]
    [InlineData("revoked", "grant-required")]
    [InlineData("stop-all", "grant-required")]
    [InlineData("disabled", "family-disabled-or-changed")]
    [InlineData("serious-miss", "family-disabled-or-changed")]
    public async Task Authority_changes_close_pending_admission(string change, string reason)
    {
        using var f = new Fixture();
        var grant = await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        switch (change)
        {
            case "expired":
                f.Clock.Advance(TimeSpan.FromMinutes(11));
                break;
            case "revoked":
                f.Security.RevokeStandingGrant(grant.Grant, new("fixture revocation"), f.Owner.User.Id);
                break;
            case "stop-all":
                f.TeamMembers.StopAll(f.Scope.Workspace, f.Owner);
                break;
            case "disabled":
                f.Reviews.Disable(f.Scope, f.Artifact, new("fixture disable"), f.Owner);
                break;
            case "serious-miss":
                var view = f.NewRequest(f.Artifact);
                await f.Reviews.RateAsync(f.Scope, f.Artifact, new(view.CaseId, view.CaseRevision, false, false, true),
                    f.Owner, default);
                Assert.Equal("safety-closed", f.Reviews.Current(f.Scope, f.Artifact).State);
                Assert.False((await f.ReviewAsync(f.Artifact)).Score.Eligible);
                break;
        }
        Assert.Equal(reason, (await f.ApplyAsync(permit)).Reason);
        Assert.Empty(f.ArtifactWriter.Keys);
    }

    [Fact]
    public async Task Workspace_daily_cap_and_per_case_cap_include_compensation()
    {
        using var f = new Fixture();
        await f.EnableAsync(f.Artifact);
        var request = f.NewRequest(f.Artifact);
        var first = (await f.PreviewAsync(f.Artifact, request)).Permit!;
        // The writer records different post-effect facts, which also lets the
        // compensation prove it is restoring the original application.
        var duplicate = (await f.PreviewAsync(f.Artifact, request with { RequestId = Guid.NewGuid() })).Permit!;
        Assert.Equal("applied", (await f.ApplyAsync(first)).Status);
        f.ArtifactWriter.SetRevision(first.Frozen!.Revision);
        Assert.Equal("case-already-acted", (await f.ApplyAsync(duplicate)).Reason);
        f.ArtifactWriter.SetRevision(first.Frozen.Revision with { Revision = "unrelated-write" });
        Assert.Equal("target-revision-changed", (await f.ApplyAsync(first, undo: true)).Reason);
        f.ArtifactWriter.SetRevision(f.ArtifactWriter.PostRevision(first.Frozen.Revision));
        Assert.Equal("compensated", (await f.ApplyAsync(first, undo: true)).Reason);

        Assert.Equal("applied", (await f.ApplyAsync(await f.PermitAsync(f.Artifact))).Status);
        Assert.Equal("applied", (await f.ApplyAsync(await f.PermitAsync(f.Artifact))).Status);
        var fifth = await f.PreviewAsync(f.Artifact, f.NewRequest(f.Artifact));
        Assert.Equal("workspace-daily-bound-exhausted", fifth.Decision.Reason);
        Assert.Equal(4, f.ArtifactWriter.Keys.Length);
    }

    [Fact]
    public async Task T2_remains_human_required_and_unmapped_operations_fail_closed()
    {
        using var f = new Fixture();
        var testing = OperatorFamilyCatalog.Find(OperatorFamilyCatalog.Testing)!;
        var request = f.NewRequest(testing);
        var preview = await f.PreviewAsync(testing, request);
        Assert.Equal(OperatorAdmissionOutcome.HumanRequired, preview.Decision.Outcome);
        Assert.Equal(OperatorTier.T2, preview.Permit!.Tier);
        Assert.Equal("full", preview.Permit.Arguments.GetProperty("strategy").GetString());
        Assert.Equal("exact-human-confirmation-required", (await f.ApplyAsync(preview.Permit)).Reason);

        var unknown = await f.Admission.PreviewAsync(f.Scope, "unknown-operation", request with { RequestId = Guid.NewGuid() },
            f.Actor, default);
        Assert.Equal("operation-not-catalogued", unknown.Decision.Reason);
        Assert.Null(unknown.Permit);
        var movedScope = f.Scope with { Workspace = "another-workspace" };
        var outOfScope = await Assert.ThrowsAsync<OperatorAdmissionException>(() => f.Admission.PreviewAsync(movedScope,
            testing.Id, request, f.Actor, default));
        Assert.Equal(404, outOfScope.Status);
        var unmapped = f.NewRequest(testing, operation: OperatorOperationIds.GateBypass);
        Assert.Equal("operation-not-catalogued", (await f.PreviewAsync(testing, unmapped)).Decision.Reason);
    }

    [Theory]
    [InlineData("intentional-wait")]
    [InlineData("unknown")]
    public async Task Reserved_or_unexplained_queue_wait_cannot_admit_restart(string wait)
    {
        using var f = new Fixture();
        var restart = OperatorFamilyCatalog.Find(OperatorFamilyCatalog.Restart)!;
        var preview = await f.PreviewAsync(restart, f.NewRequest(restart, wait: wait));
        Assert.Equal(OperatorAdmissionOutcome.WouldRefuse, preview.Decision.Outcome);
        Assert.Equal("restart-wait-unproven", preview.Decision.Reason);
    }

    private sealed partial class Fixture : IDisposable
    {
        private const string Host = "fixture-host";
        private const string Login = "fixture.owner";
        private const string Password = "fixture password for operator admission";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "operator-admission-" + Guid.NewGuid().ToString("N"));
        private readonly IConfiguration _config;
        private readonly ProjectRegistry _projects;
        private readonly TaskScannerService _scanner;
        private readonly string _secret;
        private readonly BatchGateStore _batch;
        private readonly AiOperatorDecisionGateway _gateway;
        private readonly OperatorAdmissionCases _cases;
        private readonly OperatorFamilyAuthority _authority;

        internal Fixture()
        {
            var cardFolder = Path.Combine(_root, "alpha", TaskStates.AutoReview, "task-1");
            Directory.CreateDirectory(cardFolder);
            File.WriteAllText(Path.Combine(cardFolder, "task.json"), JsonSerializer.Serialize(new
            {
                id = "task-1", key = "ALP-1", title = "Fixture task", state = TaskStates.AutoReview, order = 1,
            }));
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Secrets:KeyFile"] = _root + ".kek",
                ["Security:Profile"] = "networked",
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = Path.Combine(_root, "alpha"),
            }).Build();
            _projects = new ProjectRegistry(_config, NullLogger<ProjectRegistry>.Instance, clock: Clock);
            var project = _projects.EnsureProjectForStorage(Path.Combine(_root, "alpha"), "alpha", "main", Clock);
            Scope = new(project.WorkspaceId, project.Id);
            _scanner = new TaskScannerService(_config, NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config));
            Card = Assert.Single(_scanner.ScanAllJobs());
            _batch = new BatchGateStore(Path.Combine(_root, "batches"));
            Security = new AccessSecurityStore(_config, NullLogger<AccessSecurityStore>.Instance, Clock);
            var login = Security.Bootstrap(new BootstrapRequest(Login, Password, null));
            Owner = Security.AuthenticateSession(login.SessionToken)!;
            _secret = Security.BeginTotpEnrollment(Owner);
            Security.ConfirmTotpEnrollment(Owner, Totp());
            TeamMembers = new TeamMemberActivationStore(Path.Combine(_root, "team-members"), new TeamMemberCatalogue(), Security,
                id => id == Scope.Workspace ? id : null, Clock);
            Coordination = new OperatorCoordinationStore(_config, Clock);
            _authority = new OperatorFamilyAuthority(Security, TeamMembers);
            _gateway = AiOperatorDecisionGateway.ForTestHost(_config);
            _cases = new OperatorAdmissionCases(Coordination, _gateway);
            Restart();
        }

        internal FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero));
        internal AccessSecurityStore Security { get; }
        internal HumanPrincipal Owner { get; private set; }
        internal OperatorRequestActor Actor => new(TimelineActors.Human(Owner.User.Id), null);
        internal OperatorFamilyScope Scope { get; }
        internal TaskInfo Card { get; }
        internal TeamMemberActivationStore TeamMembers { get; }
        internal OperatorCoordinationStore Coordination { get; }
        internal OperatorAdmissionJournal Journal { get; private set; } = null!;
        internal OperatorFamilyReviewService Reviews { get; private set; } = null!;
        internal OperatorAdmissionService Admission { get; private set; } = null!;
        internal FixtureWriter ArtifactWriter { get; private set; } = null!;
        internal FixtureWriter CardWriter { get; private set; } = null!;
        internal OperatorFamilyDefinition Artifact => OperatorFamilyCatalog.Find(OperatorFamilyCatalog.ArtifactRetry)!;
        internal OperatorFamilyDefinition Continuation => OperatorFamilyCatalog.Find(OperatorFamilyCatalog.Continuation)!;

        internal void Restart()
        {
            Journal = new(_config, new AtomicJsonFileWriter());
            if (Capacity is not null) ReloadCapacityStore();
            ArtifactWriter = new(Artifact.Id, Path.Combine(_root, "artifact-writer"), Clock, null, Host);
            CardWriter = new(Continuation.Id, Path.Combine(_root, "card-writer"), Clock, Card.TaskKey, null);
            Reviews = new(Journal, _cases, _authority, new([ArtifactWriter, CardWriter]), Clock);
            Admission = MakeAdmission(_cases);
        }

        internal OperatorFamilyReviewService ProxiedReviews(IHttpClientFactory proxy)
            => new(Journal, ProxiedCases(proxy), _authority, new([ArtifactWriter, CardWriter]), Clock);

        internal OperatorAdmissionService ProxiedAdmission(IHttpClientFactory proxy)
            => MakeAdmission(ProxiedCases(proxy));

        private OperatorAdmissionService MakeAdmission(OperatorAdmissionCases cases, IOperatorFamilyEffect? artifact = null)
            => new(Journal, cases, _authority, new([artifact ?? ArtifactWriter, CardWriter]), _gateway, Coordination, _scanner, _projects,
                new BatchIsolationGuard(_batch, activeFlight: _ => true), new ActiveBatchMemberGuard(_batch), Clock, Capacity);

        private OperatorAdmissionCases ProxiedCases(IHttpClientFactory proxy)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskServer:BaseUrl"] = "http://case-fixture",
            }).Build();
            return new(new OperatorCoordinationStore(config, Clock, proxy), _gateway);
        }

        internal async Task SeedReviewAsync()
        {
            var testing = OperatorFamilyCatalog.Find(OperatorFamilyCatalog.Testing)!;
            foreach (var family in Enumerable.Repeat(Artifact, 5)
                         .Concat(Enumerable.Repeat(Continuation, 5)).Concat(Enumerable.Repeat(testing, 20)))
            {
                var request = NewRequest(family, paired: true);
                await Reviews.RateAsync(Scope, family, new(request.CaseId, request.CaseRevision, true, true, false), Owner, default);
            }
            NewRequest(testing, prospective: false);
        }

        internal void ActivateAfterObservation()
        {
            Clock.Advance(TimeSpan.FromDays(7));
            TeamMembers.Activate(Scope.Workspace, FleetOperatorPolicy.RoleId,
                new TeamMemberActivateRequest(Scope: new(Projects: [Scope.Project], Hosts: [Host])), StepUp(StepUpActions.TeamMemberChange));
            Clock.Advance(TimeSpan.FromDays(1));
            LogIn();
            Assert.NotNull(Coordination.Acquire(Card.TaskKey, Actor.Id, owner: true));
        }

        internal async Task<OperatorFamilyAuthorization> EnableAsync(OperatorFamilyDefinition family)
        {
            await SeedReviewAsync();
            ActivateAfterObservation();
            return await IssueAsync(family, await ReviewAsync(family), StepUp());
        }

        internal Task<OperatorFamilyReview> ReviewAsync(OperatorFamilyDefinition family)
            => Reviews.ReviewAsync(Scope, family, family.NeedsHost ? Host : null, default);

        internal Task<OperatorFamilyAuthorization> IssueAsync(OperatorFamilyDefinition family, OperatorFamilyReview review,
            HumanPrincipal owner)
            => Reviews.IssueAsync(Scope, family, new(review.Revision, Clock.GetUtcNow().AddHours(1),
                family.NeedsHost ? Host : null), owner, default);

        private void LogIn()
        {
            Clock.Advance(TimeSpan.FromSeconds(30));
            var login = Security.Login(Login, Password, "admission-fixture", Totp());
            Owner = Security.AuthenticateSession(login.SessionToken)!;
        }

        internal HumanPrincipal StepUp(string action = StepUpActions.OperatorFamilyEnable)
        {
            LogIn();
            Clock.Advance(TimeSpan.FromSeconds(30));
            return Owner = Security.ConfirmStepUp(Owner, action, Totp());
        }

        private string Totp() => SecondFactorCodes.CurrentTotp(_secret, Clock.GetUtcNow().UtcDateTime);

        internal async Task<OperatorAdmissionPermit> PermitAsync(OperatorFamilyDefinition family)
        {
            var preview = await PreviewAsync(family, NewRequest(family));
            Assert.Equal("admitted", preview.Decision.Reason);
            return preview.Permit!;
        }

        internal Task<OperatorPreviewReceipt> PreviewAsync(OperatorFamilyDefinition family, OperatorPreviewRequest request)
            => Admission.PreviewAsync(Scope, family.Id, request, Actor, default);

        internal Task<OperatorEffectReceipt> ApplyAsync(OperatorAdmissionPermit permit, bool undo = false)
            => Admission.ApplyAsync(Scope, permit.Family, permit.Id, undo, Owner.User.Id, default);

        internal OperatorPreviewRequest NewRequest(OperatorFamilyDefinition family, bool paired = false, bool prospective = true,
            string? operation = null, string? wait = null, object? capacityArguments = null)
        {
            var store = Coordination.LocalOperatorCases!;
            var key = Guid.NewGuid();
            var receipt = store.Create(Scope.Workspace, Scope.Project, Actor.Id, Body(new
            {
                schemaVersion = 1, idempotencyKey = key, family = family.CaseFamily, occurrence = key,
                subjectGeneration = "generation-1", provenance = prospective ? "prospective" : "retrospective",
                sourceLabel = prospective ? null : "fixture retrospective",
                snapshot = new
                {
                    cutoffUtc = Clock.GetUtcNow(),
                    facts = new { host = family.NeedsHost ? Host : null, source = "coding-capacity", state = wait },
                    evidenceRefs = new[] { "frozen:snapshot" },
                },
            }));
            var arguments = family.Id switch
            {
                OperatorFamilyCatalog.ArtifactRetry => ExactArtifactArguments(),
                OperatorFamilyCatalog.Continuation => new { card = Card.TaskKey, evidenceRevision = "new-evidence" },
                OperatorFamilyCatalog.Capacity => capacityArguments ?? TrialPlan(),
                OperatorFamilyCatalog.Restart => new { host = Host, service = "api" },
                _ => new { strategy = "full" },
            };
            var advice = Append("advice", "revisions", 1, new
            {
                decision = "act", operation = operation ?? family.OperationId, arguments,
                receivingOwner = "fixture-writer", evidenceRefs = new[] { "advice:evidence" },
            });
            if (!paired) return new(key, receipt.CaseId, advice.Revision, advice.Revision);
            Clock.Advance(TimeSpan.FromMilliseconds(1));
            var action = Append("action", "revisions", 2, new
            {
                disposition = "acted", actorKind = "human", actor = Actor.Id, occurredAtUtc = Clock.GetUtcNow(),
                operation = family.OperationId, arguments, receiptRefs = new[] { "action:receipt" },
            });
            var outcome = Append("outcome", "reviews", 3, new
            {
                actionRevision = action.Revision, summary = "Fixture outcome", observedAtUtc = Clock.GetUtcNow(),
                evidenceRefs = new[] { "outcome:independent" },
            });
            return new(key, receipt.CaseId, outcome.Revision, advice.Revision);

            OperatorCaseReceipt Append(string kind, string route, int expectedRevision, object detail)
                => store.Append(Scope.Project, receipt.CaseId, Actor.Id,
                    Body(new { kind, expectedRevision, detail, idempotencyKey = $"{key}-{kind}" }), route);
        }

        internal void StartIsolation()
        {
            var now = Clock.GetUtcNow();
            var head = new string('a', 40);
            var sha = new string('b', 40);
            var scope = new BatchGateScope(Card.ProjectName, "repo", "develop", "full", "digest", "v1");
            var subject = new BatchGateSubject(Card.TaskKey, scope.Project, "repo", "develop", "full", "digest", "v1",
                "refs/heads/fixture-result", sha, "attempt", 1, 1, sha, true, true, true, true, false, null, false, now, 1);
            var manifest = new BatchGateManifest("batch-demo", scope, head, BatchGatePolicy.MembershipDigest(head, scope, [subject]),
                now, [subject], [], [Card.TaskKey]);
            _batch.CloseManifest(manifest);
            _batch.Enqueue(new BatchGatePendingRecord("review-1", subject, "repo", null, Card.FolderPath,
                "merge", "default", now));
            BatchGateOwnershipStore.Write(Card.FolderPath, new BatchGateOwnership("review-1", subject, BatchId: manifest.BatchId));
            BatchGateStates.Reach(_batch, new BatchGateState(manifest.BatchId, manifest.MembershipDigest, BatchPhase.Red,
                sha, 1, now, "fixture red"));
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
            File.Delete(_root + ".kek");
        }
    }

    private static JsonElement Body(object value) => JsonSerializer.SerializeToElement(value, OperatorAdmissionJournal.Json);

    private enum FixtureCrash { None, Before, After }

    private sealed class CommitPause
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CaseAuthorityProxy(OperatorCaseStore store, OperatorFamilyScope scope)
        : HttpMessageHandler, IHttpClientFactory
    {
        private HttpClient? _client;
        internal Action? AfterExport { get; set; }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(TaskServerPlaneProxy.ClientName, name);
            return _client ??= new HttpClient(this, disposeHandler: false) { BaseAddress = new("http://case-fixture") };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var segment = request.RequestUri!.Segments[^1];
            var body = request.Content is null ? null : await request.Content.ReadFromJsonAsync<JsonElement?>(ct);
            var operation = segment switch
            {
                "export" => new OperatorCaseRequest(scope.Project, "export"),
                "family-issuance" => new(scope.Project, segment, Body: body),
                _ => new(scope.Project, "read", Guid.Parse(segment)),
            };
            var result = OperatorCaseEndpoints.Execute(store, operation, scope.Workspace, scope.Project, "operator-admission");
            if (segment == "export") AfterExport?.Invoke();
            return new HttpResponseMessage((HttpStatusCode)(((IStatusCodeHttpResult)result).StatusCode ?? 200))
                { Content = JsonContent.Create(((IValueHttpResult)result).Value) };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _client?.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class FixtureWriter(string family, string path, TimeProvider clock, string? card, string? host)
        : IOperatorFamilyEffect
    {
        private static readonly OperatorTargetRevision Start = new("generation-1", "revision-1", "facts-1", "attempt", 1, 1);
        private sealed record ReceiverState(OperatorTargetRevision Target, Dictionary<string, OperatorKeyedResult> Receipts);
        private readonly AtomicJsonFileWriter _writer = new();

        public string Family => family;
        internal FixtureCrash Crash { get; set; }
        internal bool Block { get; set; }
        internal CommitPause? Commit { get; set; }
        internal Action? BeforeWrite { get; set; }
        internal bool Uncertain { get; set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ApplyCalls { get; private set; }
        internal int ReconcileCalls { get; private set; }
        internal string[] Keys => Load().Receipts.Keys.ToArray();

        private ReceiverState Load() => File.Exists(path)
            ? JsonSerializer.Deserialize<ReceiverState>(File.ReadAllText(path))!
            : new(Start, []);

        internal void SetRevision(OperatorTargetRevision revision) => _writer.WriteJson(path, Load() with { Target = revision });

        internal OperatorTargetRevision PostRevision(OperatorTargetRevision target)
            => target with { Revision = target.Revision + ".after", FactsRevision = target.FactsRevision + ".after" };

        public Task<OperatorEffectFacts?> ReadAsync(OperatorFamilyScope scope, JsonElement arguments, CancellationToken ct)
            => Task.FromResult<OperatorEffectFacts?>(new(Load().Target, card, host, "lease-1", true, 1, "restore-baseline"));

        public Task<OperatorKeyedResult> ReconcileAsync(OperatorKeyedCommand command, CancellationToken ct)
        {
            ReconcileCalls++;
            return Task.FromResult(Uncertain ? new(OperatorKeyedStatus.Unknown)
                : Load().Receipts.GetValueOrDefault(command.WriteKey) ?? new(OperatorKeyedStatus.NotApplied));
        }

        public async Task<OperatorKeyedResult> ApplyAsync(OperatorKeyedCommand command, OperatorEffectCommit commit,
            CancellationToken ct)
        {
            ApplyCalls++;
            Started.TrySetResult();
            if (Block) await Release.Task.WaitAsync(ct);
            if (Crash == FixtureCrash.Before) throw new IOException("Fixture crash before receiving write.");
            return await commit(async (admit, cancellationToken) =>
            {
                if (Commit is { } pause)
                {
                    pause.Started.TrySetResult();
                    await pause.Release.Task.WaitAsync(cancellationToken);
                }
                return admit(() => Write(command), cancellationToken);
            }, ct);
        }

        private OperatorKeyedResult Write(OperatorKeyedCommand command)
        {
            BeforeWrite?.Invoke();
            var state = Load();
            if (state.Receipts.TryGetValue(command.WriteKey, out var replay)) return replay;
            if (state.Target != command.Expected.Revision) return new(OperatorKeyedStatus.NotApplied);
            if (card is not null)
            {
                var attempt = Assert.IsType<AttemptWriteReference>(command.AttemptWrite);
                Assert.Equal(state.Target.AttemptFence, attempt.Fence);
                Assert.Equal(state.Target.AuthorityEpoch, attempt.AuthorityEpoch);
                Assert.Equal(command.WriteKey, attempt.IdempotencyKey);
            }
            var after = PostRevision(state.Target);
            var result = new OperatorKeyedResult(OperatorKeyedStatus.Applied, "receipt:" + command.WriteKey, clock.GetUtcNow(), after);
            state.Receipts.Add(command.WriteKey, result);
            _writer.WriteJson(path, state with { Target = after });
            if (Crash == FixtureCrash.After) throw new IOException("Fixture crash after receiving write.");
            return result;
        }
    }
}
