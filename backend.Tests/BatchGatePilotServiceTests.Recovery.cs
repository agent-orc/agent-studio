using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.BatchGate;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

public sealed partial class BatchGatePilotRecoveryTests
{
    [Fact]
    public async Task Broken_published_manifest_does_not_block_the_next_batch()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        SeedMember(factory, "DOC-BROKEN-RECOVERY", "docs/broken.md");
        await pilot.TickAsync(CancellationToken.None);
        var first = Assert.Single(store.ListManifests());
        AssertPhase(store, first.BatchId, BatchPhase.Published);
        var publication = store.ReadPublication(first.BatchId)!;
        var verdictPath = Path.Combine(store.BatchDirectory(first.BatchId), "runs",
            publication.BatchRunId + ".verdict.json");
        File.WriteAllText(verdictPath, "{}");

        var next = SeedMember(factory, "DOC-AFTER-BROKEN-RECOVERY", "docs/next.md");
        await pilot.TickAsync(CancellationToken.None);

        var second = Assert.Single(store.ListManifests(), manifest => manifest.BatchId != first.BatchId);
        AssertPhase(store, second.BatchId, BatchPhase.Published);
        AssertLane(next.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Verified_remote_publication_releases_member_when_local_checkout_is_dirty()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-LOCAL-SYNC", "docs/local-sync.md");
        var localBase = Git(_repo, "rev-parse", "develop").Trim();
        Git(_repo, "checkout", "-q", "develop");
        Directory.CreateDirectory(Path.Combine(_repo, "docs"));
        File.WriteAllText(Path.Combine(_repo, "docs", "local-sync.md"), "local untracked edit\n");
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
        Assert.Equal(store.ReadPublication(manifest.BatchId)!.TestedCandidateSha, RemoteTip());
        Assert.Equal(localBase, Git(_repo, "rev-parse", "develop").Trim());
        Assert.Equal("local untracked edit\n",
            File.ReadAllText(Path.Combine(_repo, "docs", "local-sync.md")));
        var lag = factory.Services.GetRequiredService<AgentStudio.Git.GitService>()
            .GetDeveloperCheckoutStatus(_repo, "develop");
        Assert.Equal("behind", lag.Status);
        Assert.Equal(RemoteTip(), lag.PublishedSha);
        Assert.Equal(1, lag.Behind);
        Assert.Contains("local-sync.md", lag.Reason);
    }

    [Fact]
    public async Task Resumed_publication_releases_member_when_local_checkout_refuses_the_fast_forward()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-RESUME-DIRTY", "docs/resume-dirty.md");
        var localBase = Git(_repo, "rev-parse", "develop").Trim();
        Git(_repo, "checkout", "-q", "develop");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        string? blockedPath = null;
        _gate.Batch = request =>
        {
            var manifest = Assert.Single(store.ListManifests());
            blockedPath = Path.Combine(store.BatchDirectory(manifest.BatchId), "publication.json");
            Directory.CreateDirectory(blockedPath);
            return Green(request.ExpectedSha);
        };
        _gate.Fallback = request => Red(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        var closed = Assert.Single(store.ListManifests());
        AssertPhase(store, closed.BatchId, BatchPhase.Publishing);
        Directory.Delete(blockedPath!);
        Directory.CreateDirectory(Path.Combine(_repo, "docs"));
        File.WriteAllText(Path.Combine(_repo, "docs", "resume-dirty.md"), "local untracked edit\n");
        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 1);
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        var publication = store.ReadPublication(closed.BatchId);
        Assert.NotNull(publication);
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        AssertPhase(store, closed.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
        Assert.Equal(localBase, Git(_repo, "rev-parse", "develop").Trim());
        Assert.Equal("local untracked edit\n",
            File.ReadAllText(Path.Combine(_repo, "docs", "resume-dirty.md")));
        var lag = restarted.Services.GetRequiredService<AgentStudio.Git.GitService>()
            .GetDeveloperCheckoutStatus(_repo, "develop");
        Assert.Equal("behind", lag.Status);
        Assert.Contains("resume-dirty.md", lag.Reason);
    }

    [Fact]
    public async Task Base_red_with_matching_failure_pauses_without_publication_or_validation()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>();
        settings.SetBuildProfile(ProjectName, new BuildProfile { BuildCmds = ["cd ."] });
        var member = SeedMember(factory, "DOC-BASE-RED", "docs/base-red.md");
        _gate.Batch = request =>
        {
            Assert.Null(request.JobId);
            return Red(request.ExpectedSha);
        };
        _gate.Base = request =>
        {
            Assert.Null(request.JobId);
            return Red(request.ExpectedSha);
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var validatedBefore = settings.Get(ProjectName).BuildProfile!.LastValidatedAt;

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.Equal("integration-branch-red",
            AssertPhase(store, manifest.BatchId, BatchPhase.Paused).Reason);
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(1, _gate.BaseRuns);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        var run = Assert.Single(store.ListRuns(manifest.BatchId));
        Assert.Equal("pre-existing-base-red",
            store.ReadVerdict(manifest.BatchId, run.BatchRunId)!.Classification);
        Assert.Equal("fail", store.ReadVerdict(manifest.BatchId, run.BatchRunId)!.Outcome);
        Assert.Equal(validatedBefore, settings.Get(ProjectName).BuildProfile!.LastValidatedAt);
        Assert.NotNull(store.ReadBaseVerdict(ProjectName, manifest.BaseSha,
            manifest.Scope.GateProfileDigest));

        await pilot.TickAsync(CancellationToken.None);
        AssertPhase(store, manifest.BatchId, BatchPhase.Paused);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Single(store.ListPending());
        Assert.Single(store.ListManifests());
        Assert.Contains("integration-branch-red", JsonSerializer.Serialize(pilot.State(ProjectName)));
        using var state = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/state"));
        var shown = Assert.Single(state.RootElement.GetProperty("batches").EnumerateArray());
        Assert.Equal("integration-branch-red", shown.GetProperty("phaseReason").GetString());
        Assert.False(shown.GetProperty("baseVerdict").GetProperty("provisional").GetBoolean());
        Assert.Equal(1, pilot.Report(ProjectName).IntegrationBranchRedBatches);
        using var report = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/report"));
        Assert.Equal(1, report.RootElement.GetProperty("integrationBranchRedBatches").GetInt32());

        var previousBase = RemoteTip();
        Git(_repo, "checkout", "-q", "--detach", previousBase);
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Base moved while red.\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-qm", "base move");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        _gate.Batch = request => Green(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        var retry = Assert.Single(store.ListManifests(), item => item.BatchId != manifest.BatchId);
        AssertPhase(store, retry.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Contended_base_red_is_rechecked_before_the_batch_can_pause()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        SeedMember(factory, "DOC-CONTENDED-BASE", "docs/contended-base.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Fallback = request => Red(request.ExpectedSha);
        _gate.Base = request => _gate.BaseRuns == 1
            ? Red(request.ExpectedSha) with { GateCollisionDetected = true }
            : Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("integration-branch-red", store.LatestState(manifest.BatchId).Reason);
        Assert.Equal(2, _gate.BaseRuns);
        Assert.Equal("pass", store.ReadBaseVerdict(ProjectName, manifest.BaseSha,
            manifest.Scope.GateProfileDigest)?.Outcome);
    }

    [Fact]
    public async Task Deterministic_red_with_flaky_quarantine_enters_isolation()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        SeedMember(factory, "DOC-MIXED-RED", "docs/mixed-red.md");
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            RetryPerformed = true,
            FlakyQuarantinedFailures = ["Product.Tests.Flaky"],
        };
        _gate.Fallback = request => Red(request.ExpectedSha);
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("re-run cleared requires a fresh gate verdict",
            store.LatestState(manifest.BatchId).Reason);
        Assert.Equal("deterministic-suite-red", store.ReadVerdict(manifest.BatchId,
            Assert.Single(store.ListRuns(manifest.BatchId)).BatchRunId)?.Classification);
    }

    [Fact]
    public async Task Distinct_base_and_candidate_test_failures_isolate_members()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-TEST-A", "docs/test-a.md");
        SeedMember(factory, "DOC-TEST-B", "docs/test-b.md");
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Member [1 ms]",
            }],
        };
        _gate.Fallback = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Base [1 ms]",
            }],
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var primary = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("integration-branch-red", store.LatestState(primary.BatchId).Reason);
        Assert.Contains(store.ListManifests(), item => item.ParentBatchId == primary.BatchId);
    }

    [Fact]
    public async Task Legacy_cached_base_failure_uses_saved_test_names_for_isolation()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        SeedMember(factory, "DOC-LEGACY-BASE", "docs/legacy-base.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        var baseSha = RemoteTip();
        var evidence = Path.Combine(_workspace, "legacy-base.json");
        File.WriteAllText(evidence, JsonSerializer.Serialize(Red(baseSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Base [1 ms]",
            }],
        }));
        store.RecordBaseVerdict(new BatchGateBaseVerdict(ProjectName, baseSha,
            pending.Subject.GateProfileDigest, "fail", null, "legacy red", evidence, _clock));
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Member [1 ms]",
            }],
        };
        _gate.Fallback = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        var primary = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("integration-branch-red", store.LatestState(primary.BatchId).Reason);
        Assert.Equal(0, _gate.BaseRuns);
    }

    [Fact]
    public async Task Base_red_with_different_failure_does_not_halve_members()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-BASE-RED-A", "docs/base-a.md");
        var second = SeedMember(factory, "DOC-BASE-RED-B", "docs/base-b.md");
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            Reason = "candidate failed at an earlier step",
        };
        _gate.Base = request => Red(request.ExpectedSha) with
        {
            Reason = "base failed at another step",
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.Equal("integration-branch-red",
            AssertPhase(store, manifest.BatchId, BatchPhase.Paused).Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(1, _gate.BaseRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Equal(2, store.ListPending().Count);
        AssertLane(first.Key, TaskStates.AutoReview);
        AssertLane(second.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Eject_from_red_base_hold_releases_only_requested_member()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var ejected = SeedMember(factory, "DOC-HELD-EJECT", "docs/held-eject.md");
        var retained = SeedMember(factory, "DOC-HELD-KEEP", "docs/held-keep.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha);
        _gate.Fallback = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Paused);

        Assert.True(pilot.RequestEject(ProjectName, ejected.Key));
        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(1, _gate.FallbackRuns);
        AssertLane(retained.Key, TaskStates.AutoReview);
        Assert.Equal(1, _gate.BatchRuns);
    }

    [Fact]
    public async Task Interrupted_ejected_fallback_keeps_eject_until_terminal_retry()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var ejected = SeedMember(factory, "DOC-EJECT-RETRY", "docs/eject-retry.md");
        _ = SeedMember(factory, "DOC-EJECT-KEEP", "docs/eject-keep.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha);
        _gate.Fallback = request => new BuildTestGateResult(BuildTestGateVerdict.Fail, null, 0,
            "", "Gate cancelled: shutdown.", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Cancellation,
            CancellationReason = GateCancellationReasons.Shutdown,
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);

        Assert.True(pilot.RequestEject(ProjectName, ejected.Key));
        await pilot.TickAsync(CancellationToken.None);

        Assert.True(store.HasEject(ProjectName, ejected.Key));
        AssertLane(ejected.Key, TaskStates.AutoReview);
        Assert.Equal(1, _gate.FallbackRuns);

        _gate.Fallback = request => Red(request.ExpectedSha);
        await pilot.TickAsync(CancellationToken.None);
        Assert.False(store.HasEject(ProjectName, ejected.Key));
        AssertLane(ejected.Key, TaskStates.Escalated);
        Assert.Equal(2, _gate.FallbackRuns);
    }

    [Fact]
    public async Task Superseded_push_marker_uses_current_card_folder_and_does_not_hold_batch()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUSH-SUPERSEDED", "docs/push-superseded.md");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        pipeline.EnsureRun(folder, PipelineCatalogue.Standard, ProjectName, member.Key);
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            ApprovedIntegrationSha = RemoteTip(),
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        var reservations = factory.Services
            .GetRequiredService<BatchIntegrationReservationService>();
        reservations.MarkPushPending(ProjectName, member.Key, member.ResultSha,
            Path.Combine(_workspace, "former-card-folder"), _repo, "develop", _watchPath);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Null(reservations.GetWait(ProjectName));
        AssertPhase(factory.Services.GetRequiredService<BatchGateStore>(),
            Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
                .ListManifests()).BatchId, BatchPhase.Published);
    }

    [Fact]
    public async Task Terminal_non_fast_forward_push_does_not_hold_other_batches()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUSH-BLOCKED", "docs/push-blocked.md");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        pipeline.EnsureRun(folder, PipelineCatalogue.Standard, ProjectName, member.Key);
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            ApprovedIntegrationSha = member.ResultSha,
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "push-blocked",
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        var reservations = factory.Services
            .GetRequiredService<BatchIntegrationReservationService>();
        reservations.MarkPushPending(ProjectName, member.Key, member.ResultSha,
            folder, _repo, "develop", _watchPath);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Null(reservations.GetWait(ProjectName));
        AssertPhase(factory.Services.GetRequiredService<BatchGateStore>(),
            Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
                .ListManifests()).BatchId, BatchPhase.Published);
    }

    [Fact]
    public async Task Disabled_code_gate_does_not_reconcile_or_fetch_pending_pushes()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        var reservations = factory.Services
            .GetRequiredService<BatchIntegrationReservationService>();
        reservations.MarkPushPending(ProjectName, "AGT-MISSING", "unpublished",
            repositoryPath: _repo, integrationBranch: "develop", watchPath: _watchPath);
        var fetchHead = Path.Combine(_repo, ".git", "FETCH_HEAD");
        if (File.Exists(fetchHead)) File.Delete(fetchHead);

        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        await pilot.TickAsync(CancellationToken.None);

        Assert.NotNull(reservations.GetWait(ProjectName));
        Assert.False(File.Exists(fetchHead));
        Assert.DoesNotContain("waiting on push", JsonSerializer.Serialize(pilot.State(ProjectName)));
    }

    [Fact]
    public void Old_blocked_push_row_does_not_clear_a_new_merge_marker()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUSH-REINTEGRATED", "docs/reintegrated.md");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        pipeline.EnsureRun(folder, PipelineCatalogue.Standard, ProjectName, member.Key);
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "push-blocked",
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            ApprovedIntegrationSha = member.ResultSha,
            StartedAt = _clock.AddMinutes(1).UtcDateTime,
            CompletedAt = _clock.AddMinutes(1).UtcDateTime,
        });
        var marker = new PendingIntegrationPush(member.Key, member.ResultSha,
            folder, _repo, "develop", _watchPath, _clock);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        Assert.False(pilot.IsStalePush(ProjectName, marker,
            new Dictionary<(string Repo, string Branch), string?>(), CancellationToken.None));
    }

    [Fact]
    public async Task Publication_record_failure_after_remote_push_recovers_the_tested_batch()
    {
        var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUBLISH-RECOVER", "docs/publish-recover.md");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        string? blockedPath = null;
        _gate.Batch = request =>
        {
            var manifest = Assert.Single(store.ListManifests());
            blockedPath = Path.Combine(store.BatchDirectory(manifest.BatchId), "publication.json");
            Directory.CreateDirectory(blockedPath);
            return Green(request.ExpectedSha);
        };
        _gate.Fallback = request => Red(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        var closed = Assert.Single(store.ListManifests());
        Assert.NotEqual(closed.BaseSha, RemoteTip());
        Assert.Null(store.ReadPublication(closed.BatchId));
        var publishing = AssertPhase(store, closed.BatchId, BatchPhase.Publishing);
        Assert.NotNull(publishing.BatchRunId);
        Assert.True(publishing.RefMutationFence!.Value > 0);
        AssertLane(member.Key, TaskStates.AutoReview);

        Directory.Delete(blockedPath!);
        // A restart stops the first host: two live hosts would race their lane
        // moves on one workspace, each behind its own in-process lane mutex.
        factory.Dispose();
        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 1);
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        var publication = store.ReadPublication(closed.BatchId);
        Assert.NotNull(publication);
        Assert.Equal(publishing.RefMutationFence!.Value, publication.RefMutationFence);
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        AssertPhase(store, closed.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.NotNull(store.TryReadMember(closed.BatchId, member.Key, publication.BatchRunId));
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
    }

    [Theory]
    [InlineData("before-push")]
    [InlineData("after-push")]
    [InlineData("before-receipt")]
    [InlineData("after-receipt")]
    [InlineData("before-first-move")]
    [InlineData("after-first-move")]
    [InlineData("after-second-move")]
    public async Task Publication_transition_crash_matrix_resumes_exact_sha_and_every_member(string crashPoint)
    {
        var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-PUBLICATION-STEP-A", "docs/publication-step-a.md");
        var second = SeedMember(factory, "DOC-PUBLICATION-STEP-B", "docs/publication-step-b.md");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = request => Green(request.ExpectedSha);
        var crashed = false;
        void Crash()
        {
            if (crashed) return;
            crashed = true;
            throw new IOException("Simulated publication process exit.");
        }
        if (crashPoint == "after-push") pilot.AfterRemotePushForTesting = Crash;
        if (crashPoint is "after-first-move" or "after-second-move")
            pilot.AfterMemberMoveForTesting = key =>
            {
                if (key == (crashPoint == "after-first-move" ? first.Key : second.Key)) Crash();
            };
        BatchGateDurableWrites.ObserverForTesting = (path, stage) =>
        {
            if (stage != BatchGateWriteStage.Completed || crashed) return;
            var file = Path.GetFileName(path);
            if (crashPoint == "before-push" && file == "push-intent.json"
                || crashPoint == "before-receipt" && file == "remote-verified.json"
                || crashPoint == "after-receipt" && file == "publication.json"
                || crashPoint == "before-first-move" && file.StartsWith("attributed-", StringComparison.Ordinal))
                Crash();
        };
        try
        {
            try
            {
                await pilot.TickAsync(CancellationToken.None);
                await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
            }
            catch (IOException) when (crashed) { }
        }
        finally
        {
            BatchGateDurableWrites.ObserverForTesting = null;
            factory.Dispose();
        }
        Assert.True(crashed);

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        var recovered = restarted.Services.GetRequiredService<BatchGatePilotService>();
        for (var tick = 0; tick < 3; tick++)
            await recovered.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        var publication = Assert.IsType<BatchGatePublication>(store.ReadPublication(manifest.BatchId));
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        AssertLane(first.Key, TaskStates.HumanReview);
        AssertLane(second.Key, TaskStates.HumanReview);
        foreach (var step in new[] { "publishing", "push-intent", "remote-verified",
                     "receipt", "published" })
            Assert.Equal(publication.TestedCandidateSha,
                store.ReadPublicationStep(manifest.BatchId, step)?.CandidateSha);
        foreach (var member in new[] { first, second })
        {
            var record = Assert.IsType<BatchGateMemberRecord>(
                store.TryReadMember(manifest.BatchId, member.Key, publication.BatchRunId));
            Assert.Equal(publication.TestedCandidateSha, record.TestedCandidateSha);
            Assert.Equal(publication.TestedCandidateSha,
                store.ReadPublicationStep(manifest.BatchId, "released", member.Key)?.CandidateSha);
        }
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Ambiguous_remote_after_push_holds_all_members_without_another_sha_verdict()
    {
        var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-AMBIGUOUS-A", "docs/ambiguous-a.md");
        var second = SeedMember(factory, "DOC-AMBIGUOUS-B", "docs/ambiguous-b.md");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = request => Green(request.ExpectedSha);
        pilot.AfterRemotePushForTesting = () => throw new IOException("Process stopped after remote push.");
        try
        {
            await pilot.TickAsync(CancellationToken.None);
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }
        catch (IOException) { }
        var manifest = Assert.Single(store.ListManifests());
        Assert.Null(store.ReadPublication(manifest.BatchId));
        AssertPhase(store, manifest.BatchId, BatchPhase.Publishing);
        Git(_repo, "fetch", "-q", "origin");
        AdvanceOriginDevelop("docs/another-remote-writer.md");
        factory.Dispose();

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);
        var held = AssertPhase(store, manifest.BatchId, BatchPhase.Publishing);
        Assert.Equal("publication-remote-proof-ambiguous", held.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        AssertLane(first.Key, TaskStates.AutoReview);
        AssertLane(second.Key, TaskStates.AutoReview);
        Assert.Null(store.TryReadMember(manifest.BatchId, first.Key, held.BatchRunId!));
        Assert.Null(store.TryReadMember(manifest.BatchId, second.Key, held.BatchRunId!));
        Assert.Equal(0, _gate.FallbackRuns);
    }

    [Fact]
    public void Remote_cas_refuses_a_lost_host_fence_at_the_push_boundary()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var baseSha = RemoteTip();
        var member = SeedMember(factory, "DOC-FENCE-BOUNDARY", "docs/fence-boundary.md");
        var git = factory.Services.GetRequiredService<AgentStudio.Git.GitService>();
        var result = git.PublishBatchCandidate(_repo, "develop", baseSha,
            member.ResultSha, CancellationToken.None, mutationFenceCurrent: () => false);

        Assert.False(result.Success);
        Assert.Equal("lease-lost", result.Status);
        Assert.Equal(baseSha, RemoteTip());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unattributable_member_leaves_through_containment_after_batch_or_publication_recovery(
        bool interruptedPublication)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var contained = SeedMember(factory, "DOC-RESTART-CONTAINED", "docs/restart-contained.md",
            settleReview: false);
        var admitted = SeedMember(factory, "DOC-RESTART-ADMITTED", "docs/restart-admitted.md",
            parentSha: contained.ResultSha);
        // Both deliveries are absent from develop at formation. The first
        // replay advances the candidate past the second member's result SHA,
        // so assembly must eject that member as unattributable.
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var settled = Settle(factory, contained, ReviewTerminalOutcome.Pass);
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(contained.Key, _watchPath)!;
        await factory.Services.GetRequiredService<BatchGatePilotService>().EnqueueAsync(task,
            settled, authority.GetRun(contained.RunAttemptId)!, _clock, CancellationToken.None);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        string? blockedPath = null;
        _gate.Batch = request =>
        {
            if (interruptedPublication)
            {
                var manifest = Assert.Single(store.ListManifests());
                blockedPath = Path.Combine(store.BatchDirectory(manifest.BatchId), "publication.json");
                Directory.CreateDirectory(blockedPath);
            }
            return Green(request.ExpectedSha);
        };
        _gate.Fallback = _ => throw new InvalidOperationException("Contained member ran a per-task gate.");

        // With an interrupted publication, the process stops after the remote
        // push and before it schedules the ejected member's fallback.
        var closed = ClosePendingBatch(factory);
        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(2, closed.Members.Count);
        Assert.Equal("unattributable", store.ReadReplay(closed.BatchId, contained.Key).Outcome);
        if (interruptedPublication)
        {
            AssertPhase(store, closed.BatchId, BatchPhase.Publishing);
            Assert.Equal(0, _gate.FallbackRuns);
            Assert.False(Ownership(contained.Key)?.FallbackGateActive ?? false);
            AssertLane(contained.Key, TaskStates.AutoReview);

            Directory.Delete(blockedPath!);
            factory.Dispose();
            using var restarted = BuildFactory();
            _ = restarted.CreateClient();
            EnableBatchGate(restarted, closeSize: 2);
            await restarted.Services.GetRequiredService<BatchGatePilotService>()
                .TickAsync(CancellationToken.None);
        }

        AssertPhase(store, closed.BatchId, BatchPhase.Published);
        AssertLane(admitted.Key, TaskStates.HumanReview);
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(Assert.Single(store.ListRuns(closed.BatchId)).CandidateSha, RemoteTip());
        var completed = Path.Combine(_watchPath, TaskStates.HumanReview, contained.Key);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Equal(RemoteTip(), BatchGateOwnershipStore.Read(completed)?.ContainedInSha);
        Assert.True(BatchGateOwnershipStore.Read(completed)?.FallbackIntegrated);
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Member_superseded_during_the_gate_discards_the_verdict_and_publishes_nothing()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var superseded = SeedMember(factory, "DOC-RUN-1", "docs/run-one.md");
        var survivor = SeedMember(factory, "DOC-RUN-2", "docs/run-two.md");
        var baseTip = RemoteTip();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        _gate.Batch = request =>
        {
            // A reissue while the suite runs makes the frozen member stale.
            Supersede(authority, superseded.Key);
            return Green(request.ExpectedSha);
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal("superseded during gate", state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(superseded.Key));
        Assert.Null(Ownership(survivor.Key)?.BatchId);
        var pending = Assert.Single(store.ListPending());
        Assert.Equal(survivor.Key, pending.Subject.TaskKey);
        AssertLane(survivor.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Member_superseded_after_the_green_verdict_blocks_publication()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-GREEN-STALE", "docs/green-stale.md");
        var baseTip = RemoteTip();
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var refLeases = factory.Services.GetRequiredService<RefMutationLeaseService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();

        // Holding the shared ref-mutation lease parks the pilot between its
        // green verdict and the publish decision.
        Task tick;
        using (await refLeases.AcquireAsync(ProjectName, _repo, "develop", CancellationToken.None))
        {
            tick = pilot.TickAsync(CancellationToken.None);
            await WaitForAsync(() => store.ListManifests() is [var formed]
                && Directory.Exists(Path.Combine(store.BatchDirectory(formed.BatchId), "state"))
                && store.LatestState(formed.BatchId).Phase == BatchPhase.Green);
            Supersede(authority, member.Key);
        }
        await tick;

        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(nameof(BatchPublishDecision.Superseded), state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(member.Key));
        Assert.Empty(store.ListPending());
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Coordinator_lease_lost_during_the_run_forbids_publication()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-LEASE", "docs/lease.md");
        var baseTip = RemoteTip();
        var leases = factory.Services.GetRequiredService<BatchGateLeaseService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        BatchCoordinatorLease? intruder = null;
        _gate.Batch = request =>
        {
            // The grant expires and another coordinator takes the scope.
            _clock = _clock.AddMinutes(3);
            intruder = leases.TryAcquire(Assert.Single(store.ListManifests()).Scope, "intruder");
            return Green(request.ExpectedSha);
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.NotNull(intruder);
        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(nameof(BatchPublishDecision.LeaseLost), state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(member.Key)?.BatchId);
        Assert.Equal(member.Key, Assert.Single(store.ListPending()).Subject.TaskKey);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Coordinator_lease_lost_by_the_heartbeat_mid_gate_abandons_the_batch_without_ending_the_tick()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-HEARTBEAT", "docs/heartbeat.md");
        var baseTip = RemoteTip();
        var leases = factory.Services.GetRequiredService<BatchGateLeaseService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.HeartbeatInterval = TimeSpan.FromMilliseconds(50);
        BatchCoordinatorLease? intruder = null;
        _gate.BatchAsync = async (_, ct) =>
        {
            // The grant expires and another coordinator takes the scope while
            // the suite still runs; only the heartbeat can notice.
            _clock = _clock.AddMinutes(3);
            var scope = Assert.Single(store.ListManifests()).Scope;
            // The 50 ms heartbeat briefly holds the scope's lock file, and
            // contention throws IOException; callers retry. The pause ignores
            // ct because the heartbeat cancels it once it sees the lost lease.
            for (var attempt = 0; intruder is null && attempt < 200; attempt++)
            {
                try { intruder = leases.TryAcquire(scope, "intruder"); }
                catch (IOException) { await Task.Delay(10, CancellationToken.None); }
            }
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("The lost lease did not stop the gate.");
        };

        await pilot.TickAsync(CancellationToken.None);

        Assert.NotNull(intruder);
        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal("coordinator lease lost during the gate", state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(member.Key)?.BatchId);
        Assert.Equal(member.Key, Assert.Single(store.ListPending()).Subject.TaskKey);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Member_superseded_before_the_suite_starts_is_ejected_and_no_gate_runs()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var superseded = SeedMember(factory, "DOC-EARLY-1", "docs/early-one.md");
        var survivor = SeedMember(factory, "DOC-EARLY-2", "docs/early-two.md");
        var baseTip = RemoteTip();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = _ => throw new InvalidOperationException("A stale manifest reached the suite.");
        using var ready = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        pilot.AfterAssemblyForTesting = () =>
        {
            ready.Set();
            Assert.True(go.Wait(TimeSpan.FromMinutes(2)), "The supersession was not released.");
        };

        var tick = Task.Run(() => pilot.TickAsync(CancellationToken.None));
        try
        {
            await WaitForAsync(() => ready.IsSet);
            Supersede(authority, superseded.Key);
        }
        finally
        {
            go.Set();
        }
        await tick;

        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal("superseded after replay", state.Reason);
        Assert.Equal(0, _gate.BatchRuns);
        Assert.Empty(store.ListRuns(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(superseded.Key));
        Assert.Null(Ownership(survivor.Key)?.BatchId);
        Assert.Equal(survivor.Key, Assert.Single(store.ListPending()).Subject.TaskKey);
        AssertLane(survivor.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Member_superseded_after_verified_publication_keeps_history_and_never_transfers_the_verdict()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-AFTER", "docs/after.md");
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        await pilot.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        var publication = store.ReadPublication(manifest.BatchId)!;
        var frozen = Assert.Single(manifest.Members);

        Supersede(authority, member.Key);
        await pilot.TickAsync(CancellationToken.None);

        // The published history stays exactly as verified.
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.Equal(1, _gate.BatchRuns);
        var record = store.TryReadMember(manifest.BatchId, member.Key, publication.BatchRunId)!;
        Assert.Equal(member.RunAttemptId, record.RunAttempt);
        // The newer attempt cannot reuse the old generation's gate result.
        var newer = authority.GetTaskProjection(member.Key).CurrentRunAttempt!;
        Assert.NotEqual(member.RunAttemptId, newer.AttemptId);
        var release = store.CheckRelease(frozen with
        {
            RunAttempt = newer.AttemptId,
            FencingToken = newer.LastFence,
            DeliveryEpoch = newer.AuthorityEpoch,
            CurrentGeneration = true,
        }, manifest.BatchId, publication.BatchRunId);
        Assert.False(release.Allowed);
        Assert.Equal("batch-gate-evidence-missing", release.FailureCode);
    }
}
