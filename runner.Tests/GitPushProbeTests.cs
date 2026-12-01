using AgentRunner;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class GitPushProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agent-runner-git-push-probe-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Product_push_success_does_not_mask_private_workspace_failure()
    {
        var product = new GitPushProbeResult(GitPushProbe.Ready, "product verified");
        var workspace = new RepositoryAccessProof("workspace",
            "https://github.com/example/private-workspace.git", false, false, false,
            "fetch-failed");

        var combined = GitPushProbe.WithWorkspaceProof(product, workspace);

        Assert.Equal(GitPushProbe.ReadOnly, combined.Status);
        Assert.Contains("Workspace repository access failed", combined.Detail);
        Assert.Contains("product fallback status was ready", combined.Detail);
    }

    [Fact]
    public async Task Repair_preserves_the_record_until_the_probe_publisher_has_exited()
    {
        Directory.CreateDirectory(_root);
        var commands = new List<string>();
        var clock = new FakeTimeProvider();
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _) =>
            {
                commands.Add(args[0]);
                return Task.FromResult(new ProcessResult(args[0] == "push" ? 1 : 2, "", ""));
            }, clock);

        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using (var publisher = probes.Track())
            {
                Assert.Null(await probes.RepairAsync(CancellationToken.None));
                Assert.Empty(commands);
                publisher.RecordTermination(stopped.Task);
                var cleanup = await probes.DeleteAsync(publisher);
                Assert.False(cleanup.Success);
                Assert.Empty(commands);
            }

            Assert.Null(await probes.RepairAsync(CancellationToken.None));
            Assert.Empty(commands);
            Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        }
        finally
        {
            stopped.TrySetResult();
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (commands.Count == 0)
        {
            Assert.Null(await probes.RepairAsync(deadline.Token));
            await Task.Delay(10, deadline.Token);
        }
        // The stopped publisher was never answered, so absence is not yet proof.
        Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        clock.Advance(deadlines.Network);
        Assert.Null(await probes.RepairAsync(deadline.Token));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        Assert.Equal(new[] { "push", "ls-remote", "push", "ls-remote" }, commands);
    }

    [Fact]
    public async Task Timed_out_publish_keeps_the_record_while_the_remote_can_still_create_the_ref()
    {
        Directory.CreateDirectory(_root);
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var refExists = false;
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _) => Task.FromResult(args[0] == "push"
                ? new ProcessResult(refExists ? 0 : 1, "", "")
                : new ProcessResult(refExists ? 0 : 2, "", "")));

        // Local Git exited after its push deadline without an answer from the remote.
        using (var publisher = probes.Track())
        {
            var cleanup = await probes.DeleteAsync(publisher);
            Assert.False(cleanup.Success);
        }
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));

        // The remote finishes the abandoned publication; the record still repairs it.
        refExists = true;
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Abandoned_record_waits_a_network_deadline_after_absence_is_first_observed()
    {
        Directory.CreateDirectory(_root);
        var clock = new FakeTimeProvider();
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var refExists = false;
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _) => Task.FromResult(args[0] == "push"
                ? new ProcessResult(refExists ? 0 : 1, "", "")
                : new ProcessResult(refExists ? 0 : 2, "", "")), clock);

        // The publisher was killed after a long push; the record was created before it.
        probes.Track().Dispose();
        var marker = Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        File.SetLastWriteTimeUtc(marker, clock.GetUtcNow().UtcDateTime);
        clock.Advance(deadlines.Network + TimeSpan.FromMinutes(1));

        // Remote receive-pack is still applying the update: the ref is absent now.
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));

        refExists = true;
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Answered_publish_rejection_releases_the_record_when_the_ref_is_absent()
    {
        Directory.CreateDirectory(_root);
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _) => Task.FromResult(new ProcessResult(args[0] == "push" ? 1 : 2, "", "")));

        using (var publisher = probes.Track())
        {
            publisher.RecordPublishAnswered();
            Assert.True((await probes.DeleteAsync(publisher)).Success);
        }
        Assert.Empty(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Workflow_probe_repairs_abandoned_clones_and_deletes_its_throwaway_branch()
    {
        var source = Path.Combine(_root, "source");
        var remote = Path.Combine(_root, "remote.git");
        var work = Path.Combine(_root, "work");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(work);
        await Git(_root, "init", "--bare", "--initial-branch=main", remote);
        await Git(source, "init", "--initial-branch=main");
        await File.WriteAllTextAsync(Path.Combine(source, "README.md"), "probe fixture\n");
        await Git(source, "add", "README.md");
        await Git(
            source,
            "-c", "user.name=Runner Test",
            "-c", "user.email=runner-test@example.invalid",
            "commit", "-m", "seed");
        await Git(source, "remote", "add", "origin", remote);
        await Git(source, "push", "-u", "origin", "main");

        var abandoned = Path.Combine(work, $".git-push-probe-{Guid.NewGuid():N}");
        var live = Path.Combine(work, $".git-push-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(abandoned, ".git"));
        Directory.CreateDirectory(Path.Combine(live, ".git"));
        await File.WriteAllTextAsync(abandoned + ".clone-pending", "");
        using var liveLease = File.Open(live + ".clone-pending", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

        var result = await GitPushProbe.RunAsync(
            new RunnerOptions
            {
                ServerUrl = "http://task-server",
                RunnerId = "runner-test",
                RunnerName = "runner-test",
                Hostname = "test-host",
                BackendName = "test",
                GitRemote = remote,
                WorkDir = work,
                BaseBranch = "main",
                ClaudeCliBin = "codex",
            },
            _ => { },
            CancellationToken.None);

        Assert.Equal(GitPushProbe.Ready, result.Status);
        Assert.False(Directory.Exists(abandoned));
        Assert.False(File.Exists(abandoned + ".clone-pending"));
        Assert.Equal(live, Assert.Single(Directory.EnumerateDirectories(work, ".git-push-probe-*")));
        Assert.Equal(live + ".clone-pending", Assert.Single(Directory.EnumerateFiles(work, "*.clone-pending")));
        var refs = await RunGit(
            _root,
            "--git-dir", remote,
            "for-each-ref",
            "--format=%(refname)",
            "refs/heads/runner-capability-probe");
        Assert.True(refs.Success, refs.StdErr);
        Assert.Equal("", refs.StdOut.Trim());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }

    private static async Task Git(string workingDirectory, params string[] args)
    {
        var result = await RunGit(workingDirectory, args);
        Assert.True(
            result.Success,
            $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr}");
    }

    private static Task<ProcessResult> RunGit(string workingDirectory, params string[] args)
        => ProcessRunner.RunAsync("git", args, workingDirectory, ct: CancellationToken.None);
}
