using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5627: on 28.12.2026 hosting-01 went down with five coding runs. After the
/// restart their lease deadline had passed, and the runner released them without
/// saving their worktrees. These cases start the real daemon on the state such a
/// run leaves behind.
/// </summary>
public sealed class InterruptedRunSalvageTests : IDisposable
{
    private const string TaskKey = "AGT-INTERRUPTED";
    private static readonly DateTime LeaseEnd = new(2026, 12, 28, 4, 55, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"interrupted-run-{Guid.NewGuid():N}");
    private readonly ConcurrentQueue<string> _logs = new();
    private string Origin => Path.Combine(_root, "origin.git");

    [Fact]
    public async Task Startup_saves_the_files_of_a_dead_run_before_it_releases_the_expired_lease()
    {
        var options = Options();
        var slot = await SeedDeadRunAsync(options, changeFiles: true);
        var server = new ReleaseServer(Origin);

        await RunUntilFirstClaimAsync(options, server);

        var release = Assert.Single(server.Releases);
        Assert.Equal("authority-deadline-exhausted", release.Request.Outcome);
        Assert.StartsWith(
            $"agent-studio/salvage/{options.RunnerId}/{TaskKey}/{slot.AttemptId}/fence-3/",
            release.Request.SalvageBranch, StringComparison.Ordinal);
        Assert.True(release.RefWasOnOrigin, "the branch must exist before the lease is released");
        Assert.Equal(release.Request.SalvageCommitSha, (await GitAsync(Origin, "rev-parse", release.Request.SalvageBranch!)).Trim());
        Assert.Equal(2, release.Request.SalvageChangedFiles);
        Assert.Equal("unfinished\n", await GitAsync(Origin, "show", $"{release.Request.SalvageCommitSha}:new.txt"));
        Assert.Equal("changed\n", await GitAsync(Origin, "show", $"{release.Request.SalvageCommitSha}:README.md"));
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
    }

    [Fact]
    public async Task A_failing_push_does_not_stop_the_release()
    {
        var options = Options();
        var slot = await SeedDeadRunAsync(options, changeFiles: true);
        var hook = Path.Combine(Origin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\necho refused >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var server = new ReleaseServer(Origin);

        await RunUntilFirstClaimAsync(options, server);

        var release = Assert.Single(server.Releases).Request;
        Assert.Null(release.SalvageBranch);
        Assert.Null(release.SalvageCommitSha);
        Assert.Empty(new RunnerStateStore(options.StateDir).LoadAll());
        Assert.True(File.Exists(Path.Combine(slot.WorktreePath, "new.txt")), "the unsaved worktree must stay on the host");
        Assert.Contains(_logs, line => line.StartsWith("worker-lost-salvage-failed ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_clean_worktree_creates_no_branch()
    {
        var options = Options();
        var slot = await SeedDeadRunAsync(options, changeFiles: false);
        var server = new ReleaseServer(Origin);

        await RunUntilFirstClaimAsync(options, server);

        Assert.Null(Assert.Single(server.Releases).Request.SalvageBranch);
        Assert.Equal("refs/heads/main", (await GitAsync(Origin, "for-each-ref", "--format=%(refname)")).Trim());
        Assert.False(Directory.Exists(slot.WorktreePath));
    }

    /// <summary>
    /// The worktree is gone once its content is on origin. A release that only
    /// succeeds after another restart must still name the saved commit.
    /// </summary>
    [Fact]
    public async Task A_release_repeated_after_a_restart_still_names_the_saved_commit()
    {
        var options = Options();
        var slot = await SeedDeadRunAsync(options, changeFiles: true);
        var refusing = new ReleaseServer(Origin) { RefuseReleases = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunUntilFirstClaimAsync(options, refusing));
        Assert.False(Directory.Exists(slot.WorktreePath));
        var first = refusing.Releases.First().Request;
        Assert.NotNull(first.SalvageCommitSha);

        var server = new ReleaseServer(Origin);
        await RunUntilFirstClaimAsync(options, server);

        var release = Assert.Single(server.Releases).Request;
        Assert.Equal(first.SalvageBranch, release.SalvageBranch);
        Assert.Equal(first.SalvageCommitSha, release.SalvageCommitSha);
        Assert.Equal(2, release.SalvageChangedFiles);
    }

    private async Task<PersistedRunnerSlot> SeedDeadRunAsync(RunnerOptions options, bool changeFiles)
    {
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(_root);
        await GitAsync(_root, "init", "--bare", "--initial-branch=main", Origin);
        await GitAsync(_root, "init", "--initial-branch=main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed\n");
        await GitAsync(seed, "add", "README.md");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "seed");
        await GitAsync(seed, "push", Origin, "main");

        var lease = new RunLeaseInfoDto(
            TaskKey, options.RunnerId, options.RunnerName, options.Hostname, 1, options.BackendName,
            "lease-interrupted", 3, LeaseEnd.AddMinutes(-2), LeaseEnd, "attempt-interrupted", 1);
        var workspace = new GitWorkspace(
            options, TaskKey, _logs.Enqueue, sourceRunAttemptId: lease.AttemptId, fencingToken: lease.FencingToken);
        await workspace.PrepareAsync(CancellationToken.None);
        if (changeFiles)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "new.txt"), "unfinished\n");
            await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "README.md"), "changed\n");
        }
        var store = new RunnerStateStore(options.StateDir);
        var slot = store.Create(TaskKey, lease, workspace.RepoPath);
        // A process id that cannot be alive: the kernel's limit is below it.
        return store.Save(slot with
        {
            Phase = "running", BaseSha = workspace.BaseSha,
            ProcessId = int.MaxValue, ProcessStartedAtUtc = LeaseEnd.AddMinutes(-70),
        });
    }

    private async Task RunUntilFirstClaimAsync(RunnerOptions options, ReleaseServer server)
    {
        using var http = new HttpClient(server) { BaseAddress = new Uri(options.ServerUrl), Timeout = Timeout.InfiniteTimeSpan };
        using var client = new TaskServerClient(http, options.RunnerId, options: options);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var daemon = new RemoteRunnerDaemon(options, client, _logs.Enqueue, IdleHost.Sample)
        {
            AuthorityClock = new FakeTimeProvider(LeaseEnd.AddMinutes(10)),
        };
        var run = daemon.RunAsync(stop.Token);
        var polled = server.ClaimPolled.Task.WaitAsync(stop.Token);
        if (await Task.WhenAny(run, polled) == run) await run;
        await polled;
        await stop.CancelAsync();
        try { await run.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) { }
    }

    private RunnerOptions Options() => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "runner-interrupted",
        RunnerName = "Runner interrupted",
        Hostname = "fixture-host",
        BackendName = "fake-task-server",
        GitRemote = Origin,
        GitPushRemote = Origin,
        WorkDir = Path.Combine(_root, "work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "claude-not-started",
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 10,
        HostMaxParallelism = 1,
        PollSeconds = 1,
        ServerRequestTimeoutSeconds = 5,
        IdleWatchdogMinutes = 2,
    };

    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, directory, ct: CancellationToken.None);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StdErr}");
        return result.StdOut;
    }

    public void Dispose() => ResilientDirectory.TryDelete(_root);

    private sealed record ObservedRelease(RunLeaseReleaseRequest Request, bool RefWasOnOrigin);

    private sealed class ReleaseServer(string origin) : HttpMessageHandler
    {
        public bool RefuseReleases { get; init; }
        public ConcurrentQueue<ObservedRelease> Releases { get; } = new();
        public TaskCompletionSource ClaimPolled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/runner/lease/release")
            {
                var release = JsonSerializer.Deserialize<RunLeaseReleaseRequest>(
                    await request.Content!.ReadAsStringAsync(ct), Json)!;
                var published = release.SalvageBranch is { } branch && (await ProcessRunner.RunAsync(
                    "git", ["rev-parse", "--verify", branch], origin, ct: CancellationToken.None)).Success;
                Releases.Enqueue(new ObservedRelease(release, published));
                if (RefuseReleases) throw new HttpRequestException("Connection refused (task-server:8080)");
                return Respond(new RunLeaseResponse("Expired", false, null));
            }
            if (path == "/api/runner/claim") ClaimPolled.TrySetResult();
            return Respond(path switch
            {
                "/api/clients/register" => new ClientRegisterResponse("fixture-client", "Runner interrupted", "service"),
                "/api/clients/fixture-client/runner-git-capability" => new { },
                "/api/runner/project-chat/claim" => new RemoteChatWorkClaimResponse(RemoteChatWorkClaimStatuses.Empty),
                "/api/runner/claim" => new RunnerClaimResponse(RunnerClaimStatus.Empty),
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {path}"),
            });
        }

        private static HttpResponseMessage Respond(object response) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(response, Json), Encoding.UTF8, "application/json"),
        };
    }
}
