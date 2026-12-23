extern alias Runner;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using System.Net;
using System.Diagnostics;
using AgentStudio.TestSupport;
using AgentStudio.Pipeline;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

// Exercise the real runner client against the monolith lease and ingestion routes.
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RAcquire = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest;
using RHeartbeat = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseHeartbeatRequest;
using RRelease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseReleaseRequest;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RTelemetry = AgentStudio.TaskServer.Contracts.RunnerWire.HostTelemetrySample;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RGitCapability = Runner::AgentRunner.RunnerGitCapabilityRequest;
using RLogIngest = AgentStudio.TaskServer.Contracts.RunnerWire.LogIngestRequest;
using RResultPushOutbox = Runner::AgentRunner.MonolithResultPushOutbox;
using RCliLine = AgentStudio.TaskServer.Contracts.RunnerWire.CliOutputLine;
using RArtifactIngest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using RArtifact = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerArtifactUpload;
using RArtifactIssue = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferIssue;
using RArtifactReport = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferReportRequest;
using RRemoteComplete = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RTaskRunner = Runner::AgentRunner.RemoteTaskRunner;
using RDurableAgentProcess = Runner::AgentRunner.DurableAgentProcess;
using RRemoteCompletionResponse = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionResponse;
using RReviewDaemon = Runner::AgentRunner.RemoteReviewDaemon;
using RReviewStateStore = Runner::AgentRunner.ReviewStateStore;
using RReviewWorkspace = Runner::AgentRunner.RemoteReviewWorkspace;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    [Fact]
    public async Task Failed_artifact_write_can_retry_the_same_idempotency_key()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote artifact retry", "Prompt.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var invalid = new RArtifactIngest(TaskKey,
        [
            new RArtifact("retry.txt", "not-base64"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "artifact-retry-1");
        var invalidResponse = await http.PostAsJsonAsync("/api/runner/artifacts", invalid, ct);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalidResponse.StatusCode);

        var corrected = invalid with
        {
            Artifacts = [new RArtifact(
                "retry.txt", Convert.ToBase64String(Encoding.UTF8.GetBytes("durable evidence")))],
        };
        var retryResponse = await http.PostAsJsonAsync("/api/runner/artifacts", corrected, ct);
        retryResponse.EnsureSuccessStatusCode();
        var retry = await retryResponse.Content.ReadFromJsonAsync<ArtifactIngestResponse>(ApiJson, ct);

        Assert.Equal(1, retry!.Uploaded);
        var artifactPath = Assert.Single(Directory.GetFiles(
            _watchPath, "retry.txt", SearchOption.AllDirectories));
        Assert.Equal("durable evidence", File.ReadAllText(artifactPath));
    }

    [Fact]
    public async Task Log_delivery_retry_after_authority_persist_failure_does_not_append_twice()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote log crash window", "Prompt.", publicKey: TaskKey);
        var writer = new ControllableAtomicJsonFileWriter();

        using var factory = BuildFactory(writer);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        var failNextAuthorityPersist = true;
        writer.ShouldFail = (path, _) =>
        {
            if (!path.EndsWith(AttemptAuthorityService.RelativePath, StringComparison.Ordinal)
                || !failNextAuthorityPersist)
            {
                return false;
            }
            failNextAuthorityPersist = false;
            return true;
        };
        var delivery = new RLogIngest(TaskKey,
        [
            new RCliLine(DateTime.UtcNow, "stdout", "crash-window-line"),
        ],
            RunnerId: lease.Lease!.RunnerId,
            LeaseId: lease.Lease.LeaseId,
            FencingToken: lease.Lease.FencingToken,
            AttemptId: lease.Lease.AttemptId,
            Fence: lease.Lease.FencingToken,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "log-crash-window-1");

        var failed = await http.PostAsJsonAsync("/api/runner/logs", delivery, ct);
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, failed.StatusCode);

        var retry = await http.PostAsJsonAsync("/api/runner/logs", delivery, ct);
        retry.EnsureSuccessStatusCode();

        var logPath = Assert.Single(Directory.GetFiles(
            _watchPath, "cli-output.log", SearchOption.AllDirectories));
        var occurrences = File.ReadLines(logPath).Count(line => line.Contains("crash-window-line", StringComparison.Ordinal));
        Assert.Equal(1, occurrences);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_push_receipt_replays_after_blocked_settlement_and_lost_acknowledgement(
        bool primaryOutboxUnavailable)
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote result push rejected", "Prompt.", publicKey: TaskKey);
        using var factory = BuildFactory();
        using var http = factory.CreateDefaultClient(new DropResultPushAcknowledgement());
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var acquired = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        var lease = Assert.IsType<AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseInfoDto>(acquired.Lease);
        var receipt = new Contract.ResultPushReceipt(lease.AttemptId!, "git.test/org/repo", "git.test/org/repo",
            "refs/heads/runner/test/card", new string('a', 40), lease.AcquiredAt,
            Contract.ResultPushCustody.LocalWorktreeRetained, Contract.ResultPushRefusal.RemoteRejected, 1);

        var options = RunnerOptions("test");
        var directory = Path.Combine(options.StateDir, "result-push-outbox");
        if (primaryOutboxUnavailable)
        {
            Directory.CreateDirectory(options.StateDir);
            await File.WriteAllTextAsync(directory, "Blocks outbox directory creation.", ct);
            directory = Path.Combine(options.WorkDir, "result-push-outbox");
        }
        var outbox = new RResultPushOutbox(options, client, _ => { });
        await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() => outbox.RecordAsync(lease, receipt));
        var journal = factory.Services.GetRequiredService<ResultPushJournal>();
        Assert.Empty(journal.Project(_watchPath).Deliveries);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, "Blocked", Reason: "salvage push failed",
            AttemptId: lease.AttemptId, AuthorityEpoch: lease.AuthorityEpoch, IdempotencyKey: "push-blocked",
            GateItems: ["worktree-blocked: retained after terminal refusal"]), ct);
        Assert.Equal(TaskStates.Escalated, completion!.TargetState);

        var path = Assert.Single(Directory.GetFiles(directory, "*.json"));
        using var freshHttp = factory.CreateClient();
        using var freshClient = new RClient(freshHttp, RunnerId);
        await freshClient.RegisterAsync(ProjectName, "service", ct);
        var request = JsonSerializer.Deserialize<RLogIngest>(
            await File.ReadAllTextAsync(path, ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        using var mismatchedFence = await freshHttp.PostAsJsonAsync("/api/runner/logs",
            request with { Fence = lease.FencingToken + 1, FencingToken = lease.FencingToken + 1 }, ct);
        Assert.Equal(HttpStatusCode.Conflict, mismatchedFence.StatusCode);
        Assert.Empty(journal.Project(_watchPath).Deliveries);

        await new RResultPushOutbox(options, client, _ => { }).ReplayAsync(ct);
        Assert.True(File.Exists(path));
        Assert.Equal(receipt, Assert.Single(journal.Project(_watchPath).Deliveries).Receipt);

        await new RResultPushOutbox(options, freshClient, _ => { }).ReplayAsync(ct);
        Assert.False(File.Exists(path));
        Assert.Equal(receipt, Assert.Single(journal.Project(_watchPath).Deliveries).Receipt);
    }

    private sealed class DropResultPushAcknowledgement : DelegatingHandler
    {
        private int _receiptPosts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath != "/api/runner/logs")
                return await base.SendAsync(request, ct);

            if (++_receiptPosts == 2)
            {
                using var persisted = await base.SendAsync(request, ct);
                persisted.EnsureSuccessStatusCode();
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
    }

    [Fact]
    public async Task Fenced_worktree_delivery_failure_routes_to_escalated_error_with_recovery_coordinates()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote cleanup failure", "Prompt.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);

        const string gate =
            "worktree-blocked: host=runner-host; worktree=/runner/worktrees/AGT-100; " +
            "branch=runner/runner-host/AGT-100; failure=registered repository ref missing. " +
            "Recovery recipe: publish the retained HEAD to the registered repository, then requeue.";
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease!.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Blocked",
            Reason: "salvage push failed",
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "cleanup-blocked-1",
            GateItems: [gate]), ct);

        Assert.Equal(TaskStates.Escalated, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
        var followUp = File.ReadAllText(Path.Combine(moved, "orchestrator-follow-up.md"));
        Assert.Contains(gate, followUp);
        Assert.Contains("host=runner-host", followUp);
        Assert.Contains("worktree=/runner/worktrees/AGT-100", followUp);
        Assert.Contains("branch=runner/runner-host/AGT-100", followUp);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, TaskKey)));
        var projection = await http.GetFromJsonAsync<AttemptAuthorityProjection>(
            $"/api/attempts/tasks/{TaskKey}", ApiJson, ct);
        Assert.Equal(AttemptLifecycleState.Failed, projection!.CurrentRunAttempt!.State);
        Assert.Null(projection.CurrentReviewAttempt);
    }

    [Fact]
    public async Task Runner_completion_records_divergent_salvage_refs_and_shas_as_operator_evidence()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote salvage collision", "Continue safely.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        const string canonical = "runner/agent-runner-e2e/AGT-RUNNER-E2E";
        const string canonicalSha = "09faf1b709faf1b709faf1b709faf1b709faf1b7";
        const string localSha = "b6f23a3fb6f23a3fb6f23a3fb6f23a3fb6f23a3f";
        const string recovery = canonical + "-collision-" + localSha + "-" + canonicalSha;
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: canonical,
            SalvageCommitSha: canonicalSha,
            ResultSha: localSha,
            AttemptChainId: lease.Lease.LeaseId,
            SalvageResolution: "divergent",
            SalvageLocalCommitSha: localSha,
            SalvageRecoveryBranch: recovery,
            SalvageRecoveryCommitSha: localSha,
            SalvageAuthoritativeBaseBranch: canonical,
            SalvageAuthoritativeBaseSha: canonicalSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "salvage-collision-completion",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                lease.Lease.AttemptId!,
                lease.Lease.FencingToken,
                localSha),
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), ct);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var timeline = File.ReadAllText(Path.Combine(moved, "logs", "timeline.jsonl"));
        Assert.Contains($"\"salvageBranch\":\"{canonical}\"", timeline);
        Assert.Contains($"\"salvageCommitSha\":\"{canonicalSha}\"", timeline);
        Assert.Contains("\"salvageResolution\":\"divergent\"", timeline);
        Assert.Contains($"\"salvageLocalCommitSha\":\"{localSha}\"", timeline);
        Assert.Contains($"\"salvageRecoveryBranch\":\"{recovery}\"", timeline);
        Assert.Contains($"\"salvageAuthoritativeBaseBranch\":\"{canonical}\"", timeline);
        Assert.Contains($"\"salvageAuthoritativeBaseSha\":\"{canonicalSha}\"", timeline);
        var deliverables = File.ReadAllText(Path.Combine(moved, "results", "deliverables.md"));
        Assert.Contains($"`{canonical}` at `{canonicalSha}`", deliverables);
        Assert.Contains($"`{recovery}` at `{localSha}`", deliverables);
        Assert.Contains($"`{canonical}` at `{canonicalSha}` was the authoritative pickup base", deliverables);
    }

    /// <summary>
    /// AGT-2494 - the canonical branch of a divergent salvage keeps the remote
    /// tip it collided with, so naming it as the review ref pins the subject to
    /// a SHA that ref never held. That is what happened to AGT-2220 on 28.07.
    /// (<c>resultSha=f538f896</c> on a ref holding <c>744deb89</c>) and it ended
    /// as <c>immutable-result-mismatch</c> with an empty <c>commits[]</c>. The
    /// review subject must name a ref that carries the fenced result.
    /// </summary>
    [Fact]
    public async Task Divergent_completion_reviews_a_ref_that_carries_the_result_sha()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote salvage collision", "Continue safely.", publicKey: TaskKey);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        const string canonical = "runner/agent-runner-e2e/AGT-RUNNER-E2E";
        const string canonicalSha = "09faf1b709faf1b709faf1b709faf1b709faf1b7";
        const string localSha = "b6f23a3fb6f23a3fb6f23a3fb6f23a3fb6f23a3f";
        const string recovery = canonical + "-collision-" + localSha + "-" + canonicalSha;
        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease.AttemptId!, lease.Lease.FencingToken, localSha);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: canonical,
            SalvageCommitSha: canonicalSha,
            ResultSha: localSha,
            AttemptChainId: lease.Lease.LeaseId,
            SalvageResolution: "divergent",
            SalvageLocalCommitSha: localSha,
            SalvageRecoveryBranch: recovery,
            SalvageRecoveryCommitSha: localSha,
            SalvageAuthoritativeBaseBranch: canonical,
            SalvageAuthoritativeBaseSha: canonicalSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "salvage-collision-review-ref",
            BaseSha: "4136f00d4136f00d4136f00d4136f00d4136f00d",
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), ct);

        Assert.NotNull(completion);
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);
        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var subject = ReviewSubjectStore.Read(moved);
        Assert.NotNull(subject);
        Assert.Equal(localSha, subject!.ResultSha);
        // The reviewed ref carries the result: the fenced immutable ref is named
        // for this exact SHA. The canonical branch, which holds canonicalSha, is
        // never claimed as the subject.
        Assert.Equal(immutableRef, subject.ResultRef);
        Assert.Contains(localSha, subject.ResultRef!, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(canonical, subject.ResultRef);
    }

    /// <summary>
    /// AGT-2494, against a real origin - the completion still reports its
    /// immutable result ref, but that ref is gone from the repository (retention
    /// GC), and the canonical branch holds the foreign tip the salvage collided
    /// with. The collision branch is the only ref that carries the fenced result,
    /// so the completion must review it there: no ShaMismatch, an attributed
    /// <c>commits[]</c>, and no escalation of a delivery that demonstrably exists.
    /// </summary>
    [Fact]
    public async Task Divergent_completion_reviews_the_collision_branch_when_the_immutable_ref_is_gone()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Remote salvage collision", "Continue safely.", publicKey: TaskKey);

        const string canonical = "runner/agent-runner-e2e/AGT-RUNNER-E2E";
        var origin = Path.Combine(_workspace, "collision-origin.git");
        var seed = Path.Combine(_workspace, "collision-seed");
        await GitAsync(_workspace, "init", "--bare", "--initial-branch=main", origin);
        await GitAsync(_workspace, "init", seed);
        await GitAsync(seed, "config", "user.name", "Test");
        await GitAsync(seed, "config", "user.email", "test@example.invalid");
        await File.WriteAllTextAsync(Path.Combine(seed, "base.txt"), "base");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "commit", "-m", "chore: base");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        var baseSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();

        // The canonical branch as origin holds it: a foreign tip the salvage
        // refused to overwrite.
        await GitAsync(seed, "checkout", "-b", canonical, baseSha);
        await File.WriteAllTextAsync(Path.Combine(seed, "foreign.txt"), "foreign");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "commit", "-m", "feat: foreign tip that won the canonical ref");
        var canonicalSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(seed, "push", "origin", canonical);

        // This run's own result, parked on the collision branch.
        await GitAsync(seed, "checkout", "-b", "salvage-work", baseSha);
        await File.WriteAllTextAsync(Path.Combine(seed, "result.txt"), "result");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "commit", "-m", "feat: the delivered result");
        var localSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        var recovery = $"{canonical}-collision-{localSha}-{canonicalSha}";
        await GitAsync(seed, "push", "origin", $"HEAD:refs/heads/{recovery}");

        // The project checkout the server inspects the delivery from.
        await GitAsync(_watchPath, "init");
        await GitAsync(_watchPath, "remote", "add", "origin", origin);

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        var ct = CancellationToken.None;
        await client.RegisterAsync(ProjectName, "service", ct);
        StartInProgress(factory, TaskKey);
        var lease = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "hetzner-test", 4242, "codex"), ct);
        Assert.True(lease.Granted);
        Assert.NotNull(lease.Lease);

        // Reported, but no longer on origin - exactly what retention GC leaves
        // behind, and what made the canonical branch the only remaining claim.
        var goneImmutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.Lease.AttemptId!, lease.Lease.FencingToken, localSha);
        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey,
            lease.Lease.LeaseId,
            lease.Lease.FencingToken,
            RunnerId,
            "Done",
            Source: ProjectName,
            SalvageBranch: canonical,
            SalvageCommitSha: canonicalSha,
            ResultSha: localSha,
            AttemptChainId: lease.Lease.LeaseId,
            SalvageResolution: "divergent",
            SalvageLocalCommitSha: localSha,
            SalvageRecoveryBranch: recovery,
            SalvageRecoveryCommitSha: localSha,
            SalvageAuthoritativeBaseBranch: canonical,
            SalvageAuthoritativeBaseSha: canonicalSha,
            AttemptId: lease.Lease.AttemptId,
            AuthorityEpoch: lease.Lease.AuthorityEpoch,
            IdempotencyKey: "salvage-collision-gc-completion",
            BaseSha: baseSha,
            ImmutableResultRef: goneImmutableRef,
            ArtifactManifestDigest:
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            IntegrationBranch: "refs/heads/main"), ct);

        Assert.NotNull(completion);
        // Not escalated: the delivery exists, it just lives on the collision branch.
        Assert.Equal(TaskStates.AutoReview, completion!.TargetState);

        var moved = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        var subject = ReviewSubjectStore.Read(moved);
        Assert.NotNull(subject);
        Assert.Equal(localSha, subject!.ResultSha);
        Assert.Equal(recovery, subject.ResultRef);
        Assert.NotEqual(canonical, subject.ResultRef);

        // The reviewed ref really carries the result, and the range is attributed
        // instead of leaving commits[] empty as it did for AGT-2220.
        var cardJson = File.ReadAllText(Path.Combine(moved, "task.json"));
        var card = JsonDocument.Parse(cardJson);
        Assert.True(card.RootElement.TryGetProperty("commits", out var commitsElement), cardJson);
        var commits = commitsElement.EnumerateArray().ToArray();
        Assert.NotEmpty(commits);
        Assert.Equal(localSha, CommitField(commits[^1], "sha", cardJson));
        Assert.Equal(recovery, CommitField(commits[^1], "branch", cardJson));
    }

    [Fact]
    public async Task AGT_3245_fenced_base_refusal_requeues_with_both_commits_and_a_result_checkout_base()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Fenced salvage continuation", "Finish the earlier work.", publicKey: TaskKey);
        var origin = await SeedOriginAsync();
        var publisher = Path.Combine(_workspace, "fence-publisher");
        await GitAsync(_workspace, "clone", origin, publisher);
        await GitAsync(publisher, "config", "user.name", "Test");
        await GitAsync(publisher, "config", "user.email", "test@example.invalid");
        await GitAsync(publisher, "checkout", "-b", "previous-salvage", "origin/main");
        await File.WriteAllTextAsync(Path.Combine(publisher, "earlier.txt"), "earlier work");
        await GitAsync(publisher, "add", "earlier.txt");
        await GitAsync(publisher, "commit", "-m", "wip(runner): salvage before teardown - outcome Unknown");
        var previousSalvageSha = (await GitAsync(publisher, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(publisher, "push", "origin", "HEAD:refs/heads/previous-salvage");
        await GitAsync(publisher, "checkout", "-b", "new-attempt", "origin/main");
        await File.WriteAllTextAsync(Path.Combine(publisher, "current.txt"), "current attempt");
        await GitAsync(publisher, "add", "current.txt");
        await GitAsync(publisher, "commit", "-m", "feat: current attempt without salvage");
        var refusedResultSha = (await GitAsync(publisher, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(_watchPath, "init");
        await GitAsync(_watchPath, "remote", "add", "origin", origin);
        await GitAsync(_watchPath, "fetch", "origin");

        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await client.RegisterAsync(ProjectName, "service", CancellationToken.None);
        StartInProgress(factory, TaskKey);
        var acquired = await client.AcquireLeaseAsync(
            new RAcquire(TaskKey, RunnerId, ProjectName, "host", 4242, "codex"), CancellationToken.None);
        Assert.True(acquired.Granted);
        var lease = acquired.Lease!;
        var immutableRef = Contract.FencedGitRefs.ImmutableResult(
            lease.AttemptId!, lease.FencingToken, refusedResultSha);
        await GitAsync(publisher, "push", "origin", $"{refusedResultSha}:{immutableRef}");

        var completion = await client.CompleteRunAsync(new RRemoteComplete(
            TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, "Done",
            Source: ProjectName,
            ResultSha: refusedResultSha,
            AttemptChainId: lease.LeaseId,
            AttemptId: lease.AttemptId,
            AuthorityEpoch: lease.AuthorityEpoch,
            IdempotencyKey: "agt-3245-fence-refusal",
            BaseSha: previousSalvageSha,
            ImmutableResultRef: immutableRef,
            ArtifactManifestDigest: new string('a', 64),
            IntegrationBranch: "refs/heads/main"), CancellationToken.None);

        Assert.Equal(TaskStates.Ready, completion?.TargetState);
        Assert.Contains(previousSalvageSha, completion!.Message);
        Assert.Contains(refusedResultSha, completion.Message);
        var ready = Path.Combine(_watchPath, TaskStates.Ready, TaskKey);
        var prompt = File.ReadAllText(Path.Combine(ready, "prompt.md"));
        Assert.Contains(previousSalvageSha, prompt);
        Assert.Contains(refusedResultSha, prompt);
        Assert.Contains("Merge the previous salvage base commit into this result", prompt);
        var baseRecord = ContinuationBaseStore.Read(ready);
        Assert.Equal(immutableRef, baseRecord?.Ref);
        Assert.Equal(refusedResultSha, baseRecord?.CommitSha);
        Assert.Null(ReviewSubjectStore.Read(ready));
    }
}
