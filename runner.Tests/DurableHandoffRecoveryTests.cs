using AgentRunner.WorkContainers;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

using VersionedArtifactIngestRequest = AgentStudio.TaskServer.Contracts.ArtifactIngestRequest;

namespace AgentRunner.Tests;

public sealed class DurableHandoffRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "runner-recovery-tests",
        Guid.NewGuid().ToString("N"));

    // AGT-4829: bounds every runner call of one test, so a wait that never
    // ends fails that test with its stack instead of hanging the test host.
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(60));

    [Fact]
    public async Task Prelaunch_infrastructure_release_is_not_replayed_after_restart()
    {
        var authority = new RunOutboxAuthority("run-prelaunch", "TASK-11", "runner-a", "old-host:43", "lease-c", 11);
        var outbox = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        outbox.Enqueue("status", "{}");
        outbox.RecordHandoffState("abandoned-prelaunch");
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, "runner-a", usesDurableTaskServer: true);

        await new DurableHandoffRecovery(Options(), client, _ => { }).RecoverAllAsync(_deadline.Token);

        Assert.Equal(0, handler.RenewalCalls);
        Assert.Equal("abandoned-prelaunch", outbox.Snapshot.FinalHandoffState);
    }

    [Fact]
    public async Task Restart_replays_handoff_and_completion_without_starting_a_coding_process()
    {
        var authority = new RunOutboxAuthority(
            "run-recovery",
            "TASK-9",
            "runner-a",
            "old-host:41",
            "lease-a",
            9);
        var outbox = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        var manifest = RemoteTaskRunner.BuildArtifactManifest([]);
        var resultSha = new string('2', 40);
        var envelope = new ImmutableResultEnvelope(
            "repo-9",
            authority.RunId,
            new string('1', 40),
            resultSha,
            FencedGitRefs.ImmutableResult(authority.RunId, authority.Fence, resultSha),
            null,
            manifest.Digest);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload(
                "repo-9", null, "main", new string('1', 40)),
            WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(
            new DurableTerminalPayload("Done", null),
            WebJson));
        outbox.Enqueue("artifact-manifest", manifest.Json);
        outbox.Enqueue("final-result", JsonSerializer.Serialize(envelope, WebJson));

        var handler = new RecordingHandler();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
        };
        using var client = new TaskServerClient(
            http,
            "runner-a",
            usesDurableTaskServer: true);
        var options = Options();

        await new DurableHandoffRecovery(options, client, _ => { })
            .RecoverAllAsync(_deadline.Token);

        var reopened = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        Assert.Equal("completed", reopened.Snapshot.FinalHandoffState);
        Assert.Empty(reopened.Pending);
        Assert.Equal(1, handler.RenewalCalls);
        Assert.Equal(authority.Fence, handler.LastRenewal?.Fence);
        Assert.Equal(1, handler.HandoffCalls);
        Assert.Equal(1, handler.CompletionCalls);
        Assert.Equal(0, handler.CodingProcessCalls);
    }

    [Fact]
    public async Task Recovery_repairs_a_response_received_before_atomic_local_ack_persistence()
    {
        var authority = new RunOutboxAuthority(
            "run-split-ack",
            "TASK-10",
            "runner-a",
            "old-host:42",
            "lease-b",
            10);
        var outbox = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        var manifest = RemoteTaskRunner.BuildArtifactManifest([]);
        var resultSha = new string('4', 40);
        var envelope = new ImmutableResultEnvelope(
            "repo-10",
            authority.RunId,
            new string('3', 40),
            resultSha,
            FencedGitRefs.ImmutableResult(authority.RunId, authority.Fence, resultSha),
            null,
            manifest.Digest);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload(
                "repo-10", null, "main", new string('3', 40)),
            WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(
            new DurableTerminalPayload("Done", null),
            WebJson));
        outbox.Enqueue("artifact-manifest", manifest.Json);
        var final = outbox.Enqueue(
            "final-result",
            JsonSerializer.Serialize(envelope, WebJson));
        outbox.Acknowledge(final.Sequence);

        var handler = new RecordingHandler();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
        };
        using var client = new TaskServerClient(
            http,
            "runner-a",
            usesDurableTaskServer: true);

        await new DurableHandoffRecovery(Options(), client, _ => { })
            .RecoverAllAsync(_deadline.Token);

        var recovered = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        Assert.NotNull(recovered.HandoffAcknowledgement);
        Assert.Equal(final.Sequence, recovered.HandoffAcknowledgement!.AcknowledgedSequence);
        Assert.Equal("completed", recovered.Snapshot.FinalHandoffState);
        Assert.Equal(1, handler.HandoffCalls);
        Assert.Equal(1, handler.CompletionCalls);
        Assert.Equal(1, handler.RenewalCalls);
    }

    [Fact]
    public async Task Recovery_sends_nothing_when_exact_authority_cannot_be_reconciled()
    {
        var authority = new RunOutboxAuthority(
            "run-unreconciled",
            "TASK-10B",
            "runner-a",
            "old-host:42",
            "lease-unreconciled",
            22);
        var outbox = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        outbox.Enqueue("status", """{"phase":"terminal-queued"}""");
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload(
                "repo-10b", null, "main", new string('5', 40)),
            WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(
            new DurableTerminalPayload("Done", null),
            WebJson));
        outbox.Enqueue(
            "artifact-manifest",
            RemoteTaskRunner.BuildArtifactManifest([]).Json);

        var handler = new RecordingHandler(HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
        };
        using var client = new TaskServerClient(
            http,
            "runner-a",
            usesDurableTaskServer: true);

        await new DurableHandoffRecovery(Options(), client, _ => { })
            .RecoverAllAsync(_deadline.Token);

        var unchanged = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        Assert.Equal("collecting", unchanged.Snapshot.FinalHandoffState);
        Assert.NotEmpty(unchanged.Pending);
        Assert.Equal(1, handler.RenewalCalls);
        Assert.Equal(0, handler.EventCalls);
        Assert.Equal(0, handler.HandoffCalls);
        Assert.Equal(0, handler.ArtifactCalls);
        Assert.Equal(0, handler.CompletionCalls);
        Assert.Equal(0, handler.OutboxStatusCalls);
    }

    [Fact]
    public async Task Periodic_recovery_skips_an_outbox_owned_by_a_live_slot()
    {
        var authority = new RunOutboxAuthority(
            "run-active",
            "TASK-11",
            "runner-a",
            "new-host:43",
            "lease-c",
            11);
        var outbox = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        outbox.Enqueue("status", """{"phase":"running"}""");
        using var active = outbox.MarkActive();
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
        };
        using var client = new TaskServerClient(
            http,
            "runner-a",
            usesDurableTaskServer: true);

        await new DurableHandoffRecovery(Options(), client, _ => { })
            .RecoverAllAsync(_deadline.Token);

        var unchanged = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        Assert.Equal("collecting", unchanged.Snapshot.FinalHandoffState);
        Assert.Equal(0, handler.RenewalCalls);
        Assert.Equal(0, handler.HandoffCalls);
        Assert.Equal(0, handler.CompletionCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Crash_before_or_after_artifact_upload_converges_without_coding(
        bool artifactUploadWasAcknowledged)
    {
        var origin = await SeedOriginAsync();
        var options = Options(origin);
        var authority = new RunOutboxAuthority(
            artifactUploadWasAcknowledged ? "run-after-upload" : "run-before-upload",
            "TASK-12",
            "runner-a",
            "old-host:44",
            "lease-d",
            12);
        var workspace = new GitWorkspace(
            options,
            authority.TaskKey,
            _ => { },
            "repo-12",
            origin,
            "main",
            sourceRunAttemptId: authority.RunId,
            fencingToken: authority.Fence);
        await workspace.PrepareAsync(_deadline.Token);
        var baseSha = workspace.BaseSha!;
        await File.WriteAllTextAsync(
            Path.Combine(workspace.RepoPath, "result.txt"),
            "durable result");
        var results = Path.Combine(
            _root,
            "tasks",
            GitWorkspace.SafeSegment(authority.TaskKey),
            "results");
        Directory.CreateDirectory(results);
        var evidence = System.Text.Encoding.UTF8.GetBytes("tested evidence");
        await File.WriteAllBytesAsync(Path.Combine(results, "evidence.txt"), evidence);

        var outbox = DurableRunOutbox.Open(
            Path.Combine(_root, "outbox"),
            authority);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload("repo-12", origin, "main", baseSha),
            WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(
            new DurableTerminalPayload("Done", null),
            WebJson));
        if (artifactUploadWasAcknowledged)
        {
            var sha = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(evidence))
                .ToLowerInvariant();
            outbox.Enqueue("artifact", JsonSerializer.Serialize(
                new DurableArtifactPayload(
                    "results/evidence.txt",
                    "text/plain",
                    Convert.ToBase64String(evidence),
                    sha),
                WebJson));
            var manifest = RemoteTaskRunner.BuildArtifactManifest(
            [
                new ArtifactManifestEntry(
                    "results/evidence.txt",
                    sha,
                    evidence.LongLength),
            ]);
            var manifestItem = outbox.Enqueue("artifact-manifest", manifest.Json);
            outbox.Acknowledge(manifestItem.Sequence);
        }

        var handler = new RecordingHandler();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
        };
        using var client = new TaskServerClient(
            http,
            "runner-a",
            usesDurableTaskServer: true);
        var recovery = new DurableHandoffRecovery(options, client, _ => { });

        await recovery.RecoverAllAsync(_deadline.Token);
        var renewalsDuringRecovery = handler.RenewalCalls;
        await recovery.RecoverAllAsync(_deadline.Token);

        var envelope = Assert.IsType<ImmutableResultEnvelope>(handler.LastEnvelope);
        Assert.Equal(authority.RunId, envelope.SourceRunAttemptId);
        Assert.Equal(baseSha, envelope.BaseSha);
        Assert.False(Directory.Exists(workspace.RepoPath));
        Assert.Equal(1, handler.HandoffCalls);
        Assert.Equal(1, handler.CompletionCalls);
        // Publication can cross several heartbeat intervals on a busy host.
        Assert.True(renewalsDuringRecovery >= 2);
        Assert.Equal(renewalsDuringRecovery, handler.RenewalCalls);
        // One artifact write happens before the one fenced completion. Result
        // finalization has its own endpoint. A second recovery observes the
        // settled outbox and does not duplicate either operation.
        Assert.Equal(artifactUploadWasAcknowledged ? 0 : 1, handler.ArtifactCalls);
        Assert.Equal(0, handler.CodingProcessCalls);

        var reader = Path.Combine(_root, "read-only-reconstruction");
        await GitAsync(_root, "clone", origin, reader);
        await GitAsync(
            reader,
            "fetch",
            "origin",
            envelope.ImmutableRemoteRef!);
        Assert.Equal(
            envelope.ResultSha,
            (await GitAsync(reader, "rev-parse", "FETCH_HEAD")).StdOut);
    }

    [SkippableTheory]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task Refused_publication_recovery_parks_once_only_if_the_budget_is_exhausted(
        bool alwaysRefuse, int? unavailableRefChecks)
    {
        PlatformGate.LinuxOnly("the fake remote uses an executable POSIX pre-receive hook");
        var origin = await SeedOriginAsync();
        var options = Options(origin);
        var authority = new RunOutboxAuthority("run-refusal", "TASK-15", "runner-a", "old-host:44", "lease-f", 15);
        var workspace = new GitWorkspace(options, authority.TaskKey, _ => { }, "repo-15", origin, "main",
            sourceRunAttemptId: authority.RunId, fencingToken: authority.Fence);
        await workspace.PrepareAsync(_deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "result.txt"), "finished work");
        var outboxDir = Path.Combine(_root, "outbox");
        var outbox = DurableRunOutbox.Open(outboxDir, authority);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload("repo-15", origin, "main", workspace.BaseSha!), WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(new DurableTerminalPayload("Done", null), WebJson));

        var hook = Path.Combine(origin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\necho 'Temporary receiver failure' >&2\nexit 1\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var handler = new RecordingHandler(loseFirstCompletionAcknowledgement: alwaysRefuse);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, "runner-a", usesDurableTaskServer: true);
        var delays = new List<TimeSpan>();
        var log = new List<string>();
        var offlineOrigin = origin + ".offline";
        var recovery = new DurableHandoffRecovery(options, client, log.Add)
        {
            PushRecovery = new RepositoryPushRecovery((delay, _) =>
            {
                Assert.True(Directory.Exists(workspace.RepoPath));
                Assert.Equal(0, handler.CompletionCalls);
                delays.Add(delay);
                if (unavailableRefChecks != 0 && delays.Count == 1)
                    Directory.Move(origin, offlineOrigin);
                if (delays.Count > 1 && delays.Count - 1 == unavailableRefChecks)
                    Directory.Move(offlineOrigin, origin);
                if (!alwaysRefuse && Directory.Exists(origin))
                    File.Delete(hook);
                return Task.CompletedTask;
            }),
        };

        await recovery.RecoverAllAsync(_deadline.Token);
        var first = DurableRunOutbox.Open(outboxDir, authority);
        if (unavailableRefChecks is null)
        {
            Assert.Equal("transfer-recovery", first.Snapshot.FinalHandoffState);
            Assert.DoesNotContain(first.Items, item => item.Kind is "final-result" or "completion");
            Assert.Equal(0, handler.HandoffCalls);
            Assert.Equal(0, handler.CompletionCalls);
            Assert.True(Directory.Exists(workspace.RepoPath));

            Directory.Move(offlineOrigin, origin);
            if (!alwaysRefuse)
                File.Delete(hook);
            await recovery.RecoverAllAsync(_deadline.Token);
            first = DurableRunOutbox.Open(outboxDir, authority);
        }
        var completion = Assert.Single(first.Items, item => item.Kind == "completion");
        await recovery.RecoverAllAsync(_deadline.Token);
        await recovery.RecoverAllAsync(_deadline.Token);

        var settled = DurableRunOutbox.Open(outboxDir, authority);
        Assert.Equal("completed", settled.Snapshot.FinalHandoffState);
        Assert.Empty(settled.Pending);
        Assert.Equal(completion, Assert.Single(settled.Items, item => item.Kind == "completion"));
        var request = Assert.IsType<CompleteRunRequest>(handler.LastCompletion);
        Assert.Equal(completion.IdempotencyKey, request.IdempotencyKey);
        Assert.Equal(alwaysRefuse ? "Blocked" : "Done", request.Outcome);
        Assert.Equal(alwaysRefuse ? 0 : 1, handler.HandoffCalls);
        Assert.Equal(alwaysRefuse, Directory.Exists(workspace.RepoPath));
        var schedule = RepositoryPushRecoveryPolicy.Delays;
        var pushDelays = alwaysRefuse ? schedule : schedule.Take(1);
        var proofRetries = unavailableRefChecks ?? schedule.Count;
        var resumedDelay = unavailableRefChecks is null ? pushDelays.Take(1) : Enumerable.Empty<TimeSpan>();
        Assert.Equal(
            pushDelays.Take(1).Concat(schedule.Take(proofRetries)).Concat(resumedDelay).Concat(pushDelays.Skip(1)),
            delays);
        var failedChecks = unavailableRefChecks ?? schedule.Count + 1;
        Assert.Equal(failedChecks,
            log.Count(line => line.StartsWith("worktree-push-proof-unavailable ", StringComparison.Ordinal)));
        Assert.Equal(alwaysRefuse ? 5 : 1,
            log.Count(line => line.StartsWith("worktree-push-refused ", StringComparison.Ordinal)));
        if (alwaysRefuse)
        {
            var receiptItem = Assert.Single(settled.Items, item => item.Kind == ResultPushReceipt.OutboxKind);
            Assert.True(receiptItem.Sequence < completion.Sequence);
            var receipt = Assert.Single(handler.ResultPushEvents);
            Assert.Equal(ResultPushRefusal.TransientRetriesExhausted, receipt.Refusal);
            Assert.Equal(ResultPushCustody.LocalWorktreeRetained, receipt.Custody);
            Assert.Equal(schedule.Count, receipt.Retries);
            Assert.Equal(0, handler.ResultPushEventsAfterCompletion);
            Assert.Equal(2, handler.CompletionCalls);
            Assert.Equal(1, handler.CompletedRuns);
            Assert.Contains("failed after 5 push attempts", request.Summary);
            Assert.Contains("Temporary receiver failure", request.Summary);
            Assert.Contains("worktree-blocked", request.NeedsInputMessage);
        }
    }

    [Fact]
    public async Task Failed_upload_and_outcome_report_replay_after_completion_without_duplicate_artifacts()
    {
        var authority = new RunOutboxAuthority(
            "run-artifact-replay", "TASK-13", "runner-a", "old-host:45", "lease-e", 13);
        var evidence = RemoteTaskRunner.AttemptEvidenceDir(
            _root, authority.TaskKey, authority.RunId);
        Directory.CreateDirectory(evidence);
        var bytes = Encoding.UTF8.GetBytes("replay evidence");
        await File.WriteAllBytesAsync(Path.Combine(evidence, "evidence.txt"), bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
            .ToLowerInvariant();
        var manifest = RemoteTaskRunner.BuildArtifactManifest(
        [
            new ArtifactManifestEntry("results/evidence.txt", sha, bytes.LongLength),
        ]);
        var resultSha = new string('6', 40);
        var outbox = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload("repo-13", null, "main", new string('5', 40)),
            WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(
            new DurableTerminalPayload("Done", null), WebJson));
        outbox.Enqueue("artifact-manifest", manifest.Json);
        outbox.Enqueue("final-result", JsonSerializer.Serialize(
            new ImmutableResultEnvelope(
                "repo-13", authority.RunId, new string('5', 40), resultSha,
                FencedGitRefs.ImmutableResult(authority.RunId, authority.Fence, resultSha),
                null, manifest.Digest), WebJson));

        var handler = new RecordingHandler(
            loseFirstArtifactAcknowledgement: true,
            failFirstPartialReport: true);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(
            http, "runner-a", usesDurableTaskServer: true);
        var recovery = new DurableHandoffRecovery(Options(), client, _ => { });

        await recovery.RecoverAllAsync(_deadline.Token);
        var partial = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        Assert.Equal("artifact-replay", partial.Snapshot.FinalHandoffState);
        Assert.NotNull(partial.PendingArtifactReport);
        Assert.Equal(1, handler.CompletionCalls);
        Assert.Equal(1, handler.StoredArtifactCount);
        Assert.Equal(1, handler.PartialReportCalls);

        await recovery.RecoverAllAsync(_deadline.Token);
        var completed = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        Assert.Equal("completed", completed.Snapshot.FinalHandoffState);
        Assert.Null(completed.PendingArtifactReport);
        Assert.Equal(1, handler.CompletionCalls);
        Assert.Equal(1, handler.RenewalCalls);
        Assert.Equal(2, handler.ArtifactCalls);
        Assert.Equal(1, handler.StoredArtifactCount);
        Assert.Equal(2, handler.PartialReportCalls);
        Assert.Equal(1, handler.ArtifactCallsAfterCompletion);
        Assert.Equal(authority.RunnerId, handler.LastArtifact!.RunnerId);
        Assert.Equal(authority.InstanceId, handler.LastArtifact.InstanceId);
        Assert.Equal(authority.LeaseId, handler.LastArtifact.LeaseId);
        Assert.Equal(authority.Fence, handler.LastArtifact.Fence);
        var reported = JsonSerializer.Deserialize<ArtifactTransferReportRequest>(
            handler.LastPartialReport!.PayloadJson, WebJson)!;
        Assert.Equal(ArtifactTransferOutcomes.TransferFailed, Assert.Single(reported.Issues).Outcome);
        Assert.Equal(1, reported.Issues[0].Attempts);

        await recovery.RecoverAllAsync(_deadline.Token);
        Assert.Equal(2, handler.ArtifactCalls);
    }

    [Fact]
    public async Task Failed_pending_report_does_not_skip_artifact_transfer_before_completion()
    {
        var authority = new RunOutboxAuthority(
            "run-pending-report", "TASK-14", "runner-a", "old-host:46", "lease-f", 14);
        var evidence = RemoteTaskRunner.AttemptEvidenceDir(
            _root, authority.TaskKey, authority.RunId);
        Directory.CreateDirectory(evidence);
        var bytes = Encoding.UTF8.GetBytes("evidence after report failure");
        await File.WriteAllBytesAsync(Path.Combine(evidence, "evidence.txt"), bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
            .ToLowerInvariant();
        var manifest = RemoteTaskRunner.BuildArtifactManifest(
        [
            new ArtifactManifestEntry("results/evidence.txt", sha, bytes.LongLength),
        ]);
        var resultSha = new string('7', 40);
        var outbox = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload("repo-14", null, "main", new string('5', 40)),
            WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(
            new DurableTerminalPayload("Done", null), WebJson));
        outbox.Enqueue("artifact-manifest", manifest.Json);
        outbox.Enqueue("final-result", JsonSerializer.Serialize(
            new ImmutableResultEnvelope(
                "repo-14", authority.RunId, new string('5', 40), resultSha,
                FencedGitRefs.ImmutableResult(authority.RunId, authority.Fence, resultSha),
                null, manifest.Digest), WebJson));
        outbox.RecordPendingArtifactReport(new ArtifactTransferReportRequest(
            authority.TaskKey,
            "partial",
            [new ArtifactTransferIssue(
                "results/evidence.txt", bytes.LongLength, "previous upload failed",
                ArtifactTransferOutcomes.TransferFailed, Attempts: 1)],
            authority.RunnerId,
            authority.LeaseId,
            authority.Fence,
            authority.RunId));

        var handler = new RecordingHandler(failFirstPartialReport: true);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(
            http, "runner-a", usesDurableTaskServer: true);
        var recovery = new DurableHandoffRecovery(Options(), client, _ => { });

        await recovery.RecoverAllAsync(_deadline.Token);

        var partial = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        Assert.Equal("artifact-replay", partial.Snapshot.FinalHandoffState);
        Assert.NotNull(partial.PendingArtifactReport);
        Assert.Equal(1, handler.PartialReportCalls);
        Assert.Equal(1, handler.ArtifactCalls);
        Assert.Equal(0, handler.ArtifactCallsAfterCompletion);
        Assert.Equal(1, handler.StoredArtifactCount);
        Assert.Equal(1, handler.CompletionCalls);

        await recovery.RecoverAllAsync(_deadline.Token);

        var completed = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        Assert.Equal("completed", completed.Snapshot.FinalHandoffState);
        Assert.Null(completed.PendingArtifactReport);
        Assert.Equal(2, handler.PartialReportCalls);
        Assert.Equal(1, handler.CompletionCalls);
        Assert.Equal(1, handler.ArtifactCalls); // the acknowledged file is not sent again
        Assert.Equal(1, handler.StoredArtifactCount);
    }

    [Fact]
    public async Task Restart_after_half_of_the_files_sends_only_the_rest_as_packages()
    {
        var authority = new RunOutboxAuthority(
            "run-half-sent", "TASK-16", "runner-a", "old-host:48", "lease-h", 16);
        var evidence = RemoteTaskRunner.AttemptEvidenceDir(_root, authority.TaskKey, authority.RunId);
        Directory.CreateDirectory(evidence);
        var files = new List<ArtifactTransferCandidate>();
        for (var index = 0; index < 120; index++)
        {
            var bytes = Encoding.UTF8.GetBytes($"evidence {index}");
            var path = Path.Combine(evidence, $"{index:D3}.txt");
            await File.WriteAllBytesAsync(path, bytes);
            files.Add(new ArtifactTransferCandidate(path, $"results/{index:D3}.txt", bytes.LongLength,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()));
        }
        var manifest = RemoteTaskRunner.BuildArtifactManifest(
            files.Select(file => new ArtifactManifestEntry(file.RelativePath, file.Sha256!, file.SizeBytes)).ToList());
        var resultSha = new string('8', 40);
        var outbox = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload("repo-16", null, "main", new string('5', 40)), WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(new DurableTerminalPayload("Done", null), WebJson));
        outbox.Enqueue("artifact-manifest", manifest.Json);
        outbox.Enqueue("final-result", JsonSerializer.Serialize(
            new ImmutableResultEnvelope(
                "repo-16", authority.RunId, new string('5', 40), resultSha,
                FencedGitRefs.ImmutableResult(authority.RunId, authority.Fence, resultSha),
                null, manifest.Digest), WebJson));
        // The first process recorded the acknowledgement of half of the files and died.
        ArtifactAcknowledgementJournal.Open(_root, authority.TaskKey, authority.RunId).Record(files.Take(60));
        var handler = new RecordingHandler(filesPerRequest: ArtifactPackageProtocol.MaxFiles);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, "runner-a", usesDurableTaskServer: true);

        await new DurableHandoffRecovery(Options(), client, _ => { }).RecoverAllAsync(_deadline.Token);

        Assert.Equal([50, 10], handler.Packages.Select(package => package.Files.Count));
        Assert.Equal(0, handler.ArtifactCalls);
        Assert.Equal(files.Skip(60).Select(file => file.RelativePath),
            handler.Packages.SelectMany(package => package.Files).Select(file => file.Name));
        Assert.All(handler.Packages, package =>
        {
            Assert.Equal(authority.Fence, package.Fence);
            Assert.Equal(authority.InstanceId, package.InstanceId);
            Assert.Equal(authority.LeaseId, package.LeaseId);
        });
        Assert.Equal(1, handler.CompletionCalls);
        Assert.Equal("completed",
            DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority).Snapshot.FinalHandoffState);
    }

    [Fact]
    public async Task Accepted_completion_without_local_ack_recovers_from_a_transferring_outbox()
    {
        var authority = new RunOutboxAuthority(
            "run-unacked-completion", "TASK-15", "runner-a", "old-host:47", "lease-g", 15);
        var evidence = RemoteTaskRunner.AttemptEvidenceDir(
            _root, authority.TaskKey, authority.RunId);
        Directory.CreateDirectory(evidence);
        var bytes = Encoding.UTF8.GetBytes("evidence transferred before completion");
        await File.WriteAllBytesAsync(Path.Combine(evidence, "evidence.txt"), bytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
            .ToLowerInvariant();
        var manifest = RemoteTaskRunner.BuildArtifactManifest(
        [
            new ArtifactManifestEntry("results/evidence.txt", sha, bytes.LongLength),
        ]);
        var resultSha = new string('8', 40);
        var envelope = new ImmutableResultEnvelope(
            "repo-15", authority.RunId, new string('5', 40), resultSha,
            FencedGitRefs.ImmutableResult(authority.RunId, authority.Fence, resultSha),
            null, manifest.Digest);
        var outbox = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(
            new DurableRunContextPayload("repo-15", null, "main", new string('5', 40)),
            WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(
            new DurableTerminalPayload("Done", null), WebJson));
        outbox.Enqueue("artifact-manifest", manifest.Json);
        var finalItem = outbox.Enqueue("final-result", JsonSerializer.Serialize(envelope, WebJson));
        var envelopeDigest = ResultEnvelopeDigest.Compute(envelope);
        outbox.Acknowledge(finalItem.Sequence);
        outbox.RecordHandoffAcknowledgement(new ResultHandoffAck(
            authority.RunId, finalItem.Sequence, envelopeDigest, "acknowledged",
            new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc), // clock-independent: fixed journal fact
            new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc), // clock-independent: fixed journal fact
            false));
        // The artifact stage succeeded and the completion item was journaled
        // and accepted by the server, but the runner stopped before it
        // persisted the local acknowledgement.
        outbox.RecordHandoffState("transferring", envelopeDigest);
        outbox.Enqueue("completion", JsonSerializer.Serialize(
            new DurableCompletionPayload("Done", null, envelopeDigest), WebJson));

        var handler = new RecordingHandler(
            HttpStatusCode.Conflict,
            completedOnServer: true);
        // The artifact was stored before completion; only its idempotent
        // replay is accepted now.
        handler.SeedStoredArtifact($"runner-artifact:{authority.RunId}:results/evidence.txt:{sha}");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(
            http, "runner-a", usesDurableTaskServer: true);
        var recovery = new DurableHandoffRecovery(Options(), client, _ => { });

        await recovery.RecoverAllAsync(_deadline.Token);

        var completed = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        Assert.Equal("completed", completed.Snapshot.FinalHandoffState);
        Assert.Empty(completed.Pending);
        Assert.Null(completed.PendingArtifactReport);
        Assert.Equal(1, handler.RenewalCalls);
        Assert.Equal(1, handler.CompletionCalls);
        Assert.Equal(0, handler.RejectedArtifactCalls);
        Assert.Equal(0, handler.PartialReportCalls);
        Assert.Equal(1, handler.StoredArtifactCount);

        await recovery.RecoverAllAsync(_deadline.Token);
        Assert.Equal(1, handler.RenewalCalls);
        Assert.Equal(1, handler.CompletionCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Journaled_completion_replays_with_its_original_fence_and_required_host_steps(bool alreadySettled)
    {
        var options = Options();
        var authority = new RunOutboxAuthority("run-host", "TASK-16", "runner-a", "old-host:48", "lease-h", 16);
        var now = DateTime.UnixEpoch;
        var task = new TaskDto("task-host", "project-1", authority.TaskKey, "Task", "3-progress", 1, now, now, "");
        var run = new RunDto(authority.RunId, task.TaskId, "running", authority.RunnerId, authority.Fence, now, now, null);
        var lease = new LeaseDto(authority.LeaseId, run.RunId, task.TaskId, authority.RunnerId, authority.InstanceId,
            authority.Fence, now, now.AddMinutes(2), "process-unknown");
        var step = new PostStepPlanDto("step-host", run.RunId, HostPostStepIds.WorktreeContainment, authority.RunnerId, "available");
        var acceptance = new WorkPermitAcceptanceDto("accepted", "permit-host", run, task, lease, lease.ExpiresAt, [step]);
        var outbox = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        var baseSha = new string('1', 40);
        var resultSha = new string('2', 40);
        var manifest = RemoteTaskRunner.BuildArtifactManifest([]);
        var envelope = new ImmutableResultEnvelope("repo-host", run.RunId, baseSha, resultSha,
            FencedGitRefs.ImmutableResult(run.RunId, authority.Fence, resultSha), null, manifest.Digest);
        var digest = ResultEnvelopeDigest.Compute(envelope);
        outbox.Enqueue("run-context", JsonSerializer.Serialize(new DurableRunContextPayload("repo-host", null, "main", baseSha), WebJson));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(new DurableTerminalPayload("Done", null), WebJson));
        outbox.Enqueue("artifact-manifest", manifest.Json);
        var final = outbox.Enqueue("final-result", JsonSerializer.Serialize(envelope, WebJson));
        outbox.RecordHandoffAcknowledgement(new ResultHandoffAck(
            run.RunId, final.Sequence, digest, "acknowledged", now, now.AddDays(30), false));
        var completion = outbox.Enqueue("completion", JsonSerializer.Serialize(
            new DurableCompletionPayload("Done", null, digest), WebJson));
        var handler = new HostCompletionHandler(run, step, alreadySettled);
        using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true,
            options: options, runnerInstanceId: "new-host:49", supportsHostOrchestrator: true);
        client.RestoreHostWorkAuthority(acceptance);
        await client.ReportHostAsync(new HostReportRequest(
            HostOrchestratorContract.Current, options.Hostname, client.RunnerInstanceId, 1, now,
            new HostCapacityDto(1, 1, 0, 0, 1), [], [], [], []), _deadline.Token);

        await new DurableHandoffRecovery(options, client, _ => { }).RecoverAllAsync(_deadline.Token);

        var recovered = DurableRunOutbox.Open(Path.Combine(_root, "outbox"), authority);
        Assert.Equal("completed", recovered.Snapshot.FinalHandoffState);
        Assert.Empty(recovered.Pending);
        Assert.Equal(alreadySettled ? 0 : 1, handler.PostStepCompletions);
        Assert.Equal(alreadySettled ? 1 : 2, handler.CompletionRequests.Count);
        Assert.All(handler.CompletionRequests, request =>
        {
            Assert.Equal(completion.IdempotencyKey, request.IdempotencyKey);
            Assert.Equal(completion.Sequence, request.Sequence);
            Assert.Equal(authority.Fence, request.Fence);
            Assert.Equal(authority.InstanceId, request.InstanceId);
            Assert.Equal(authority.LeaseId, request.LeaseId);
            Assert.Equal(digest, request.ResultEnvelopeDigest);
        });
    }

    [Fact]
    public async Task Container_coding_result_reuses_fenced_publication_and_replays_lost_completion_acknowledgement()
    {
        var origin = await SeedOriginAsync();
        var options = Options(origin);
        const string taskKey = "TASK-CONTAINER";
        const string runId = "run-container";
        const string repositoryId = "repository-container";
        var workspace = new GitWorkspace(options, taskKey, _ => { }, repositoryId, origin, "main",
            sourceRunAttemptId: runId, fencingToken: 9);
        await workspace.PrepareAsync(_deadline.Token);
        // Like a v1 coding claim: no separate epoch, so the fence is the container
        // authority epoch that every lease renewal must echo.
        var lease = new RunLeaseInfoDto(taskKey, options.RunnerId, options.RunnerName, options.Hostname, 0,
            options.BackendName, "lease-container", 9, DateTime.UnixEpoch, DateTime.MaxValue, runId);
        var state = new RunnerStateStore(options.StateDir);
        var slot = state.Save(state.Create(taskKey, lease, workspace.RepoPath, runId,
            "new-host:1", repositoryId, origin, "main") with { BaseSha = workspace.BaseSha });
        var work = Path.Combine(_root, "container");
        Directory.CreateDirectory(Path.Combine(work, "worker"));
        Directory.CreateDirectory(Path.Combine(work, "results"));
        var repo = Path.Combine(work, "repo");
        await GitAsync(work, "clone", origin, repo);
        await GitAsync(repo, "checkout", "--detach", workspace.BaseSha!);
        await File.WriteAllBytesAsync(Path.Combine(repo, "changed.bin"), [0, 9, 255]);
        await File.WriteAllTextAsync(Path.Combine(work, "results", "status.md"), "Container evidence");
        await File.WriteAllTextAsync(Path.Combine(work, "worker", "result.json"),
            JsonSerializer.Serialize(new DetachedJobResult(0, "[[TASK_DONE]]", "", false, DateTime.UnixEpoch), WebJson));
        await WorkContainerResultStaging.StageAsync(work, "coding", workspace.BaseSha!, _deadline.Token);
        var spool = WorkContainerResultSpool.For(slot);
        await using (await spool.LockAsync(_deadline.Token))
        {
            var input = new WorkContainerResultSpool.Intent(WorkResultOwner.From(slot),
                workspace.BaseSha!, "image", workspace.ContainerSourceLineage(), RepositoryIdentityContract.FromUrl(origin)!,
                10001, new(2, 1L << 30, 32), null);
            spool.Store(input, 0, await File.ReadAllTextAsync(Path.Combine(work, "terminal-export.json")));
        }
        var expectedTree = spool.ReadExport()!.Payload.OutputTree;

        var handler = new RecordingHandler(loseFirstCompletionAcknowledgement: true);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true, options: options);
        client.RestoreRunAuthority(taskKey, runId, slot.LeaseInstanceId, lease);
        var runner = new RemoteTaskRunner(options, client, _ => { }, state);
        await runner.ReattachAsync(slot, _deadline.Token);
        Assert.True(spool.IsExported);
        var envelope = Assert.IsType<ImmutableResultEnvelope>(handler.LastEnvelope);
        Assert.Equal(workspace.BaseSha, envelope.BaseSha);
        Assert.Equal(expectedTree, (await GitAsync(origin, "show", "-s", "--format=%T", envelope.ResultSha)).StdOut);
        Assert.Equal(1, handler.CompletedRuns);
        Assert.Equal(1, handler.StoredArtifactCount);

        var recovery = new DurableHandoffRecovery(options, client, _ => { });
        await recovery.RecoverAllAsync(_deadline.Token, state.LoadAll());
        await new CodingFinalizationReconciler(options, client, state, _ => { })
            .DriveAsync([], new RunnerProcessInventoryTracker(), _deadline.Token);
        await recovery.RecoverAllAsync(_deadline.Token, state.LoadAll());
        Assert.Equal(1, handler.CompletedRuns);
        Assert.Equal(1, handler.StoredArtifactCount);
        Assert.True(spool.IsAcknowledged);
        Assert.False(spool.IsExported);
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task Missing_container_coding_result_releases_the_original_fence()
    {
        var origin = Path.Combine(_root, "origin.git");
        var options = Options(origin);
        const string taskKey = "TASK-CONTAINER";
        const string runId = "run-container";
        // Like a v1 coding claim: no separate epoch, so the fence is the container
        // authority epoch that every lease renewal must echo.
        var lease = new RunLeaseInfoDto(taskKey, options.RunnerId, options.RunnerName, options.Hostname, 0,
            options.BackendName, "lease-container", 9, DateTime.UnixEpoch, DateTime.MaxValue, runId);
        var state = new RunnerStateStore(options.StateDir);
        var slot = state.Save(state.Create(taskKey, lease, Path.Combine(_root, "missing-worktree"), runId,
            "new-host:1", "repository-container", origin, "main") with { BaseSha = new string('a', 40) });
        var spool = WorkContainerResultSpool.For(slot);
        await using (await spool.LockAsync(_deadline.Token))
        {
            var input = new WorkContainerResultSpool.Intent(WorkResultOwner.From(slot),
                slot.BaseSha!, "image", null, "example", 10001, new(2, 1L << 30, 32), null);
            spool.RecordMissing(input, 137);
        }

        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true, options: options);
        client.RestoreRunAuthority(taskKey, runId, slot.LeaseInstanceId, lease);
        var runner = new RemoteTaskRunner(options, client, _ => { }, state);

        Assert.Equal(3, await runner.ReattachAsync(slot, _deadline.Token));
        var release = Assert.Single(handler.Releases);
        Assert.Equal(lease.LeaseId, release.LeaseId);
        Assert.Equal(lease.FencingToken, release.Fence);
        Assert.Equal(WorkContainerResultSpool.MissingResultReason, release.Detail);
        Assert.Equal(0, handler.HandoffCalls);
        Assert.Equal(0, handler.CompletionCalls);
        Assert.Empty(state.LoadAll());
    }

    private sealed class HostCompletionHandler(RunDto run, PostStepPlanDto step, bool alreadySettled) : HttpMessageHandler
    {
        public int PostStepCompletions { get; private set; }
        public List<CompleteRunRequest> CompletionRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/completion", StringComparison.Ordinal))
            {
                CompletionRequests.Add((await request.Content!.ReadFromJsonAsync<CompleteRunRequest>(ct))!);
                return alreadySettled || PostStepCompletions == 1
                    ? Json(HttpStatusCode.OK, run with { Status = "completed" })
                    : Json(HttpStatusCode.Conflict, new ApiError("host-post-processing-incomplete", "Host step pending."));
            }
            if (path.EndsWith("/post-steps/step-host/complete", StringComparison.Ordinal))
            {
                PostStepCompletions++;
                return Json(HttpStatusCode.OK, new PostStepCompleteResponse("completed", step, "passed", []));
            }
            return path switch
            {
                "/api/v1/runners/runner-a/reports" => Json(HttpStatusCode.OK, new HostReportResponse(
                    "accepted", 1, new HostContractRangeDto(HostOrchestratorContract.Current, HostOrchestratorContract.Current),
                    1, "active", [], [])),
                "/api/v1/runs/run-host/lease/renew" => Json(
                    HttpStatusCode.Conflict, new ApiError("lease-not-active", "Original lease is inactive.")),
                "/api/v1/runs/run-host/post-steps/step-host/claim" => Json(
                    HttpStatusCode.OK, new PostStepClaimResponse("claimed", step, run.Fence!.Value)),
                "/api/v1/artifact-limits" => Json(
                    HttpStatusCode.OK, new ArtifactTransferLimitsResponse(25_000_000, 18_000_000, 100_000_000)),
                "/api/v1/runs/run-host/result-finalization" => Json(
                    HttpStatusCode.OK, new ResultFinalizationDto(
                        run.RunId, ResultFinalizationStatus.Ready, 1, 3, null, null, null, DateTime.UnixEpoch)),
                "/api/v1/runners/runner-a/outbox-status" => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => throw new InvalidOperationException($"Unexpected recovery request: {path}"),
            };
        }

        private static HttpResponseMessage Json<T>(HttpStatusCode status, T payload) =>
            new(status) { Content = JsonContent.Create(payload) };
    }

    private RunnerOptions Options(string? gitRemote = null) => new()
    {
        ServerUrl = "http://localhost",
        RunnerId = "runner-a",
        RunnerName = "runner-a",
        Hostname = "new-host",
        BackendName = "test",
        GitRemote = gitRemote,
        WorkDir = _root,
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "must-not-run",
    };

    private static readonly JsonSerializerOptions WebJson =
        new(JsonSerializerDefaults.Web);

    public void Dispose()
    {
        // The root holds a git clone; its read-only objects make a plain recursive
        // delete throw on Windows and fail the test from teardown.
        ResilientDirectory.TryDelete(_root);
        _deadline.Dispose();
    }

    private async Task<string> SeedOriginAsync()
    {
        Directory.CreateDirectory(_root);
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", origin);
        await GitAsync(_root, "init", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed");
        await GitAsync(seed, "add", "--all");
        await GitAsync(
            seed,
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.invalid",
            "commit",
            "-m",
            "seed");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        return origin;
    }

    private static async Task<ProcessResult> GitAsync(
        string workingDirectory,
        params string[] args)
    {
        var result = await ProcessRunner.RunAsync(
            "git",
            args,
            workingDirectory: workingDirectory);
        Assert.True(
            result.Success,
            $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr}");
        return new ProcessResult(
            result.ExitCode,
            result.StdOut.Trim(),
            result.StdErr.Trim());
    }

    private sealed class RecordingHandler(
        HttpStatusCode renewalStatus = HttpStatusCode.OK,
        bool loseFirstArtifactAcknowledgement = false,
        bool failFirstPartialReport = false,
        bool completedOnServer = false,
        bool loseFirstCompletionAcknowledgement = false,
        int? filesPerRequest = null) : HttpMessageHandler
    {
        private readonly HashSet<string> _storedArtifactKeys = new(StringComparer.Ordinal);
        public void SeedStoredArtifact(string idempotencyKey) => _storedArtifactKeys.Add(idempotencyKey);
        public int RejectedArtifactCalls { get; private set; }
        public int RenewalCalls { get; private set; }
        public int HandoffCalls { get; private set; }
        public int CompletionCalls { get; private set; }
        public int CompletedRuns { get; private set; }
        public CompleteRunRequest? LastCompletion { get; private set; }
        public int ArtifactCalls { get; private set; }
        public List<ArtifactPackageRequest> Packages { get; } = [];
        public int ArtifactCallsAfterCompletion { get; private set; }
        public int StoredArtifactCount => _storedArtifactKeys.Count;
        public int PartialReportCalls { get; private set; }
        public EventIngestRequest? LastPartialReport { get; private set; }
        public VersionedArtifactIngestRequest? LastArtifact { get; private set; }
        public int EventCalls { get; private set; }
        public List<ResultPushReceipt> ResultPushEvents { get; } = [];
        public int ResultPushEventsAfterCompletion { get; private set; }
        public int OutboxStatusCalls { get; private set; }
        public int CodingProcessCalls { get; private set; }
        public LeaseRenewRequest? LastRenewal { get; private set; }
        public List<LeaseReleaseRequest> Releases { get; } = [];
        public ImmutableResultEnvelope? LastEnvelope { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/lease/renew", StringComparison.Ordinal))
            {
                RenewalCalls++;
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                LastRenewal = JsonSerializer.Deserialize<LeaseRenewRequest>(
                    body,
                    WebJson)!;
                if (loseFirstCompletionAcknowledgement && CompletedRuns > 0)
                    return Json(HttpStatusCode.Conflict, new { error = "completed" });
                if (renewalStatus != HttpStatusCode.OK)
                    return Json(renewalStatus, new { error = "partitioned" });
                var runId = path.Split(
                    '/',
                    StringSplitOptions.RemoveEmptyEntries)[3];
                return Json(HttpStatusCode.OK, new LeaseResponse(
                    "renewed",
                    new LeaseDto(
                        LastRenewal.LeaseId,
                        runId,
                        "task-9",
                        LastRenewal.RunnerId,
                        LastRenewal.InstanceId,
                        LastRenewal.Fence,
                        DateTime.UtcNow,
                        DateTime.UtcNow.AddMinutes(15),
                        "active")));
            }
            if (path.EndsWith("/lease/release", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                Releases.Add(JsonSerializer.Deserialize<LeaseReleaseRequest>(body, WebJson)!);
                return Json(HttpStatusCode.OK, new LeaseResponse("Released", null));
            }
            if (path.EndsWith("/result-handoff", StringComparison.Ordinal))
            {
                HandoffCalls++;
                var runId = path.Split(
                    '/',
                    StringSplitOptions.RemoveEmptyEntries)[3];
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var handoff = JsonSerializer.Deserialize<ResultHandoffRequest>(
                    body,
                    WebJson)!;
                LastEnvelope = handoff.Envelope;
                return Json(HttpStatusCode.OK, new ResultHandoffAck(
                    runId,
                    handoff.Sequence,
                    handoff.EnvelopeDigest,
                    "acknowledged",
                    DateTime.UtcNow,
                    DateTime.UtcNow.AddDays(30),
                    false));
            }
            if (path.EndsWith("/completion", StringComparison.Ordinal))
            {
                CompletionCalls++;
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var completion = JsonSerializer.Deserialize<CompleteRunRequest>(body, WebJson)!;
                if (LastCompletion?.IdempotencyKey != completion.IdempotencyKey) CompletedRuns++;
                LastCompletion = completion;
                if (loseFirstCompletionAcknowledgement && CompletionCalls == 1)
                    return Json(HttpStatusCode.ServiceUnavailable, new { error = "lost completion acknowledgement" });
                var runId = path.Split(
                    '/',
                    StringSplitOptions.RemoveEmptyEntries)[3];
                return Json(HttpStatusCode.OK, new RunDto(
                    runId,
                    "task-9",
                    completion.Outcome,
                    completion.RunnerId,
                    completion.Fence,
                    DateTime.UtcNow,
                    DateTime.UtcNow,
                    DateTime.UtcNow));
            }
            if (path.EndsWith("/outbox-status", StringComparison.Ordinal))
            {
                OutboxStatusCalls++;
                return Json(HttpStatusCode.OK, new RunnerOutboxStatusDto(
                    "runner-a",
                    "new-host:1",
                    0,
                    0,
                    0,
                    null,
                    "completed",
                    "run-recovery",
                    null,
                    DateTime.UtcNow));
            }
            if (path.EndsWith("/result-finalization", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new ResultFinalizationDto(
                    path.Split('/', StringSplitOptions.RemoveEmptyEntries)[3],
                    ResultFinalizationStatus.Ready, 1, 3, null, null, null, DateTime.UnixEpoch));
            if (path.EndsWith("/artifact-limits", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, new ArtifactTransferLimitsResponse(
                    25L * 1024 * 1024,
                    18L * 1024 * 1024,
                    100L * 1024 * 1024,
                    MaxFilesPerRequest: filesPerRequest));
            }
            if (path.EndsWith("/artifacts/package", StringComparison.Ordinal))
            {
                var package = JsonSerializer.Deserialize<ArtifactPackageRequest>(
                    await request.Content!.ReadAsStringAsync(cancellationToken), WebJson)!;
                Packages.Add(package);
                return Json(HttpStatusCode.OK,
                    new ArtifactPackageResponse(package.Files.Select(file => file.Name).ToList(), []));
            }
            if (path.EndsWith("/artifacts", StringComparison.Ordinal))
            {
                ArtifactCalls++;
                if (CompletionCalls > 0) ArtifactCallsAfterCompletion++;
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var artifact = JsonSerializer.Deserialize<
                    VersionedArtifactIngestRequest>(
                    body,
                    WebJson)!;
                LastArtifact = artifact;
                if (completedOnServer && !_storedArtifactKeys.Contains(artifact.IdempotencyKey))
                {
                    // The server checks idempotency before attempt state, so
                    // only a replay of an already-stored write is accepted.
                    RejectedArtifactCalls++;
                    return Json(HttpStatusCode.Conflict, new
                    {
                        error = "RunAttempt is Completed and no longer has write authority.",
                    });
                }
                var firstDelivery = _storedArtifactKeys.Add(artifact.IdempotencyKey);
                if (firstDelivery && loseFirstArtifactAcknowledgement)
                    return Json(HttpStatusCode.ServiceUnavailable, new { error = "acknowledgement lost" });
                return Json(HttpStatusCode.Created, new ArtifactDto(
                    artifact.ArtifactId,
                    path.Split('/', StringSplitOptions.RemoveEmptyEntries)[3],
                    artifact.Name,
                    artifact.MediaType,
                    artifact.Sha256,
                    Convert.FromBase64String(artifact.ContentBase64).LongLength,
                    artifact.IdempotencyKey,
                    artifact.Fence,
                    DateTime.UtcNow,
                    artifact.Sequence));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                EventCalls++;
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                var ingest = JsonSerializer.Deserialize<EventIngestRequest>(body, WebJson)!;
                if (ingest.Kind == $"runner.{ResultPushReceipt.OutboxKind}")
                {
                    ResultPushEvents.Add(JsonSerializer.Deserialize<ResultPushReceipt>(ingest.PayloadJson, WebJson)!);
                    if (CompletionCalls > 0) ResultPushEventsAfterCompletion++;
                }
                if (ingest.Kind == "runner.artifact-partial")
                {
                    PartialReportCalls++;
                    LastPartialReport = ingest;
                    if (failFirstPartialReport && PartialReportCalls == 1)
                        return Json(HttpStatusCode.ServiceUnavailable, new { error = "report refused" });
                }
                return Json(HttpStatusCode.Created, new EventDto(
                    1,
                    $"event-{Guid.NewGuid():N}",
                    "run-recovery",
                    "task-9",
                    "runner.event",
                    "{}",
                    $"key-{Guid.NewGuid():N}",
                    9,
                    DateTime.UtcNow));
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json<T>(HttpStatusCode status, T body)
            => new(status)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(body, WebJson),
                    Encoding.UTF8,
                    "application/json"),
            };
    }
}
