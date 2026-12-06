// clock-independent: runtime log timestamps are parsed data; only their differences are asserted.
using AgentRunner.WorkContainers;
using Xunit;

namespace AgentRunner.Tests.WorkContainers;

public class WorkContainerExecutorTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), $"wc-exec-{Guid.NewGuid():N}");
    private static readonly HostMemory Memory = new(56L << 30, 62L << 30);

    public void Dispose()
    {
        if (Directory.Exists(_state)) Directory.Delete(_state, true);
    }

    private WorkContainerSettings Settings => WorkContainerPolicyTests.Settings() with { StateDirectory = _state };

    [Fact]
    public async Task Over_budget_launch_fails_before_any_runtime_call()
    {
        var runtime = new FakeRuntime();
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var receipt = await executor.RunAsync(WorkContainerPolicyTests.Attempt(), WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(1, 1, 21), CancellationToken.None);

        Assert.Equal("denied", receipt.Outcome);
        Assert.StartsWith("profile-ceiling", receipt.Reason);
        Assert.Empty(runtime.Calls);
        Assert.True(File.Exists(Path.Combine(_state, "receipts", "attempt-42-f7.json")));
    }

    [Fact]
    public async Task Live_reservations_deny_a_launch_without_creating_anything()
    {
        var runtime = new FakeRuntime();
        runtime.Containers.Add(new ManagedWorkContainer(
            new ManagedWorkResource("container", "agent-work-other-f1", "other", "lease-other", 1, true), 18, "running"));
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var receipt = await executor.RunAsync(WorkContainerPolicyTests.Attempt(), WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(1, 1, 3), CancellationToken.None);

        Assert.Equal("denied", receipt.Outcome);
        Assert.StartsWith("host-grant-exhausted", receipt.Reason);
        Assert.DoesNotContain(runtime.Calls, call => call.StartsWith("create", StringComparison.Ordinal) || call.StartsWith("start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Successful_attempt_flushes_its_log_before_removal_and_verifies_cleanup()
    {
        var runtime = new FakeRuntime { ImagePresent = false, ExitCode = 0, Log = string.Join('\n',
            "2026-10-28T10:00:00.100000000Z AGENT_PHASE materialize",
            "2026-10-28T10:00:00.200000000Z AGENT_CACHE repo miss",
            "2026-10-28T10:00:01.000000000Z AGENT_SHA_VERIFIED " + WorkContainerPolicyTests.Sha,
            "2026-10-28T10:00:01.050000000Z AGENT_CACHE npm hit",
            "2026-10-28T10:00:01.060000000Z AGENT_MIRROR_REJECTED old-generation.git",
            "2026-10-28T10:00:01.070000000Z AGENT_ALLOCATED_BYTES checkout 4096",
            "2026-10-28T10:00:01.100123456Z AGENT_PHASE first-command",
            "2026-10-28T10:00:03.100123456Z AGENT_PHASE exit 0") };
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var receipt = await executor.RunAsync(WorkContainerPolicyTests.Attempt(), WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(4, 4, 3), CancellationToken.None);

        Assert.Equal("succeeded", receipt.Outcome);
        Assert.True(receipt.ShaVerified);
        Assert.True(receipt.CleanupVerified);
        Assert.Equal("miss", receipt.Cache["repo"]);
        Assert.Equal("hit", receipt.Cache["npm"]);
        Assert.Equal(4096, receipt.AllocatedBytes!["checkout"]);
        Assert.Equal("old-generation.git", receipt.RejectedMirrorGeneration);
        Assert.Equal(Settings.CacheVersion, receipt.SeedVersion);
        Assert.Equal(1000.1, receipt.Timings.MaterializeMs!.Value, 1);
        Assert.Equal(2000, receipt.Timings.CommandMs!.Value, 1);
        Assert.NotNull(receipt.Timings.ImagePullMs);
        Assert.Contains("AGENT_PHASE exit 0", File.ReadAllText(receipt.LogPath!));
        var order = runtime.Calls.Select(call => call.Split(' ')[0]).ToList();
        Assert.True(order.IndexOf("pull") < order.IndexOf("create-volume"));
        Assert.True(order.IndexOf("logs") < order.IndexOf("rm"));
        Assert.Empty(runtime.Containers);
        Assert.Empty(runtime.Volumes);
    }

    [Fact]
    public async Task Running_receipt_is_reported_only_after_container_start()
    {
        var runtime = new FakeRuntime();
        var reports = new List<string>();
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory,
            reportStarted: (attempt, image, grant, _) =>
            {
                reports.Add($"{attempt.AttemptId}:{image}:{grant}");
                Assert.Contains(runtime.Calls, call => call.StartsWith("start ", StringComparison.Ordinal));
                Assert.DoesNotContain(runtime.Calls, call => call.StartsWith("wait ", StringComparison.Ordinal));
                return Task.CompletedTask;
            });
        await executor.RunAsync(WorkContainerPolicyTests.Attempt(), WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(1, 1, 2), CancellationToken.None);
        Assert.Single(reports);
        Assert.Contains("attempt-42", reports[0]);
    }

    [Fact]
    public async Task Brokered_token_uses_tmpfs_injection_and_is_redacted_before_log_persistence()
    {
        var token = "opaque-" + Guid.NewGuid().ToString("N");
        var runtime = new FakeRuntime { Log = "2026-10-28T10:00:00Z accidental=" + token };
        var credentials = new FakeCredentials(token);
        var attempt = WorkContainerPolicyTests.Attempt() with
            { RepositorySource = "https://github.com/example/one.git" };
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory, credentials: credentials);
        var receipt = await executor.RunAsync(attempt, WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(1, 1, 2), CancellationToken.None);

        Assert.Equal("succeeded", receipt.Outcome);
        Assert.Equal("revoked", receipt.CredentialRevocationStatus);
        Assert.Equal("container-tmpfs-removed", receipt.SecretDeletionStatus);
        Assert.Equal(token, runtime.InjectedToken);
        Assert.DoesNotContain(token, File.ReadAllText(receipt.LogPath!), StringComparison.Ordinal);
        Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(_state, "receipts", "attempt-42-f7.json")), StringComparison.Ordinal);
        Assert.Contains("omitted-credential-boundary", File.ReadAllText(receipt.LogPath!));
        Assert.DoesNotContain(runtime.Calls, call => call.Contains(token, StringComparison.Ordinal));
        Assert.True(credentials.Revoked);
    }

    [Fact]
    public async Task Sha_mismatch_is_reported_and_still_cleaned_up()
    {
        var runtime = new FakeRuntime { ExitCode = WorkContainerLaunchPlanner.ShaMismatchExitCode };
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var receipt = await executor.RunAsync(WorkContainerPolicyTests.Attempt(), WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(1, 1, 2), CancellationToken.None);

        Assert.Equal("sha-mismatch", receipt.Outcome);
        Assert.True(receipt.CleanupVerified);
    }

    [Theory]
    [InlineData(88, true, true, "failed")]
    [InlineData(86, true, true, "failed")]
    [InlineData(88, true, false, "preparation-failed")]
    [InlineData(88, false, false, "failed")]
    public async Task Reserved_exit_codes_use_phase_evidence(
        int exitCode, bool prepareFinished, bool commandStarted, string expected)
    {
        var log = new List<string> { "2026-10-28T10:00:00Z AGENT_PHASE prepare" };
        if (prepareFinished) log.Add("2026-10-28T10:00:01Z AGENT_PHASE prepare-finished");
        if (commandStarted)
        {
            log.Add("2026-10-28T10:00:02Z AGENT_PHASE first-command");
            log.Add($"2026-10-28T10:00:03Z AGENT_PHASE exit {exitCode}");
        }
        var runtime = new FakeRuntime { ExitCode = exitCode, Log = string.Join('\n', log) };
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var receipt = await executor.RunAsync(WorkContainerPolicyTests.Attempt() with { PrepareProject = true },
            WorkContainerPolicyTests.Digest, new WorkContainerGrant(1, 1, 2), CancellationToken.None);

        Assert.Equal(expected, receipt.Outcome);
        Assert.Equal(exitCode, receipt.ExitCode);
        Assert.True(receipt.CleanupVerified);
    }

    [Fact]
    public async Task Lease_loss_removes_the_running_container_after_flushing_its_log()
    {
        var runtime = new FakeRuntime { BlockWait = true };
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);
        using var lease = new CancellationTokenSource();

        var running = executor.RunAsync(WorkContainerPolicyTests.Attempt(), WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(1, 1, 2), lease.Token);
        await runtime.Started.Task;
        lease.Cancel();
        var receipt = await running;

        Assert.Equal("stopped", receipt.Outcome);
        Assert.True(receipt.CleanupVerified);
        Assert.Empty(runtime.Containers);
    }

    [Fact]
    public async Task Residue_after_removal_is_reported_as_unverified_cleanup()
    {
        var runtime = new FakeRuntime { RemovalFails = true };
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var receipt = await executor.RunAsync(WorkContainerPolicyTests.Attempt(), WorkContainerPolicyTests.Digest,
            new WorkContainerGrant(1, 1, 2), CancellationToken.None);

        Assert.False(receipt.CleanupVerified);
        Assert.Contains("container:agent-work-attempt-42-f7", receipt.CleanupResidue);
    }

    [Fact]
    public async Task Restart_reconciliation_never_starts_and_removes_everything_but_the_live_fence()
    {
        var runtime = new FakeRuntime();
        void Add(string attempt, long fence, bool running)
        {
            var name = $"agent-work-{attempt}-f{fence}";
            runtime.Containers.Add(new(new("container", name, attempt, $"lease-{attempt}", fence, running), 2, running ? "running" : "exited"));
            runtime.Volumes.Add(new("volume", name, attempt, $"lease-{attempt}", fence, false));
        }
        Add("fenced", 3, true);
        Add("exited", 1, false);
        Add("live", 1, true);
        Add("unknown", 1, true);
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var actions = await executor.ReconcileAsync("agent-runner-01",
        [
            new WorkAttemptAuthority("fenced", "lease-fenced", 4, true),
            new WorkAttemptAuthority("exited", "lease-exited", 1, true),
            new WorkAttemptAuthority("live", "lease-live", 1, true),
        ], CancellationToken.None);

        Assert.DoesNotContain(runtime.Calls, call => call.StartsWith("start", StringComparison.Ordinal));
        Assert.Equal(["agent-work-live-f1"], runtime.Containers.Select(item => item.Resource.Name));
        Assert.Equal(["agent-work-live-f1"], runtime.Volumes.Select(item => item.Name));
        Assert.Equal(3, actions.Count(action => action is { Kind: "container", Action: "FlushAndRemove" }));
        Assert.True(File.Exists(Path.Combine(_state, "logs", "orphan-agent-work-fenced-f3.log")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_reconciles_the_start_boundary_without_invoking_start_again(bool started)
    {
        var attempt = WorkContainerPolicyTests.Attempt() with { Role = "review", ExportResult = true };
        var owner = WorkResultOwner.From(attempt);
        var spool = new WorkContainerResultSpool(_state, owner);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new FakeRuntime
        {
            BeforeStart = () =>
            {
                Assert.Equal("agent-work-attempt-42-f7", spool.ReadIntent()!.ContainerName);
                Assert.True(File.Exists(spool.StartedPath));
                if (!started) throw new IOException("Lost start request.");
            },
            AfterStart = () => throw new IOException("Lost start response."),
            WaitUntil = complete.Task,
            OnExport = () => ReviewResult(attempt),
            BeforeRemoveVolume = () => Assert.True(spool.IsExported || spool.IsMissing),
        };
        var image = WorkContainerPolicyTests.Digest;
        await Assert.ThrowsAsync<IOException>(() =>
            new WorkContainerExecutor(runtime, Settings, () => Memory).RunAsync(attempt, image, new(1, 1, 2), default));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var confirmations = 0;
        var resume = new WorkContainerExecutor(runtime, Settings, () => Memory).RecoverAsync(owner, attempt.ExactSha,
            deadline.Token, async ct =>
            {
                confirmations++;
                observed.TrySetResult();
                await confirm.Task.WaitAsync(ct);
            });
        await observed.Task.WaitAsync(deadline.Token);
        Assert.DoesNotContain(runtime.Calls, call => call.StartsWith("wait ", StringComparison.Ordinal));
        confirm.SetResult();
        if (started)
        {
            await runtime.WaitEntered.Task.WaitAsync(deadline.Token);
            Assert.Equal("running", Assert.Single(runtime.Containers).State);
            complete.SetResult();
        }
        await resume;

        Assert.Equal(started ? 2 : 1, confirmations);
        Assert.Equal(started, spool.IsExported);
        Assert.Equal(!started, spool.IsMissing);
        Assert.False(spool.IsPending);
        Assert.Empty(runtime.Containers);
        Assert.Empty(runtime.Volumes);
        Assert.Single(runtime.Calls.Where(call => call.StartsWith("start ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Lost_observer_leaves_custody_and_supersession_cleans_only_the_old_generation()
    {
        var attempt = WorkContainerPolicyTests.Attempt() with
        {
            Role = "coding", ExportResult = true, RepositorySource = "https://github.com/example/one.git",
            SourceLineage = new("task", "refs/heads/main", null, null),
        };
        var owner = WorkResultOwner.From(attempt);
        var spool = new WorkContainerResultSpool(_state, owner);
        var token = Guid.NewGuid().ToString("N");
        var credentials = new FakeCredentials(token)
        {
            BeforeDeletion = () => throw new IOException("Deletion receipt did not reach the broker."),
        };
        var runtime = new FakeRuntime
        {
            BlockWait = true,
            BeforeStart = () =>
            {
                var intent = spool.ReadIntent()!;
                Assert.Equal("issuance", intent.CredentialIssuanceId);
                Assert.DoesNotContain(token, System.Text.Json.JsonSerializer.Serialize(intent));
            },
        };
        using var daemon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new WorkContainerExecutor(runtime, Settings, () => Memory, credentials: credentials)
            .RunAsync(attempt, WorkContainerPolicyTests.Digest, new(1, 1, 2), daemon.Token);
        var reachedWait = await Task.WhenAny(runtime.WaitEntered.Task, first).WaitAsync(daemon.Token);
        if (reachedWait == first) await first;
        Assert.Same(runtime.WaitEntered.Task, reachedWait);
        await daemon.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(spool.IsPending);
        Assert.Equal("running", Assert.Single(runtime.Containers).State);
        Assert.Equal(0, credentials.Revocations);

        var newer = Assert.Single(runtime.Containers).Resource with
        {
            Name = "agent-work-attempt-42-f8", Fence = 8, AuthorityEpoch = 9, LeaseId = "new-lease",
        };
        runtime.Containers.Add(new(newer, 2, "running"));
        runtime.Volumes.Add(newer with { Kind = "volume", Running = false });
        var restarted = new WorkContainerExecutor(runtime, Settings, () => Memory, credentials: credentials);
        await Assert.ThrowsAsync<IOException>(() =>
            restarted.RecoverAsync(owner, attempt.ExactSha, default, confirm: null, abandon: true));
        Assert.True(spool.IsPending);
        Assert.True(spool.ReadIntent()!.RuntimeRemoved);
        Assert.Equal(1, credentials.Revocations);
        credentials.BeforeDeletion = null;
        await restarted.RecoverAsync(owner, attempt.ExactSha, default, confirm: null, abandon: true);
        await restarted.RecoverAsync(owner, attempt.ExactSha, default, confirm: null, abandon: true);

        Assert.Equal(newer, Assert.Single(runtime.Containers).Resource);
        Assert.Equal(newer.Name, Assert.Single(runtime.Volumes).Name);
        Assert.False(spool.IsPending);
        Assert.True(spool.IsMissing);
        Assert.Equal(1, credentials.Revocations);
        Assert.Equal(1, credentials.Deletions);
        Assert.Single(runtime.Calls.Where(call => call.StartsWith("start ", StringComparison.Ordinal)));
        Assert.Single(runtime.Calls.Where(call => call.StartsWith("wait ", StringComparison.Ordinal)));
        Assert.DoesNotContain(runtime.Calls, call => call.StartsWith("export ", StringComparison.Ordinal));
    }

    private static WorkRuntimeResult ReviewResult(WorkContainerAttempt attempt) =>
        new(true, System.Text.Json.JsonSerializer.Serialize(new WorkResultPayload(
            attempt.ExactSha, null, null, null,
            new DetachedReviewResult(null, "ExecutorFailure", "Fixture", DateTime.UnixEpoch), []),
            WorkResultPayload.Json));

    [Fact]
    public async Task Export_replays_after_transport_loss_before_cleanup_and_never_reruns_after_acknowledgement()
    {
        var attempt = WorkContainerPolicyTests.Attempt() with
        {
            Role = "coding", ExportResult = true, SourceLineage = new("task", "refs/heads/main", null, null),
        };
        var spool = new WorkContainerResultSpool(_state, WorkResultOwner.From(attempt));
        var payload = new WorkResultPayload(attempt.ExactSha, new string('b', 40), [],
            new DetachedJobResult(0, "[[TASK_DONE]]", "", false, DateTime.UnixEpoch),
            null, [new("nested/report.md", [1, 2, 3])]);
        var calls = 0;
        var runtime = new FakeRuntime
        {
            OnExport = () => ++calls == 1
                ? throw new IOException("lost export response")
                : new(true, System.Text.Json.JsonSerializer.Serialize(payload, WorkResultPayload.Json)),
            BeforeRemoveVolume = () => Assert.True(spool.IsExported),
        };
        var grant = new WorkContainerGrant(1, 1, 2);
        var digest = WorkContainerPolicyTests.Digest;

        await Assert.ThrowsAsync<IOException>(() =>
            new WorkContainerExecutor(runtime, Settings, () => Memory).RunAsync(attempt, digest, grant, default));
        Assert.Single(runtime.Volumes);
        Assert.True(spool.IsPending);
        Assert.False(spool.IsExported);

        var restarted = new WorkContainerExecutor(runtime, Settings, () => Memory);
        var actions = await restarted.ReconcileAsync(attempt.HostId,
            [new(attempt.AttemptId, attempt.LeaseId, attempt.Fence, true, attempt.AuthorityEpoch)], default);
        Assert.All(actions, action => Assert.Equal("Keep", action.Action));
        var receipt = await restarted.RunAsync(attempt, digest, grant, default);
        Assert.True(receipt.CleanupVerified);
        Assert.Empty(runtime.Volumes);
        Assert.Equal("[[TASK_DONE]]", spool.ReadExport()!.Payload.Coding!.StdOut);
        Assert.Equal(payload.OutputTree, spool.ReadExport()!.Payload.OutputTree);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(spool.ReadExport()!.Payload.Files).Content);
        Assert.False(new WorkContainerResultSpool(_state, WorkResultOwner.From(attempt with { AuthorityEpoch = 4 })).IsExported);

        spool.Acknowledge();
        Assert.Null(spool.ReadExport());
        Assert.Equal("result-acknowledged", (await restarted.RunAsync(attempt, digest, grant, default)).Outcome);
        Assert.Single(runtime.Calls.Where(call => call.StartsWith("start ", StringComparison.Ordinal)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Exited_worker_without_staged_result_flushes_logs_and_cleans_up()
    {
        var attempt = WorkContainerPolicyTests.Attempt() with
        {
            Role = "coding", ExportResult = true, SourceLineage = new("task", "refs/heads/main", null, null),
        };
        var spool = new WorkContainerResultSpool(_state, WorkResultOwner.From(attempt));
        var runtime = new FakeRuntime
        {
            ExitCode = 89,
            OnExport = () => new(false, "") { ResultMissing = true },
            BeforeRemoveVolume = () => Assert.True(spool.IsMissing),
        };
        var executor = new WorkContainerExecutor(runtime, Settings, () => Memory);

        var receipt = await executor.RunAsync(attempt, WorkContainerPolicyTests.Digest, new(1, 1, 2), default);

        Assert.Equal("runtime-lost", receipt.Outcome);
        Assert.Equal(89, receipt.ExitCode);
        Assert.Equal(WorkContainerResultSpool.MissingResultReason, receipt.Reason);
        Assert.True(File.Exists(receipt.LogPath));
        Assert.True(receipt.CleanupVerified);
        Assert.False(spool.IsPending);
        Assert.False(spool.IsExported);
        Assert.Empty(runtime.Containers);
        Assert.Empty(runtime.Volumes);
    }

    [Fact]
    public async Task Missing_result_survives_interrupted_cleanup_and_is_acknowledged_without_reexport()
    {
        var attempt = WorkContainerPolicyTests.Attempt() with { Role = "review", ExportResult = true };
        var spool = new WorkContainerResultSpool(_state, WorkResultOwner.From(attempt));
        var calls = 0;
        var runtime = new FakeRuntime
        {
            ExitCode = 137,
            OnExport = () => ++calls == 1
                ? new(false, "launcher unavailable")
                : new(false, "") { ResultMissing = true },
        };
        var grant = new WorkContainerGrant(1, 1, 2);
        var digest = WorkContainerPolicyTests.Digest;
        Task<WorkContainerReceipt> Run() =>
            new WorkContainerExecutor(runtime, Settings, () => Memory).RunAsync(attempt, digest, grant, default);

        await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.True(spool.IsPending);
        Assert.False(spool.IsMissing);
        Assert.Single(runtime.Volumes);

        runtime.BeforeRemoveVolume = () => throw new IOException("cleanup interrupted");
        await Assert.ThrowsAsync<IOException>(Run);
        Assert.True(spool.IsPending);
        Assert.True(spool.IsMissing);
        Assert.Single(runtime.Volumes);

        runtime.BeforeRemoveVolume = null;
        var receipt = await Run();
        Assert.Equal("runtime-lost", receipt.Outcome);
        Assert.Equal(137, receipt.ExitCode);
        Assert.True(receipt.CleanupVerified);
        Assert.Empty(runtime.Containers);
        Assert.Empty(runtime.Volumes);
        Assert.False(spool.IsPending);
        Assert.Equal("runtime-lost", (await Run()).Outcome);

        spool.Acknowledge();
        Assert.Equal("result-acknowledged", (await Run()).Outcome);
        Assert.False(spool.IsMissing);
        Assert.Equal(2, calls);
        Assert.Single(runtime.Calls.Where(call => call.StartsWith("start ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Crash_after_spooling_does_not_export_again_on_cleanup_replay()
    {
        var attempt = WorkContainerPolicyTests.Attempt() with { Role = "review", ExportResult = true };
        var runtime = new FakeRuntime
        {
            OnExport = () => new(true, System.Text.Json.JsonSerializer.Serialize(new WorkResultPayload(
                attempt.ExactSha, null, null, null, new DetachedReviewResult(null, "ExecutorFailure", "Fixture",
                    DateTime.UnixEpoch), []), WorkResultPayload.Json)),
            BeforeRemoveVolume = () => throw new IOException("cleanup interrupted"),
        };
        var digest = WorkContainerPolicyTests.Digest;
        var grant = new WorkContainerGrant(1, 1, 2);
        await Assert.ThrowsAsync<IOException>(() =>
            new WorkContainerExecutor(runtime, Settings, () => Memory).RunAsync(attempt, digest, grant, default));
        Assert.True(new WorkContainerResultSpool(_state, WorkResultOwner.From(attempt)).IsExported);
        Assert.Single(runtime.Volumes);
        runtime.BeforeRemoveVolume = null;
        var receipt = await new WorkContainerExecutor(runtime, Settings, () => Memory).RunAsync(attempt, digest, grant, default);
        Assert.True(receipt.CleanupVerified);
        Assert.Empty(runtime.Volumes);
        Assert.Single(runtime.Calls.Where(call => call.StartsWith("export ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("nested/../../outside")]
    [InlineData(".git/config")]
    [InlineData("nested\\report")]
    public void Invalid_artifact_path_cannot_enter_the_host_spool(string path)
    {
        var attempt = WorkContainerPolicyTests.Attempt() with { Role = "coding" };
        var payload = new WorkResultPayload(attempt.ExactSha, attempt.ExactSha, [],
            new DetachedJobResult(0, "[[TASK_DONE]]", "", false, DateTime.UnixEpoch), null, [new(path, [])]);
        var wire = System.Text.Json.JsonSerializer.Serialize(payload, WorkResultPayload.Json);
        Assert.Throws<InvalidDataException>(() => WorkResultPayload.Parse(wire, WorkResultOwner.From(attempt), attempt.ExactSha));
    }

    [Fact]
    public void Log_markers_and_runtime_inventory_parse_for_docker_and_podman()
    {
        var markers = WorkContainerExecutor.ParseMarkers("2026-10-28T10:00:00.123456789Z AGENT_PHASE first-command\nnoise");
        Assert.Equal(new DateTimeOffset(2026, 10, 28, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567), markers.FirstCommand);

        var docker = CliWorkContainerRuntime.ParseInventory(
            """{"Names":"agent-work-a-f2","State":"running","Labels":"agent-studio.attempt=a,agent-studio.fence=2,agent-studio.lease=l,agent-studio.grant-half-cores=3"}""",
            """{"Name":"agent-work-a-f2","Labels":"agent-studio.attempt=a,agent-studio.fence=2"}""");
        var podman = CliWorkContainerRuntime.ParseInventory(
            """{"Names":["agent-work-a-f2"],"State":"created","Labels":{"agent-studio.attempt":"a","agent-studio.fence":"2","agent-studio.grant-half-cores":"3"}}""",
            "");

        Assert.Equal(3, docker.ReservedHalfCores);
        Assert.Equal("a", docker.Volumes.Single().AttemptId);
        Assert.True(docker.Containers.Single().Resource.Running);
        Assert.Equal(3, podman.ReservedHalfCores);
        Assert.Equal(2, podman.Containers.Single().Resource.Fence);
    }

    internal sealed class FakeRuntime : IWorkContainerRuntime
    {
        public List<string> Calls { get; } = [];
        public List<ManagedWorkContainer> Containers { get; } = [];
        public List<ManagedWorkResource> Volumes { get; } = [];
        public bool ImagePresent { get; set; } = true;
        public int? ExitCode { get; init; } = 0;
        public string Log { get; init; } = "2026-10-28T10:00:00Z AGENT_PHASE exit 0";
        public bool BlockWait { get; init; }
        public Task? WaitUntil { get; init; }
        public bool RemovalFails { get; init; }
        public Action? OnPull { get; init; }
        public Func<string, CancellationToken, Task<int?>>? OnWait { get; init; }
        public Func<string, string>? OnLogs { get; init; }
        public Action? BeforeStart { get; init; }
        public Action? AfterStart { get; init; }
        public Func<WorkRuntimeResult>? OnExport { get; init; }
        public Action? BeforeRemoveVolume { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WaitEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? InjectedToken { get; private set; }
        public Action<string>? OnTokenInjected { get; init; }
        public IReadOnlyList<string>? CreateArguments { get; private set; }
        private readonly Lock _gate = new();

        private void Call(string text) { lock (_gate) Calls.Add(text); }

        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ImagePresentAsync(string image, CancellationToken ct) { Call($"image-inspect {image}"); return Task.FromResult(ImagePresent); }
        public Task<WorkRuntimeResult> PullAsync(string image, CancellationToken ct)
        {
            Call($"pull {image}");
            OnPull?.Invoke();
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public Task<WorkRuntimeResult> CreateVolumeAsync(string name, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
        {
            Call($"create-volume {name}");
            Volumes.Add(new("volume", name, labels[WorkContainerLaunchPlanner.AttemptLabel], labels[WorkContainerLaunchPlanner.LeaseLabel],
                long.Parse(labels[WorkContainerLaunchPlanner.FenceLabel]), false,
                long.Parse(labels[WorkContainerLaunchPlanner.EpochLabel])));
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public Task<WorkRuntimeResult> CreateContainerAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            Call("create-container");
            CreateArguments = args;
            string Label(string name) => args.First(value => value.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];
            Containers.Add(new(new("container", args[args.ToList().IndexOf("--name") + 1], Label(WorkContainerLaunchPlanner.AttemptLabel),
                Label(WorkContainerLaunchPlanner.LeaseLabel), long.Parse(Label(WorkContainerLaunchPlanner.FenceLabel)), false,
                long.Parse(Label(WorkContainerLaunchPlanner.EpochLabel))),
                int.Parse(Label(WorkContainerLaunchPlanner.GrantLabel)), "created"));
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public Task<WorkRuntimeResult> PrepareAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            Call($"prepare {args[args.ToList().IndexOf("--name") + 1]}");
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public Task<WorkRuntimeResult> StartAsync(string container, CancellationToken ct)
        {
            Call($"start {container}");
            BeforeStart?.Invoke();
            var index = Containers.FindIndex(item => item.Resource.Name == container);
            Containers[index] = Containers[index] with { State = "running", Resource = Containers[index].Resource with { Running = true } };
            Started.TrySetResult();
            AfterStart?.Invoke();
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public Task<WorkRuntimeResult> InjectGitTokenAsync(string container, string token, CancellationToken ct)
        {
            InjectedToken = token;
            Call("inject-secret");
            OnTokenInjected?.Invoke(token);
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public async Task<int?> WaitAsync(string container, CancellationToken ct)
        {
            Call($"wait {container}");
            WaitEntered.TrySetResult();
            if (WaitUntil is not null) await WaitUntil.WaitAsync(ct);
            if (BlockWait) await Task.Delay(Timeout.Infinite, ct);
            var exitCode = OnWait is null ? ExitCode : await OnWait(container, ct);
            var index = Containers.FindIndex(item => item.Resource.Name == container);
            Containers[index] = Containers[index] with { State = "exited", Resource = Containers[index].Resource with { Running = false } };
            return exitCode;
        }

        public Task<WorkRuntimeResult> ExportResultAsync(string container, CancellationToken ct)
        {
            Call($"export {container}");
            Assert.Contains(Volumes, volume => volume.Name == container);
            return Task.FromResult(OnExport!());
        }

        public Task<WorkRuntimeResult> LogsAsync(string container, CancellationToken ct)
        {
            Call($"logs {container}");
            return Task.FromResult(new WorkRuntimeResult(true, OnLogs?.Invoke(container) ?? Log));
        }

        public Task<WorkRuntimeResult> RemoveContainerAsync(string container, CancellationToken ct)
        {
            Call($"rm {container}");
            if (!RemovalFails) Containers.RemoveAll(item => item.Resource.Name == container);
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public Task<WorkRuntimeResult> RemoveVolumeAsync(string volume, CancellationToken ct)
        {
            BeforeRemoveVolume?.Invoke();
            Call($"volume-rm {volume}");
            if (!RemovalFails) Volumes.RemoveAll(item => item.Name == volume);
            return Task.FromResult(WorkRuntimeResult.Success);
        }

        public Task<ManagedWorkInventory> ListManagedAsync(string hostId, string? attemptId, CancellationToken ct)
            => Task.FromResult(new ManagedWorkInventory(
                Containers.Where(item => attemptId is null || item.Resource.AttemptId == attemptId).ToArray(),
                Volumes.Where(item => attemptId is null || item.AttemptId == attemptId).ToArray()));
    }

    private sealed class FakeCredentials(string token) : IWorkContainerCredentialSource
    {
        public bool Revoked => Revocations > 0;
        public int Revocations { get; private set; }
        public int Deletions { get; private set; }
        public Action? BeforeDeletion { get; set; }
        public Task<WorkCredential> AcquireAsync(WorkContainerAttempt attempt, CancellationToken ct)
            => Task.FromResult(new WorkCredential("issuance", token, DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)));
        public Task<WorkCredential?> RenewAsync(WorkContainerAttempt attempt, WorkCredential current, CancellationToken ct)
            => Task.FromResult<WorkCredential?>(null);
        public Task<string> RevokeAsync(WorkContainerAttempt attempt, WorkCredential current, CancellationToken ct)
        {
            Revocations++;
            return Task.FromResult("revoked");
        }
        public Task RecordDeletionAsync(WorkContainerAttempt attempt, WorkCredential current,
            string deletionStatus, CancellationToken ct)
        {
            BeforeDeletion?.Invoke();
            Deletions++;
            return Task.CompletedTask;
        }
    }
}
