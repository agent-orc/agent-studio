using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class GitWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agent-runner-git-" + Guid.NewGuid().ToString("N"));
    private readonly string _origin;
    private readonly string _workDir;

    public GitWorkspaceTests()
    {
        _origin = Path.Combine(_root, "origin.git");
        _workDir = Path.Combine(_root, "runner");
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Split_remote_verification_resolves_only_after_the_push_remote_has_the_retained_head()
    {
        PlatformGate.LinuxOnly("the push remote refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var pushRemote = Path.Combine(_root, "push.git");
        await GitAsync(_root, "clone", "--bare", _origin, pushRemote);
        var workspace = CreateWorkspace(sourceRunAttemptId: "run_split", fencingToken: 51, pushRemote: pushRemote);
        var receipts = new List<ResultPushReceipt>();
        workspace.ResultPushRecorded = receipt => { receipts.Add(receipt); return Task.CompletedTask; };
        await workspace.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(workspace.RepoPath, "work.txt", "finished work", "work");
        await FailPushesAsync(1, "remote: protected branch", origin: pushRemote);

        await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            workspace.TeardownAsync("Done", CancellationToken.None));
        var rejection = Assert.Single(receipts);
        Assert.NotNull(rejection.Refusal);
        Assert.NotEqual(rejection.Repository, rejection.Remote);
        Assert.Equal(ResultPushReceipt.RepositoryKey(pushRemote), rejection.Remote);

        await GitAsync(workspace.RepoPath, "push", _origin, $"HEAD:{rejection.Ref}");
        await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            workspace.SecureForHandoffAsync("Done", "run_split", CancellationToken.None));
        Assert.Single(receipts, receipt => receipt.Ref == rejection.Ref);
        Assert.True(Directory.Exists(workspace.RepoPath));

        await GitAsync(workspace.RepoPath, "push", pushRemote, $"HEAD:{rejection.Ref}");
        await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            workspace.SecureForHandoffAsync("Done", "run_split", CancellationToken.None));

        var verification = Assert.Single(receipts, receipt => receipt.Ref == rejection.Ref && receipt.Refusal is null);
        Assert.Equal(rejection.Repository, verification.Repository);
        Assert.Equal(rejection.Remote, verification.Remote);
        Assert.Equal(rejection.LocalSha, verification.LocalSha);
        Assert.Equal(ResultPushCustody.IntendedRefVerified, verification.Custody);
        Assert.True(Directory.Exists(workspace.RepoPath));
    }

    [Fact]
    public async Task Salvage_scans_staged_diff_and_next_claim_repairs_retained_worktree()
    {
        await SeedOriginAsync();
        var first = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 21);
        await first.PrepareAsync(CancellationToken.None);
        var fake = "key-" + new string('a', 32);
        await File.WriteAllTextAsync(Path.Combine(first.RepoPath, "fixture.cs"),
            $"var value = \"{fake}\";\n" + new string('x', 2_200_000));

        var error = await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            first.TeardownAsync("Done", "run_a", CancellationToken.None));
        Assert.Equal(new PushProtectionCause("Mailgun API Key", null, "fixture.cs", 1), error.PushProtection);
        Assert.True(Directory.Exists(first.RepoPath));
        Assert.False((await RunGitAsync(_origin, "show-ref", "--verify", "--quiet",
            "refs/heads/runner/runner-test/AGT-2147")).Success);

        var second = CreateWorkspace(sourceRunAttemptId: "run_b", fencingToken: 22);
        await second.PrepareAsync(CancellationToken.None);
        Assert.Equal(error.PushProtection, second.PushProtectionRecovery);
        Assert.Equal(fake, (await File.ReadAllTextAsync(Path.Combine(second.RepoPath, "fixture.cs"))).Split('"')[1]);

        await File.WriteAllTextAsync(Path.Combine(second.RepoPath, "fixture.cs"),
            "var value = \"key-\" + new string('a', 32);\n");
        var secured = await second.TeardownAsync("Done", "run_b", CancellationToken.None);
        Assert.True(secured.SecuredWork);
        Assert.False(Directory.Exists(second.RepoPath));
    }

    [Fact]
    public async Task Github_rejection_in_unpushed_commit_resumes_for_history_rewrite()
    {
        await SeedOriginAsync();
        var first = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 31);
        await first.PrepareAsync(CancellationToken.None);
        var fake = "key-" + new string('a', 32);
        await CommitFileAsync(first.RepoPath, "fixture.cs", $"var value = \"{fake}\";\n", "fixture");
        var commit = (await GitAsync(first.RepoPath, "rev-parse", "HEAD")).StdOut;
        var hook = Path.Combine(_origin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\ncat >&2 <<'EOF'\n" +
            "error: GH013: Repository rule violations\n" +
            "- GITHUB PUSH PROTECTION\n" +
            "Push cannot contain secrets\n" +
            "-- Mailgun API Key --\n" +
            $"- commit: {commit}\n" +
            "  path: fixture.cs:1\n" +
            "EOF\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var rejected = await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            first.TeardownAsync("Done", "run_a", CancellationToken.None));
        Assert.Equal(commit, rejected.PushProtection?.Commit);
        var second = CreateWorkspace(sourceRunAttemptId: "run_b", fencingToken: 32);
        await second.PrepareAsync(CancellationToken.None);
        Assert.Equal(commit, second.PushProtectionRecovery?.Commit);
        Assert.Equal(commit, (await GitAsync(second.RepoPath, "rev-parse", "HEAD")).StdOut);

        await File.WriteAllTextAsync(Path.Combine(second.RepoPath, "fixture.cs"),
            "var value = \"key-\" + new string('a', 32);\n");
        await GitAsync(second.RepoPath, "add", "fixture.cs");
        await GitAsync(second.RepoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--amend", "--no-edit");
        File.Delete(hook);
        var secured = await second.TeardownAsync("Done", "run_b", CancellationToken.None);
        Assert.True(secured.SecuredWork);
        Assert.DoesNotContain(fake,
            (await GitAsync(_origin, "show", $"refs/heads/{secured.Branch}:fixture.cs")).StdOut);
    }

    // 4 November 2026: GitHub intermittently failed pushes while accepting others.
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Transient_salvage_push_fails_twice_then_finishes_with_a_complete_result_ref()
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var timeline = new List<string>();
        var workspace = CreateWorkspace(logs.Add, sourceRunAttemptId: "run_a", fencingToken: 41,
            pushRecovery: new RepositoryPushRecovery((delay, _) =>
                {
                    delays.Add(delay);
                    return Task.CompletedTask;
                }));
        workspace.PushRefusalRecorded = timeline.Add;
        var receipts = new List<ResultPushReceipt>();
        workspace.ResultPushRecorded = receipt => { receipts.Add(receipt); return Task.CompletedTask; };
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "finished work");
        var attempts = await FailPushesAsync(2, "remote: Internal Server Error");

        var secured = await workspace.TeardownAsync("Done", "run_a", CancellationToken.None);

        Assert.True(secured.SecuredWork);
        Assert.NotNull(secured.ImmutableResultRef);
        Assert.Equal(4, int.Parse(await File.ReadAllTextAsync(attempts)));
        Assert.Equal(RepositoryPushRecoveryPolicy.Delays.Take(2), delays);
        Assert.Equal(2, logs.Count(line => line.StartsWith("worktree-push-refused ", StringComparison.Ordinal)));
        Assert.Equal(2, timeline.Count(line => line.Contains("worktree-push-refused", StringComparison.Ordinal)));
        Assert.Equal("finished work", (await GitAsync(_origin, "show", $"refs/heads/{secured.Branch}:work.txt")).StdOut);
        Assert.False(Directory.Exists(workspace.RepoPath));
        Assert.Equal(new[] { $"refs/heads/{secured.Branch}", secured.ImmutableResultRef },
            receipts.Select(receipt => receipt.Ref));
        Assert.All(receipts, receipt =>
        {
            Assert.Null(receipt.Refusal);
            Assert.Equal(ResultPushCustody.IntendedRefVerified, receipt.Custody);
            Assert.Equal(secured.ResultSha, receipt.LocalSha);
        });
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Transient_salvage_push_exhausts_retries_and_retains_the_worktree()
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var delays = new List<TimeSpan>();
        var first = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 51,
            pushRecovery: new RepositoryPushRecovery((delay, _) =>
                {
                    delays.Add(delay);
                    return Task.CompletedTask;
                }));
        var receipts = new List<ResultPushReceipt>();
        first.ResultPushRecorded = receipt => { receipts.Add(receipt); return Task.CompletedTask; };
        await first.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(first.RepoPath, "work.txt"), "finished work");
        var attempts = await FailPushesAsync(int.MaxValue, "remote: fatal error in commit_refs");

        var refused = await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            first.TeardownAsync("Done", "run_a", CancellationToken.None));

        Assert.Null(refused.PushProtection);
        Assert.Contains("failed after 5 push attempts", refused.InnerException?.Message);
        Assert.Equal(RepositoryPushRecoveryPolicy.Delays, delays);
        Assert.Equal(5, int.Parse(await File.ReadAllTextAsync(attempts)));
        Assert.True(Directory.Exists(first.RepoPath));
        var retainedHead = (await GitAsync(first.RepoPath, "rev-parse", "HEAD")).StdOut;

        var receipt = Assert.Single(receipts);
        Assert.Equal("run_a", receipt.AttemptId);
        Assert.Equal($"refs/heads/{refused.Branch}", receipt.Ref);
        Assert.Equal(retainedHead, receipt.LocalSha);
        Assert.Equal(ResultPushRefusal.TransientRetriesExhausted, receipt.Refusal);
        Assert.Equal(ResultPushCustody.LocalWorktreeRetained, receipt.Custody);
        Assert.Equal(4, receipt.Retries);

        // The credential is repaired; the card's next round needs no manual step.
        File.Delete(Path.Combine(_origin, "hooks", "pre-receive"));
        var logs = new List<string>();
        var second = CreateWorkspace(logs.Add, sourceRunAttemptId: "run_b", fencingToken: 52);
        await second.PrepareAsync(CancellationToken.None);

        Assert.Contains(logs, line => line.StartsWith("worktree-retained-resumed ", StringComparison.Ordinal));
        Assert.Equal(retainedHead, (await GitAsync(second.RepoPath, "rev-parse", "HEAD")).StdOut);
        var secured = await second.TeardownAsync("Done", "run_b", CancellationToken.None);
        Assert.True(secured.SecuredWork);
        Assert.Contains("/run_b/fence-52/", secured.Branch, StringComparison.Ordinal);
        Assert.Equal("finished work", (await GitAsync(_origin, "show", $"refs/heads/{secured.Branch}:work.txt")).StdOut);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Legacy_teardown_retains_worktree_when_a_terminal_result_receipt_cannot_be_preserved()
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var workspace = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 51);
        workspace.ResultPushRecorded = receipt => receipt.Refusal is null
            ? Task.CompletedTask
            : Task.FromException(new ResultPushReceiptPersistenceException(receipt, new IOException("Outbox unavailable.")));
        await workspace.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(workspace.RepoPath, "work.txt", "finished work", "work");
        await FailPushesAsync(int.MaxValue, "remote: rejected", resultsOnly: true);

        var refused = await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            workspace.TeardownAsync("Done", "run_a", CancellationToken.None));

        var pending = Assert.IsType<ResultPushReceiptPersistenceException>(refused.InnerException).Receipt;
        Assert.Equal(ResultPushCustody.RemoteSalvageVerified, pending.Custody);
        Assert.Equal(ResultPushRefusal.TransientRetriesExhausted, pending.Refusal);
        Assert.Equal(RepositoryPushRecoveryPolicy.Delays.Count, pending.Retries);
        Assert.True(workspace.HasUnretainedResultPushReceipt);
        Assert.True(Directory.Exists(workspace.RepoPath));
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Permission_failure_is_not_retried()
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var delays = new List<TimeSpan>();
        var workspace = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 53,
            pushRecovery: new RepositoryPushRecovery((delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            }));
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "finished work");
        var attempts = await FailPushesAsync(int.MaxValue, "remote: Write access to repository not granted.");

        await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            workspace.TeardownAsync("Done", "run_a", CancellationToken.None));

        Assert.Empty(delays);
        Assert.Equal(1, int.Parse(await File.ReadAllTextAsync(attempts)));
        Assert.True(Directory.Exists(workspace.RepoPath));
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Transient_result_ref_push_fails_twice_then_completes_the_envelope()
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var delays = new List<TimeSpan>();
        var workspace = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 54,
            pushRecovery: new RepositoryPushRecovery((delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            }));
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "finished work");
        var attempts = await FailPushesAsync(2, "remote: Internal Server Error", resultsOnly: true);

        var secured = await workspace.TeardownAsync("Done", "run_a", CancellationToken.None);

        Assert.NotNull(secured.ImmutableResultRef);
        Assert.Equal(3, int.Parse(await File.ReadAllTextAsync(attempts)));
        Assert.Equal(RepositoryPushRecoveryPolicy.Delays.Take(2), delays);
        Assert.True((await GitAsync(_origin, "show-ref", "--verify", "--quiet", secured.ImmutableResultRef!)).Success);
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Exhausted_result_ref_push_retains_the_worktree_and_names_the_attempts()
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var delays = new List<TimeSpan>();
        var workspace = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 55,
            pushRecovery: new RepositoryPushRecovery((delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            }));
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "finished work");
        var attempts = await FailPushesAsync(int.MaxValue, "remote: Internal Server Error", resultsOnly: true);

        var refused = await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            workspace.TeardownAsync("Done", "run_a", CancellationToken.None));

        var reason = RemoteTaskRunner.BuildUnsecuredWorktreeReason(refused);
        Assert.Contains("failed after 5 push attempts", reason);
        Assert.Contains("Internal Server Error", reason);
        Assert.Equal(5, int.Parse(await File.ReadAllTextAsync(attempts)));
        Assert.Equal(RepositoryPushRecoveryPolicy.Delays, delays);
        Assert.True(Directory.Exists(workspace.RepoPath));
    }

    [SkippableTheory]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, int.MaxValue)]
    [InlineData(true, int.MaxValue)]
    public async Task Remote_refusals_wait_with_the_worktree_retained_and_log_each_attempt(
        bool resultsOnly, int failureCount)
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var workspace = CreateWorkspace(logs.Add, sourceRunAttemptId: "run_a", fencingToken: 56,
            pushRecovery: new RepositoryPushRecovery((delay, _) =>
            {
                Assert.True(Directory.Exists(Path.Combine(_workDir, "worktrees", "AGT-2147")));
                delays.Add(delay);
                return Task.CompletedTask;
            }));
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "finished work");
        var secret = Guid.NewGuid().ToString("N");
        var attempts = await FailPushesAsync(failureCount,
            $"Create a pull request by visiting https://user:{secret}@example.invalid/repo\n" +
            $"Remote diagnostic line two. https://{secret}@example.invalid/repo",
            resultsOnly);

        if (failureCount == 1)
        {
            var secured = await workspace.SecureForHandoffAsync("Done", "run_a", CancellationToken.None);
            Assert.NotNull(secured.ImmutableResultRef);
            Assert.Equal(secured.ResultSha, (await GitAsync(_origin, "rev-parse", secured.ImmutableResultRef!)).StdOut);
            Assert.Equal(RepositoryPushRecoveryPolicy.Delays.Take(1), delays);
            Assert.Equal(resultsOnly ? "2" : "3", (await File.ReadAllTextAsync(attempts)).Trim());
        }
        else
        {
            var error = await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
                workspace.SecureForHandoffAsync("Done", "run_a", CancellationToken.None));
            var reason = RemoteTaskRunner.BuildUnsecuredWorktreeReason(error);
            Assert.Contains("failed after 5 push attempts", reason);
            Assert.Contains("Remote diagnostic line two.", reason);
            Assert.DoesNotContain(secret, reason);
            Assert.Equal(RepositoryPushRecoveryPolicy.Delays, delays);
            Assert.Equal("5", (await File.ReadAllTextAsync(attempts)).Trim());
        }

        var refusals = logs.Where(line => line.StartsWith("worktree-push-refused ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(failureCount == 1 ? 1 : 5, refusals.Length);
        Assert.All(refusals, line =>
        {
            Assert.Contains("Create a pull request", line);
            Assert.Contains("Remote diagnostic line two.", line);
            Assert.Contains("[remote rejected]", line);
            Assert.DoesNotContain(secret, line);
        });
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Result_ref_that_landed_despite_a_refusal_is_verified_without_another_push()
    {
        PlatformGate.LinuxOnly("the fake remote uses executable POSIX hooks");
        await SeedOriginAsync();
        var workspace = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 57);
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "finished work");
        var count = Path.Combine(_root, "client-pushes");
        var prePush = Path.Combine(workspace.SharedRepoPath, ".git", "hooks", "pre-push");
        var preReceive = Path.Combine(_origin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(prePush, $"#!/bin/sh\necho push >> '{count}'\n");
        await File.WriteAllTextAsync(preReceive,
            """
            #!/bin/sh
            read old new ref
            case "$ref" in
                refs/heads/agent-studio/results/*)
                    # The preceding salvage push has already uploaded this commit.
                    unset GIT_QUARANTINE_PATH GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES
                    git update-ref "$ref" "$new" "$old" || exit 2
                    echo "Ref stored before the error response" >&2
                    exit 1 ;;
            esac
            """);
        foreach (var hook in new[] { prePush, preReceive })
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var secured = await workspace.SecureForHandoffAsync("Done", "run_a", CancellationToken.None);

        Assert.NotNull(secured.ImmutableResultRef);
        Assert.Equal(secured.ResultSha, (await GitAsync(_origin, "rev-parse", secured.ImmutableResultRef!)).StdOut);
        Assert.Equal(new[] { "push", "push" }, await File.ReadAllLinesAsync(count));
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task A_retained_worktree_that_changed_since_it_was_retained_is_secured_instead_of_resumed()
    {
        PlatformGate.LinuxOnly("the origin refuses through an executable POSIX pre-receive hook");
        await SeedOriginAsync();
        var flag = Path.Combine(_root, "read-token");
        var first = CreateWorkspace(sourceRunAttemptId: "run_a", fencingToken: 61);
        await first.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(first.RepoPath, "work.txt"), "finished work");
        await RefusePushesWhileAsync(flag);
        await Assert.ThrowsAsync<WorktreeSalvageException>(() =>
            first.TeardownAsync("Done", "run_a", CancellationToken.None));
        File.Delete(flag);
        await CommitFileAsync(first.RepoPath, "later.txt", "edited by hand\n", "later edit");

        var logs = new List<string>();
        var second = CreateWorkspace(logs.Add, sourceRunAttemptId: "run_b", fencingToken: 62);
        await second.PrepareAsync(CancellationToken.None);

        Assert.DoesNotContain(logs, line => line.StartsWith("worktree-retained-resumed ", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(second.RepoPath, "work.txt")));
        var quarantined = await GitAsync(_origin, "for-each-ref", "--format=%(refname)", "refs/heads/agent-studio/quarantine/");
        Assert.NotEmpty(quarantined.StdOut);
    }

    [Fact]
    public async Task New_project_clone_sets_fetch_and_push_urls_from_registry()
    {
        await SeedOriginAsync();
        var logs = new List<string>();
        var workspace = CreateProjectWorkspace(_origin, logs.Add);

        await workspace.PrepareAsync(CancellationToken.None);

        Assert.Equal("refs/heads/main", workspace.IntegrationBranchRef);
        Assert.True(File.Exists(workspace.WorktreeLeasePath));
        Assert.Equal("main", (await GitAsync(workspace.SharedRepoPath, "branch", "--show-current")).StdOut);
        Assert.Equal(string.Empty, (await GitAsync(workspace.SharedRepoPath, "status", "--porcelain")).StdOut);
        Assert.Equal(_origin,
            (await GitAsync(workspace.SharedRepoPath, "remote", "get-url", "origin")).StdOut);
        Assert.Equal(_origin,
            (await GitAsync(workspace.SharedRepoPath, "remote", "get-url", "--push", "origin")).StdOut);
        Assert.Equal(_origin,
            (await GitAsync(workspace.SharedRepoPath, "config", "--get-all", "remote.origin.pushurl")).StdOut);
        Assert.Contains(logs, line => line ==
            $"git-remote-configured projectId=PROJ-016 source=project-registry " +
            $"fetchUrl={_origin} pushUrl={_origin}");

        await workspace.TeardownAsync("Done", CancellationToken.None);
        Assert.False(File.Exists(workspace.WorktreeLeasePath));
    }

    [Fact]
    public async Task Missing_git_metadata_is_quarantined_and_next_preparation_succeeds()
    {
        await SeedOriginAsync();
        var first = CreateWorkspace();
        await first.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(first.RepoPath, "container-output.txt"), "keep for inspection");
        File.Delete(Path.Combine(first.RepoPath, ".git"));
        var logs = new List<string>();

        var replacement = CreateWorkspace(logs.Add);
        await replacement.PrepareAsync(CancellationToken.None);

        var quarantineRoot = Path.Combine(_workDir, ".runner-state", "quarantine", "AGT-2147");
        var retained = Assert.Single(Directory.GetDirectories(quarantineRoot));
        Assert.Equal("keep for inspection", await File.ReadAllTextAsync(Path.Combine(retained, "container-output.txt")));
        Assert.True(File.Exists(Path.Combine(replacement.RepoPath, ".git")));
        Assert.Contains(logs, line => line.Contains("worktree-metadata-missing quarantined", StringComparison.Ordinal)
            && line.Contains("salvageRefs=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Existing_project_clone_repairs_wrong_push_url_from_registry()
    {
        await SeedOriginAsync();
        var first = CreateProjectWorkspace(_origin);
        await first.PrepareAsync(CancellationToken.None);
        await first.TeardownAsync("Done", CancellationToken.None);
        await GitAsync(first.SharedRepoPath, "config", "--replace-all", "remote.origin.url",
            "https://github.com/agent-orc/stale-fetch.git");
        await GitAsync(first.SharedRepoPath, "config", "--add", "remote.origin.url",
            "https://github.com/agent-orc/another-stale-fetch.git");
        await GitAsync(first.SharedRepoPath, "config", "--replace-all", "remote.origin.pushurl",
            "git@github.com-agentstudio:agent-orc/agent-studio.git");
        await GitAsync(first.SharedRepoPath, "config", "--add", "remote.origin.pushurl",
            "https://github.com/agent-orc/another-fallback.git");

        var refreshed = CreateProjectWorkspace(_origin);
        await refreshed.PrepareAsync(CancellationToken.None);

        Assert.Equal(_origin,
            (await GitAsync(refreshed.SharedRepoPath, "remote", "get-url", "origin")).StdOut);
        Assert.Equal(_origin,
            (await GitAsync(refreshed.SharedRepoPath, "config", "--get-all", "remote.origin.url")).StdOut);
        Assert.Equal(_origin,
            (await GitAsync(refreshed.SharedRepoPath, "remote", "get-url", "--push", "origin")).StdOut);
        Assert.Equal(_origin,
            (await GitAsync(refreshed.SharedRepoPath, "config", "--get-all", "remote.origin.pushurl")).StdOut);
    }

    [Fact]
    public async Task Project_without_registry_url_creates_no_clone_and_reports_not_remote_capable()
    {
        var workspace = CreateProjectWorkspace(repositoryUrl: null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => workspace.PrepareAsync(CancellationToken.None));

        Assert.Contains("not remote-capable", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("registry has no repository URL", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(workspace.ProjectCachePath));
        Assert.False(Directory.Exists(workspace.SharedRepoPath));
    }

    [Fact]
    public async Task Project_claim_without_id_still_never_inherits_host_fallback()
    {
        var workspace = new GitWorkspace(new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = _origin,
            GitPushRemote = "git@github.com-agentstudio:agent-orc/agent-studio.git",
            WorkDir = _workDir,
            BaseBranch = "main",
            ClaudeCliBin = "test",
        }, "QS-31", _ => { }, isProjectClone: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => workspace.PrepareAsync(CancellationToken.None));

        Assert.Contains("not remote-capable", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(workspace.ProjectCachePath));
    }

    [Fact]
    public async Task Project_preflight_creates_shared_clone_verifies_urls_and_proves_push()
    {
        await SeedOriginAsync();
        var result = await GitWorkspace.PreflightProjectAsync(
            PreflightOptions(), "PROJ-042", _origin, "main", _ => { }, CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal(_origin, result.FetchUrl);
        Assert.Equal(_origin, result.PushUrl);
        var repo = Path.Combine(_workDir, "PROJ-042", "repo");
        Assert.True(Directory.Exists(Path.Combine(repo, ".git")));
        Assert.Equal(_origin, (await GitAsync(repo, "remote", "get-url", "origin")).StdOut);
        Assert.Equal(_origin, (await GitAsync(repo, "remote", "get-url", "--push", "origin")).StdOut);
        var probeRefs = await GitAsync(_origin, "for-each-ref", "--format=%(refname)",
            "refs/heads/runner/runner-test/delivery-preflight-*");
        Assert.Empty(probeRefs.StdOut);
    }

    [Fact]
    public async Task Project_preflight_clears_stale_commit_graph_lock()
    {
        await SeedOriginAsync();
        var first = await GitWorkspace.PreflightProjectAsync(
            PreflightOptions(), "PROJ-042", _origin, "main", _ => { }, CancellationToken.None);
        Assert.True(first.Succeeded, first.Detail);
        await GitAsync(Path.Combine(_workDir, "PROJ-042", "repo"), "config", "fetch.writeCommitGraph", "true");
        var lockPath = Path.Combine(_workDir, "PROJ-042", "repo", ".git", "objects", "info",
            "commit-graphs", "commit-graph-chain.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        File.WriteAllBytes(lockPath, []);
        File.SetLastWriteTimeUtc(lockPath, File.GetLastWriteTimeUtc(lockPath).AddMinutes(-5));

        var logs = new List<string>();
        var second = await GitWorkspace.PreflightProjectAsync(
            PreflightOptions(), "PROJ-042", _origin, "main", logs.Add, CancellationToken.None);

        Assert.True(second.Succeeded, second.Detail);
        Assert.False(File.Exists(lockPath), string.Join(" | ", logs));
    }

    // AGT-2985: on a fresh host the delivery preflight creates the shared clone
    // before the first claim. A `--no-checkout` clone left an empty index there,
    // so the first preparation saw every tracked file as a staged deletion and
    // refused the "stable checkout with local changes" three times in a row.
    [Fact]
    public async Task Project_preflight_clone_is_a_stable_checkout_the_first_claim_can_prepare()
    {
        await SeedOriginAsync();
        // A hosted repository's HEAD names its default branch; without it a
        // clone checks nothing out either way and the defect stays hidden.
        await GitAsync(_origin, "symbolic-ref", "HEAD", "refs/heads/main");
        var preflight = await GitWorkspace.PreflightProjectAsync(
            PreflightOptions(), "PROJ-016", _origin, "main", _ => { }, CancellationToken.None);
        Assert.True(preflight.Succeeded, preflight.Detail);

        var workspace = CreateProjectWorkspace(_origin);
        Assert.Equal(string.Empty, (await GitAsync(workspace.SharedRepoPath, "status", "--porcelain")).StdOut);
        await workspace.PrepareAsync(CancellationToken.None);

        Assert.Equal("main", (await GitAsync(workspace.SharedRepoPath, "branch", "--show-current")).StdOut);
        Assert.Equal(string.Empty, (await GitAsync(workspace.SharedRepoPath, "status", "--porcelain")).StdOut);
        await workspace.TeardownAsync("Done", CancellationToken.None);
    }

    [Fact]
    public async Task Project_preflight_fails_when_registered_clone_cannot_be_created()
    {
        var missing = Path.Combine(_root, "no-access", "origin.git");
        var result = await GitWorkspace.PreflightProjectAsync(
            PreflightOptions(), "PROJ-042", missing, "main", _ => { }, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("clone failed", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_workDir, "PROJ-042", "repo", ".git")));
    }

    // Linux-only 02.08. (AGT-2472): the rejection is produced by an executable
    // POSIX pre-receive hook; Windows has no executable bit for git to honour.
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Project_preflight_fails_when_origin_rejects_the_write_probe()
    {
        PlatformGate.LinuxOnly("the origin rejects through an executable POSIX pre-receive hook");

        await SeedOriginAsync();
        var hook = Path.Combine(_origin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook, """
            #!/bin/sh
            echo "permission denied by test origin" >&2
            exit 1
            """);
        File.SetUnixFileMode(hook,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = await GitWorkspace.PreflightProjectAsync(
            PreflightOptions(), "PROJ-042", _origin, "main", _ => { }, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("write probe failed", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("permission denied", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Project_preflight_fails_when_the_delivery_target_branch_does_not_exist()
    {
        await SeedOriginAsync();

        var result = await GitWorkspace.PreflightProjectAsync(
            PreflightOptions(), "PROJ-042", _origin, "develop", _ => { }, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("target branch 'develop' does not exist", result.Detail, StringComparison.OrdinalIgnoreCase);
        var probeRefs = await GitAsync(_origin, "for-each-ref", "--format=%(refname)",
            "refs/heads/runner/runner-test/delivery-preflight-*");
        Assert.Empty(probeRefs.StdOut);
    }

    [Fact]
    public async Task Teardown_commits_and_pushes_uncommitted_changes_before_removal()
    {
        await SeedOriginAsync();
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(CancellationToken.None);
        var authoritativeMain = (await GitAsync(
            _origin, "rev-parse", "refs/heads/main")).StdOut;
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "valuable work");

        var result = await workspace.TeardownAsync("Unknown", CancellationToken.None);

        Assert.True(result.SecuredWork);
        Assert.Equal("runner/runner-test/AGT-2147", result.Branch);
        Assert.Equal(authoritativeMain, (await GitAsync(
            _origin, "rev-parse", "refs/heads/main")).StdOut);
        Assert.False(Directory.Exists(workspace.RepoPath));
        Assert.Equal("valuable work", (await GitAsync(_origin,
            "show", $"refs/heads/{result.Branch}:work.txt")).StdOut);
        Assert.Equal("AGT-2147: salvaged work (outcome Unknown)",
            (await GitAsync(_origin, "log", "-1", "--format=%s", $"refs/heads/{result.Branch}")).StdOut);
        var message = (await GitAsync(_origin, "log", "-1", "--format=%B", $"refs/heads/{result.Branch}")).StdOut;
        Assert.Contains("Runner committed changes the agent left uncommitted (outcome Unknown).", message);
        Assert.Contains("Agent-Studio-Task: AGT-2147", message);
        Assert.Contains("Agent-Studio-Run: unknown", message);
        Assert.Contains("Agent-Studio-Salvage: teardown", message);
        Assert.Contains("Agent-Studio-Outcome: Unknown", message);
    }

    [Fact]
    public async Task Teardown_commit_uses_claimed_title_and_attempt_in_git_message()
    {
        await SeedOriginAsync();
        var workspace = CreateWorkspace(
            sourceRunAttemptId: "run_title", fencingToken: 7,
            taskTitle: "Make teardown commits explain the card they deliver");
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "work");

        var result = await workspace.TeardownAsync("Done", "run_title", CancellationToken.None);
        var message = (await GitAsync(_origin, "log", "-1", "--format=%B",
            $"refs/heads/{result.Branch}")).StdOut;

        Assert.StartsWith("AGT-2147: Make teardown commits explain the card they deliver\n", message);
        Assert.Contains("Runner committed changes the agent left uncommitted (outcome Done).", message);
        Assert.Contains("Agent-Studio-Task: AGT-2147\n", message);
        Assert.Contains("Agent-Studio-Run: run_title\n", message);
        Assert.Contains("Agent-Studio-Salvage: teardown\n", message);
        Assert.Contains("Agent-Studio-Outcome: Done", message);
    }

    [Fact]
    public void Salvage_commit_subject_cuts_at_word_boundary()
    {
        var workspace = CreateWorkspace(taskTitle:
            "Make every runner salvage commit describe the card clearly while retaining its provenance");
        var subject = workspace.SalvageCommitMessage("Done", "run_title").Split('\n')[0];

        Assert.True(subject.Length <= 72);
        Assert.EndsWith("clearly", subject);
        Assert.DoesNotContain("retain", subject);
    }

    /// <summary>
    /// AGT-3717: the server rejects a delivery range whose commit subject names
    /// another card. Playthrough slices and follow-up cards name keys in their
    /// title, so the subject drops them and the body keeps the full title.
    /// </summary>
    [Theory]
    [InlineData("CP-9 · Guided playthrough slice", "AGT-2147: Guided playthrough slice")]
    [InlineData("Follow-up: review findings in AGT-3591", "AGT-2147: Follow-up: review findings in")]
    [InlineData("Fix the badge (MAG-1) and np-10 layout", "AGT-2147: Fix the badge and layout")]
    [InlineData("AGT-2147 · Own key in the title", "AGT-2147: Own key in the title")]
    [InlineData("SU-4", "AGT-2147: salvaged work (outcome Done)")]
    public void Salvage_commit_subject_names_no_other_task_key(string title, string expected)
    {
        var workspace = CreateWorkspace(taskTitle: title);
        var message = workspace.SalvageCommitMessage("Done", "run_title");
        var subject = message.Split('\n')[0];

        Assert.Equal(expected, subject);
        Assert.Equal(["AGT-2147"], System.Text.RegularExpressions.Regex.Matches(subject,
                @"\b[A-Z][A-Z0-9]{1,15}-\d+\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Select(match => match.Value));
        Assert.Contains($"\n\nCard: {title}\n\n", message);
        Assert.Contains("Agent-Studio-Task: AGT-2147\n", message);
        Assert.Contains("Agent-Studio-Salvage: teardown\n", message);
    }

    [Fact]
    public async Task Teardown_preserves_root_status_as_card_artifact_without_committing_it()
    {
        await SeedOriginAsync(legacyReports: true);
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "status.md"), "card result\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "feature.txt"), "feature\n");

        var result = await workspace.TeardownAsync("Done", CancellationToken.None);

        Assert.True(result.SecuredWork);
        Assert.Equal("card result\n", await File.ReadAllTextAsync(
            Path.Combine(_workDir, "tasks", "AGT-2147", "results", "legacy-repository-status.md")));
        Assert.Equal("feature", (await GitAsync(_origin,
            "show", $"refs/heads/{result.Branch}:feature.txt")).StdOut);
        var report = await RunGitAsync(_origin, "show", $"refs/heads/{result.Branch}:status.md");
        Assert.False(report.Success);
    }

    [Fact]
    public async Task Teardown_limits_and_replaces_the_legacy_report_artifact()
    {
        await SeedOriginAsync(legacyReports: true);
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(CancellationToken.None);
        var report = Path.Combine(workspace.RepoPath, "status.md");
        var artifact = Path.Combine(_workDir, "tasks", "AGT-2147", "results",
            "legacy-repository-status.md");
        await File.WriteAllTextAsync(report, "first entry\n" + new string('é', 10_000) + "first tail");
        await workspace.CaptureLegacyRepositoryReportsAsync(CancellationToken.None);
        Assert.True(new FileInfo(artifact).Length <= 16 * 1024);
        Assert.EndsWith("first tail", await File.ReadAllTextAsync(artifact));
        Assert.StartsWith("first entry\n", await File.ReadAllTextAsync(artifact));

        await File.WriteAllTextAsync(report, "second round\n");
        await workspace.CaptureLegacyRepositoryReportsAsync(CancellationToken.None);
        Assert.Equal("second round\n", await File.ReadAllTextAsync(artifact));
    }

    [Fact]
    public async Task Teardown_keeps_root_status_as_content_without_project_opt_in()
    {
        await SeedOriginAsync();
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "status.md"), "product content\n");

        var result = await workspace.TeardownAsync("Done", CancellationToken.None);

        Assert.Equal("product content", (await GitAsync(_origin,
            "show", $"refs/heads/{result.Branch}:status.md")).StdOut);
        Assert.False(File.Exists(Path.Combine(_workDir, "tasks", "AGT-2147", "results",
            "legacy-repository-status.md")));
    }

    [Theory]
    [InlineData("runner/runner-test/AGT-2147", true)]
    [InlineData("runner/runner-test/AGT-2147-collision-local-remote", true)]
    [InlineData("main", false)]
    [InlineData("develop", false)]
    [InlineData("refs/heads/main", false)]
    [InlineData("runner/runner-test/AGT-9999", false)]
    public void Salvage_target_policy_allows_only_the_card_branch_and_its_collision_refs(
        string targetBranch,
        bool expected)
    {
        Assert.Equal(
            expected,
            GitWorkspace.IsCardScopedSalvageTarget(
                "runner/runner-test/AGT-2147",
                targetBranch));
    }

    [Fact]
    public async Task Teardown_pushes_an_unpushed_local_commit_before_removal()
    {
        await SeedOriginAsync();
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "committed.txt"), "local commit");
        await GitAsync(workspace.RepoPath, "add", "--all");
        await GitAsync(workspace.RepoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "local work");
        var localHead = (await GitAsync(workspace.RepoPath, "rev-parse", "HEAD")).StdOut;

        var result = await workspace.TeardownAsync("Done", CancellationToken.None);

        Assert.True(result.SecuredWork);
        Assert.False(Directory.Exists(workspace.RepoPath));
        Assert.Equal(localHead,
            (await GitAsync(_origin, "rev-parse", $"refs/heads/{result.Branch}")).StdOut);
    }

    [Fact]
    public async Task Teardown_removes_a_clean_worktree_without_creating_a_salvage_branch()
    {
        await SeedOriginAsync();
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(CancellationToken.None);

        var result = await workspace.TeardownAsync("Done", CancellationToken.None);

        Assert.False(result.SecuredWork);
        Assert.False(string.IsNullOrWhiteSpace(result.ResultSha));
        Assert.Equal((await GitAsync(_origin, "rev-parse", "refs/heads/main")).StdOut, result.ResultSha);
        Assert.False(Directory.Exists(workspace.RepoPath));
        var branch = await RunGitAsync(_origin, "show-ref", "--verify", "--quiet",
            "refs/heads/runner/runner-test/AGT-2147");
        Assert.False(branch.Success);
    }

    // Linux-only 02.08. (AGT-2472): WorktreeProcessReaper finds the offending
    // processes through /proc/<pid>/cwd and is a no-op elsewhere.
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Teardown_kills_processes_with_cwd_in_worktree_before_removal()
    {
        PlatformGate.LinuxOnly("the worktree process reaper scans /proc/<pid>/cwd");

        await SeedOriginAsync();
        var logs = new List<string>();
        var workspace = CreateWorkspace(logs.Add);
        await workspace.PrepareAsync(CancellationToken.None);
        var processTask = ProcessRunner.RunAsync(
            "/bin/sh",
            ["-c", "sleep 300 & wait"],
            workingDirectory: workspace.RepoPath);
        for (var attempt = 0;
             attempt < 100 && WorktreeProcessReaper.FindByCwd(workspace.RepoPath).Count == 0;
             attempt++)
            await Task.Delay(20);
        Assert.NotEmpty(WorktreeProcessReaper.FindByCwd(workspace.RepoPath));

        await workspace.TeardownAsync("Done", CancellationToken.None);
        var process = await processTask;

        Assert.NotEqual(0, process.ExitCode);
        Assert.False(Directory.Exists(workspace.RepoPath));
        var reapStart = logs.FindIndex(line => line.Contains("worktree-process-reap-started", StringComparison.Ordinal));
        var teardownDone = logs.FindIndex(line => line.Contains("worktree-teardown-completed", StringComparison.Ordinal));
        Assert.True(reapStart >= 0 && teardownDone > reapStart);
    }

    [Fact]
    public async Task Teardown_keeps_the_worktree_when_the_salvage_push_fails()
    {
        await SeedOriginAsync();
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt"), "must survive");
        var offlineOrigin = _origin + ".offline";
        Directory.Move(_origin, offlineOrigin);

        var error = await Assert.ThrowsAsync<WorktreeSalvageException>(
            () => workspace.TeardownAsync("Unknown", CancellationToken.None));

        Assert.Equal(workspace.RepoPath, error.WorktreePath);
        Assert.True(Directory.Exists(workspace.RepoPath));
        Assert.Equal("must survive", await File.ReadAllTextAsync(Path.Combine(workspace.RepoPath, "work.txt")));
        Directory.Move(offlineOrigin, _origin);
    }

    [Fact]
    public async Task Teardown_rejects_push_to_wrong_repo_and_keeps_recovery_state()
    {
        await SeedOriginAsync();
        var wrongOrigin = Path.Combine(_root, "wrong-origin.git");
        await RunGitAsync(_root, "init", "--bare", wrongOrigin);
        var workspace = CreateProjectWorkspace(_origin);
        await workspace.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(workspace.RepoPath, "result.txt", "wrong destination", "valuable result");
        var localHead = (await GitAsync(workspace.RepoPath, "rev-parse", "HEAD")).StdOut;
        await GitAsync(workspace.SharedRepoPath, "config", "--replace-all", "remote.origin.pushurl", wrongOrigin);

        var error = await Assert.ThrowsAsync<WorktreeSalvageException>(
            () => workspace.TeardownAsync("Unknown", CancellationToken.None));

        Assert.Equal(workspace.RepoPath, error.WorktreePath);
        Assert.Equal("runner/runner-test/QS-30", error.Branch);
        Assert.Equal(localHead, error.LocalCommitSha);
        Assert.Contains(
            "registered project repository",
            error.InnerException?.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(workspace.RepoPath));
        Assert.Equal(localHead, (await GitAsync(wrongOrigin, "rev-parse", $"refs/heads/{error.Branch}")).StdOut);
        var expectedRepoRef = await RunGitAsync(
            _origin, "show-ref", "--verify", "--quiet", $"refs/heads/{error.Branch}");
        Assert.False(expectedRepoRef.Success);
    }

    [Fact]
    public async Task Correct_push_with_missing_sentinel_is_reported_as_an_incident()
    {
        await SeedOriginAsync();
        var workspace = CreateProjectWorkspace(_origin);
        await workspace.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(workspace.RepoPath, "result.txt", "correct destination", "valuable result");
        var localHead = (await GitAsync(workspace.RepoPath, "rev-parse", "HEAD")).StdOut;

        var result = await workspace.TeardownAsync("Unknown", CancellationToken.None);

        Assert.Equal(
            new RemoteDeliveryProof(
                _origin,
                "refs/heads/runner/runner-test/QS-30",
                localHead),
            result.DeliveryProof);
        var incident = RemoteTaskRunner.MissingSentinelIncidentFor(
            new RunOutcome(RunOutcomeKind.Unknown, "terminal sentinel missing"),
            ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
                "run-test",
                ExecutionAttemptKind.Coding,
                FinalAssistantOutput: "Committed the requested work.",
                ExitCode: 0)),
            result,
            workspace.BaseSha,
            "runner-test");
        Assert.NotNull(incident);
        Assert.Contains(localHead, incident!.Reason);
        Assert.Contains($"refs/heads/runner/runner-test/QS-30@{localHead}", incident.GateItem);
        Assert.Contains(MissingSentinelIncidentPolicy.GateKey, incident.GateItem);
    }

    [Fact]
    public async Task Durable_handoff_keeps_worktree_until_matching_ack_and_publishes_immutable_ref()
    {
        await SeedOriginAsync();
        const string runId = "run_test";
        const long fence = 17;
        var workspace = CreateWorkspace(sourceRunAttemptId: runId, fencingToken: fence);
        await workspace.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(workspace.RepoPath, "result.txt", "durable", "durable result");

        var secured = await workspace.SecureForHandoffAsync(
            "Done", runId, CancellationToken.None);

        Assert.True(Directory.Exists(workspace.RepoPath));
        Assert.Equal(
            FencedGitRefs.ImmutableResult(runId, fence, secured.ResultSha!),
            secured.ImmutableResultRef);
        Assert.Equal(
            secured.ResultSha,
            (await GitAsync(_origin, "rev-parse", secured.ImmutableResultRef!)).StdOut);
        var expectedDigest = new string('a', 64);
        var wrongAck = new ResultHandoffAck(
            runId,
            5,
            new string('b', 64),
            "acknowledged",
            DateTime.UtcNow,
            DateTime.UtcNow.AddDays(30),
            false);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workspace.TeardownAfterHandoffAsync(
                secured, wrongAck, runId, expectedDigest, CancellationToken.None));
        Assert.True(Directory.Exists(workspace.RepoPath));

        await workspace.TeardownAfterHandoffAsync(
            secured,
            wrongAck with { EnvelopeDigest = expectedDigest },
            runId,
            expectedDigest,
            CancellationToken.None);

        Assert.False(Directory.Exists(workspace.RepoPath));
    }

    [Fact]
    public async Task Durable_handoff_cleans_preserved_report_edits_before_teardown()
    {
        await SeedOriginAsync(legacyReports: true, trackedReport: true);
        const string runId = "run_dirty_report";
        var workspace = CreateWorkspace(sourceRunAttemptId: runId, fencingToken: 19);
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "status.md"), "card result\n");
        Directory.CreateDirectory(Path.Combine(workspace.RepoPath, "results"));
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "results", "status.md"), "extra report\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "feature.txt"), "feature\n");
        await GitAsync(workspace.RepoPath, "add", "status.md");

        var secured = await workspace.SecureForHandoffAsync("Done", runId, CancellationToken.None);

        Assert.Equal("base report\n", await File.ReadAllTextAsync(Path.Combine(workspace.RepoPath, "status.md")));
        Assert.False(File.Exists(Path.Combine(workspace.RepoPath, "results", "status.md")));
        Assert.Equal("", (await GitAsync(workspace.RepoPath, "status", "--porcelain")).StdOut);
        Assert.Equal("card result\n", await File.ReadAllTextAsync(Path.Combine(
            _workDir, "tasks", "AGT-2147", "results", "legacy-repository-status.md")));
        Assert.Equal("extra report\n", await File.ReadAllTextAsync(Path.Combine(
            _workDir, "tasks", "AGT-2147", "results", "legacy-repository-results-status.md")));
        var digest = new string('a', 64);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 21, 0, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        await workspace.TeardownAfterHandoffAsync(secured,
            new ResultHandoffAck(runId, 5, digest, "acknowledged", now, now.AddDays(30), false),
            runId, digest, CancellationToken.None);
        Assert.False(Directory.Exists(workspace.RepoPath));
    }

    [Fact]
    public async Task Durable_handoff_refuses_cleanup_when_worktree_changes_after_envelope_publication()
    {
        await SeedOriginAsync();
        const string runId = "run_post_handoff_change";
        var workspace = CreateWorkspace(sourceRunAttemptId: runId, fencingToken: 18);
        await workspace.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(workspace.RepoPath, "result.txt", "durable", "durable result");
        var secured = await workspace.SecureForHandoffAsync(
            "Done", runId, CancellationToken.None);
        var digest = new string('a', 64);
        var acknowledgement = new ResultHandoffAck(
            runId,
            5,
            digest,
            "acknowledged",
            DateTime.UtcNow,
            DateTime.UtcNow.AddDays(30),
            false);
        await File.WriteAllTextAsync(
            Path.Combine(workspace.RepoPath, "late-work.txt"),
            "must not be discarded");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workspace.TeardownAfterHandoffAsync(
                secured,
                acknowledgement,
                runId,
                digest,
                CancellationToken.None));

        Assert.Contains("changed after handoff", error.Message);
        Assert.True(Directory.Exists(workspace.RepoPath));
        Assert.Equal(
            "must not be discarded",
            await File.ReadAllTextAsync(Path.Combine(workspace.RepoPath, "late-work.txt")));
    }

    [Fact]
    public async Task Attempt_generations_publish_distinct_fenced_refs_without_moving_the_card_ref()
    {
        await SeedOriginAsync();
        var first = CreateWorkspace(
            sourceRunAttemptId: "run_generation_a",
            fencingToken: 21);
        await first.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(first.RepoPath, "generation.txt", "first", "first generation");
        var firstResult = await first.TeardownAsync(
            "Done",
            "run_generation_a",
            CancellationToken.None);

        var second = CreateWorkspace(
            sourceRunAttemptId: "run_generation_b",
            fencingToken: 22);
        var pickupBranch = await second.PrepareAsync(CancellationToken.None);
        Assert.Equal("main", pickupBranch);
        Assert.False(File.Exists(Path.Combine(second.RepoPath, "generation.txt")));
        await CommitFileAsync(second.RepoPath, "generation.txt", "second", "second generation");
        var secondResult = await second.TeardownAsync(
            "Done",
            "run_generation_b",
            CancellationToken.None);

        Assert.NotEqual(firstResult.Branch, secondResult.Branch);
        Assert.Contains("/run_generation_a/fence-21/", firstResult.Branch);
        Assert.Contains("/run_generation_b/fence-22/", secondResult.Branch);
        Assert.Equal(
            FencedGitRefs.ImmutableResult(
                "run_generation_a",
                21,
                firstResult.ResultSha!),
            firstResult.ImmutableResultRef);
        Assert.Equal(
            FencedGitRefs.ImmutableResult(
                "run_generation_b",
                22,
                secondResult.ResultSha!),
            secondResult.ImmutableResultRef);
        Assert.Equal(
            "first",
            (await GitAsync(
                _origin,
                "show",
                $"refs/heads/{firstResult.Branch}:generation.txt")).StdOut);
        Assert.Equal(
            "second",
            (await GitAsync(
                _origin,
                "show",
                $"refs/heads/{secondResult.Branch}:generation.txt")).StdOut);
        Assert.False((await RunGitAsync(
            _origin,
            "show-ref",
            "--verify",
            "--quiet",
            "refs/heads/runner/runner-test/AGT-2147")).Success);
    }

    [Fact]
    public async Task Fenced_teardown_publishes_the_salvage_fence_before_removing_the_worktree()
    {
        await SeedOriginAsync();
        const string runId = "run_delivery_failure_recovery";
        var logs = new List<string>();
        var workspace = CreateWorkspace(
            logs.Add,
            sourceRunAttemptId: runId,
            fencingToken: 24);
        await workspace.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(
            workspace.RepoPath,
            "recoverable.txt",
            "recover from this fence",
            "recoverable result");

        var result = await workspace.TeardownAsync(
            "Blocked",
            runId,
            CancellationToken.None);

        Assert.True(result.SecuredWork);
        Assert.Contains($"/{runId}/fence-24/", result.Branch);
        Assert.Equal(
            result.ResultSha,
            (await GitAsync(
                _origin,
                "rev-parse",
                $"refs/heads/{result.Branch}")).StdOut);
        Assert.False(Directory.Exists(workspace.RepoPath));
        var fencePublished = logs.FindIndex(line => line.Contains(
            "worktree-salvage-reconciled kind=generation-scoped",
            StringComparison.Ordinal));
        var teardownCompleted = logs.FindIndex(line => line.Contains(
            "worktree-teardown-completed",
            StringComparison.Ordinal));
        Assert.True(fencePublished >= 0 && teardownCompleted > fencePublished);
    }

    [Fact]
    public async Task Fenced_clean_teardown_still_publishes_the_salvage_fence_before_removal()
    {
        await SeedOriginAsync();
        const string runId = "run_clean_delivery_recovery";
        var workspace = CreateWorkspace(
            sourceRunAttemptId: runId,
            fencingToken: 25);
        await workspace.PrepareAsync(CancellationToken.None);

        var result = await workspace.TeardownAsync(
            "NoOp",
            runId,
            CancellationToken.None);

        Assert.False(result.SecuredWork);
        Assert.Contains($"/{runId}/fence-25/", result.Branch);
        Assert.Equal(
            result.ResultSha,
            (await GitAsync(
                _origin,
                "rev-parse",
                $"refs/heads/{result.Branch}")).StdOut);
        Assert.False(Directory.Exists(workspace.RepoPath));
    }

    [Fact]
    public async Task Fenced_out_generation_publishes_only_a_quarantine_ref()
    {
        await SeedOriginAsync();
        const string runId = "run_stale_generation";
        var workspace = CreateWorkspace(
            sourceRunAttemptId: runId,
            fencingToken: 31);
        await workspace.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(
            Path.Combine(workspace.RepoPath, "stale.txt"),
            "preserve but never deliver");

        var result = await workspace.TeardownToQuarantineAsync(
            "LeaseLoss",
            runId,
            CancellationToken.None);

        Assert.True(result.SecuredWork);
        Assert.StartsWith(
            "agent-studio/quarantine/runner-test/AGT-2147/" +
            $"{runId}/fence-31/",
            result.Branch);
        Assert.Null(result.ImmutableResultRef);
        Assert.Equal("quarantined", result.Reconciliation?.Kind);
        Assert.Equal(
            "preserve but never deliver",
            (await GitAsync(
                _origin,
                "show",
                $"refs/heads/{result.Branch}:stale.txt")).StdOut);
        Assert.Empty((await GitAsync(
            _origin,
            "for-each-ref",
            "--format=%(refname)",
            $"refs/heads/agent-studio/results/{runId}/*")).StdOut);
    }

    [Fact]
    public async Task Requeue_resumes_and_relinks_the_existing_salvage_branch()
    {
        await SeedOriginAsync();
        var first = CreateWorkspace();
        await first.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(first.RepoPath, "work.txt"), "first run");
        var salvaged = await first.TeardownAsync("Unknown", CancellationToken.None);

        var requeue = CreateWorkspace();
        var sourceBranch = await requeue.PrepareAsync(CancellationToken.None);
        Assert.Equal(salvaged.Branch, sourceBranch);
        Assert.Equal("refs/heads/main", requeue.IntegrationBranchRef);
        Assert.Equal("first run", await File.ReadAllTextAsync(Path.Combine(requeue.RepoPath, "work.txt")));

        var result = await requeue.TeardownAsync("Done", CancellationToken.None);

        Assert.True(result.SecuredWork);
        Assert.Equal(salvaged.Branch, result.Branch);
        Assert.Equal(salvaged.CommitSha, result.CommitSha);
    }

    [Fact]
    public async Task Provider_refusal_continuation_starts_from_the_claimed_salvage_commit()
    {
        await SeedOriginAsync();
        const string salvageBranch =
            "agent-studio/salvage/runner-test/AGT-2147/refused/fence-1/continuation";
        await GitAsync(_origin, "branch", salvageBranch, "main");
        var salvageSha = await PublishRemoteCommitAsync(
            salvageBranch,
            "provider-refusal-work.txt",
            "work preserved before provider refusal",
            "preserve refused run work");

        var continuation = CreateWorkspace(
            continuationBaseRef: $"refs/heads/{salvageBranch}",
            continuationBaseSha: salvageSha);
        var source = await continuation.PrepareAsync(CancellationToken.None);

        Assert.Equal(salvageBranch, source);
        Assert.Equal(salvageSha, (await GitAsync(continuation.RepoPath, "rev-parse", "HEAD")).StdOut);
        Assert.Equal(
            "work preserved before provider refusal",
            await File.ReadAllTextAsync(Path.Combine(continuation.RepoPath, "provider-refusal-work.txt")));
    }

    [Fact]
    public async Task Review_fix_round_starts_on_the_reviewed_result_and_keeps_the_integration_branch_as_target()
    {
        await SeedOriginAsync();
        var (resultRef, reviewedSha) = await PublishReviewedResultAsync("reviewed.txt", "graded delivery");
        // The integration branch moved on after the review; the round must not start there.
        var integrationTip = await PublishRemoteCommitAsync("main", "unrelated.txt", "later develop work", "later work");
        var log = new List<string>();

        var fixRound = CreateWorkspace(
            log.Add,
            sourceRunAttemptId: "run_fix",
            fencingToken: 2,
            continuationBaseRef: resultRef,
            continuationBaseSha: reviewedSha,
            continuationBaseReason: ContinuationBaseReasons.ReviewFixRound);
        await fixRound.PrepareAsync(CancellationToken.None);

        Assert.Equal(reviewedSha, (await GitAsync(fixRound.RepoPath, "rev-parse", "HEAD")).StdOut);
        Assert.Equal(reviewedSha, fixRound.BaseSha);
        Assert.Equal("refs/heads/main", fixRound.IntegrationBranchRef);
        Assert.Equal("graded delivery", await File.ReadAllTextAsync(Path.Combine(fixRound.RepoPath, "reviewed.txt")));
        Assert.False(File.Exists(Path.Combine(fixRound.RepoPath, "unrelated.txt")));
        Assert.NotEqual(integrationTip, reviewedSha);
        Assert.Contains(log, line => line.StartsWith("worktree-continuation-base ", StringComparison.Ordinal)
                                     && line.Contains("required=true", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Review_fix_round_prepares_the_published_net_change_or_reports_a_conflict(bool targetChangedDelivery)
    {
        await SeedOriginAsync();
        var (publishedRef, publishedSha) = await PublishReviewedResultAsync("reviewed.txt", "published delivery");
        await GitAsync(_origin, "branch", "next-round", publishedRef);
        var previousRound = await PublishRemoteCommitAsync("next-round", "reviewed.txt", "follow-up edits", "first follow-up");
        await PublishRemoteCommitAsync("main", "reviewed.txt", "published delivery",
            $"Integrate net change\n\nAgent-Studio-Net-Change-Of: {publishedSha}");
        var target = targetChangedDelivery
            ? await PublishRemoteCommitAsync("main", "reviewed.txt", "changed on target", "advance target")
            : await PublishRemoteCommitAsync("main", "upstream.txt", "unrelated target edit", "advance target");
        Assert.Equal(1, (await RunGitAsync(_origin, "merge-tree", "--write-tree", target, previousRound)).ExitCode);

        var fixRound = CreateWorkspace(sourceRunAttemptId: "run_fix", fencingToken: 2,
            continuationBaseRef: "refs/heads/next-round", continuationBaseSha: previousRound,
            continuationBaseReason: ContinuationBaseReasons.ReviewFixRound);
        if (targetChangedDelivery)
        {
            var failure = await Assert.ThrowsAsync<ContinuationMergePreparationException>(
                () => fixRound.PrepareAsync(CancellationToken.None));
            Assert.Equal(ContinuationMergePreparationOutcome.Aborted, failure.Preparation.Outcome);
            Assert.Equal(target, failure.Preparation.IntegrationSha);
            Assert.Contains("reviewed.txt", failure.Message, StringComparison.Ordinal);
            Assert.Equal(previousRound, (await GitAsync(fixRound.RepoPath, "rev-parse", "HEAD")).StdOut);
            Assert.Equal(string.Empty, (await GitAsync(fixRound.RepoPath, "status", "--porcelain")).StdOut);
            Assert.Null(fixRound.BaseSha);
            return;
        }
        await fixRound.PrepareAsync(CancellationToken.None);

        Assert.Equal(ContinuationMergePreparationOutcome.Merged, fixRound.ContinuationPreparation?.Outcome);
        Assert.Equal(previousRound, (await GitAsync(fixRound.RepoPath, "rev-parse", "HEAD^1")).StdOut);
        Assert.Equal(target, (await GitAsync(fixRound.RepoPath, "rev-parse", "HEAD^2")).StdOut);
        Assert.Equal("follow-up edits", await File.ReadAllTextAsync(Path.Combine(fixRound.RepoPath, "reviewed.txt")));
        Assert.Equal("unrelated target edit", await File.ReadAllTextAsync(Path.Combine(fixRound.RepoPath, "upstream.txt")));

        await CommitFileAsync(fixRound.RepoPath, "reviewed.txt", "second follow-up", "second follow-up");
        Assert.True((await RunGitAsync(fixRound.RepoPath, "merge-tree", "--write-tree", target, "HEAD")).Success);
    }

    [Theory]
    [InlineData(ContinuationBaseUnavailableException.Moved)]
    [InlineData(ContinuationBaseUnavailableException.Missing)]
    public async Task Review_fix_round_never_falls_back_to_the_integration_branch(string reasonCode)
    {
        await SeedOriginAsync();
        var (resultRef, reviewedSha) = await PublishReviewedResultAsync("reviewed.txt", "graded delivery");
        if (reasonCode == ContinuationBaseUnavailableException.Moved)
            await PublishRemoteCommitAsync(resultRef["refs/heads/".Length..], "moved.txt", "moved", "move the ref");
        else
            await GitAsync(_origin, "update-ref", "-d", resultRef);
        var log = new List<string>();

        var fixRound = CreateWorkspace(
            log.Add,
            sourceRunAttemptId: "run_fix",
            fencingToken: 2,
            continuationBaseRef: resultRef,
            continuationBaseSha: reviewedSha,
            continuationBaseReason: ContinuationBaseReasons.ReviewFixRound);
        var failure = await Assert.ThrowsAsync<ContinuationBaseUnavailableException>(
            () => fixRound.PrepareAsync(CancellationToken.None));

        Assert.Equal(reasonCode, failure.ReasonCode);
        Assert.Equal(resultRef, failure.Ref);
        Assert.Equal(reviewedSha, failure.ExpectedSha);
        Assert.StartsWith(reasonCode + ":", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixRound.RepoPath));
        Assert.DoesNotContain(log, line => line.Contains("; starting from the integration branch", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith($"worktree-{reasonCode} ", StringComparison.Ordinal)
                                     && line.EndsWith("; not starting from the integration branch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_salvage_base_that_moved_refuses_to_start_on_the_integration_branch()
    {
        await SeedOriginAsync();
        var (resultRef, reviewedSha) = await PublishReviewedResultAsync("salvaged.txt", "salvage");
        await PublishRemoteCommitAsync(resultRef["refs/heads/".Length..], "moved.txt", "moved", "move the ref");

        var continuation = CreateWorkspace(
            sourceRunAttemptId: "run_next",
            fencingToken: 2,
            continuationBaseRef: resultRef,
            continuationBaseSha: reviewedSha,
            continuationBaseReason: "lost-worker-with-salvage");
        var failure = await Assert.ThrowsAsync<ContinuationBaseUnavailableException>(
            () => continuation.PrepareAsync(CancellationToken.None));
        Assert.Equal(ContinuationBaseUnavailableException.Moved, failure.ReasonCode);
        Assert.Equal(reviewedSha, failure.ExpectedSha);
        Assert.False(Directory.Exists(continuation.RepoPath));
    }

    [Fact]
    public async Task AGT_3245_unknown_salvage_starts_the_next_fenced_attempt_and_survives_develop_merge()
    {
        await SeedOriginAsync();
        var first = CreateWorkspace(sourceRunAttemptId: "run_3245_first", fencingToken: 1);
        await first.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(first.RepoPath, "salvaged.txt"), "earlier work");
        var salvage = await first.TeardownAsync("Unknown", "run_3245_first", CancellationToken.None);
        Assert.NotNull(salvage.CommitSha);
        var developTip = await PublishRemoteCommitAsync("main", "new-develop.txt", "current develop", "advance develop");

        var second = CreateWorkspace(
            sourceRunAttemptId: "run_3245_second",
            fencingToken: 2,
            continuationBaseRef: $"refs/heads/{salvage.Branch}",
            continuationBaseSha: salvage.CommitSha,
            continuationBaseReason: "run-timeout-with-salvage");
        await second.PrepareAsync(CancellationToken.None);
        var preparedBase = (await GitAsync(second.RepoPath, "rev-parse", "HEAD")).StdOut;
        Assert.Equal(preparedBase, second.BaseSha);
        Assert.Equal("earlier work", await File.ReadAllTextAsync(Path.Combine(second.RepoPath, "salvaged.txt")));
        Assert.Equal("current develop", await File.ReadAllTextAsync(Path.Combine(second.RepoPath, "new-develop.txt")));
        Assert.True((await RunGitAsync(second.RepoPath, "merge-base", "--is-ancestor",
            salvage.CommitSha!, preparedBase)).Success);
        Assert.True((await RunGitAsync(second.RepoPath, "merge-base", "--is-ancestor",
            developTip, preparedBase)).Success);
        var result = await second.TeardownAsync("Done", "run_3245_second", CancellationToken.None);
        Assert.Equal(preparedBase, second.BaseSha);
        Assert.True((await RunGitAsync(_origin, "merge-base", "--is-ancestor",
            salvage.CommitSha!, result.ResultSha!)).Success);
        Assert.True((await RunGitAsync(_origin, "merge-base", "--is-ancestor",
            developTip, result.ResultSha!)).Success);
    }

    [Fact]
    public async Task Retained_local_ahead_tip_fast_forwards_canonical_salvage_ref_and_starts_pickup()
    {
        await SeedOriginAsync();
        const string branch = "runner/runner-test/AGT-2147";
        await GitAsync(_origin, "branch", branch, "main");
        var retained = CreateWorkspace();
        await retained.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(retained.RepoPath, "local.txt", "local ahead", "local ahead");
        var localHead = (await GitAsync(retained.RepoPath, "rev-parse", "HEAD")).StdOut;

        var pickup = CreateWorkspace();
        var source = await pickup.PrepareAsync(CancellationToken.None);

        Assert.Equal(branch, source);
        Assert.Equal(localHead, (await GitAsync(_origin, "rev-parse", $"refs/heads/{branch}")).StdOut);
        Assert.Equal("local ahead", await File.ReadAllTextAsync(Path.Combine(pickup.RepoPath, "local.txt")));
    }

    [Fact]
    public async Task Retained_tip_creates_missing_canonical_ref_and_uses_it_as_authoritative_base()
    {
        await SeedOriginAsync();
        const string branch = "runner/runner-test/AGT-2147";
        var retained = CreateWorkspace();
        await retained.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(retained.RepoPath, "retained.txt", "retained history", "retained side");
        var retainedHead = (await GitAsync(retained.RepoPath, "rev-parse", "HEAD")).StdOut;

        var pickup = CreateWorkspace();
        var source = await pickup.PrepareAsync(CancellationToken.None);

        Assert.Equal(branch, source);
        Assert.Equal(retainedHead, (await GitAsync(_origin, "rev-parse", $"refs/heads/{branch}")).StdOut);
        Assert.Equal(retainedHead, (await GitAsync(pickup.RepoPath, "rev-parse", "HEAD")).StdOut);
        Assert.Equal("retained history", await File.ReadAllTextAsync(Path.Combine(pickup.RepoPath, "retained.txt")));
        Assert.Equal("local-ahead", pickup.PickupReconciliation?.Kind);
        Assert.Equal(retainedHead, pickup.PickupReconciliation?.AuthoritativeBaseSha);
    }

    [Fact]
    public async Task Retained_remote_ahead_tip_uses_remote_tip_as_authoritative_base_without_republishing_local()
    {
        await SeedOriginAsync();
        const string branch = "runner/runner-test/AGT-2147";
        await GitAsync(_origin, "branch", branch, "main");
        var retained = CreateWorkspace();
        await retained.PrepareAsync(CancellationToken.None);
        var localHead = (await GitAsync(retained.RepoPath, "rev-parse", "HEAD")).StdOut;
        var remoteHead = await PublishRemoteCommitAsync(branch, "remote.txt", "remote ahead", "remote ahead");

        var pickup = CreateWorkspace();
        var source = await pickup.PrepareAsync(CancellationToken.None);

        Assert.Equal(branch, source);
        Assert.NotEqual(localHead, remoteHead);
        Assert.Equal(remoteHead, (await GitAsync(pickup.RepoPath, "rev-parse", "HEAD")).StdOut);
        Assert.Equal("remote ahead", await File.ReadAllTextAsync(Path.Combine(pickup.RepoPath, "remote.txt")));
    }

    [Fact]
    public async Task Divergent_retained_tip_is_published_to_deterministic_collision_ref_and_pickup_is_idempotent()
    {
        await SeedOriginAsync();
        const string branch = "runner/runner-test/AGT-2147";
        await GitAsync(_origin, "branch", branch, "main");
        var retained = CreateWorkspace();
        await retained.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(retained.RepoPath, "local.txt", "valuable local history", "local side");
        await File.WriteAllTextAsync(Path.Combine(retained.RepoPath, "dirty.txt"), "valuable dirty work");
        var remoteHead = await PublishRemoteCommitAsync(branch, "remote.txt", "canonical remote history", "remote side");
        var logs = new List<string>();

        var pickup = CreateWorkspace(logs.Add);
        var source = await pickup.PrepareAsync(CancellationToken.None);
        var collisionRefs = await CollisionRefsAsync(branch);

        Assert.Equal(branch, source);
        var collisionRef = Assert.Single(collisionRefs);
        var collisionHead = (await GitAsync(_origin, "rev-parse", collisionRef)).StdOut;
        Assert.Equal(remoteHead, (await GitAsync(_origin, "rev-parse", $"refs/heads/{branch}")).StdOut);
        Assert.Equal("canonical remote history", await File.ReadAllTextAsync(Path.Combine(pickup.RepoPath, "remote.txt")));
        Assert.Equal("valuable local history", (await GitAsync(_origin, "show", $"{collisionRef}:local.txt")).StdOut);
        Assert.Equal("valuable dirty work", (await GitAsync(_origin, "show", $"{collisionRef}:dirty.txt")).StdOut);
        Assert.Contains(logs, line =>
            line.Contains("worktree-salvage-reconciled kind=divergent", StringComparison.Ordinal)
            && line.Contains($"canonicalSha={remoteHead}", StringComparison.Ordinal)
            && line.Contains($"recoveryRef={collisionRef}", StringComparison.Ordinal)
            && line.Contains($"recoverySha={collisionHead}", StringComparison.Ordinal));

        var repeated = CreateWorkspace();
        await repeated.PrepareAsync(CancellationToken.None);

        Assert.Equal(remoteHead, (await GitAsync(repeated.RepoPath, "rev-parse", "HEAD")).StdOut);
        Assert.Equal(collisionRefs, await CollisionRefsAsync(branch));
        Assert.Equal("valuable local history", (await GitAsync(_origin, "show", $"{collisionRef}:local.txt")).StdOut);
    }

    [Fact]
    public async Task Clean_divergent_retained_tip_preserves_both_histories_and_starts_from_canonical_tip()
    {
        await SeedOriginAsync();
        const string branch = "runner/runner-test/AGT-2147";
        await GitAsync(_origin, "branch", branch, "main");
        var retained = CreateWorkspace();
        await retained.PrepareAsync(CancellationToken.None);
        await CommitFileAsync(retained.RepoPath, "clean-local.txt", "clean local history", "clean local side");
        Assert.Equal(string.Empty, (await GitAsync(retained.RepoPath, "status", "--porcelain")).StdOut);
        var localHead = (await GitAsync(retained.RepoPath, "rev-parse", "HEAD")).StdOut;
        var remoteHead = await PublishRemoteCommitAsync(
            branch, "clean-remote.txt", "clean canonical history", "clean remote side");

        var pickup = CreateWorkspace();
        await pickup.PrepareAsync(CancellationToken.None);

        var collisionRef = Assert.Single(await CollisionRefsAsync(branch));
        Assert.Equal(localHead, (await GitAsync(_origin, "rev-parse", collisionRef)).StdOut);
        Assert.Equal(remoteHead, (await GitAsync(_origin, "rev-parse", $"refs/heads/{branch}")).StdOut);
        Assert.Equal(remoteHead, (await GitAsync(pickup.RepoPath, "rev-parse", "HEAD")).StdOut);
        Assert.Equal("clean local history", (await GitAsync(_origin, "show", $"{collisionRef}:clean-local.txt")).StdOut);
        Assert.Equal("clean canonical history", await File.ReadAllTextAsync(Path.Combine(pickup.RepoPath, "clean-remote.txt")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private GitWorkspace CreateWorkspace(
        Action<string>? log = null,
        string? sourceRunAttemptId = null,
        long? fencingToken = null,
        string? continuationBaseRef = null,
        string? continuationBaseSha = null,
        string? continuationBaseReason = null,
        RepositoryPushRecovery? pushRecovery = null,
        string? taskTitle = null,
        string? pushRemote = null)
        => new(new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = _origin,
            GitPushRemote = pushRemote,
            WorkDir = _workDir,
            StateDir = Path.Combine(_workDir, ".runner-state"),
            BaseBranch = "main",
            ClaudeCliBin = "test",
        },
            "AGT-2147",
            log ?? (_ => { }),
            sourceRunAttemptId: sourceRunAttemptId,
            fencingToken: fencingToken,
            continuationBaseRef: continuationBaseRef,
            continuationBaseSha: continuationBaseSha,
            continuationBaseReason: continuationBaseReason,
            taskTitle: taskTitle)
        {
            PushRecovery = pushRecovery ?? new RepositoryPushRecovery((_, _) => Task.CompletedTask),
        };

    private async Task<string> FailPushesAsync(
        int failures, string message, bool resultsOnly = false, string? origin = null)
    {
        var count = Path.Combine(_root, "push-attempts");
        var hook = Path.Combine(origin ?? _origin, "hooks", "pre-receive");
        var filter = resultsOnly
            ? "case \"$ref\" in refs/heads/agent-studio/results/*) ;; *) exit 0 ;; esac\n"
            : "";
        await File.WriteAllTextAsync(hook,
            "#!/bin/sh\nread old new ref\n" + filter +
            $"n=0; [ -f '{count}' ] && n=$(cat '{count}')\n" +
            $"n=$((n+1)); echo \"$n\" > '{count}'\n" +
            $"if [ \"$n\" -le {failures} ]; then echo '{message}' >&2; exit 1; fi\n" +
            "exit 0\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return count;
    }

    /// <summary>
    /// An origin that refuses every push like GitHub refuses a read token, while
    /// <paramref name="flag"/> exists. Deleting the flag stands for fresh write tokens.
    /// </summary>
    private async Task RefusePushesWhileAsync(string flag)
    {
        await File.WriteAllTextAsync(flag, "read token\n");
        var hook = Path.Combine(_origin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook,
            $"#!/bin/sh\nif [ -f '{flag}' ]; then echo 'Write access to repository not granted.' >&2; exit 1; fi\nexit 0\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private GitWorkspace CreateProjectWorkspace(string? repositoryUrl, Action<string>? log = null)
        => new(new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = Path.Combine(_root, "fallback-fetch.git"),
            GitPushRemote = "git@github.com-agentstudio:agent-orc/agent-studio.git",
            WorkDir = _workDir,
            BaseBranch = "main",
            ClaudeCliBin = "test",
        }, "QS-30", log ?? (_ => { }), "PROJ-016", repositoryUrl, "main");

    private RunnerOptions PreflightOptions() => new()
    {
        ServerUrl = "http://localhost",
        RunnerId = "runner-test",
        RunnerName = "runner-test",
        Hostname = "test-host",
        BackendName = "test",
        WorkDir = _workDir,
        BaseBranch = "main",
        ClaudeCliBin = "test",
    };

    private async Task CommitFileAsync(string repo, string path, string content, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(repo, path), content);
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", message);
    }

    private async Task<string> PublishRemoteCommitAsync(string branch, string path, string content, string message)
    {
        var publisher = Path.Combine(_root, "publisher-" + Guid.NewGuid().ToString("N"));
        await GitAsync(_root, "clone", _origin, publisher);
        await GitAsync(publisher, "checkout", "-B", "publish", $"origin/{branch}");
        await CommitFileAsync(publisher, path, content, message);
        await GitAsync(publisher, "push", "origin", $"HEAD:refs/heads/{branch}");
        return (await GitAsync(publisher, "rev-parse", "HEAD")).StdOut;
    }

    /// <summary>
    /// A reviewed delivery as a previous attempt's runner publishes it: one
    /// commit on top of main under its fenced, immutable result ref.
    /// </summary>
    private async Task<(string Ref, string Sha)> PublishReviewedResultAsync(string path, string content)
    {
        const string staging = "reviewed-staging";
        await GitAsync(_origin, "branch", staging, "main");
        var sha = await PublishRemoteCommitAsync(staging, path, content, "reviewed delivery");
        var resultRef = FencedGitRefs.ImmutableResult("run_reviewed", 1, sha);
        await GitAsync(_origin, "update-ref", resultRef, sha);
        await GitAsync(_origin, "branch", "-D", staging);
        return (resultRef, sha);
    }

    private async Task<List<string>> CollisionRefsAsync(string branch)
    {
        var refs = await GitAsync(_origin, "for-each-ref", "--format=%(refname)",
            $"refs/heads/{branch}-collision-*");
        return refs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private async Task SeedOriginAsync(bool legacyReports = false, bool trackedReport = false)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", _origin);
        await GitAsync(_root, "init", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed");
        if (legacyReports)
        {
            Directory.CreateDirectory(Path.Combine(seed, ".agent-studio"));
            await File.WriteAllTextAsync(Path.Combine(seed, ".agent-studio", "legacy-status-reports"),
                "enabled\n");
        }
        if (trackedReport)
            await File.WriteAllTextAsync(Path.Combine(seed, "status.md"), "base report\n");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "seed");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", _origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
    }

    private static async Task<ProcessResult> GitAsync(string workingDirectory, params string[] args)
    {
        var result = await RunGitAsync(workingDirectory, args);
        Assert.True(result.Success,
            $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr}");
        return new ProcessResult(result.ExitCode, result.StdOut.Trim(), result.StdErr.Trim());
    }

    private static Task<ProcessResult> RunGitAsync(string workingDirectory, params string[] args)
        => ProcessRunner.RunAsync("git", args, workingDirectory: workingDirectory);
}
