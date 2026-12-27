using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

// clock-independent: fixed dates are passed directly to the pure retention eligibility policy.
public sealed class RunnerWorktreeRetentionTests : IDisposable
{
    private const string Card = "AGT-5443";
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "worktree-retention-git-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Next_sweep_finishes_a_secured_removal_of_a_card_in_review(bool gitFileMissing)
    {
        var workspace = await DeferRemovalAsync();
        if (gitFileMissing) File.Delete(Path.Combine(workspace.RepoPath, ".git"));

        await SweepAsync(Card);
        Assert.True(Directory.Exists(workspace.RepoPath));

        await SweepAsync();
        Assert.False(Directory.Exists(workspace.RepoPath));
        Assert.False(File.Exists(workspace.WorktreeLeasePath));
        Assert.False(File.Exists(MarkerPath(workspace)));
        Assert.DoesNotContain(Card, await GitAsync(workspace.SharedRepoPath, "worktree", "list"));
    }

    [Theory]
    [InlineData("no-remote-branch")]
    [InlineData("not-secured")]
    public async Task Sweep_keeps_the_folder_when_the_result_is_not_proven(string reason)
    {
        var workspace = await DeferRemovalAsync();
        if (reason == "not-secured")
        {
            var marker = JsonNode.Parse(await File.ReadAllTextAsync(MarkerPath(workspace)))!.AsObject();
            Assert.True(marker.Remove("secured"));
            await File.WriteAllTextAsync(MarkerPath(workspace), marker.ToJsonString());
        }
        else
        {
            var refs = await GitAsync(Origin, "for-each-ref", "--format=%(refname)", "refs/heads/agent-studio");
            foreach (var name in refs.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                await GitAsync(Origin, "update-ref", "-d", name);
            await GitAsync(workspace.SharedRepoPath, "fetch", "origin", "--prune");
        }

        await SweepAsync();

        Assert.Equal("ready", await File.ReadAllTextAsync(Path.Combine(workspace.RepoPath, "delivery.txt")));
        Assert.True(File.Exists(workspace.WorktreeLeasePath));
        Assert.True(File.Exists(MarkerPath(workspace)));
    }

    [Fact]
    public void Referenced_or_unsettled_worktree_is_kept()
    {
        var root = Path.Combine(Path.GetTempPath(), "worktree-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var now = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);
            var old = new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, now.AddDays(-20));
            Assert.False(RunnerWorktreeRetention.Eligible(root, old, now, ["AGT-1"], 14));
            Assert.False(RunnerWorktreeRetention.Eligible(root,
                new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Open, null), now, [], 14));
            File.WriteAllText(root + ".retained.json", "retained");
            Assert.False(RunnerWorktreeRetention.Eligible(root, old, now, [], 14));
            File.Delete(root + ".retained.json");
            Assert.True(RunnerWorktreeRetention.Eligible(root, old, now, [], 14));
        }
        finally
        {
            File.Delete(root + ".retained.json");
            Directory.Delete(root, recursive: true);
        }
    }

    public void Dispose() => ResilientDirectory.TryDelete(_root);

    private string Origin => Path.Combine(_root, "origin.git");

    private RunnerOptions Options => new()
    {
        ServerUrl = "http://localhost",
        RunnerId = "runner-test",
        RunnerName = "runner-test",
        Hostname = "test-host",
        BackendName = "test",
        WorkDir = Path.Combine(_root, "work"),
        StateDir = Path.Combine(_root, "state"),
        BaseBranch = "main",
        ClaudeCliBin = "test",
    };

    private static string MarkerPath(GitWorkspace workspace) => workspace.WorktreeLeasePath + ".cleanup-pending.json";

    /// <summary>A delivered run whose folder Git refused to remove while the worktree was locked.</summary>
    private async Task<GitWorkspace> DeferRemovalAsync()
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", "-b", "main", Origin);
        await GitAsync(_root, "init", "-b", "main", seed);
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "-m", "seed");
        await GitAsync(seed, "push", Origin, "main");
        var workspace = new GitWorkspace(Options, Card, _ => { }, "PROJ-A", Origin,
            sourceRunAttemptId: "run_deferred", fencingToken: 1);
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "delivery.txt"), "ready");
        await GitAsync(workspace.SharedRepoPath, "worktree", "lock", workspace.RepoPath);
        Assert.NotNull((await workspace.TeardownAsync("Done", "run_deferred", CancellationToken.None)).ResultSha);
        await GitAsync(workspace.SharedRepoPath, "worktree", "unlock", workspace.RepoPath);
        Assert.True(File.Exists(MarkerPath(workspace)));
        return workspace;
    }

    private async Task SweepAsync(params string[] activeCards)
    {
        using var http = new HttpClient(new CardInReview()) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, "runner-test", options: Options);
        using var gate = new SemaphoreSlim(1, 1);
        await new RunnerWorktreeRetention(Options, client, () => activeCards, gate, _ => { })
            .SweepOnceAsync(CancellationToken.None);
    }

    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, directory);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StdErr}");
        return result.StdOut;
    }

    private sealed class CardInReview : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var at = new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
            object body = request.RequestUri!.AbsolutePath == "/api/v1/projects"
                ? new[] { new ProjectDto("PROJ-A", "workspace", "Project", "AGT", 1, at, at) }
                : new TaskDto(Card, "PROJ-A", Card, "Card", "4-auto-review", 1, at, at);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web),
                    Encoding.UTF8, "application/json"),
            });
        }
    }
}
