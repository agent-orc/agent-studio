using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4790: seven attempts kept their completions pending for hours after the
/// Task Server restart of 6 December 2026. Six runners replayed the completion
/// every minute and got "RunAttempt is Completed and no longer has write
/// authority" because a trim had dropped the settle key (fixed for new
/// attempts by AGT-4774); one attempt never became terminal. Every claim of
/// those cards was refused.
/// </summary>
public sealed class PendingCompletionRecoveryTests : IDisposable
{
    private static readonly string ResultSha = new('a', 40);
    private static readonly string BaseSha = new('b', 40);
    private static readonly string ManifestDigest = new('c', 64);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pending-completion-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 6, 22, 2, 42, DateTimeKind.Utc);
    private Func<string, string, DeliveryVerificationResult> _verify = Verified;
    private string WatchPath => Path.Combine(_root, "projects", "pending");

    [Fact]
    public void Completion_replay_after_a_trimmed_settle_key_is_answered_as_the_recorded_settlement()
    {
        var service = NewAuthority();
        var run = service.AcquireRun("AGT-4742", "repo", null, "runner-a", "host-a", 600, "claim").RunAttempt!;
        var completion = Completion(run, "AGT-4742");
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleRun(completion).Status);
        service.CheckpointForMigration();
        DropSettleKeys(run.AttemptId);
        _now = _now.AddHours(13);
        var restarted = NewAuthority();

        var replay = restarted.SettleRun(completion);

        Assert.Equal(AttemptWriteStatus.Duplicate, replay.Status);
        Assert.Equal(AttemptAuthorityService.SettleReplayRecovered, replay.Message);
        var unchanged = restarted.GetRun(run.AttemptId)!;
        Assert.True(unchanged.CompletionPending);
        Assert.Equal((AttemptLifecycleState.Completed, "done", ResultSha),
            (unchanged.State, unchanged.TerminalOutcome, unchanged.ResultSha));

        // Any fact that differs from the recorded settlement keeps the refusal.
        var otherSha = new string('d', 40);
        var otherResult = completion with
        {
            ResultSha = otherSha,
            ResultEnvelope = completion.ResultEnvelope! with
            {
                ResultSha = otherSha,
                ImmutableRemoteRef = FencedGitRefs.ImmutableResult(run.AttemptId, run.LastFence, otherSha),
            },
            ResultEnvelopeDigest = null,
        };
        Assert.Equal(AttemptWriteStatus.InvalidState, restarted.SettleRun(otherResult).Status);
        Assert.Equal(AttemptWriteStatus.InvalidState, restarted.SettleRun(completion with
        {
            Outcome = "blocked", RequireResultSha = false,
        }).Status);
        Assert.False(restarted.SettleRun(completion with { LeaseId = "lease-of-another-holder" }).Accepted);
        Assert.False(restarted.SettleRun(completion with { RequiresCompletionReceipt = false }).Accepted);
        Assert.True(restarted.GetRun(run.AttemptId)!.CompletionPending);
    }

    [Theory]
    [InlineData(29, null, PendingCompletionRecoveryCodes.PendingTooRecent)]
    [InlineData(31, DeliveryVerificationStatus.RefMissing, PendingCompletionRecoveryCodes.ResultRefMissing)]
    [InlineData(31, DeliveryVerificationStatus.ShaMismatch, PendingCompletionRecoveryCodes.ResultRefMismatch)]
    [InlineData(31, DeliveryVerificationStatus.VerifiedContained, PendingCompletionRecoveryCodes.ResultRefMismatch)]
    [InlineData(31, DeliveryVerificationStatus.NotVerifiable, PendingCompletionRecoveryCodes.ResultRefUnverified)]
    [InlineData(31, DeliveryVerificationStatus.Verified, PendingCompletionRecoveryCodes.Settled)]
    public void Policy_settles_a_terminal_attempt_only_when_its_pushed_result_agrees(
        int minutes, DeliveryVerificationStatus? remote, string expected)
    {
        var run = SettledDto();
        var observation = new ResultRefObservation(remote ?? DeliveryVerificationStatus.Verified,
            run.ResultEnvelope!.ImmutableRemoteRef, ResultSha,
            remote == DeliveryVerificationStatus.Verified ? ResultSha : new string('e', 40), "observed");

        var decision = PendingCompletionRecoveryPolicy.Decide(
            run, isCurrent: true, run.CompletionPendingSince!.Value.AddMinutes(minutes), TimeSpan.FromMinutes(30), observation);

        Assert.Equal(expected, decision.Code);
    }

    [Fact]
    public void Policy_refuses_evidence_that_disagrees_with_the_recorded_attempt()
    {
        var run = SettledDto();
        var at = run.CompletionPendingSince!.Value.AddHours(1);
        var threshold = TimeSpan.FromMinutes(30);
        var verified = new ResultRefObservation(DeliveryVerificationStatus.Verified,
            run.ResultEnvelope!.ImmutableRemoteRef, ResultSha, ResultSha, null);

        Assert.Equal(PendingCompletionRecoveryCodes.EnvelopeMismatch, PendingCompletionRecoveryPolicy.Decide(
            run with { ResultEnvelopeDigest = new string('f', 64) }, true, at, threshold, verified).Code);
        Assert.Equal(PendingCompletionRecoveryCodes.EnvelopeMismatch, PendingCompletionRecoveryPolicy.Decide(
            run with { ResultEnvelope = run.ResultEnvelope with { SourceRunAttemptId = "run_other" } },
            true, at, threshold, verified).Code);
        Assert.Equal(PendingCompletionRecoveryCodes.EnvelopeMissing, PendingCompletionRecoveryPolicy.Decide(
            run with { ResultEnvelope = null, ResultEnvelopeDigest = null }, true, at, threshold, verified).Code);
        Assert.Equal(PendingCompletionRecoveryCodes.ResultRefUnverified, PendingCompletionRecoveryPolicy.Decide(
            run, true, at, threshold, ResultRefObservation.NotRequired).Code);
        Assert.Equal(PendingCompletionRecoveryCodes.NotCurrent, PendingCompletionRecoveryPolicy.Decide(
            run, false, at, threshold, verified).Code);
        Assert.Equal(PendingCompletionRecoveryCodes.NotPending, PendingCompletionRecoveryPolicy.Decide(
            run with { CompletionPending = false }, true, at, threshold, verified).Code);
        // A failed attempt has no result to check and keeps its outcome.
        Assert.Equal(PendingCompletionRecoveryCodes.Settled, PendingCompletionRecoveryPolicy.Decide(
            run with
            {
                State = AttemptLifecycleState.Failed, TerminalOutcome = "blocked", ResultSha = null,
                ResultEnvelope = null, ResultEnvelopeDigest = null,
            }, true, at, threshold, ResultRefObservation.NotRequired).Code);
    }

    [Fact]
    public async Task Late_completion_replay_after_a_lost_acknowledgement_settles_without_moving_the_card()
    {
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "late-replay", "AGT-9101", TaskStates.Progress);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        // The first delivery settled the attempt, then lost its acknowledgement.
        // A different key stands in for the settle key the trim dropped.
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(Completion(attempt, taskKey) with
        {
            Write = new AttemptWriteReference(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, "trimmed-settle-key"),
        }).Status);
        var parked = await client.PostAsJsonAsync(MoveRoute("late-replay"), new { targetState = TaskStates.Backlog });
        Assert.Equal(HttpStatusCode.OK, parked.StatusCode);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            authority.AcquireRun(taskKey, "repo", null, "runner-b", "host-b", 120, "blocked-claim").Status);
        _now = _now.AddHours(4);

        var replay = await client.PostAsJsonAsync("/api/runner/completion", RunnerCompletion(taskKey, attempt));

        Assert.True(replay.StatusCode == HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        var receipt = (await replay.Content.ReadFromJsonAsync<RemoteRunCompletionResponse>())!;
        Assert.Equal(attempt.AttemptId, receipt.RunAttemptId);
        Assert.Equal(TaskStates.Backlog, receipt.TargetState);
        Assert.Contains("runner-replay", receipt.Message);
        var card = Current(factory, "late-replay");
        Assert.Equal(TaskStates.Backlog, card.State);
        var settled = authority.GetRun(attempt.AttemptId)!;
        Assert.False(settled.CompletionPending);
        Assert.Equal((AttemptLifecycleState.Completed, "done", ResultSha),
            (settled.State, settled.TerminalOutcome, settled.ResultSha));
        var recovered = Assert.Single(Timeline(factory, card), item => item.Kind == TimelineEventKinds.RunCompletionRecovered);
        Assert.Equal(PendingCompletionRecoveryService.RunnerReplaySource, recovered.Details!["source"]);

        var again = await client.PostAsJsonAsync("/api/runner/completion", RunnerCompletion(taskKey, attempt));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(receipt, await again.Content.ReadFromJsonAsync<RemoteRunCompletionResponse>());
        Assert.Equal(TaskStates.Backlog, Current(factory, "late-replay").State);
        Assert.Equal(AttemptWriteStatus.Accepted,
            authority.AcquireRun(taskKey, "repo", null, "runner-b", "host-b", 120, "next-claim").Status);
    }

    [Fact]
    public async Task Late_completion_replay_keeps_the_completion_pending_when_the_pushed_result_disagrees()
    {
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "late-mismatch", "AGT-9102", TaskStates.Progress);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        authority.SettleRun(Completion(attempt, taskKey) with
        {
            Write = new AttemptWriteReference(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, "trimmed-settle-key"),
        });
        await client.PostAsJsonAsync(MoveRoute("late-mismatch"), new { targetState = TaskStates.Backlog });
        _verify = (gitRef, sha) => new DeliveryVerificationResult(
            DeliveryVerificationStatus.ShaMismatch, "moved", sha, gitRef, new string('e', 40));

        var replay = await client.PostAsJsonAsync("/api/runner/completion", RunnerCompletion(taskKey, attempt));

        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        var refusal = (await replay.Content.ReadFromJsonAsync<RemoteRunCompletionResponse>())!;
        // InvalidState is not a displacement: the runner keeps its completion and retries.
        Assert.Equal(nameof(AttemptWriteStatus.InvalidState), refusal.FailureClassification);
        Assert.True(authority.GetRun(attempt.AttemptId)!.CompletionPending);
        Assert.Equal(TaskStates.Backlog, Current(factory, "late-mismatch").State);
    }

    [Fact]
    public async Task Operator_recovery_settles_an_overdue_completion_and_restores_the_reviewed_subject()
    {
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "overdue", "AGT-9103", TaskStates.Escalated);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(Completion(attempt, taskKey)).Status);
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "repo", ResultSha, attempt.AttemptId, "requirements", "policy", [], "review-create")).ReviewAttempt!;
        var route = $"/api/attempts/runs/{attempt.AttemptId}/recover-completion";

        _now = _now.AddMinutes(10);
        var early = await client.PostAsJsonAsync(route, new { reason = "Runner replay refused since the restart" });
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal(PendingCompletionRecoveryCodes.PendingTooRecent, await Code(early));

        _now = _now.AddMinutes(21);
        var unexplained = await client.PostAsJsonAsync(route, new { reason = " " });
        Assert.Equal(HttpStatusCode.BadRequest, unexplained.StatusCode);
        _verify = (gitRef, sha) => new DeliveryVerificationResult(
            DeliveryVerificationStatus.RefMissing, "gone", sha, gitRef, null);
        var missing = await client.PostAsJsonAsync(route, new { reason = "Runner replay refused since the restart" });
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal(PendingCompletionRecoveryCodes.ResultRefMissing, await Code(missing));
        Assert.True(authority.GetRun(attempt.AttemptId)!.CompletionPending);
        Assert.Null(ReviewSubjectStore.Read(Current(factory, "overdue").FolderPath));

        _verify = Verified;
        var settled = await client.PostAsJsonAsync(route, new { reason = "Runner replay refused since the restart" });

        Assert.True(settled.StatusCode == HttpStatusCode.OK, await settled.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await settled.Content.ReadAsStringAsync());
        Assert.Equal("settle", body.RootElement.GetProperty("action").GetString());
        Assert.Equal("restored", body.RootElement.GetProperty("reviewSubject").GetString());
        var card = Current(factory, "overdue");
        Assert.Equal(TaskStates.Escalated, card.State);
        var run = authority.GetRun(attempt.AttemptId)!;
        Assert.False(run.CompletionPending);
        Assert.Equal(review.AttemptId, run.CompletionReceipt!.ReviewAttemptId);
        Assert.Equal((AttemptLifecycleState.Completed, ResultSha), (run.State, run.ResultSha));
        var subject = ReviewSubjectStore.Read(card.FolderPath)!;
        Assert.Equal((attempt.AttemptId, ResultSha, run.ResultEnvelope!.ImmutableRemoteRef),
            (subject.RunAttemptId, subject.ResultSha, subject.ImmutableResultRef));
        Assert.True(ReviewSubjectStore.TryValidateCurrentAttempt(card.FolderPath, subject, authority, out var error), error);
        var recovered = Assert.Single(Timeline(factory, card), item => item.Kind == TimelineEventKinds.RunCompletionRecovered);
        Assert.Equal(PendingCompletionRecoveryService.OperatorSource, recovered.Details!["source"]);
        Assert.Equal("restored", recovered.Details["reviewSubject"]);

        var repeated = await client.PostAsJsonAsync(route, new { reason = "Runner replay refused since the restart" });
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.Equal(PendingCompletionRecoveryCodes.NotPending, await Code(repeated));
    }

    [Fact]
    public async Task Operator_recovery_closes_a_never_terminal_attempt_only_after_its_lease_expired()
    {
        // AGT-4719: the runner announced finalization, the server marked the
        // completion pending, and no completion ever arrived.
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "stalled", "AGT-9104", TaskStates.Backlog);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptWriteStatus.Accepted, authority.RenewRun(
            new AttemptWriteReference(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, "finalizing"),
            "runner-a", 600, attempt.Lease!.LeaseId, finalizing: true).Status);
        var route = $"/api/attempts/runs/{attempt.AttemptId}/recover-completion";
        var reason = new { reason = "The runner holds no slot or outbox entry for this attempt" };

        _now = _now.AddMinutes(35);
        var live = await client.PostAsJsonAsync(route, reason);
        Assert.Equal(HttpStatusCode.Conflict, live.StatusCode);
        Assert.Equal(PendingCompletionRecoveryCodes.LeaseLive, await Code(live));

        _now = _now.AddMinutes(6);
        var closed = await client.PostAsJsonAsync(route, reason);

        Assert.True(closed.StatusCode == HttpStatusCode.OK, await closed.Content.ReadAsStringAsync());
        Assert.Equal(PendingCompletionRecoveryCodes.Abandoned, await Code(closed));
        var run = authority.GetRun(attempt.AttemptId)!;
        Assert.Equal((AttemptLifecycleState.Superseded, PendingCompletionRecoveryPolicy.AbandonedOutcome, false),
            (run.State, run.TerminalOutcome, run.CompletionPending));
        Assert.Null(run.ResultSha);
        Assert.Equal(TaskStates.Backlog, Current(factory, "stalled").State);
        // A late delivery of the old holder is fenced out; a new claim starts.
        Assert.False(authority.SettleRun(Completion(attempt, taskKey)).Accepted);
        var next = authority.AcquireRun(taskKey, "repo", null, "runner-b", "host-b", 120, "after-recovery");
        Assert.Equal(AttemptWriteStatus.Accepted, next.Status);
        Assert.True(next.RunAttempt!.LastFence > attempt.LastFence + 1);
    }

    [Fact]
    public async Task Watchdog_alarms_once_per_attempt_after_the_threshold_and_retries_a_failed_alarm()
    {
        await using var factory = BuildFactory();
        var (taskKey, attempt) = Claim(factory, "watched", "AGT-9105", TaskStates.Backlog);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        authority.SettleRun(Completion(attempt, taskKey));
        var pendingSince = authority.GetRun(attempt.AttemptId)!.CompletionPendingSince!.Value;
        var clock = new FakeTimeProvider(new DateTimeOffset(pendingSince.AddMinutes(29)));
        var alarms = new List<CompletionPendingAlarm>();
        var failNext = false;
        CompletionPendingWatchdog Watchdog() => new(authority,
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<TimelineLog>(),
            factory.Services.GetRequiredService<IConfiguration>(),
            NullLogger<CompletionPendingWatchdog>.Instance, clock,
            (alarm, _) =>
            {
                if (failNext) { failNext = false; throw new IOException("feed unavailable"); }
                alarms.Add(alarm);
                return Task.CompletedTask;
            });
        var watchdog = Watchdog();

        Assert.Empty(await watchdog.SweepAsync());
        clock.Advance(TimeSpan.FromMinutes(1));
        failNext = true;
        Assert.Empty(await watchdog.SweepAsync());
        var card = Current(factory, "watched");
        Assert.DoesNotContain(Timeline(factory, card), item => item.Kind == TimelineEventKinds.CompletionPendingOverdue);

        var raised = Assert.Single(await watchdog.SweepAsync());

        Assert.Equal((taskKey, attempt.AttemptId, card.Id), (raised.TaskKey, raised.AttemptId, raised.JobId));
        Assert.Contains("30 minutes", raised.Summary);
        Assert.Contains($"/api/attempts/runs/{attempt.AttemptId}/recover-completion", raised.Recovery);
        var overdue = Assert.Single(Timeline(factory, card), item => item.Kind == TimelineEventKinds.CompletionPendingOverdue);
        Assert.Equal(attempt.AttemptId, overdue.RunId);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Empty(await watchdog.SweepAsync());
        // A restarted server reads the alarm from the card timeline.
        Assert.Empty(await Watchdog().SweepAsync());
        Assert.Single(alarms);
    }

    private static DeliveryVerificationResult Verified(string gitRef, string sha)
        => new(DeliveryVerificationStatus.Verified, null, sha, gitRef, sha);

    private static ImmutableResultEnvelope Envelope(RunAttemptDto attempt) => new(
        "repo", attempt.AttemptId, BaseSha, ResultSha,
        FencedGitRefs.ImmutableResult(attempt.AttemptId, attempt.LastFence, ResultSha), null, ManifestDigest);

    /// <summary>The settlement the completion endpoint records for <see cref="RunnerCompletion"/>.</summary>
    private static SettleRunAttemptRequest Completion(RunAttemptDto attempt, string taskKey)
    {
        var envelope = Envelope(attempt);
        return new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch,
                "complete-" + attempt.AttemptId),
            Outcome = "done",
            ResultSha = ResultSha,
            ExecutorId = "runner-a",
            LeaseId = attempt.Lease!.LeaseId,
            ExpectedTaskKey = taskKey,
            RequireResultSha = true,
            RequiresCompletionReceipt = true,
            ResultEnvelope = envelope,
            ResultEnvelopeDigest = ResultEnvelopeDigest.Compute(envelope),
        };
    }

    private static RemoteRunCompletionRequest RunnerCompletion(string taskKey, RunAttemptDto attempt) => new(
        taskKey, attempt.Lease!.LeaseId, attempt.LastFence, "runner-a", "done",
        AttemptId: attempt.AttemptId, AuthorityEpoch: attempt.AuthorityEpoch,
        IdempotencyKey: "complete-" + attempt.AttemptId)
    {
        ResultSha = ResultSha,
        BaseSha = BaseSha,
        ArtifactManifestDigest = ManifestDigest,
        ImmutableResultRef = FencedGitRefs.ImmutableResult(attempt.AttemptId, attempt.LastFence, ResultSha),
        AttemptChainId = attempt.Lease!.LeaseId,
    };

    private RunAttemptDto SettledDto()
    {
        var service = NewAuthority();
        var run = service.AcquireRun("AGT-4721", "repo", null, "runner-a", "host-a", 600, "claim").RunAttempt!;
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleRun(Completion(run, "AGT-4721")).Status);
        return service.GetRun(run.AttemptId)!;
    }

    private AttemptAuthorityService NewAuthority()
    {
        Directory.CreateDirectory(_root);
        return new AttemptAuthorityService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
            }).Build(),
            NullLogger<AttemptAuthorityService>.Instance,
            () => _now);
    }

    /// <summary>Rewrites the checkpointed store as a record the pre-AGT-4774 trim left behind.</summary>
    private void DropSettleKeys(string attemptId)
    {
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        var state = JsonNode.Parse(File.ReadAllText(path))!;
        var run = state["runAttempts"]!.AsArray().Single(item => (string?)item!["attemptId"] == attemptId)!;
        var keys = run["idempotencyKeys"]!.AsArray();
        foreach (var key in keys.Where(key => ((string?)key)!.StartsWith("settle:", StringComparison.Ordinal)).ToList())
            keys.Remove(key);
        File.WriteAllText(path, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Delete(path + ".bak");
    }

    private (string TaskKey, RunAttemptDto Attempt) Claim(
        WebApplicationFactory<Program> factory, string id, string key, string lane)
    {
        var folder = Path.Combine(WatchPath, lane, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key, title = "Pending completion fixture", state = lane, order = 1, agent = "codex",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Original brief");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var card = Current(factory, id);
        var taskKey = card.Key ?? card.TaskKey;
        var claim = factory.Services.GetRequiredService<AttemptAuthorityService>().AcquireRun(
            taskKey, "repo", null, "runner-a", "host-a", 120, "claim-" + id,
            briefVersion: BriefVersionStore.ReadOrCreate(folder));
        Assert.Equal(AttemptWriteStatus.Accepted, claim.Status);
        return (taskKey, claim.RunAttempt!);
    }

    private static async Task<string?> Code(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("code").GetString();
    }

    private static IReadOnlyList<TimelineEvent> Timeline(WebApplicationFactory<Program> factory, TaskInfo card)
        => factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath);

    private static TaskInfo Current(WebApplicationFactory<Program> factory, string id)
    {
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs().Single(task => task.Id == id);
    }

    private string MoveRoute(string id)
        => $"/api/tasks/{id}/move?watchPath={Uri.EscapeDataString(WatchPath)}";

    private WebApplicationFactory<Program> BuildFactory()
    {
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(WatchPath, state));
        return new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root,
                    ["WatchPaths:0:Name"] = "pending",
                    ["WatchPaths:0:Path"] = WatchPath,
                    ["WatchPaths:0:RootPath"] = WatchPath,
                }));
            builder.ConfigureTestServices(services =>
            {
                // The fixture drives time and sweeps; no periodic worker may move a card.
                services.RemoveAll<IHostedService>();
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(sp => new AttemptAuthorityService(
                    sp.GetRequiredService<IConfiguration>(),
                    sp.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                    () => _now));
                services.RemoveAll<PendingCompletionRecoveryService>();
                services.AddSingleton(sp => new PendingCompletionRecoveryService(
                    sp.GetRequiredService<AttemptAuthorityService>(),
                    sp.GetRequiredService<TaskScannerService>(),
                    sp.GetRequiredService<TimelineLog>(),
                    sp.GetRequiredService<IConfiguration>(),
                    sp.GetRequiredService<ILogger<PendingCompletionRecoveryService>>(),
                    (_, gitRef, sha) => _verify(gitRef, sha)));
            });
        });
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
