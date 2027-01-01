using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.RunnerWire;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-2869: a result transfer that fails because the Task Server is restarting
/// is retried from the persisted slot by the running daemon, not abandoned until
/// an operator restarts the service.
///
/// <para>
/// The fixture reproduces the reported incident shape: the worker reaches a
/// terminal result, the very next Task Server call dies with a transport fault,
/// and the daemon keeps polling. What used to happen then was "slot failed:
/// HttpRequestException" and nine minutes of nothing.
/// </para>
/// </summary>
[Trait("Category", "MachineBound")]
[Trait("Category", "ReviewFlaky")]
public sealed class CodingFinalizationRetryTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"coding-finalization-retry-{Guid.NewGuid():N}");

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Transport_failure_during_transfer_keeps_the_slot_finalizing_and_the_poll_loop_redrives_it()
    {
        PlatformGate.LinuxOnly("the detached worker result is verified through /proc");

        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var options = Options(origin);
        var lease = Lease(options);
        var server = new RestartingTaskServer(lease, refuseCompletions: 1);
        var logs = new ConcurrentQueue<string>();

        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var daemon = new RemoteRunnerDaemon(options, client, logs.Enqueue, IdleHost.Sample);
        var run = daemon.RunAsync(stop.Token);

        await WaitForLogAsync(
            logs,
            line => line.Contains("coding-finalization-deferred", StringComparison.Ordinal)
                    && line.Contains($"task={lease.TaskKey}", StringComparison.Ordinal),
            stop.Token);

        // The persisted slot is the whole recovery contract: phase, retry
        // bookkeeping and the attempt identity survive the failed transfer.
        var deferred = Assert.Single(new RunnerStateStore(options.StateDir).LoadAll());
        Assert.Equal("finalizing", deferred.Phase);
        Assert.Equal(FinalizationRetryPolicy.ResultReadyStage, deferred.FinalizationStage);
        Assert.NotNull(deferred.Finalization);
        Assert.Equal(1, deferred.Finalization!.Attempts);
        Assert.False(string.IsNullOrWhiteSpace(deferred.Finalization.LastReason));
        Assert.Equal(0, server.CompletionCount);
        Assert.Contains(lease.TaskKey, RemoteRunnerDaemon.ActiveTaskKeys(
            new RunnerProcessInventory(DateTime.UtcNow, []),
            new RunnerStateStore(options.StateDir)));
        // The delivery was already secured before completion failed. The retry
        // uses the persisted teardown facts and does not need the worktree.
        Assert.True(File.Exists(Path.Combine(
            options.WorkDir, "tasks", lease.TaskKey, "results", "deliverables.md")));
        Assert.NotNull(deferred.Finalization.Teardown);
        Assert.False(string.IsNullOrWhiteSpace(deferred.Finalization.Teardown!.ResultSha));

        // Fast-forward the durable backoff instead of sleeping through it. The
        // schedule is read back from disk, so this is the same decision the
        // daemon makes 15 s later.
        new RunnerStateStore(options.StateDir).Save(deferred with
        {
            Finalization = deferred.Finalization with { NextAttemptAtUtc = DateTime.UtcNow },
        });

        await WaitForLogAsync(
            logs,
            line => line.Contains("coding-slot-reconciliation scope=poll", StringComparison.Ordinal)
                    && line.Contains("outcome=redriven", StringComparison.Ordinal)
                    && line.Contains($"task={lease.TaskKey}", StringComparison.Ordinal),
            stop.Token);
        await AwaitCompletionAsync(server, logs, TimeSpan.FromSeconds(45));

        await stop.CancelAsync();
        try { await run.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        // Idempotence: both transfer attempts present the same fenced
        // idempotency key, and exactly one completion is recorded.
        Assert.Equal(2, server.CompletionIdempotencyKeys.Count);
        Assert.Single(server.CompletionIdempotencyKeys.Distinct(StringComparer.Ordinal));
        Assert.Equal(1, server.CompletionCount);
        Assert.DoesNotContain("none", server.ResultShas);
        Assert.Contains(logs, line => line.Contains("finalizationRetries=1", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("coding-finalization-redrive", StringComparison.Ordinal)
            && line.Contains("retry=1", StringComparison.Ordinal));
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Prompt_transport_failure_before_launch_reports_a_preparation_failure()
    {
        PlatformGate.LinuxOnly("the runner fixture uses the Linux detached-worker boundary");

        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var options = Options(origin);
        var lease = Lease(options);
        var server = new RestartingTaskServer(
            lease,
            refuseCompletions: 0,
            refusePromptReads: 1);
        var logs = new ConcurrentQueue<string>();

        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var runner = new RemoteTaskRunner(options, client, logs.Enqueue);
        Assert.Equal(1, await runner.RunClaimedAsync(lease.TaskKey, lease, stop.Token));
        Assert.Contains("ResponseEnded", Assert.Single(server.CompletionBodies));
        Assert.Equal("EnvironmentFailure", Assert.Single(server.CompletedOutcomes));
        Assert.DoesNotContain(
            logs,
            line => line.Contains("coding-finalization-deferred", StringComparison.Ordinal)
                    || line.Contains("coding-finalization-redrive", StringComparison.Ordinal));
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
        Assert.Equal(1, server.ReleaseCount);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Brief_files_are_ready_at_cli_start_and_shared_with_the_follow_up(bool workstation)
    {
        PlatformGate.LinuxOnly("The worker fixture uses a shell CLI.");
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var capture = Path.Combine(_root, "cli-files");
        var options = Options(origin, workstation: workstation, workerSetup:
            $"cat attachments/page.png attachments/detail.png > '{capture}'; ");
        var lease = Lease(options);
        var server = new RestartingTaskServer(lease, refuseCompletions: 0,
            taskPrompt: "Use attachments/page.png and attachments/detail.png.");
        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var logs = new ConcurrentQueue<string>();
        var runner = new RemoteTaskRunner(options, client, logs.Enqueue);
        const string followUp = "Check attachments/page.png again.";
        var spec = workstation ? new RunSpecDto(FollowUp: new FollowUpDeliveryDto(
            followUp, "continue", FollowUpPromptDigest.Compute(followUp), DateTime.UnixEpoch, "operator")) : null;

        var exit = await runner.RunClaimedAsync(lease.TaskKey, lease, stop.Token, repositoryUrl: origin, runSpec: spec);

        Assert.True(File.Exists(capture), string.Join(" | ", logs));
        Assert.Equal(new byte[] { 137, 0, 255, 17, 42 }, await File.ReadAllBytesAsync(capture));
        Assert.Single(server.RequestOrder, path => path.EndsWith("/attachments/page.png"));
        Assert.Single(server.RequestOrder, path => path.EndsWith("/attachments/detail.png"));
        Assert.Equal(0, exit);
    }

    [SkippableTheory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Attachment_response_controls_cli_start_and_failed_claim_reporting(HttpStatusCode status)
    {
        PlatformGate.LinuxOnly("The worker fixture uses a shell CLI.");
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var capture = Path.Combine(_root, "cli-input");
        var options = Options(origin, workerSetup: $"cat > '{capture}'; cat attachments/available.txt >> '{capture}'; ");
        var lease = Lease(options);
        var server = new RestartingTaskServer(lease, refuseCompletions: 0, attachmentStatus: status,
            taskPrompt: "Read attachments/missing.md and attachments/available.txt.");
        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var logs = new ConcurrentQueue<string>();
        var runner = new RemoteTaskRunner(options, client, logs.Enqueue);
        var spec = new RunSpecDto(
            ModeFraming: "See attachments/missing.md.");
        var exit = await runner.RunClaimedAsync(lease.TaskKey, lease, stop.Token, runSpec: spec);

        if (status == HttpStatusCode.NotFound)
        {
            Assert.True(File.Exists(capture), string.Join(" | ", logs));
            var input = await File.ReadAllTextAsync(capture);
            Assert.Contains("available bytes", input);
            Assert.Contains("missing.md is unavailable", input);
            Assert.Single(logs, line => line.Contains(lease.TaskKey) && line.Contains("missing.md"));
            Assert.Equal(0, exit);
            Assert.Equal("Done", Assert.Single(server.CompletedOutcomes));
            return;
        }

        Assert.Equal(1, exit);
        Assert.False(File.Exists(capture));
        Assert.DoesNotContain(logs, line => line.Contains("detached worker started"));
        Assert.Equal("EnvironmentFailure", Assert.Single(server.CompletedOutcomes));
        var body = JsonNode.Parse(Assert.Single(server.CompletionBodies))!;
        Assert.Contains($"attachment 'missing.md' failed with {(int)status}", body["reason"]!.GetValue<string>());
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task A_fresh_claim_fenced_during_preparation_never_launches_a_worker()
    {
        PlatformGate.LinuxOnly("the fixture uses a Linux worker stub");
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var options = Options(origin);
        var lease = Lease(options);
        var server = new RestartingTaskServer(lease, refuseCompletions: 0, rejectLaunch: true);
        using var client = Client(server, options);
        var logs = new ConcurrentQueue<string>();
        var runner = new RemoteTaskRunner(options, client, logs.Enqueue);

        Assert.Equal(3, await runner.RunClaimedAsync(lease.TaskKey, lease, CancellationToken.None));
        Assert.Contains(logs, line => line.Contains("coding-worker-launch-refused", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("detached worker started", StringComparison.Ordinal));
        Assert.Equal(0, server.CompletionCount);
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Startup_reconciliation_still_delivers_a_slot_whose_daemon_died_mid_retry()
    {
        PlatformGate.LinuxOnly("the detached worker result is verified through /proc");

        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var options = Options(origin);
        var lease = Lease(options);
        var server = new RestartingTaskServer(lease, refuseCompletions: 1);
        var logs = new ConcurrentQueue<string>();

        using (var firstClient = Client(server, options))
        using (var stopFirst = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
        {
            var firstDaemon = new RemoteRunnerDaemon(options, firstClient, logs.Enqueue, IdleHost.Sample);
            var firstRun = firstDaemon.RunAsync(stopFirst.Token);
            await WaitForLogAsync(
                logs,
                line => line.Contains("coding-finalization-deferred", StringComparison.Ordinal),
                stopFirst.Token);

            // The daemon dies while the finalization is still waiting.
            await stopFirst.CancelAsync();
            try { await firstRun.WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (OperationCanceledException) when (stopFirst.IsCancellationRequested) { }
        }

        var retained = Assert.Single(new RunnerStateStore(options.StateDir).LoadAll());
        Assert.Equal("finalizing", retained.Phase);
        Assert.Equal(FinalizationRetryPolicy.ResultReadyStage, retained.FinalizationStage);
        Assert.NotNull(retained.Finalization);

        // A pre-stage slot remains a valid startup-reconciliation input. Remove
        // the additive property to reproduce the exact JSON an older runner
        // persisted, then prove the replacement daemon still adopts it.
        var slotPath = Assert.Single(Directory.EnumerateFiles(options.StateDir, "*.slot.json"));
        var legacyJson = JsonNode.Parse(await File.ReadAllTextAsync(slotPath))!.AsObject();
        Assert.True(legacyJson.Remove("finalizationStage"));
        await File.WriteAllTextAsync(slotPath, legacyJson.ToJsonString(Json));
        Assert.Null(Assert.Single(new RunnerStateStore(options.StateDir).LoadAll()).FinalizationStage);

        using var replacementClient = Client(server, options);
        using var stopReplacement = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var replacement = new RemoteRunnerDaemon(options, replacementClient, logs.Enqueue, IdleHost.Sample);
        var replacementRun = replacement.RunAsync(stopReplacement.Token);

        await WaitForLogAsync(
            logs,
            line => line.Contains("coding-slot-reconciliation scope=startup", StringComparison.Ordinal)
                    && line.Contains("outcome=reattached", StringComparison.Ordinal),
            stopReplacement.Token);
        await AwaitCompletionAsync(server, logs, TimeSpan.FromSeconds(45));

        await stopReplacement.CancelAsync();
        try { await replacementRun.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) when (stopReplacement.IsCancellationRequested) { }

        Assert.Equal(1, server.CompletionCount);
        Assert.Single(logs, line => line.Contains("detached worker started", StringComparison.Ordinal));
        Assert.Contains("results/evidence.txt", server.StoredArtifactPaths);
        Assert.Contains(logs, line => line.Contains("finalizationRetries=1", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("coding-finalization-redrive", StringComparison.Ordinal)
            && line.Contains("retry=1", StringComparison.Ordinal));
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Artifact_413_before_settlement_is_partial_and_does_not_fail_the_slot()
    {
        PlatformGate.LinuxOnly("the detached worker and Git delivery use Linux process boundaries");

        var origin = Path.Combine(_root, "origin-413.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed-413"));
        var options = Options(origin);
        var lease = Lease(options) with
        {
            TaskKey = "AGT-ARTIFACT-413",
            LeaseId = "lease-artifact-413",
            AttemptId = "attempt-artifact-413",
        };
        var server = new RestartingTaskServer(
            lease,
            refuseCompletions: 0,
            artifactResponseStatus: HttpStatusCode.RequestEntityTooLarge);
        var logs = new ConcurrentQueue<string>();

        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var daemon = new RemoteRunnerDaemon(options, client, logs.Enqueue, IdleHost.Sample);
        var run = daemon.RunAsync(stop.Token);

        await AwaitCompletionAsync(server, logs, TimeSpan.FromSeconds(45));
        await WaitForLogAsync(
            logs,
            line => line.Contains("artifact-transfer", StringComparison.Ordinal)
                    && line.Contains("artifacts=partial", StringComparison.Ordinal),
            stop.Token);

        await stop.CancelAsync();
        try { await run.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        Assert.Equal(1, server.CompletionCount);
        Assert.DoesNotContain("none", server.ResultShas);
        var requests = server.RequestOrder.ToList();
        Assert.True(
            requests.IndexOf("/api/runner/artifacts") < requests.IndexOf("/api/runner/artifacts/outcome"),
            string.Join(Environment.NewLine, requests));
        Assert.True(
            requests.IndexOf("/api/runner/artifacts/outcome") < requests.IndexOf("/api/runner/completion"),
            string.Join(Environment.NewLine, requests));
        Assert.Contains(logs, line => line.Contains("outcome=ArtifactTooLarge", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("slot failed", StringComparison.Ordinal));

        var results = Path.Combine(options.WorkDir, "tasks", lease.TaskKey, "results");
        var limits = new ArtifactTransferLimitsResponse(
            25L * 1024 * 1024,
            18L * 1024 * 1024,
            100L * 1024 * 1024);
        var (selected, _) = ArtifactTransferPolicy.Select(
            results,
            RemoteTaskRunner.ObserveResultFiles(results),
            limits);
        var entries = new List<ArtifactManifestEntry>();
        foreach (var file in selected)
        {
            var bytes = await File.ReadAllBytesAsync(file.FullPath);
            entries.Add(new ArtifactManifestEntry(
                file.RelativePath,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                    .ToLowerInvariant(),
                bytes.LongLength));
        }
        Assert.Contains(
            RemoteTaskRunner.BuildArtifactManifest(entries).Digest,
            server.ArtifactManifestDigests);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Eligible_artifacts_transfer_before_settlement_and_a_retry_does_not_duplicate_them()
    {
        PlatformGate.LinuxOnly("the detached worker and Git delivery use Linux process boundaries");

        var origin = Path.Combine(_root, "origin-completed-upload-race.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed-completed-upload-race"));
        var options = Options(origin);
        var lease = Lease(options) with
        {
            TaskKey = "AGT-COMPLETED-UPLOAD-RACE",
            LeaseId = "lease-completed-upload-race",
            AttemptId = "attempt-completed-upload-race",
        };
        // This reproduces the production race: a completed RunAttempt rejects
        // writes. The first accepted artifact response is deliberately lost to
        // prove its deterministic idempotency key makes the runner retry safe.
        var server = new RestartingTaskServer(
            lease,
            refuseCompletions: 0,
            rejectArtifactsAfterCompletion: true,
            loseFirstArtifactAcknowledgement: true);
        var logs = new ConcurrentQueue<string>();

        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = new RemoteRunnerDaemon(options, client, logs.Enqueue, IdleHost.Sample).RunAsync(stop.Token);

        await AwaitCompletionAsync(server, logs, TimeSpan.FromSeconds(45));
        await stop.CancelAsync();
        try { await run.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        var requests = server.RequestOrder.ToList();
        var completionIndex = requests.IndexOf("/api/runner/completion");
        Assert.True(completionIndex >= 0, string.Join(Environment.NewLine, requests));
        Assert.All(
            requests
                .Select((path, index) => (path, index))
                .Where(item => item.path == "/api/runner/artifacts"),
            item => Assert.True(item.index < completionIndex, string.Join(Environment.NewLine, requests)));
        Assert.Equal(0, server.RejectedArtifactsAfterCompletion);
        Assert.Equal(
            ["results/deliverables.md", "results/evidence.txt"],
            server.StoredArtifactPaths.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal(2, server.StoredArtifactIdempotencyKeys.Count);
        Assert.Contains(
            server.ArtifactIdempotencyKeys.GroupBy(key => key, StringComparer.Ordinal),
            group => group.Count() == 2);
        Assert.Contains(logs, line => line.Contains("artifact upload retry", StringComparison.Ordinal));
        Assert.Equal(0, server.PartialArtifactReports);
        Assert.Equal(1, server.CompletionCount);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Thirty_megabyte_results_are_delivered_with_a_withheld_trace()
    {
        PlatformGate.LinuxOnly("the detached worker and Git delivery use Linux process boundaries");
        var origin = Path.Combine(_root, "origin-large.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed-large"));
        var options = Options(origin, includeOversizedTrace: true);
        var lease = Lease(options) with
        {
            TaskKey = "AGT-LARGE-EVIDENCE",
            LeaseId = "lease-large-evidence",
            AttemptId = "attempt-large-evidence",
        };
        var server = new RestartingTaskServer(lease, refuseCompletions: 0);
        var logs = new ConcurrentQueue<string>();
        using var client = Client(server, options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = new RemoteRunnerDaemon(options, client, logs.Enqueue, IdleHost.Sample).RunAsync(stop.Token);

        await AwaitCompletionAsync(server, logs, TimeSpan.FromSeconds(60));
        await WaitForLogAsync(logs,
            line => line.Contains("artifacts=partial", StringComparison.Ordinal), stop.Token);
        await stop.CancelAsync();
        try { await run.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        Assert.Equal(1, server.CompletionCount);
        Assert.Contains("Done", server.CompletedOutcomes);
        Assert.True(server.PartialArtifactReports > 0);
        Assert.DoesNotContain(logs, line => line.Contains("slot failed", StringComparison.Ordinal));
        var results = Path.Combine(options.WorkDir, "tasks", lease.TaskKey, "results");
        Assert.Equal(30L * 1024 * 1024,
            new FileInfo(Path.Combine(results, "playwright", "trace.zip")).Length);
        var preserved = RemoteTaskRunner.AttemptEvidenceDir(
            options.WorkDir, lease.TaskKey, lease.AttemptId!);
        Assert.Equal(30L * 1024 * 1024,
            new FileInfo(Path.Combine(preserved, "playwright", "trace.zip")).Length);
        Assert.Contains("results/playwright/trace.zip",
            await File.ReadAllTextAsync(Path.Combine(results, "deliverables.md")));
        var limits = new ArtifactTransferLimitsResponse(
            25L * 1024 * 1024, 18L * 1024 * 1024, 100L * 1024 * 1024);
        var (selected, skipped) = ArtifactTransferPolicy.Select(
            preserved, RemoteTaskRunner.ObserveResultFiles(preserved), limits);
        var manifestEntries = new List<ArtifactManifestEntry>();
        foreach (var file in selected)
        {
            var bytes = await File.ReadAllBytesAsync(file.FullPath);
            manifestEntries.Add(new ArtifactManifestEntry(file.RelativePath,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                    .ToLowerInvariant(), bytes.LongLength));
        }
        manifestEntries.AddRange(await RemoteTaskRunner.BuildWithheldManifestEntriesAsync(
            preserved, skipped, CancellationToken.None));
        Assert.Contains(RemoteTaskRunner.BuildArtifactManifest(manifestEntries).Digest,
            server.ArtifactManifestDigests);
        var refs = await ProcessRunner.RunAsync("git", ["ls-remote", "--heads", origin], _root,
            ct: CancellationToken.None);
        Assert.True(refs.Success, refs.StdErr);
        Assert.Contains("runner/", refs.StdOut);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Failed_worktree_removal_after_the_delivery_completes_the_run_as_done()
    {
        PlatformGate.LinuxOnly("the detached worker and Git delivery use Linux process boundaries");
        var origin = Path.Combine(_root, "origin-removal.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed-removal"));
        // Git refuses to remove a locked worktree, after the result is published.
        var options = Options(origin, workerSetup: "git worktree lock . || exit 1; ");
        var lease = Lease(options);
        var server = new RestartingTaskServer(lease, refuseCompletions: 0);
        using var client = Client(server, options);
        var logs = new ConcurrentQueue<string>();

        Assert.Equal(0, await new RemoteTaskRunner(options, client, logs.Enqueue)
            .RunClaimedAsync(lease.TaskKey, lease, CancellationToken.None));

        Assert.Contains(logs, line => line.StartsWith("worktree-removal-deferred ", StringComparison.Ordinal));
        Assert.Equal("Done", Assert.Single(server.CompletedOutcomes));
        var completion = Assert.Single(server.CompletionBodies);
        Assert.DoesNotContain("worktree-blocked", completion);
        var envelope = JsonNode.Parse(completion)!;
        Assert.NotNull(envelope["resultSha"]);
        Assert.NotNull(envelope["immutableResultRef"]);
        Assert.NotNull(envelope["artifactManifestDigest"]);
        Assert.DoesNotContain(logs, line => line.Contains("worktree-salvage-escalated", StringComparison.Ordinal));
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
    }

    private RunnerOptions Options(string origin, bool includeOversizedTrace = false, string workerSetup = "",
        bool workstation = false) => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "finalization-retry-runner",
        RunnerName = "Finalization retry runner",
        Hostname = "fixture-host",
        BackendName = "fake-task-server",
        GitRemote = origin,
        IsWorkstation = workstation,
        WorkstationRepositoryRoots = workstation ? [new WorkstationRepositoryRoot("fixture", _root)] : [],
        GitPushRemote = origin,
        WorkDir = Path.Combine(_root, "work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = CarStubCli.Write(
            Path.Combine(_root, "stubs"),
            workerSetup + "printf 'delivered\\n' > delivered.txt; "
            + "printf 'delivered\\n' > $JOB_RESULTS_DIR/deliverables.md; "
            + "printf 'evidence\\n' > $JOB_RESULTS_DIR/evidence.txt; "
            + (includeOversizedTrace
                ? "mkdir -p $JOB_RESULTS_DIR/playwright; truncate -s 30M $JOB_RESULTS_DIR/playwright/trace.zip; "
                : string.Empty)
            + "printf 'delivered\\n[[TASK_DONE]]\\n'"),
        // The worker writes a real deliverable and a real source change, so the
        // retry has both an artifact transfer and a salvage push to repeat.
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        HandoffLeaseTtlSeconds = 300,
        RunTimeoutSeconds = 120,
        HostMaxParallelism = 1,
        PollSeconds = 1,
        ServerRequestTimeoutSeconds = 5,
        IdleWatchdogMinutes = 5,
    };

    private static RunLeaseInfoDto Lease(RunnerOptions options) => new(
        "AGT-FINALIZATION-RETRY",
        options.RunnerId,
        options.RunnerName,
        options.Hostname,
        Environment.ProcessId,
        options.BackendName,
        "lease-finalization-retry",
        11,
        DateTime.UtcNow,
        DateTime.UtcNow.AddSeconds(options.TtlSeconds),
        "attempt-finalization-retry",
        1);

    private static TaskServerClient Client(HttpMessageHandler handler, RunnerOptions options)
    {
        var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(options.ServerUrl),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new TaskServerClient(http, options.RunnerId, options: options);
    }

    private static async Task AwaitCompletionAsync(
        RestartingTaskServer server,
        ConcurrentQueue<string> logs,
        TimeSpan timeout)
    {
        try
        {
            await server.Completion.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException(
                "No completion reached the fake Task Server. Daemon journal:\n"
                + string.Join("\n", logs));
        }
    }

    private static async Task WaitForLogAsync(
        ConcurrentQueue<string> logs,
        Func<string, bool> predicate,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (logs.Any(predicate)) return;
            await Task.Delay(50, cancellationToken);
        }
        throw new Xunit.Sdk.XunitException(
            "The expected journal line never appeared. Daemon journal:\n"
            + string.Join("\n", logs));
    }

    private async Task CreateOriginAsync(string origin, string seed)
    {
        Directory.CreateDirectory(_root);
        await GitAsync(_root, "init", "--bare", origin);
        await GitAsync(_root, "init", seed);
        await GitAsync(seed, "config", "user.name", "Runner Test");
        await GitAsync(seed, "config", "user.email", "runner@example.invalid");
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed\n");
        await GitAsync(seed, "add", "README.md");
        await GitAsync(seed, "commit", "-m", "seed");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        await GitAsync(origin, "symbolic-ref", "HEAD", "refs/heads/main");
    }

    private static async Task GitAsync(string workingDirectory, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync(
            "git",
            arguments,
            workingDirectory,
            ct: CancellationToken.None);
        Assert.True(
            result.Success,
            $"git {string.Join(' ', arguments)} failed: {result.StdErr}");
    }

    public void Dispose() => ResilientDirectory.TryDelete(_root);

    /// <summary>
    /// Answers every route the coding daemon needs, but drops the first
    /// <c>refuseCompletions</c> completion responses the way a Task Server that
    /// is being stopped mid-response does. <c>/api/system/about</c> keeps
    /// answering, which is exactly the "the server is back" signal the retry
    /// waits for.
    /// </summary>
    private sealed class RestartingTaskServer(
        RunLeaseInfoDto initialLease,
        int refuseCompletions,
        int refusePromptReads = 0,
        HttpStatusCode? artifactResponseStatus = null,
        bool rejectArtifactsAfterCompletion = false,
        bool loseFirstArtifactAcknowledgement = false,
        bool rejectLaunch = false,
        HttpStatusCode? attachmentStatus = null,
        string taskPrompt = "Deliver the result.") : HttpMessageHandler
    {
        private readonly object _gate = new();
        private int _claimCount;
        private int _artifactCount;
        private int _nonEmptyArtifactAttemptCount;
        private int _promptReadCount;
        private int _releaseCount;
        private readonly HashSet<string> _storedArtifactIdempotencyKeys = new(StringComparer.Ordinal);

        public TaskCompletionSource Completion { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> ArtifactIdempotencyKeys { get; } = [];
        public List<string> CompletionIdempotencyKeys { get; } = [];
        public List<string> ArtifactManifestDigests { get; } = [];
        public List<string> StoredArtifactPaths { get; } = [];
        public List<string> StoredArtifactIdempotencyKeys { get; } = [];
        public List<string> ResultShas { get; } = [];
        public List<string> CompletedOutcomes { get; } = [];
        public List<string> CompletionBodies { get; } = [];
        public ConcurrentQueue<string> RequestOrder { get; } = new();
        public int CompletionCount { get; private set; }
        public int PartialArtifactReports { get; private set; }
        public int RejectedArtifactsAfterCompletion { get; private set; }
        public int ReleaseCount => Volatile.Read(ref _releaseCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            RequestOrder.Enqueue(path);
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            if (path == $"/api/tasks/{initialLease.TaskKey}/attachments/missing.md" && attachmentStatus is { } status)
                return new HttpResponseMessage(status);
            if (path == $"/api/tasks/{initialLease.TaskKey}/attachments/available.txt")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("available bytes") };
            if (path == $"/api/tasks/{initialLease.TaskKey}/attachments/page.png")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([137, 0, 255]) };
            if (path == $"/api/tasks/{initialLease.TaskKey}/attachments/detail.png")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([17, 42]) };

            if (path == $"/api/tasks/{initialLease.TaskKey}/files/prompt.md")
            {
                if (Interlocked.Increment(ref _promptReadCount) <= refusePromptReads)
                {
                    throw new HttpRequestException(
                        "The response ended prematurely. (ResponseEnded)",
                        null,
                        HttpStatusCode.ServiceUnavailable);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(taskPrompt),
                };
            }

            if (path == "/api/runner/artifacts")
            {
                var artifactResponse = Artifacts(body);
                if (rejectArtifactsAfterCompletion && CompletionCount > 0)
                {
                    RejectedArtifactsAfterCompletion++;
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(
                            "RunAttempt is Completed and no longer has write authority"),
                    };
                }
                if (artifactResponseStatus is { } rejectedStatus)
                {
                    return new HttpResponseMessage(rejectedStatus)
                    {
                        Content = new StringContent("artifact payload refused"),
                    };
                }
                if (loseFirstArtifactAcknowledgement
                    && artifactResponse.Uploaded > 0
                    && Interlocked.Increment(ref _nonEmptyArtifactAttemptCount) == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("artifact persisted but acknowledgement was lost"),
                    };
                }
                return JsonResponse(artifactResponse);
            }

            object? response = path switch
            {
                "/api/system/about" => new { application = "task-server", version = "0.8.0" },
                "/api/clients/register" => new ClientRegisterResponse(
                    "finalization-retry-client",
                    "Finalization retry runner",
                    "service"),
                "/api/clients/finalization-retry-client/runner-git-capability" => new { },
                "/api/runner/project-chat/claim" => new RemoteChatWorkClaimResponse(
                    RemoteChatWorkClaimStatuses.Empty),
                "/api/runner/claim" => Claim(),
                "/api/runner/lease/renew" => Renew(body),
                "/api/runner/logs" => new LogIngestResponse(initialLease.TaskKey, 2),
                "/api/runner/artifacts/limits" => new ArtifactTransferLimitsResponse(
                    25L * 1024 * 1024,
                    18L * 1024 * 1024,
                    100L * 1024 * 1024),
                "/api/runner/artifacts/outcome" => ReportPartialArtifacts(),
                "/api/runner/completion" => Complete(body),
                "/api/runner/lease/release" => Release(),
                _ => throw new InvalidOperationException(
                    $"Unexpected fake Task Server request: {request.Method} {path}"),
            };

            return JsonResponse(response);
        }

        private RunnerClaimResponse Claim()
            => Interlocked.Increment(ref _claimCount) == 1
                ? new RunnerClaimResponse(
                    RunnerClaimStatus.Claimed,
                    initialLease.TaskKey,
                    initialLease.TaskKey,
                    "Fixture project",
                    initialLease)
                : new RunnerClaimResponse(RunnerClaimStatus.Empty);

        private RunLeaseResponse Renew(string body)
        {
            var request = JsonSerializer.Deserialize<RunLeaseHeartbeatRequest>(body, Json)
                          ?? throw new InvalidDataException("Missing lease renewal body.");
            if (rejectLaunch && request.IdempotencyKey?.StartsWith("worker-launch:", StringComparison.Ordinal) == true)
                return new RunLeaseResponse("StaleFence", false, null);
            return new RunLeaseResponse("Renewed", true, initialLease with
            {
                ExpiresAt = DateTime.UtcNow.AddSeconds(request.RequestedTtlSeconds ?? 120),
                LastHeartbeatAt = DateTime.UtcNow,
            });
        }

        private RunLeaseResponse Release()
        {
            Interlocked.Increment(ref _releaseCount);
            return new RunLeaseResponse("Released", false, initialLease);
        }

        private ArtifactIngestResponse Artifacts(string body)
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var paths = root.TryGetProperty("artifacts", out var artifacts)
                ? artifacts.EnumerateArray()
                    .Select(artifact => artifact.GetProperty("path").GetString() ?? string.Empty)
                    .ToList()
                : [];
            var idempotencyKey = Text(root, "idempotencyKey");
            lock (_gate)
            {
                ArtifactIdempotencyKeys.Add(idempotencyKey);
                if (paths.Count > 0 && _storedArtifactIdempotencyKeys.Add(idempotencyKey))
                {
                    StoredArtifactIdempotencyKeys.Add(idempotencyKey);
                    StoredArtifactPaths.AddRange(paths);
                }
            }
            Interlocked.Increment(ref _artifactCount);

            return new ArtifactIngestResponse(
                initialLease.TaskKey,
                paths.Count,
                paths,
                ResultDocumentGenerated: true,
                ResultDocumentStatus: "generated");
        }

        private object ReportPartialArtifacts()
        {
            PartialArtifactReports++;
            return new { status = "partial" };
        }

        private RemoteRunCompletionResponse Complete(string body)
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            lock (_gate)
            {
                CompletionBodies.Add(body);
                CompletionIdempotencyKeys.Add(Text(root, "idempotencyKey"));
                ArtifactManifestDigests.Add(Text(root, "artifactManifestDigest"));
                ResultShas.Add(Text(root, "resultSha"));
            }
            if (CompletionIdempotencyKeys.Count <= refuseCompletions)
                throw new HttpRequestException(
                    "The response ended prematurely. (ResponseEnded)",
                    null,
                    HttpStatusCode.ServiceUnavailable);
            CompletionCount++;
            CompletedOutcomes.Add(Text(root, "outcome"));
            Completion.TrySetResult();
            return new RemoteRunCompletionResponse(
                TaskKey: initialLease.TaskKey,
                Outcome: Text(root, "outcome"),
                TargetState: "4-auto-review",
                Message: "remote-runner");
        }

        private static string Text(JsonElement root, string property)
            => root.TryGetProperty(property, out var value)
               && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "none"
                : "none";

        private static HttpResponseMessage JsonResponse(object? response)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(response, Json),
                    Encoding.UTF8,
                    "application/json"),
            };
    }
}
