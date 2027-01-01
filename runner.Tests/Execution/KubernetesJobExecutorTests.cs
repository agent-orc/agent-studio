using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Execution;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests.Execution;

public sealed class KubernetesJobExecutorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dev-job-fixture-" + Guid.NewGuid().ToString("N"));
    private readonly FakeKubernetesFixtureApi _api = new();
    private readonly FakeTimeProvider _clock = new();
    private static readonly AttemptExecutionKey Key = new("attempt-fixture", "lease-1", 7);
    private static readonly KubernetesFixtureWork Work = new("http://fixture.invalid/start");
    private const string Image = "example.invalid/fixture@sha256:" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly CancellationToken Ct = CancellationToken.None;

    public void Dispose()
    {
        _api.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private KubernetesJobExecutor Create() => new(new KubernetesFixtureApi(_api.Client()), _root, _clock);
    private AttemptExecutionRequest Request(AttemptExecutionKey? key = null) => new(AttemptExecutionRoles.Verification, key ?? Key,
        new(AttemptExecutorKinds.KubernetesJob, "dev-fixture", "kata", true, "test", _clock.GetUtcNow().UtcDateTime, Image));

    [Fact]
    public async Task Uncertain_create_is_found_by_label_after_controller_restart_without_duplicate()
    {
        _api.LoseCreateReply = true;
        _api.OnCreate = () => Assert.Equal("Submitted", LedgerState());
        await using (var before = Create())
        {
            var submitted = await before.SubmitAsync(Request(), Work, Ct);
            Assert.Equal(AttemptExecutionState.Submitted, submitted.State);
            Assert.Equal("kubernetes-api-uncertain", submitted.Reason);
        }
        await using var after = Create();
        var replay = await after.SubmitAsync(Request(), Work, Ct);
        Assert.Null(replay.Reason);
        Assert.Equal(1, _api.Creates);
        Assert.Single(_api.Jobs);
        Assert.All(_api.Calls.Where(c => c.Contains("GET") && c.Contains("/jobs")),
            c => Assert.Contains("labelSelector=studio.agent/attempt-id=" + Key.AttemptId, c));
        Assert.True(await StartAsync(after));
        _api.Complete(Key);
        Assert.Equal(AttemptExecutionState.Exited, (await after.LookupAsync(Key, Ct)).State);
    }

    [Fact]
    public async Task Uncertain_absent_create_waits_for_the_request_window_and_reconciles_before_resubmit()
    {
        _api.DropCreateBeforeCommit = true;
        await using var executor = Create();
        Assert.Equal("kubernetes-api-uncertain", (await executor.SubmitAsync(Request(), Work, Ct)).Reason);
        Assert.Empty(_api.Jobs);
        await executor.SubmitAsync(Request(), Work, Ct);
        Assert.Equal(1, _api.Creates);
        _clock.Advance(TimeSpan.FromSeconds(KubernetesFixturePlan.CreateUncertaintySeconds + 1));
        await executor.SubmitAsync(Request(), Work, Ct);
        Assert.Equal(2, _api.Creates);
        Assert.Single(_api.Jobs);
        Assert.Contains("GET", _api.Calls[^2]);
        Assert.Contains("labelSelector=studio.agent/attempt-id=" + Key.AttemptId, _api.Calls[^2]);
    }

    [Fact]
    public async Task Cancellation_cannot_confirm_absence_while_create_is_uncertain()
    {
        _api.DropCreateBeforeCommit = true;
        await using var executor = Create();
        await executor.SubmitAsync(Request(), Work, Ct);
        await Assert.ThrowsAsync<KubernetesApiUnavailableException>(() => executor.CancelAsync(Key, "stop", Ct));
        Assert.Equal("Submitted", LedgerState());
        _clock.Advance(TimeSpan.FromSeconds(KubernetesFixturePlan.CreateUncertaintySeconds + 1));
        Assert.Equal(AttemptExecutionState.Cancelled, (await executor.CancelAsync(Key, "stop", Ct)).State);
        Assert.Equal(1, _api.Creates);
    }

    [Fact]
    public async Task Malformed_inventory_is_uncertain_and_never_treated_as_an_empty_list()
    {
        _api.MalformedInventory = true;
        await using var executor = Create();
        var submitted = await executor.SubmitAsync(Request(), Work, Ct);
        Assert.Equal("kubernetes-api-uncertain", submitted.Reason);
        Assert.Equal(0, _api.Creates);
        _api.MalformedInventory = false;
        await executor.LookupAsync(Key, Ct);
        Assert.Equal(1, _api.Creates);
    }

    [Fact]
    public async Task Grant_is_durable_and_only_the_assigned_pod_can_start_or_supply_result()
    {
        string uid;
        await using (var before = Create())
        {
            await before.SubmitAsync(Request(), Work, Ct);
            var job = _api.For(Key);
            uid = job.Pods[0].Uid;
            job.Pods.Add(new("duplicate", "duplicate-uid", job.Uid, "Running"));
            Assert.False(await before.GrantStartAsync(Key, "wrong-token", uid, Ct));
            Assert.False(await before.GrantStartAsync(Key, job.Token, "unknown-pod", Ct));
            Assert.True(await before.GrantStartAsync(Key, job.Token, uid, Ct));
            Assert.False(await before.GrantStartAsync(Key, job.Token, "duplicate-uid", Ct));
        }
        await using var after = Create();
        var observed = _api.For(Key);
        Assert.Equal(AttemptExecutionState.Running, (await after.LookupAsync(Key, Ct)).State);
        Assert.True(await after.GrantStartAsync(Key, observed.Token, uid, Ct));
        Assert.False(await after.GrantStartAsync(Key, observed.Token, "duplicate-uid", Ct));
        _api.Complete(Key);
        _api.LogOverride = KubernetesFixturePlan.ResultPrefix + "duplicate-uid";
        Assert.Equal(AttemptExecutionState.Lost, (await after.LookupAsync(Key, Ct)).State);
        await Assert.ThrowsAsync<AttemptExecutionException>(() => after.CollectResultAsync(Key, Ct));
    }

    [Fact]
    public async Task Result_is_staged_then_acknowledged_before_foreground_deletion_even_after_lost_reply()
    {
        string digest;
        await using (var before = Create())
        {
            await before.SubmitAsync(Request(), Work, Ct);
            Assert.True(await StartAsync(before));
            _api.Complete(Key);
            var result = Assert.IsType<AttemptExecutionResult>(await before.CollectResultAsync(Key, Ct));
            digest = result.Digest;
            Assert.Single(_api.Jobs);
            Assert.Single(Directory.GetFiles(_root, "*.result"));
            Assert.Equal("Collected", LedgerState());
            _api.OnDelete = _ => Assert.Equal("Acknowledged", LedgerState());
            _api.LoseDeleteReply = true;
            await Assert.ThrowsAsync<KubernetesApiUnavailableException>(() => before.AcknowledgeAsync(Key, digest, Ct));
            Assert.Equal("Acknowledged", LedgerState());
        }
        await using var after = Create();
        Assert.Equal(digest, (await after.CollectResultAsync(Key, Ct))!.Digest);
        Assert.Equal(AttemptExecutionState.Acknowledged, (await after.AcknowledgeAsync(Key, digest, Ct)).State);
        Assert.Empty(_api.Jobs);
    }

    [Fact]
    public async Task Cancellation_retains_intent_during_API_loss_and_never_grants_or_collects_late_result()
    {
        await using (var before = Create())
        {
            await before.SubmitAsync(Request(), Work, Ct);
            Assert.True(await StartAsync(before));
            _api.Outage = true;
            await Assert.ThrowsAsync<KubernetesApiUnavailableException>(() => before.CancelAsync(Key, "stop", Ct));
            Assert.False(await before.GrantStartAsync(Key, _api.For(Key).Token, _api.For(Key).Pods[0].Uid, Ct));
        }
        _api.Outage = false;
        _api.Complete(Key);
        await using var after = Create();
        Assert.Equal(AttemptExecutionState.Cancelled, (await after.LookupAsync(Key, Ct)).State);
        Assert.Empty(_api.Jobs);
        await Assert.ThrowsAsync<AttemptExecutionException>(() => after.CollectResultAsync(Key, Ct));
    }

    [Theory]
    [InlineData("Evicted", "Failed")]
    [InlineData("NodeLost", "Unknown")]
    [InlineData("InvalidRuntimeClass", "Pending")]
    public async Task Infrastructure_failures_become_lost_and_only_a_higher_fence_can_retry(string reason, string phase)
    {
        await using var executor = Create();
        await executor.SubmitAsync(Request(), Work, Ct);
        if (phase != "Pending") Assert.True(await StartAsync(executor));
        var job = _api.For(Key);
        job.Pods[0] = job.Pods[0] with { Phase = phase, Reason = reason };
        var lost = await executor.LookupAsync(Key, Ct);
        Assert.Equal(AttemptExecutionState.Lost, lost.State);
        Assert.Contains(reason, lost.Reason);
        Assert.Equal(AttemptExecutionState.Lost, (await executor.SubmitAsync(Request(), Work, Ct)).State);
        Assert.Equal(1, _api.Creates);
        await Assert.ThrowsAsync<AttemptExecutionException>(() => executor.CollectResultAsync(Key, Ct));
        var next = Key with { Fence = Key.Fence + 1 };
        Assert.Equal(AttemptExecutionState.Submitted, (await executor.SubmitAsync(Request(next), Work, Ct)).State);
        Assert.Equal(2, _api.Creates);
        Assert.Single(_api.Jobs);
    }

    [Fact]
    public async Task Pending_beyond_scheduling_deadline_and_rejected_create_are_infrastructure_failures()
    {
        _api.Pending = true;
        await using var executor = Create();
        await executor.SubmitAsync(Request(), Work, Ct);
        _clock.Advance(TimeSpan.FromSeconds(KubernetesFixturePlan.SchedulingSeconds + 1));
        var lost = await executor.LookupAsync(Key, Ct);
        Assert.Equal(AttemptExecutionState.Lost, lost.State);
        Assert.Contains("Pending scheduling", lost.Reason);
        _api.RejectCreate = true;
        var rejected = await executor.SubmitAsync(Request(Key with { Fence = Key.Fence + 1 }), Work, Ct);
        Assert.Equal(AttemptExecutionState.Lost, rejected.State);
        Assert.Contains("admission refused", rejected.Reason);
    }

    [Fact]
    public async Task API_loss_is_uncertain_even_beyond_deadline_until_the_label_can_be_reconciled()
    {
        await using var executor = Create();
        await executor.SubmitAsync(Request(), Work, Ct);
        Assert.True(await StartAsync(executor));
        _api.Outage = true;
        _clock.Advance(TimeSpan.FromSeconds(KubernetesFixturePlan.ActiveSeconds + 1));
        var uncertain = await executor.LookupAsync(Key, Ct);
        Assert.Equal(AttemptExecutionState.Running, uncertain.State);
        Assert.Equal("kubernetes-api-uncertain", uncertain.Reason);
        _api.Outage = false;
        _api.Complete(Key);
        Assert.Equal(AttemptExecutionState.Exited, (await executor.LookupAsync(Key, Ct)).State);
        Assert.Equal(1, _api.Creates);
    }

    [Fact]
    public async Task Rendered_fixture_has_digest_runtime_security_and_no_host_mounts_or_socket()
    {
        await using var executor = Create();
        await executor.SubmitAsync(Request(), Work, Ct);
        using var rendered = JsonDocument.Parse(_api.LastManifest!);
        var job = rendered.RootElement.GetProperty("spec");
        Assert.Equal(0, job.GetProperty("backoffLimit").GetInt32());
        Assert.False(job.TryGetProperty("ttlSecondsAfterFinished", out _));
        var pod = job.GetProperty("template").GetProperty("spec");
        Assert.Equal("kata", pod.GetProperty("runtimeClassName").GetString());
        Assert.False(pod.GetProperty("hostNetwork").GetBoolean());
        Assert.False(pod.GetProperty("hostPID").GetBoolean());
        Assert.False(pod.GetProperty("hostIPC").GetBoolean());
        Assert.False(pod.GetProperty("automountServiceAccountToken").GetBoolean());
        Assert.False(pod.TryGetProperty("volumes", out _));
        var container = pod.GetProperty("containers")[0];
        Assert.Equal(Image, container.GetProperty("image").GetString());
        Assert.False(container.TryGetProperty("volumeMounts", out _));
        Assert.True(container.GetProperty("securityContext").GetProperty("readOnlyRootFilesystem").GetBoolean());
        Assert.Equal("250m", container.GetProperty("resources").GetProperty("limits").GetProperty("cpu").GetString());
        Assert.DoesNotContain(".sock", _api.LastManifest);
        Assert.Throws<ArgumentException>(() => KubernetesFixturePlan.Render(Request() with { Choice = Request().Choice with { Image = "fixture:latest" } }, Work, "token"));
    }

    private Task<bool> StartAsync(KubernetesJobExecutor executor)
    {
        var job = _api.For(Key);
        return executor.GrantStartAsync(Key, job.Token, job.Pods[0].Uid, Ct);
    }

    private string? LedgerState()
    {
        using var ledger = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(_root, "*.json").Single()));
        return ledger.RootElement.GetProperty("state").GetString();
    }
}
