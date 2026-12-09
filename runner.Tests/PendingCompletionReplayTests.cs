using System.Net;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4790: the server-side recovery of a pending completion relies on the
/// runner keeping an unacknowledged completion and replaying it. On 7 December
/// 2026 kori-coding still held five such completions after 700 refused replays
/// each; once the server accepts the replay, the runner must drop the slot.
/// </summary>
public sealed class PendingCompletionReplayTests : IDisposable
{
    private const string ResultSha = "5e623480a3dc4e829f17c72b3f64d668258448f3";
    private static readonly DateTime AcquiredAt = new(2026, 12, 6, 21, 48, 38, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pending-completion-replay", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Refused_completion_replay_keeps_the_slot_until_the_server_acknowledges_it()
    {
        var options = Options();
        var lease = new RunLeaseInfoDto("AGT-4742", options.RunnerId, options.RunnerName, options.Hostname,
            Environment.ProcessId, options.BackendName, "lease-4742", 1, AcquiredAt, AcquiredAt.AddMinutes(10),
            "run_8148bc6ed01c4883b2f08bb8c5bff2e4") with { AuthorityEpoch = 5 };
        var store = new RunnerStateStore(options.StateDir);
        var slot = store.Create(lease.TaskKey, lease, Path.Combine(_root, "worktree"));
        var completion = new RemoteRunCompletionRequest(
            lease.TaskKey, lease.LeaseId, lease.FencingToken, options.RunnerId, "Done",
            ResultSha: ResultSha, AttemptChainId: lease.LeaseId, AttemptId: lease.AttemptId, AuthorityEpoch: 5,
            IdempotencyKey: $"completion:{lease.AttemptId}:Done:{ResultSha}");
        slot = store.Save(slot with
        {
            Phase = FinalizationRetryPolicy.Phase,
            PendingCompletion = completion,
            Finalization = FinalizationRetryPolicy.Schedule(null, "first delivery lost", null, AcquiredAt.AddMinutes(11)),
        });
        var server = new CompletionServer(lease) { Refuse = true };
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteTaskRunner(options, client, _ => { }, store);

        // InvalidState is not a displacement: the completion stays for the next poll.
        Assert.Equal(5, await runner.ReattachAsync(slot, CancellationToken.None));
        var retained = Assert.Single(store.LoadAll());
        Assert.False(retained.CompletionAcknowledged);
        Assert.Equal(completion, retained.PendingCompletion);
        Assert.Equal(2, retained.Finalization!.Attempts);
        Assert.Contains("no longer has write authority", retained.Finalization.LastReason);
        Assert.DoesNotContain("/api/runner/lease/release", server.Paths);

        server.Refuse = false;
        Assert.Equal(0, await runner.ReattachAsync(retained, CancellationToken.None));

        Assert.Empty(store.LoadAll());
        Assert.Equal(2, server.CompletionKeys.Count);
        Assert.All(server.CompletionKeys, key => Assert.Equal(completion.IdempotencyKey, key));
        Assert.Contains("/api/runner/lease/release", server.Paths);
    }

    private RunnerOptions Options() => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "runner-replay-test",
        RunnerName = "runner-replay-test",
        Hostname = "test-host",
        BackendName = "test",
        GitRemote = Path.Combine(_root, "origin.git"),
        GitPushRemote = Path.Combine(_root, "origin.git"),
        WorkDir = Path.Combine(_root, "runner-work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "claude-not-started",
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 10,
        HostMaxParallelism = 1,
        PollSeconds = 1,
    };

    private sealed class CompletionServer(RunLeaseInfoDto lease) : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        private readonly object _gate = new();
        public bool Refuse { get; set; }
        public List<string> Paths { get; } = [];
        public List<string?> CompletionKeys { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_gate)
            {
                Paths.Add(path);
                if (path == "/api/runner/completion")
                    CompletionKeys.Add(JsonSerializer.Deserialize<RemoteRunCompletionRequest>(body, Web)?.IdempotencyKey);
            }
            var (status, json) = path switch
            {
                "/api/runner/completion" when Refuse => (HttpStatusCode.Conflict, $$"""
                    {"taskKey":"{{lease.TaskKey}}","outcome":"Done","targetState":"0-backlog","message":"RunAttempt is Completed and no longer has write authority.","runAttemptId":"{{lease.AttemptId}}","failureClassification":"InvalidState"}
                    """),
                "/api/runner/completion" => (HttpStatusCode.OK, $$"""
                    {"taskKey":"{{lease.TaskKey}}","outcome":"done","targetState":"0-backlog","message":"Completion recovered by runner-replay-test (runner-replay).","runAttemptId":"{{lease.AttemptId}}"}
                    """),
                "/api/runner/lease/release" => (HttpStatusCode.OK, $$"""
                    {"outcome":"Released","granted":false,"lease":{{JsonSerializer.Serialize(lease, Web)}}}
                    """),
                _ => (HttpStatusCode.OK, "{}"),
            };
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    public void Dispose() => ResilientDirectory.TryDelete(_root);
}
