using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4753: a review reuses green verification receipts of identical
/// commands on an identical tree, runs only what is missing or failed, and
/// skips preparation only when nothing that needs it runs.
/// </summary>
public sealed class ReviewVerifyReceiptReuseTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "review-verify-receipts-" + Guid.NewGuid().ToString("N"));
    private readonly string _origin;
    private readonly string _reviewRoot;
    private DateTime _now = new(2026, 12, 6, 21, 0, 0, DateTimeKind.Utc);

    public ReviewVerifyReceiptReuseTests()
    {
        _origin = Path.Combine(_root, "origin.git");
        _reviewRoot = Path.Combine(_root, "review");
    }

    [Fact]
    public async Task A_second_review_of_the_same_tree_reuses_green_commands_and_runs_the_failed_one()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = await SeedOriginAsync();
        var toolGone = Path.Combine(_root, "lint-tool-gone-once");
        await File.WriteAllTextAsync(toolGone, "");
        IReadOnlyList<ReviewCommandDto> plan =
        [
            Verify("build"),
            Verify("release-build"),
            Verify("lint", $"if [ -f '{toolGone}' ]; then rm '{toolGone}'; exit 127; fi"),
        ];

        // The first review passes both builds, then loses the lint tool.
        var first = Workspace("attempt-a", origin.Sha, plan);
        await first.PrepareAsync(null!, default);
        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => first.ExecutePlanAsync(default));
        Assert.Equal("ToolUnavailable", failure.Classification);
        var published = ReviewVerifyReceiptPolicy.PublishableResults(failure.Evidence!.Commands);
        // The lint exit 127 is a missing tool, not a red result of the code.
        Assert.Equal(["build", "release-build"], published.Select(result => result.Key.StepId));
        await first.CleanupAsync();
        var receipts = Receipts(published, "attempt-a", origin.Sha);

        // A second review of another commit with the identical tree.
        _now = _now.AddMinutes(20);
        var second = Workspace("attempt-b", origin.SameTreeSha, plan, resultRef: "refs/heads/task/same-tree",
            offered: receipts);
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(1, Invocations("build"));
        Assert.Equal(1, Invocations("release-build"));
        Assert.Equal(2, Invocations("lint"));
        foreach (var stepId in new[] { "build", "release-build" })
        {
            var command = Assert.Single(evidence.Commands, item => item.StepId == stepId);
            Assert.Equal("attempt-a", command.VerifyReusedFromAttemptId);
            Assert.Equal(1200, command.VerifyReusedAgeSeconds);
            Assert.Equal(0, command.ExitCode);
            Assert.Equal(command.StartedAt, command.FinishedAt);
            Assert.Equal("attempt-a", command.VerifyReceipt!.ReusedFromAttemptId);
            Assert.Equal("review-host-a", command.VerifyReceipt.ReusedFromHostId);
            Assert.Equal(published.Single(result => result.Key.StepId == stepId).DurationMs,
                command.VerifyReceipt.OriginalDurationMs);
            Assert.Contains("verify result reused from attempt attempt-a",
                Assert.Single(evidence.Verdicts, item => item.EvidenceChecked == $"command:{stepId}").Summary,
                StringComparison.Ordinal);
        }
        var lint = Assert.Single(evidence.Commands, item => item.StepId == "lint");
        Assert.Null(lint.VerifyReusedFromAttemptId);
        Assert.NotNull(lint.VerifyReceipt);
        Assert.Null(lint.VerifyReceipt!.ReusedFromAttemptId);
        // Only the command this review ran is published again.
        Assert.Equal(["lint"], ReviewVerifyReceiptPolicy.PublishableResults(evidence.Commands)
            .Select(result => result.Key.StepId));
        var summary = ReviewVerifyReceiptPolicy.Summarize(evidence.Commands)!;
        Assert.Equal(["build", "release-build"], summary.Reused.Select(item => item.StepId));
        Assert.Equal(published.Sum(result => result.DurationMs) / 1000, summary.SavedSeconds);
        Assert.Empty(summary.Conflicts);
    }

    [Theory]
    [InlineData("receipts off")]
    [InlineData("other tree")]
    [InlineData("other command line")]
    [InlineData("other toolchain")]
    [InlineData("red result")]
    [InlineData("expired")]
    public async Task A_receipt_that_does_not_match_leaves_the_command_to_run(string variant)
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = await SeedOriginAsync();
        var first = Workspace("attempt-a", origin.Sha, [Verify("verify-1")]);
        await first.PrepareAsync(null!, default);
        var source = await first.ExecutePlanAsync(default);
        Assert.Equal("Pass", source.Outcome);
        await first.CleanupAsync();
        var receipts = Receipts(ReviewVerifyReceiptPolicy.PublishableResults(source.Commands), "attempt-a", origin.Sha);
        var receipt = Assert.Single(receipts);
        _now = _now.AddMinutes(5);

        var second = variant switch
        {
            "receipts off" => Workspace("attempt-b", origin.Sha, [Verify("verify-1")], receiptsOn: false),
            "other tree" => Workspace("attempt-b", origin.NextSha, [Verify("verify-1")],
                resultRef: "refs/heads/task/next", offered: receipts),
            "other command line" => Workspace("attempt-b", origin.Sha, [Verify("verify-1", ": changed")],
                offered: receipts),
            "other toolchain" => Workspace("attempt-b", origin.Sha, [Verify("verify-1")],
                offered: [receipt with { Key = receipt.Key with { ToolchainDigest = "other-sdk" } }]),
            "red result" => Workspace("attempt-b", origin.Sha, [Verify("verify-1")],
                offered: [receipt with { ExitCode = 1 }]),
            "expired" => Workspace("attempt-b", origin.Sha, [Verify("verify-1")],
                offered: [receipt with { ExpiresAt = _now.AddSeconds(-1) }]),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null),
        };
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(2, Invocations("verify-1"));
        var command = Assert.Single(evidence.Commands);
        Assert.Null(command.VerifyReusedFromAttemptId);
        Assert.Null(command.VerifyReceipt?.ReusedFromAttemptId);
        Assert.Null(ReviewVerifyReceiptPolicy.Summarize(evidence.Commands));
    }

    [Fact]
    public async Task A_test_without_a_receipt_reads_the_build_output_in_the_new_checkout()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = await SeedOriginAsync();
        ReviewCommandDto[] plan =
        [
            Verify("compile", "touch dist") with { VerifyKind = "Build" },
            Verify("suite", "test -f dist || exit 1; rm dist") with { VerifyKind = "Test" },
        ];
        var first = Workspace("attempt-a", origin.Sha, plan);
        await first.PrepareAsync(null!, default);
        var source = await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        var receipts = Receipts(ReviewVerifyReceiptPolicy.PublishableResults(source.Commands), "attempt-a", origin.Sha);
        Assert.Equal(2, receipts.Count);

        var buildReceipt = Assert.Single(receipts, receipt => receipt.Key.StepId == "compile");
        var retry = Workspace("attempt-b", origin.Sha, plan, offered: [buildReceipt]);
        await retry.PrepareAsync(null!, default);
        var evidence = await retry.ExecutePlanAsync(default);
        Assert.Equal(2, Invocations("compile"));
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(["compile", "suite"], ReviewVerifyReceiptPolicy.PublishableResults(evidence.Commands)
            .Select(result => result.Key.StepId));
        Assert.All(evidence.Commands, command => Assert.Null(command.VerifyReusedFromAttemptId));
        await retry.CleanupAsync();

        var complete = Workspace("attempt-c", origin.Sha, plan, offered: receipts);
        await complete.PrepareAsync(null!, default);
        var reused = await complete.ExecutePlanAsync(default);
        Assert.Equal("Pass", reused.Outcome);
        Assert.Equal(2, reused.Commands.Count);
        Assert.All(reused.Commands, command => Assert.Equal("attempt-a", command.VerifyReusedFromAttemptId));
        Assert.Equal(2, Invocations("compile"));
        Assert.Equal(2, Invocations("suite"));
    }

    [Fact]
    public async Task Preparation_is_skipped_only_when_every_tool_step_is_reused()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = await SeedOriginAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare", PosixShell.RequirePath(), ["-c", $"printf 'prepare\\n' >> '{InvocationLog}'"]);
        IReadOnlyList<ReviewCommandDto> plan = [Verify("verify-1"), Verify("verify-2")];

        var first = Workspace("attempt-a", origin.Sha, plan, preparation: [preparation]);
        await first.PrepareAsync(null!, default);
        var source = await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        Assert.Equal(1, Invocations("prepare"));
        var receipts = Receipts(ReviewVerifyReceiptPolicy.PublishableResults(source.Commands), "attempt-a", origin.Sha);
        Assert.Equal(2, receipts.Count);

        var everyStep = Workspace("attempt-b", origin.Sha, plan, preparation: [preparation], offered: receipts);
        await everyStep.PrepareAsync(null!, default);
        var reused = await everyStep.ExecutePlanAsync(default);
        await everyStep.CleanupAsync();

        Assert.Equal("Pass", reused.Outcome);
        Assert.Equal(1, Invocations("prepare"));
        Assert.DoesNotContain(reused.Commands, item => item.StepId == "prepare");
        Assert.Equal(1, Invocations("verify-1"));
        Assert.Equal(1, Invocations("verify-2"));

        var oneStep = Workspace("attempt-c", origin.Sha, plan, preparation: [preparation],
            offered: receipts.Where(receipt => receipt.Key.StepId == "verify-1").ToArray());
        await oneStep.PrepareAsync(null!, default);
        var partial = await oneStep.ExecutePlanAsync(default);

        Assert.Equal("Pass", partial.Outcome);
        Assert.Equal(2, Invocations("prepare"));
        Assert.Equal(1, Invocations("verify-1"));
        Assert.Equal(2, Invocations("verify-2"));
    }

    /// <summary>
    /// AGT-5474: with every tool step reused the preparation is skipped, so
    /// <c>node_modules</c> never exists. That is no loss: the review passes,
    /// its report is valid, and a failing aspect keeps its own cause.
    /// </summary>
    [Theory]
    [InlineData("passes", null)]
    [InlineData("fails", "ToolUnavailable")]
    [InlineData("deletes existing", "DependencyDirectoryMissing")]
    public async Task A_skipped_preparation_is_not_a_lost_dependency_directory(string aspect, string? classification)
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = await SeedOriginAsync(lockfile: true);
        var fakeCodex = Path.Combine(_root, "fake-codex.sh");
        ExecutableScript.Write(fakeCodex, "#!/bin/sh\n" + aspect switch
        {
            "passes" => """
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=Inspected.]]"}}'
                """,
            "fails" => "exit 1\n",
            _ => "rm -rf frontend/node_modules; exit 1\n",
        });
        var preparation = new ReviewPreparationCommandDto("prepare", PosixShell.RequirePath(),
            ["-c", $"mkdir -p node_modules; printf 'prepare\\n' >> '{InvocationLog}'"], "frontend",
            DependencyScopes: [new ReviewDependencyScopeDto("frontend", ["package-lock.json"])],
            CoveredByDependencyScopes: true);
        ReviewCommandDto[] tools = [Verify("verify-1"), Verify("verify-2")];
        var first = Workspace("attempt-a", origin.Sha, tools, preparation: [preparation], sealPlan: true);
        await first.PrepareAsync(null!, default);
        var source = await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        var receipts = Receipts(ReviewVerifyReceiptPolicy.PublishableResults(source.Commands), "attempt-a", origin.Sha);
        Assert.Equal(2, receipts.Count);

        var plan = new ReviewPlanDto(
            [.. tools, new ReviewCommandDto("aspect-code-quality", "code-quality", "codex", [], TimeoutSeconds: 30,
                ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.", CliType: "codex",
                Model: "gpt-5.4-mini", ThinkingLevel: "high")],
            ["build-tests", "code-quality"], Preparation: [preparation], LibraryVersion: ReviewLibraryStepPolicy.Version);
        var second = Workspace("attempt-b", origin.Sha, plan.Commands, preparation: [preparation], offered: receipts,
            sealPlan: true, codexCliBin: fakeCodex);
        await second.PrepareAsync(null!, default);
        var dependencies = Path.Combine(second.RepositoryPath, "frontend", "node_modules");
        if (aspect == "deletes existing") Directory.CreateDirectory(dependencies);

        if (classification is null)
        {
            var evidence = await second.ExecutePlanAsync(default);
            Assert.Equal("Pass", evidence.Outcome);
            Assert.DoesNotContain(evidence.Commands, item => item.Phase == "preparation");
            Assert.Null(ReviewLibraryStepPolicy.FirstMismatch(
                ReviewLibraryStepPolicy.Seal(plan, origin.Sha), evidence.Commands, evidence.Outcome));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => second.ExecutePlanAsync(default));
            Assert.Equal(classification, failure.Classification);
        }
        Assert.False(Directory.Exists(dependencies));
        Assert.Equal(1, Invocations("prepare"));
    }

    [Fact]
    public async Task A_build_a_no_build_test_needs_runs_again_and_its_red_run_contradicts_the_receipt()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = await SeedOriginAsync();
        var breakBuild = Path.Combine(_root, "break-build");
        IReadOnlyList<ReviewCommandDto> plan =
        [
            Verify("build", $": dotnet build; if [ -f '{breakBuild}' ]; then exit 1; fi"),
            Verify("test", ": dotnet test --no-build"),
        ];
        var first = Workspace("attempt-a", origin.Sha, plan);
        await first.PrepareAsync(null!, default);
        var source = await first.ExecutePlanAsync(default);
        Assert.Equal("Pass", source.Outcome);
        await first.CleanupAsync();
        var buildReceipt = Receipts(ReviewVerifyReceiptPolicy.PublishableResults(source.Commands), "attempt-a", origin.Sha)
            .Single(receipt => receipt.Key.StepId == "build");

        // Only the build has a receipt; the test runs and needs the build's output.
        await File.WriteAllTextAsync(breakBuild, "");
        var second = Workspace("attempt-b", origin.Sha, plan, offered: [buildReceipt]);
        await second.PrepareAsync(null!, default);
        IReadOnlyList<ReviewCommandEvidenceDto> commands;
        try
        {
            commands = (await second.ExecutePlanAsync(default)).Commands;
        }
        catch (ReviewInfrastructureException exception)
        {
            commands = exception.Evidence!.Commands;
        }

        Assert.True(Invocations("build") >= 2);
        var build = commands.First(item => item.StepId == "build" && item.WorkspaceRole == "candidate");
        Assert.Equal(1, build.ExitCode);
        Assert.Null(build.VerifyReusedFromAttemptId);
        Assert.Equal("attempt-a", build.VerifyReceipt!.ContradictsAttemptId);
        var conflict = Assert.Single(ReviewVerifyReceiptPolicy.Summarize(commands)!.Conflicts);
        Assert.Equal(new ReviewVerifyReceiptConflictNoteDto("build", "attempt-a", 1), conflict);
        // The red run is published, so the store can record it beside the green receipt.
        Assert.Contains(ReviewVerifyReceiptPolicy.PublishableResults(commands),
            result => result.Key.StepId == "build" && result.ExitCode == 1);
    }

    [Fact]
    public async Task The_daemon_and_a_worker_elsewhere_compute_the_same_key_for_the_same_tree()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = await SeedOriginAsync();
        IReadOnlyList<ReviewCommandDto> plan =
        [
            Verify("verify-1"),
            Verify("verify-2", ": other"),
            new("aspect", "code-quality", "codex", [], ExecutionKind: ReviewCommandKinds.AgentAspect),
        ];
        var daemon = Workspace("attempt-a", origin.Sha, plan);
        await daemon.PrepareAsync(null!, default);
        var daemonKeys = await daemon.VerifyReceiptKeysAsync(default);
        var elsewhere = Workspace("attempt-b", origin.SameTreeSha, plan, resultRef: "refs/heads/task/same-tree",
            reviewRoot: Path.Combine(_root, "other-host-root"));
        await elsewhere.PrepareAsync(null!, default);
        var elsewhereKeys = await elsewhere.VerifyReceiptKeysAsync(default);
        var nextTree = Workspace("attempt-c", origin.NextSha, plan, resultRef: "refs/heads/task/next");
        await nextTree.PrepareAsync(null!, default);
        var nextKeys = await nextTree.VerifyReceiptKeysAsync(default);

        // Aspects never get a key: they always run.
        Assert.Equal(["verify-1", "verify-2"], daemonKeys.Keys.Order());
        Assert.Equal(daemonKeys["verify-1"].Digest(), elsewhereKeys["verify-1"].Digest());
        Assert.NotEqual(daemonKeys["verify-1"].CommandDigest, daemonKeys["verify-2"].CommandDigest);
        Assert.Equal(daemonKeys["verify-1"].ToolchainDigest, daemonKeys["verify-2"].ToolchainDigest);
        Assert.NotEqual(daemonKeys["verify-1"].TreeHash, nextKeys["verify-1"].TreeHash);
        Assert.Equal(daemonKeys["verify-1"].CommandDigest, nextKeys["verify-1"].CommandDigest);
        Assert.Matches("^(linux|macos)-(x64|arm64)$", daemonKeys["verify-1"].HostClass);
        Assert.Equal(TaskServerClient.RepositoryIdentity(_origin), daemonKeys["verify-1"].RepositoryId);
    }

    private IReadOnlyList<ReviewVerifyReceiptDto> Receipts(
        IReadOnlyList<ReviewVerifyResultDto> results, string attemptId, string resultSha)
        => results.Where(result => result.ExitCode == 0)
            .Select(result => new ReviewVerifyReceiptDto(
                result.Key, 0, result.DurationMs, result.StartedAt, result.FinishedAt,
                result.StdoutSha256, result.StderrSha256, resultSha, attemptId,
                "review-executor-a", "review-host-a", _now, _now.AddDays(14)) with { FinishedAt = _now })
            .ToArray();

    private ReviewCommandDto Verify(string stepId, string prefix = ":")
        => new(
            stepId,
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", $"printf '{stepId}\\n' >> '{InvocationLog}'; {prefix}; printf '{stepId} output\\n'"]);

    private string InvocationLog => Path.Combine(_root, "invocations.log");

    private int Invocations(string name)
        => File.Exists(InvocationLog) ? File.ReadAllLines(InvocationLog).Count(line => line == name) : 0;

    private RemoteReviewWorkspace Workspace(
        string attemptId,
        string sha,
        IReadOnlyList<ReviewCommandDto> commands,
        string resultRef = "refs/heads/main",
        IReadOnlyList<ReviewVerifyReceiptDto>? offered = null,
        IReadOnlyList<ReviewPreparationCommandDto>? preparation = null,
        string? reviewRoot = null,
        bool receiptsOn = true,
        bool sealPlan = false,
        string codexCliBin = "codex")
    {
        var portBase = BuiltProcessLauncher.FreePort();
        var plan = new ReviewPlanDto(
            commands,
            commands.Select(command => command.Aspect).Distinct().ToArray(),
            IntegrationRef: "refs/heads/main",
            Preparation: preparation);
        if (sealPlan)
            plan = ReviewLibraryStepPolicy.Seal(plan with { LibraryVersion = ReviewLibraryStepPolicy.Version }, sha);
        var subject = new ReviewSubjectDto(
            "subject-" + attemptId,
            "task-verify-receipts",
            "run-verify-receipts",
            TaskServerClient.RepositoryIdentity(_origin)!,
            _origin,
            sha,
            resultRef,
            null,
            null,
            "coding-host",
            "policy",
            plan,
            _now) { DeliveryRange = new(sha) };
        var lease = new ReviewLeaseDto(
            "lease-" + attemptId,
            attemptId,
            subject.SubjectId,
            "review-executor",
            "review-instance",
            "review-host",
            1,
            _now,
            _now.AddMinutes(2),
            "active",
            $"review-{attemptId}-f1",
            portBase);
        var options = new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "review-executor",
            RunnerName = "review-executor",
            Hostname = "review-host",
            BackendName = "remote-review",
            Role = "review",
            WorkDir = Path.Combine(_root, "coding"),
            ReviewWorkDir = reviewRoot ?? _reviewRoot,
            // Keeps the short attempt temp roots inside the test root (AGT-3429).
            ReviewTempBase = Path.Combine(_root, "t"),
            BaseBranch = "main",
            ClaudeCliBin = "unused",
            CodexCliBin = codexCliBin,
            TtlSeconds = 120,
            HeartbeatSeconds = 30,
        };
        var workspace = new RemoteReviewWorkspace(
            options,
            subject,
            lease,
            _ => { },
            _ => Task.FromResult<FailureFingerprintHistoryDto?>(null),
            utcNow: () => _now)
        {
            ReceiptToolVersionReader = (tool, _) => Task.FromResult($"{tool}-fixture-version"),
        };
        // The daemon hands an offer, possibly empty, to every worker it launches;
        // a worker of an older daemon finds none and keeps receipts off.
        if (receiptsOn) workspace.EnableVerifyReceipts(offered ?? []);
        return workspace;
    }

    /// <summary>
    /// main carries the reviewed result; task/same-tree an empty commit on top
    /// of it (another SHA, the same tree); task/next a different tree.
    /// </summary>
    private async Task<(string Sha, string SameTreeSha, string NextSha)> SeedOriginAsync(bool lockfile = false)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", _origin);
        await GitAsync(_root, "init", "-b", "main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "immutable product");
        if (lockfile)
        {
            Directory.CreateDirectory(Path.Combine(seed, "frontend"));
            await File.WriteAllTextAsync(Path.Combine(seed, "frontend", "package-lock.json"), "lock-v1");
            await File.WriteAllTextAsync(Path.Combine(seed, ".gitignore"), "frontend/node_modules/\nfrontend/.nm-state\n");
        }
        await GitAsync(seed, "add", ".");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "result");
        await GitAsync(seed, "remote", "add", "origin", _origin);
        await GitAsync(seed, "push", "origin", "main");
        var sha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(seed, "checkout", "-b", "task/same-tree");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "-m", "same tree, new commit");
        await GitAsync(seed, "push", "origin", "task/same-tree");
        var sameTree = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(seed, "checkout", "-b", "task/next", "main");
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "next product");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-am", "next result");
        await GitAsync(seed, "push", "origin", "task/next");
        return (sha, sameTree, (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim());
    }

    private static async Task<ProcessResult> GitAsync(string workingDirectory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory);
        Assert.True(result.Success, result.StdErr);
        return result;
    }

    public void Dispose()
    {
        ResilientDirectory.TryDelete(_root);
    }
}
