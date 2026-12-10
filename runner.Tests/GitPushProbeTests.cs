using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

public sealed class GitPushProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "agent-runner-git-push-probe-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_preflight_keeps_the_GitHub_reason_in_either_git_output_stream(bool porcelain)
    {
        const string reason = "Unable to determine if workflow can be created or updated due to timeout; `workflows` scope may be required";
        const string error = "error: failed to push some refs to 'https://github.com/o/r.git'";
        const string header = "To https://github.com/o/r.git";
        var result = porcelain
            ? new ProcessResult(1, $"{header}\n!\trunner/x:runner/x\t[remote rejected] ({reason})\nDone", error)
            : new ProcessResult(1, "", $"{header}\n ! [remote rejected] runner/x -> runner/x ({reason}) \n{error}");

        var preflight = GitWorkspace.Failed("write probe", result, "origin", "origin");

        Assert.False(preflight.Succeeded);
        Assert.StartsWith("write probe failed (1): ! [remote rejected]", preflight.Detail);
        Assert.Contains(reason, preflight.Detail);
        Assert.EndsWith(error, preflight.Detail);
        Assert.DoesNotContain(header, preflight.Detail);
    }

    [Fact]
    public void Oversize_push_evidence_keeps_the_first_rejection_and_final_error()
    {
        var tooLong = "remote: " + new string('x', 580);
        var rejection = "! [rejected] runner/x -> runner/x (fetch first)";
        var stderr = $"{tooLong}\nremote: first\n{rejection}\nremote: second\n"
            + "! [remote rejected] runner/y -> runner/y (hook declined)\n"
            + "error: intermediate\nerror: final";
        var formatted = GitPushProbe.FormatFailure("push-dry-run", new ProcessResult(1, "", stderr));

        Assert.Equal($"push-dry-run failed (1): remote: first {rejection} remote: second "
            + "! [remote rejected] runner/y -> runner/y (hook declined) error: final", formatted);

        var truncated = GitPushProbe.FormatFailure("write probe",
            new ProcessResult(1, "", rejection + new string('x', 700) + "\nerror: final"));
        Assert.Equal(600, truncated.Length);
        Assert.StartsWith("write probe failed (1): " + rejection, truncated);
        Assert.EndsWith("… error: final", truncated);
    }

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
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _, _) =>
            {
                commands.Add(args[0]);
                return Task.FromResult(new ProcessResult(args[0] == "push" ? 1 : 2, "", ""));
            });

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
        Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        Assert.Equal(new[] { "ls-remote" }, commands);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Timed_out_publish_keeps_the_record_while_the_remote_can_still_create_the_ref(int absentDeleteExit)
    {
        Directory.CreateDirectory(_root);
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var refExists = false;
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _, _) => Task.FromResult(args[0] == "push"
                ? new ProcessResult(refExists ? 0 : absentDeleteExit, "", "")
                : new ProcessResult(refExists ? 0 : 2, "", "")));

        // Local Git exited after its push deadline without an answer from the remote.
        using (var publisher = probes.Track())
        {
            var cleanup = await probes.DeleteAsync(publisher);
            Assert.False(cleanup.Success);
        }
        var marker = Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        File.SetLastWriteTimeUtc(marker, DateTime.UnixEpoch);
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.True(File.Exists(marker));

        // The remote finishes the abandoned publication; the record still repairs it.
        refExists = true;
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_keeps_abandoned_legacy_records_until_the_ref_appears(bool absenceWasRecorded)
    {
        Directory.CreateDirectory(_root);
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var refExists = false;
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _, _) => Task.FromResult(args[0] == "push"
                ? new ProcessResult(refExists ? 0 : 1, "", "")
                : new ProcessResult(refExists ? 0 : 2, "", "")));

        probes.Track().Dispose();
        var marker = Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        if (absenceWasRecorded)
            await File.WriteAllBytesAsync(marker, new byte[] { 1 });
        File.SetLastWriteTimeUtc(marker, DateTime.UnixEpoch);

        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.True(File.Exists(marker));

        refExists = true;
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("[remote rejected] (pre-receive hook declined)", true)]
    [InlineData("[remote failure] (remote failed to report status)", false)]
    public async Task Repair_uses_the_persisted_publish_outcome_when_the_ref_is_absent(
        string pushStatus, bool answered)
    {
        Directory.CreateDirectory(_root);
        var deadlines = new RunnerGitDeadlines(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var probes = new PendingGitProbeCleanup(_root, "origin", "refs/heads/probe-", deadlines,
            (args, _, _) =>
            {
                if (args[0] == "ls-remote") return Task.FromResult(new ProcessResult(2, "", ""));
                var output = args.Contains("--porcelain") ? $"!\t{args[^1]}\t{pushStatus}\n" : "";
                return Task.FromResult(new ProcessResult(1, output, ""));
            });

        using (var publisher = probes.Track())
        {
            Assert.False((await probes.PublishAsync(publisher, "HEAD", CancellationToken.None)).Success);
        }

        var marker = Assert.Single(Directory.EnumerateFiles(_root, "*.pending", SearchOption.AllDirectories));
        Assert.Null(await probes.RepairAsync(CancellationToken.None));
        Assert.Equal(!answered, File.Exists(marker));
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
