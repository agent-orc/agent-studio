using System.Text.Json;
using AgentRunner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Gates;
using AgentStudio.Git;
using AgentStudio.Prompts;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ProjectSettings = AgentStudio.Shared.ProjectSettings;
using TaskInfo = AgentStudio.Shared.TaskInfo;
using TaskModes = AgentStudio.Shared.TaskModes;
using TaskStates = AgentStudio.Shared.TaskStates;

namespace AgentRunner.Tests;

/// <summary>
/// Baseline result reuse, missing or unusable reports, the baseline cache and
/// baseline checkouts.
/// </summary>
public sealed partial class RemoteReviewWorkspaceBaselineCacheTests : RemoteReviewWorkspaceTests
{
    [Fact]
    public async Task Second_clean_repeat_blocked_by_a_shared_build_reports_the_failed_build()
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, sha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, "first-clean-build");
        var build = new ReviewCommandDto("compile", "build-tests", PosixShell.RequirePath(),
            ["-c", $"case \"$PWD\" in */clean-repeat-*) " +
                $"if [ -f '{marker}' ]; then echo 'compile failed' >&2; exit 3; fi; touch '{marker}';; esac"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus) { VerifyKind = "Build" };
        ReviewCommandDto Suite(string id) => BaselineCommand(
            $"if grep -q subject product.txt; then echo '  Failed Product.{id} [1 ms]'; exit 1; fi") with
            { StepId = id, VerifyKind = "Test" };
        var workspace = Workspace("attempt-shared-build", sha, [build, Suite("First"), Suite("Second")], 26658,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main").Workspace;
        await workspace.PrepareAsync(null!, default);

        var report = Report(await workspace.ExecutePlanAsync(default), workspace);

        Assert.Contains(report.Commands, item => item is { WorkspaceRole: "clean-repeat", StepId: "First", ExitCode: 1 });
        Assert.DoesNotContain(report.Commands, item => item is { WorkspaceRole: "clean-repeat", StepId: "Second" });
        var failed = Assert.Single(report.Commands, item => item is
            { Phase: "clean-repeat", WorkspaceRole: "clean-repeat", StepId: "compile" });
        Assert.Equal(3, failed.ExitCode);
        var stderr = Assert.Single(report.Artifacts, item => item.Name == "clean-repeat.compile.stderr.log");
        Assert.Equal(failed.StderrSha256, stderr.Sha256);
        Assert.Contains("compile failed", await File.ReadAllTextAsync(Path.Combine(workspace.ArtifactPath, stderr.Name)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merge_base_rebuilds_local_outputs_before_a_non_dotnet_suite(bool brokenBuild)
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, sha) = await SeedSubjectBranchAsync();
        var compile = new ReviewCommandDto("compile", "build-tests", PosixShell.RequirePath(),
            ["-c", "touch intermediate"], CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus)
            { VerifyKind = "Build" };
        var bundle = compile with
        {
            StepId = "bundle",
            Arguments = ["-c", (brokenBuild ? "grep -q subject product.txt || exit 3; " : "")
                + "test -f intermediate && touch dist"],
        };
        var test = new ReviewCommandDto("suite", "build-tests", PosixShell.RequirePath(),
            ["-c", "test -f dist || exit 2; rm dist intermediate; " +
                "if grep -q subject product.txt; then echo '  Failed Product.Cart [1 ms]'; exit 1; fi; " +
                "echo 'Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1'"],
            CompareToBaseline: true) { VerifyKind = "Test" };
        var workspace = Workspace("attempt-bundle", sha, [compile, bundle, test], 26650,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main").Workspace;
        await workspace.PrepareAsync(null!, default);

        if (brokenBuild)
        {
            var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));
            Assert.Equal("BaselineUnavailable", failure.Classification);
            Assert.Contains("baseline build 'bundle'", failure.Message, StringComparison.Ordinal);
            Assert.Contains(failure.Evidence!.Commands, item => item.StepId == "bundle"
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal) && item.ExitCode == 3);
            Assert.DoesNotContain(failure.Evidence!.Commands, item => item.StepId == "suite"
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
            return;
        }

        var evidence = await workspace.ExecutePlanAsync(default);
        var baseline = evidence.Commands.Where(item => item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        Assert.Equal(["compile", "bundle", "suite"], baseline.Select(item => item.StepId));
        Assert.All(baseline, item => Assert.Equal(0, item.ExitCode));
    }

    /// <summary>
    /// AGT-5326: a review on runner-01 held nine baseline checkouts of 3 GB
    /// each. Each step's baseline records how many checkouts exist while it
    /// runs; the checkout and its runtime folders are gone once it has ended.
    /// </summary>
    [Fact]
    public async Task Three_baselines_hold_at_most_one_checkout_and_keep_their_evidence()
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var observed = Path.Combine(_root, "checkouts-during-baseline.txt");
        ReviewCommandDto Step(int index) => BaselineCommand(
            $"case \"$PWD\" in */baseline-*) ls -d \"$PWD\"/../baseline-* | grep -vc /baseline-runtime- >> '{observed}';; esac; " +
            $"printf '  Failed Product.Step{index} [1 ms]\\n'; exit 1") with { StepId = $"verify-{index}" };
        var (workspace, subject) = Workspace("attempt-checkout-bound", subjectSha, [Step(1), Step(2), Step(3)], 26532,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        var counts = await File.ReadAllLinesAsync(observed);
        Assert.True(counts.Length >= 3, $"baseline runs observed: {counts.Length}");
        Assert.All(counts, count => Assert.Equal("1", count.Trim()));
        Assert.Empty(Directory.GetDirectories(workspace.AttemptRoot, "baseline-*"));
        var worktrees = await GitAsync(workspace.RepositoryPath, "worktree", "list", "--porcelain");
        Assert.Single(worktrees.StdOut.Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        var report = Report(evidence, workspace);
        foreach (var step in new[] { "verify-1", "verify-2", "verify-3" })
        {
            var baseline = Assert.Single(report.Commands, item => item.StepId == step
                && item.Phase == "verification" && item.BaselineSha is not null
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
            Assert.Equal(1, baseline.ExitCode);
            var stdout = Assert.Single(report.Artifacts, item => item.Sha256 == baseline.StdoutSha256
                && item.Name.StartsWith(baseline.WorkspaceRole + "." + step, StringComparison.Ordinal));
            Assert.Contains($"Product.Step{step[^1]}",
                await File.ReadAllTextAsync(Path.Combine(workspace.ArtifactPath, stdout.Name)));
        }
    }

    [Fact]
    public async Task Failed_baseline_leaves_no_checkout_behind()
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition,
            [".agent-studio/prepare"] = "echo base-tool-failed >&2; exit 3\n",
        });
        var (_, sha) = await SeedSubjectBranchWithFileAsync("task/new-failure", ".agent-studio/prepare", "exit 0\n");
        var (workspace, _) = Workspace("attempt-failed-checkout", sha,
            [BaselineCommand("printf '  Failed Product.Tests.Prepared [1 ms]\n'; exit 1")], 26540,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));

        Assert.Equal("ProjectPreparationFailed", failure.Classification);
        Assert.Empty(Directory.GetDirectories(workspace.AttemptRoot, "baseline-*"));
        var worktrees = await GitAsync(workspace.RepositoryPath, "worktree", "list", "--porcelain");
        Assert.Single(worktrees.StdOut.Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.Contains("baseline-", failure.Message);
    }

    [Fact]
    public async Task Relaunched_worker_removes_the_baseline_checkout_of_the_dead_worker()
    {
        if (OperatingSystem.IsWindows()) return;
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var (workspace, _) = Workspace("attempt-relaunch-checkout", subjectSha, [BaselineCommand("exit 0")], 26548,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        // What a worker that died during its baseline leaves behind.
        const string key = "0123456789ab";
        var checkout = Path.Combine(workspace.AttemptRoot, "baseline-" + key);
        Assert.True((await GitAsync(workspace.RepositoryPath, "worktree", "add", "--detach", checkout, baselineSha)).Success);
        var runtime = Path.Combine(workspace.AttemptRoot, "baseline-runtime-" + key, "home");
        Directory.CreateDirectory(runtime);
        await File.WriteAllTextAsync(Path.Combine(runtime, "state"), "left");
        var temp = workspace.BaselineTempPath(key);
        Directory.CreateDirectory(temp);
        await File.WriteAllTextAsync(Path.Combine(temp, "socket"), "left");
        var preparation = Path.Combine(workspace.CachePath, "project-preparation");
        var ownCache = Path.Combine(preparation, "clean-repeat-project-prepare-" + key + ".json");
        var sharedCache = Path.Combine(preparation, "shared");
        Directory.CreateDirectory(ownCache);
        Directory.CreateDirectory(sharedCache);

        var log = new List<string>();
        var restarted = Workspace("attempt-relaunch-checkout", subjectSha, [BaselineCommand("exit 0")], 26548,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main", log: log.Add).Workspace;
        await restarted.AdoptPreparedAsync(default, relaunched: true);

        Assert.Empty(Directory.GetDirectories(restarted.AttemptRoot, "baseline-*"));
        Assert.False(Directory.Exists(temp));
        Assert.False(Directory.Exists(ownCache));
        Assert.True(Directory.Exists(sharedCache));
        Assert.True(Directory.Exists(restarted.RepositoryPath));
        var worktrees = await GitAsync(restarted.RepositoryPath, "worktree", "list", "--porcelain");
        Assert.Single(worktrees.StdOut.Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith("review isolated checkout removed restart freedBytes=", StringComparison.Ordinal)
            && !line.Contains("freedBytes=0 ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ReviewBaselineModes.TestFailures)]
    [InlineData(ReviewBaselineModes.ExitStatus)]
    public async Task Declared_variable_regression_uses_pinned_control_environment_with_warm_cache(string mode)
    {
        const string definitionPath = ".agent-studio/project.yml";
        static string Definition(string value) => $"""
            schemaVersion: 1
            stack: [dotnet]
            commands:
              prepare: .agent-studio/prepare
              test: [echo test]
            environment:
              FEATURE_MODE: {value}
            """;
        var baselineSha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [definitionPath] = Definition("healthy"),
            [".agent-studio/prepare"] = "#!/bin/sh\nexit 0\n",
        });
        var seed = Path.Combine(_root, "seed");
        Assert.Equal("healthy", ProjectDefinitionReader.ReadWorkspace(seed).Definition!.Environment["FEATURE_MODE"]);
        var command = BaselineCommand(
            "printf 'FEATURE_MODE=%s\\n' \"$FEATURE_MODE\"; " +
            "if [ \"$FEATURE_MODE\" != healthy ]; then " +
            "printf '  Failed Product.DeclaredMode [1 ms]\\n'; exit 1; fi") with { BaselineMode = mode };
        var preparation = new ReviewPreparationCommandDto("prepare-env", PosixShell.RequirePath(),
            ["-c", "printf 'prepare FEATURE_MODE=%s\\n' \"$FEATURE_MODE\""]);
        var attempts = new List<ReviewExecutionEvidence>();
        foreach (var value in new[] { "broken", "broken-again" })
        {
            await GitAsync(seed, "checkout", "-B", "task/" + value, baselineSha);
            await File.WriteAllTextAsync(Path.Combine(seed, definitionPath), Definition(value));
            await GitAsync(seed, "add", definitionPath);
            await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-m", "change only declared environment");
            await GitAsync(seed, "push", "origin", "task/" + value);
            var sha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
            var workspace = Workspace("declared-" + value, sha, [command], 26400,
                resultRef: "refs/heads/task/" + value, integrationRef: "refs/heads/main",
                preparation: [preparation]).Workspace;
            await workspace.PrepareAsync(null!, default);
            attempts.Add(await workspace.ExecutePlanAsync(default));
            await workspace.CleanupAsync();
        }

        Assert.All(attempts, evidence => Assert.Equal("ProductFailure", evidence.Outcome));
        for (var index = 0; index < attempts.Count; index++)
        {
            var evidence = attempts[index];
            Assert.Equal("ProductFailure", evidence.Outcome);
            var candidate = CandidateVerification(evidence);
            Assert.Equal(0, candidate.BaselineExitCode);
            Assert.Equal(index == 1, candidate.BaselineCacheHit);
            if (!ReviewBaselineModes.IsExitStatus(mode))
                Assert.Contains("Product.DeclaredMode", candidate.NewFailures!);
            var baseline = Assert.Single(evidence.Commands, item => item.Phase == "verification"
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
            Assert.Equal(baselineSha, baseline.HeadBefore);
            var declared = new Dictionary<string, string> { ["FEATURE_MODE"] = "healthy" };
            var sharedAllowlist = TestEnvelope.NamesDigest(
                TestEnvelope.BuildEnvironment(declared, "home", "temp").Keys.Append("TEST_ENVELOPE_CGROUP"));
            Assert.Equal(sharedAllowlist, baseline.Envelope!.AllowlistDigest);
            Assert.Equal(sharedAllowlist, candidate.Envelope!.AllowlistDigest);
            Assert.Equal(TestEnvelope.DeclaredDigest(new Dictionary<string, string> { ["FEATURE_MODE"] = "healthy" }),
                baseline.Envelope!.DeclaredEnvironmentDigest);
            Assert.Equal(TestEnvelope.DeclaredDigest(new Dictionary<string, string>
                { ["FEATURE_MODE"] = index == 0 ? "broken" : "broken-again" }),
                candidate.Envelope!.DeclaredEnvironmentDigest);
            Assert.Equal(RemoteReviewWorkspace.HashText($"FEATURE_MODE=healthy{Environment.NewLine}Total tests: 1{Environment.NewLine}"),
                Assert.Single(evidence.Artifacts, artifact => artifact.Name ==
                    $"{baseline.WorkspaceRole}.{command.StepId}.stdout.log").Sha256);
            Assert.All(evidence.Commands.Where(item => item.Phase == "preparation"
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)), item =>
                Assert.Equal(baseline.Envelope.DeclaredEnvironmentDigest, item.Envelope!.DeclaredEnvironmentDigest));
        }
    }

    [Fact]
    public async Task Baseline_result_is_reused_for_same_repository_sha_and_command()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "printf '  Failed Product.ExistingFailure [1 ms]\\n'; exit 1");
        var first = Workspace(
            "attempt-cache-fill",
            subjectSha,
            [command],
            26016,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        var firstEvidence = await first.ExecutePlanAsync(default);
        await first.CleanupAsync();

        var second = Workspace(
            "attempt-cache-hit",
            subjectSha,
            [command],
            26024,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var secondEvidence = await second.ExecutePlanAsync(default);

        Assert.False(CandidateVerification(firstEvidence).BaselineCacheHit);
        var reused = CandidateVerification(secondEvidence);
        Assert.True(reused.BaselineCacheHit);
        Assert.Equal("attempt-cache-fill", reused.BaselineReusedFromAttemptId);
        Assert.Single(Directory.EnumerateFiles(second.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));

        // The reused result carries the complete baseline evidence a fresh run
        // would have produced, so the grade can cite the same streams.
        var baselineEvidence = Assert.Single(secondEvidence.Commands, item =>
            item is { Phase: "verification" } && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        Assert.Equal("attempt-cache-fill", baselineEvidence.BaselineReusedFromAttemptId);
        Assert.Equal(
            BaselineArtifactText(firstEvidence, "stdout"),
            BaselineArtifactText(secondEvidence, "stdout"));
        Assert.Contains(
            $"baseline result reused from attempt attempt-cache-fill (",
            Assert.Single(secondEvidence.Verdicts).Summary,
            StringComparison.Ordinal);
        Assert.Contains(
            "baseline executed in this attempt",
            Assert.Single(firstEvidence.Verdicts).Summary,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Baseline_result_past_the_cache_lifetime_is_re_executed_instead_of_reused()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "printf '  Failed Product.ExistingFailure [1 ms]\\n'; exit 1");
        var first = Workspace(
            "attempt-expiry-fill",
            subjectSha,
            [command],
            26120,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        AgeBaselineCacheEntries(first.BaselineCacheRoot, DateTime.UtcNow.AddHours(-25));

        var second = Workspace(
            "attempt-expiry-miss",
            subjectSha,
            [command],
            26128,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        Assert.False(candidate.BaselineCacheHit);
        Assert.Null(candidate.BaselineReusedFromAttemptId);
        // The expired entry was dropped and refilled by this attempt, not kept
        // alongside a second copy.
        var entry = Assert.Single(
            Directory.EnumerateFiles(second.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
        Assert.True(
            DateTime.UtcNow - File.GetLastWriteTimeUtc(entry) < TimeSpan.FromMinutes(5),
            "The refilled entry must be the one this attempt wrote.");
    }

    [Fact]
    public async Task Candidate_failure_against_a_reused_baseline_is_still_classified_as_new()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.ExistingFailure [1 ms]\\n  Failed Product.NewFailure [1 ms]\\n'; " +
            "else printf '  Failed Product.ExistingFailure [1 ms]\\n'; fi; exit 1");
        var first = Workspace(
            "attempt-new-fill",
            subjectSha,
            [command],
            26136,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();

        var second = Workspace(
            "attempt-new-reuse",
            subjectSha,
            [command],
            26144,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var candidate = CandidateVerification(evidence);
        Assert.True(candidate.BaselineCacheHit);
        Assert.Equal(["Product.NewFailure"], candidate.NewFailures);
        Assert.Equal(["Product.ExistingFailure"], candidate.PreExistingFailures);
        // A hit replaces the baseline run only: the candidate command still ran
        // in this attempt's own workspace, including its one flake retry.
        Assert.True(candidate.RetryPerformed);
        Assert.Equal(1, candidate.ExitCode);
        Assert.Equal("attempt-new-reuse", candidate.AttemptId);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal(DeliveryFailureDiagnosis.Product, verdict.Classification);
        Assert.Equal("block", verdict.Status);
    }

    /// <summary>
    /// AGT-3089 (AGT-3033 shape): the merge-base test run exited 1 with only
    /// "The argument ... is invalid" on stderr. It ran no test, so it is an
    /// unavailable baseline, not a red merge base, and it is never cached.
    /// </summary>
    [Fact]
    public async Task Unrun_test_failures_baseline_is_unavailable_and_never_cached()
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; " +
            "else printf 'The argument /review/baseline/bin/Debug/net10.0/Fixture.dll is invalid.\\n' >&2; fi; exit 1");
        var (workspace, _) = Workspace(
            "attempt-unrun-baseline",
            subjectSha,
            [command],
            26216,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        Assert.Contains(
            "baseline verify-2 exited 1 without reporting a test result: " +
            "The argument /review/baseline/bin/Debug/net10.0/Fixture.dll is invalid.",
            exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("already exiting", exception.Message, StringComparison.Ordinal);
        var facts = ReviewInfrastructureDiagnosis.Parse(exception.Message);
        Assert.Equal(baselineSha, facts[ReviewInfrastructureDiagnosis.BaseKey]);
        Assert.Equal("refs/heads/main", facts[ReviewInfrastructureDiagnosis.RefKey]);
        Assert.Equal("verify-2", facts[ReviewInfrastructureDiagnosis.StepKey]);
        var evidence = Assert.IsType<ReviewExecutionEvidence>(exception.Evidence);
        Assert.Equal("ReviewInfra", evidence.Outcome);
        Assert.Empty(evidence.Verdicts);
        Assert.Contains(evidence.Commands, item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal) && item.ExitCode == 1);
        Assert.Empty(Directory.EnumerateFiles(
            workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unreadable_baseline_requires_a_completed_retry_on_the_frozen_candidate(bool mutateRetryBuild)
    {
        if (OperatingSystem.IsWindows()) return;
        await SeedOriginWithFilesAsync(new Dictionary<string, string> { [".gitignore"] = "bin/\n" });
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var build = new ReviewCommandDto("verify-1", "build", PosixShell.RequirePath(),
            ["-c", ": 'dotnet build'; cp product.txt bin/compiled"
                + (mutateRetryBuild
                    ? " && { if [ -f ../candidate-ran ] && grep -q subject product.txt; then " +
                      "printf 'changed subject\\n' > product.txt; fi; }"
                    : "")]);
        var preparation = new ReviewPreparationCommandDto(
            "prepare-bin", PosixShell.RequirePath(), ["-c", "mkdir -p bin"]);
        var command = BaselineCommand(
            ": 'dotnet test --no-build'; " +
            "if ! grep -q subject bin/compiled; then " +
            "printf '  Passed Product.Tests.Other [1 ms]\\n'; exit 1; fi; " +
            "if [ -f ../candidate-ran ]; then printf 'Total tests: 1\\n'; exit 0; fi; " +
            "touch ../candidate-ran; printf 'stale build output\\n' > bin/compiled; " +
            "printf '  Failed Product.Tests.Example [1 ms]\\n'; exit 1",
            reportPassingTest: false);
        var fakeCodex = Path.Combine(_root, "fake-codex.sh");
        ExecutableScript.Write(fakeCodex, """
            #!/bin/sh
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=Reviewed the source.]]"}}'
            """);
        var aspect = new ReviewCommandDto("aspect-code-quality", "code-quality", "codex", [],
            TimeoutSeconds: 30, ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
            CliType: CliSelection.CodexCli, Model: "gpt-5.4-mini", ThinkingLevel: "high");
        var (workspace, subject) = Workspace(
            "attempt-unreadable-baseline", subjectSha, [build, command, aspect], 26219,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            preparation: [preparation], codexCliBin: fakeCodex, deliveryRange: new(baselineSha));
        await workspace.PrepareAsync(null!, default);

        if (mutateRetryBuild)
        {
            var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(
                () => workspace.ExecutePlanAsync(default));
            Assert.Equal("CommandSubjectMismatch", failure.Classification);
            Assert.DoesNotContain(failure.Evidence!.Commands, item => item.StepId == command.StepId
                && item.WorkspaceRole == "candidate");
            return;
        }

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.False(evidence.Workspace.DirtyAfter);
        var verdict = Assert.Single(evidence.Verdicts, item => item.Aspect == command.Aspect);
        Assert.Equal("BaselineUnavailableCandidatePassed", verdict.Classification);
        Assert.Contains("Baseline unavailable, candidate passed", verdict.Summary, StringComparison.Ordinal);
        var candidate = Assert.Single(evidence.Commands, item => item.StepId == command.StepId
            && item is { Phase: "verification", WorkspaceRole: "candidate" });
        Assert.Equal(0, candidate.ExitCode);
        Assert.True(candidate.RetryPerformed);
        Assert.Null(candidate.BaselineExitCode);
        Assert.Equal(subjectSha, candidate.HeadBefore);
        Assert.Equal((await GitAsync(Path.Combine(_root, "seed"), "rev-parse", $"{subjectSha}^{{tree}}")).StdOut.Trim(),
            candidate.TreeBefore);
        Assert.Contains(evidence.Commands, item => item.StepId == preparation.StepId
            && item.WorkspaceRole == ReviewRepeatFilterPolicy.CandidateReportRetryRolePrefix + command.StepId);
        Assert.Contains(evidence.Commands, item => item is { WorkspaceRole: "candidate-report-first", ExitCode: 1 });
        Assert.Equal(2, evidence.Commands.Count(item => item.StepId == command.StepId
            && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal) && item.ExitCode == 1));
        Assert.Contains(evidence.Verdicts, item => item.Aspect == aspect.Aspect && item.Status == "pass");
        Assert.Equal("Pass", ReviewMeasurementPolicy.NormalizeReport(Report(evidence, workspace), subject.Plan).Outcome);
        Assert.Empty(Directory.EnumerateFiles(workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Green_incomplete_runner_is_unavailable_and_never_cached()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; fi; " +
            "printf 'Application bundle generation complete.\\n'",
            reportPassingTest: false);
        var (workspace, _) = Workspace(
            "attempt-unrun-green-baseline", subjectSha, [command], 26220,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        Assert.Contains("exited 0 without reporting a test result", exception.Message, StringComparison.Ordinal);
        Assert.Contains("report path:", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, exception.Evidence!.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)));
        Assert.Empty(Directory.EnumerateFiles(
            workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Baseline_missing_report_retries_once_and_uses_the_second_report()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; " +
            "else n=$(cat ../baseline-report-runs 2>/dev/null || echo 0); n=$((n+1)); " +
            "printf '%s' \"$n\" > ../baseline-report-runs; " +
            "if [ \"$n\" -eq 2 ]; then printf 'Total tests: 1\\n'; " +
            "else printf 'Application bundle generation complete.\\n'; fi; fi",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-baseline-report-retry", subjectSha, [command], 26221,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal(2, evidence.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Baseline_report_retry_keeps_declared_dependencies_until_the_second_run()
    {
        if (OperatingSystem.IsWindows()) return;
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var preparation = new ReviewPreparationCommandDto(
            "prepare-dependencies", PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules && touch node_modules/ready"],
            DependencyScopes: [new ReviewDependencyScopeDto("", [])]);
        var command = BaselineCommand(
            "test -f node_modules/ready || exit 127; " +
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; " +
            "else n=$(cat ../baseline-report-runs 2>/dev/null || echo 0); n=$((n+1)); " +
            "printf '%s' \"$n\" > ../baseline-report-runs; " +
            "if [ \"$n\" -eq 2 ]; then printf 'Total tests: 1\\n'; " +
            "else printf 'Application bundle generation complete.\\n'; fi; fi",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-baseline-report-dependencies", subjectSha,
            [command], 26225, resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main", preparation: [preparation],
            preserveGlobs: ["node_modules"]);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var baselineRuns = evidence.Commands.Where(item =>
            item.StepId == command.StepId && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, baselineRuns.Length);
        Assert.All(baselineRuns, item => Assert.Equal(0, item.ExitCode));
        Assert.Contains("report-retry", baselineRuns[1].WorkspaceRole, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Candidate_missing_report_without_setup_change_is_review_infrastructure(int exitCode)
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(exitCode == 0 ? "printf 'Application bundle generation complete.\\n'" :
            "printf 'Vitest completed without a readable report at /tmp/review-vite/report.json: ENOENT\\n' >&2; exit 2",
            reportPassingTest: false);
        var passed = BaselineCommand("exit 0") with { StepId = "verify-1" };
        var (workspace, subject) = Workspace("attempt-candidate-report-missing", subjectSha, [passed, command], 26222,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));
        Assert.Equal(ReviewTestReportPolicy.MissingReportClassification, exception.Classification);
        Assert.Contains("report path:", exception.Message, StringComparison.Ordinal);
        if (exitCode == 2)
            Assert.Contains("report path: /tmp/review-vite/report.json", exception.Message,
                StringComparison.Ordinal);
        var evidence = Assert.IsType<ReviewExecutionEvidence>(exception.Evidence);
        Assert.Equal(2, evidence.Commands.Count(item => item.StepId == command.StepId
            && item.WorkspaceRole.StartsWith("candidate", StringComparison.Ordinal)));
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal("command:verify-1", verdict.EvidenceChecked);
        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
            Report(evidence, workspace) with { FailureClassification = exception.Classification }, subject.Plan);
        Assert.Equal("ReviewInfra", settled.Outcome);
        Assert.Equal(verdict, Assert.Single(settled.Verdicts));
    }

    [Fact]
    public async Task Candidate_explicit_empty_filter_records_the_selection_without_retrying()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var filter = "FullyQualifiedName~" + new string('X', 260);
        var command = BaselineCommand(
            "dotnet() { printf 'No test matches the given testcase filter `%.256s...` in Fixture.Tests.dll\\n' \"$6\"; }; "
            + $"dotnet test Fixture.Tests.csproj -f net10.0 --filter '{filter}'", reportPassingTest: false);
        var (workspace, subject) = Workspace("attempt-empty-test-filter", subjectSha, [command], 26228,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("not-applicable", verdict.Status);
        Assert.Equal("EmptyTestSelection", verdict.Classification);
        Assert.Equal($"command:{command.StepId}", verdict.EvidenceChecked);
        Assert.Contains(filter, verdict.Summary, StringComparison.Ordinal);
        Assert.False(Assert.Single(evidence.Commands, item => item.StepId == command.StepId).RetryPerformed);
        Assert.Equal("Pass", ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Required_assertion_reports_inherited_red_and_missing_trx_remains_incomplete(bool writeReport)
    {
        if (OperatingSystem.IsWindows()) return;
        const string testClass = "Example.RequiredTests";
        const string testName = testClass + ".Assertion";
        const string filter = "FullyQualifiedName~" + testClass + ".";
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["test.sh"] = $$"""
                while [ "$1" != --results-directory ]; do shift; done
                mkdir -p "$2"
                cat > "$2/review.trx" <<'TRX'
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <TestDefinitions><UnitTest id="one"><TestMethod className="{{testClass}}" /></UnitTest></TestDefinitions>
                  <Results><UnitTestResult testId="one" testName="{{testName}}" outcome="Failed" /></Results>
                  <ResultSummary outcome="Failed">
                    <Counters total="1" passed="0" failed="1" error="0" aborted="0" />
                    <RunInfos><RunInfo outcome="Error"><Text>[xUnit.net 00:00:00.10]     {{testName}} [FAIL]</Text></RunInfo></RunInfos>
                  </ResultSummary>
                </TestRun>
                TRX
                exit 1
                """,
        });
        var (baseline, subjectSha) = await SeedSubjectBranchAsync();
        var body = writeReport ? """sh test.sh "$@" """ : "exit 1";
        var command = new ReviewCommandDto("verify-required", "build-tests", "sh",
            ["-lc", $$"""dotnet() { {{body}}; }; dotnet test Fixture.csproj --filter "{{filter}}" """],
            CompareToBaseline: true, RequiredTests: new(filter, [testClass]));
        var next = BaselineCommand("exit 0") with { StepId = "verify-next" };
        var (workspace, subject) = Workspace("required-review", subjectSha, [command, next], 26235,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var run = await workspace.ExecutePlanAsync(default);
        var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
            Report(run, workspace), subject.Plan);
        var verdict = Assert.Single(settled.Verdicts, item => item.EvidenceChecked!
            .Split(';')[0] == "command:" + command.StepId);
        if (writeReport)
        {
            Assert.Equal("IntegrationBranchDefect", settled.Outcome);
            Assert.Equal("IntegrationBranchDefect", verdict.Classification);
            Assert.Contains(testName, verdict.Summary, StringComparison.Ordinal);
            var measured = Assert.Single(settled.Commands, item => item.StepId == command.StepId
                && item.WorkspaceRole == "candidate");
            Assert.Equal(baseline, measured.BaselineSha);
            Assert.Equal([testName], measured.PreExistingFailures);
            Assert.Empty(measured.NewFailures!);
            Assert.Contains(settled.Verdicts, item => item.EvidenceChecked == "command:" + next.StepId
                && item.Status == "pass");
        }
        else
        {
            Assert.Equal("ReviewInfra", settled.Outcome);
            Assert.Equal(ReviewRequiredTestPolicy.Incomplete, settled.FailureClassification);
            Assert.Equal(ReviewRequiredTestPolicy.Incomplete, verdict.Classification);
            Assert.Contains("VSTest report unavailable", verdict.Summary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Candidate_report_retry_with_missing_declared_dependencies_is_harness_defect()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = "lock-v1",
            [".gitignore"] = "node_modules/\n.nm-state\n",
        });
        var preparation = new ReviewPreparationCommandDto(
            "prepare-dependencies", PosixShell.RequirePath(),
            ["-c", "mkdir -p node_modules && touch node_modules/ready"],
            DependencyScopes: [new ReviewDependencyScopeDto("", ["package-lock.json"])],
            CoveredByDependencyScopes: true);
        var command = BaselineCommand("rm -rf node_modules; printf 'Application bundle generation complete.\\n'",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-candidate-report-lost-dependencies", sha,
            [command], 26226, preparation: [preparation], preserveGlobs: ["node_modules"]);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("DependencyDirectoryMissing", exception.Classification);
        Assert.Contains("Review harness defect", exception.Message, StringComparison.Ordinal);
        Assert.Contains("candidate report retry", exception.Message, StringComparison.Ordinal);
        Assert.Equal("ReviewInfra", exception.Evidence!.Outcome);
    }

    [Fact]
    public async Task Candidate_missing_report_after_spec_list_change_is_product_finding()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/new-spec", "frontend/src/new.spec.ts", "test('new', () => {})");
        var command = BaselineCommand(
            "case \"$PWD\" in *baseline-*) printf 'Total tests: 1\\n';; " +
            "*) printf '# tests 0\\n';; esac",
            reportPassingTest: false);
        var (workspace, subject) = Workspace("attempt-candidate-new-spec-no-report", subjectSha, [command], 26223,
            resultRef: "refs/heads/task/new-spec", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Contains("spec file list changed", Assert.Single(evidence.Verdicts).Summary, StringComparison.Ordinal);
        Assert.Equal("ProductFailure",
            ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
    }

    [Fact]
    public async Task Candidate_without_report_after_test_project_change_is_product_finding()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/disabled-tests", "backend.Tests.csproj", "<Project />");
        var command = BaselineCommand("printf 'custom check passed\\n'", reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-disabled-tests-no-report", subjectSha, [command], 26227,
            resultRef: "refs/heads/task/disabled-tests", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("block", verdict.Status);
        Assert.Equal(ReviewTestReportPolicy.MissingReportClassification, verdict.Classification);
        Assert.Contains("test configuration or runner changed: backend.Tests.csproj", verdict.Summary,
            StringComparison.Ordinal);
        Assert.Equal(2, evidence.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("candidate", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Zero_test_baseline_retries_and_remains_unavailable()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; fi; " +
            "printf 'No test is available in backend.Tests.dll\\n'",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-zero-test-baseline", subjectSha, [command], 26228,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("BaselineUnavailable", exception.Classification);
        Assert.Equal(2, exception.Evidence!.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Candidate_missing_report_after_spec_renamed_to_non_spec_is_product_finding()
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["frontend/src/existing.spec.ts"] = "test('existing', () => {})",
        });
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "checkout", "-b", "task/removed-spec");
        await GitAsync(seed, "mv", "frontend/src/existing.spec.ts", "frontend/src/helper.ts");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "rename spec to helper");
        await GitAsync(seed, "push", "origin", "task/removed-spec");
        var subjectSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        var command = BaselineCommand(
            "case \"$PWD\" in *baseline-*) printf 'Total tests: 1\\n';; " +
            "*) printf 'No tests found, exiting with code 0\\n';; esac",
            reportPassingTest: false);
        var (workspace, subject) = Workspace("attempt-candidate-removed-spec-no-report", subjectSha,
            [command], 26225, resultRef: "refs/heads/task/removed-spec", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Contains("spec file list changed: frontend/src/existing.spec.ts",
            Assert.Single(evidence.Verdicts).Summary, StringComparison.Ordinal);
        Assert.Equal("ProductFailure",
            ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
        Assert.Equal(2, evidence.Commands.Count(item =>
            item.WorkspaceRole.StartsWith("candidate", StringComparison.Ordinal)));
    }

    /// <summary>
    /// AGT-3089: entries written before this change (parser version 3) and an
    /// unrun test-failures result (exit 1, no failure name) are both cache
    /// misses. The baseline executes again in the next attempt.
    /// </summary>
    [Theory]
    [InlineData("parser version 3")]
    [InlineData("exit 1 without failures")]
    public async Task Unusable_baseline_cache_entry_is_executed_again_instead_of_reused(string variant)
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = BaselineCommand(
            "if grep -q subject product.txt; then " +
            "printf '  Failed Product.ExistingFailure [1 ms]\\n  Failed Product.NewFailure [1 ms]\\n'; " +
            "else printf '  Failed Product.ExistingFailure [1 ms]\\n'; fi; exit 1");
        var first = Workspace(
            "attempt-unusable-fill",
            subjectSha,
            [command],
            26224,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        if (variant == "parser version 3")
            RewriteBaselineCacheEntries(first.BaselineCacheRoot, parserVersion: 3);
        else
            RewriteBaselineCacheEntries(first.BaselineCacheRoot, exitCode: 1, clearFailures: true);

        var second = Workspace(
            "attempt-unusable-miss",
            subjectSha,
            [command],
            26232,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        Assert.False(candidate.BaselineCacheHit);
        Assert.Null(candidate.BaselineReusedFromAttemptId);
        Assert.Equal(["Product.ExistingFailure"], candidate.PreExistingFailures);
        var baseline = Assert.Single(evidence.Commands, item =>
            item is { Phase: "verification" } && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal));
        Assert.Null(baseline.BaselineReusedFromAttemptId);
        Assert.Equal("attempt-unusable-miss", baseline.AttemptId);
        Assert.Contains(
            ReviewBaselineReuse.ExecutedInThisAttempt,
            Assert.Single(evidence.Verdicts).Summary,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-3089 Expected 5 (AGT-3033 shape on an upgraded worker): the host
    /// still holds a version-3 entry with exit 1 and no failures for the key.
    /// The worker ignores it, builds the baseline before its --no-build test,
    /// finds it green, and the clean repeat reproduces both failures, so the
    /// delivery is charged with both names.
    /// </summary>
    [Fact]
    public async Task Upgraded_worker_ignores_an_unrun_cached_baseline_and_charges_the_reproduced_failures()
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            ["Fixture.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["Fixture.cs"] = "public class Fixture { public int Value => 1; }",
        });
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/clock-guard", "product.txt", "subject product");
        IReadOnlyList<ReviewCommandDto> plan =
        [
            IsolatedBuildPlan()[0],
            new("verify-test", "test", PosixShell.RequirePath(),
                ["-c",
                    "test -f bin/Debug/net10.0/Fixture.dll || " +
                    "{ printf 'The argument bin/Debug/net10.0/Fixture.dll is invalid.\\n' >&2; exit 1; }; " +
                    ": 'dotnet test --no-build'; " +
                    "if grep -q subject product.txt; then " +
                    "printf '  Failed Product.ClockGuard [1 ms]\\n  Failed Product.WaitsOn [1 ms]\\n'; exit 1; fi; " +
                    "printf 'Total tests: 1\\n'"],
                CompareToBaseline: true),
        ];
        var first = Workspace("attempt-clock-guard-fill", subjectSha, plan, 26240,
            resultRef: "refs/heads/task/clock-guard", integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        RewriteBaselineCacheEntries(
            first.BaselineCacheRoot, parserVersion: 3, exitCode: 1, clearFailures: true);

        var (second, subject) = Workspace("attempt-clock-guard", subjectSha, plan, 26248,
            resultRef: "refs/heads/task/clock-guard", integrationRef: "refs/heads/main");
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);
        var normalized = ReviewReportDiagnosisPolicy.Normalize(Report(evidence, second), subject.Plan);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("ProductFailure", normalized.Outcome);
        Assert.Equal(DeliveryFailureDiagnosis.Product, normalized.FailureClassification);
        var candidate = Assert.Single(evidence.Commands, item =>
            item is { StepId: "verify-test", Phase: "verification", WorkspaceRole: "candidate" });
        Assert.False(candidate.BaselineCacheHit);
        Assert.Equal(0, candidate.BaselineExitCode);
        // The baseline test exits 1 unless the DLL exists, so a green baseline
        // proves it was built before its --no-build run.
        Assert.Contains(evidence.Commands, item => item.StepId == "verify-test"
            && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal) && item.ExitCode == 0);
        Assert.Contains(evidence.Commands, item => item is
            { StepId: "verify-test", WorkspaceRole: "clean-repeat", ExitCode: > 0 });
        var verdict = Assert.Single(evidence.Verdicts, item => item.Aspect == "test");
        Assert.Equal("block", verdict.Status);
        Assert.Equal(DeliveryFailureDiagnosis.Product, verdict.Classification);
        Assert.Contains("Product.ClockGuard", verdict.Missing, StringComparison.Ordinal);
        Assert.Contains("Product.WaitsOn", verdict.Missing, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("same key", true)]
    [InlineData("other repository", false)]
    [InlineData("other baseline", false)]
    [InlineData("other command", false)]
    [InlineData("other toolchain", false)]
    [InlineData("other declaration", false)]
    [InlineData("old environment contract", false)]
    [InlineData("other environment contract", false)]
    [InlineData("missing envelope", false)]
    [InlineData("wrong measured declaration", false)]
    [InlineData("older parser", false)]
    [InlineData("parser version 3", false)]
    [InlineData("expired", false)]
    [InlineData("wrong mode", false)]
    [InlineData("test-failures exit 1 without failures", false)]
    [InlineData("test-failures exit 0 without failures", false)]
    [InlineData("test-failures exit 0 with zero tests", false)]
    [InlineData("test-failures exit 0 with test summary", true)]
    [InlineData("test-failures exit 1 with wrapper only", false)]
    [InlineData("exit-status exit 1", true)]
    public void Baseline_cache_reuse_decision_matrix(string variant, bool reusable)
    {
        var now = new DateTime(2026, 9, 15, 20, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromHours(24), ReviewBaselineResultCache.MaximumAge);
        var key = new ReviewBaselineCacheKey("repo", new string('a', 40), "command", "toolchain",
            TestEnvelope.DeclaredDigest(TestEnvelope.EmptyEnvironment), ReviewBaselineResultCache.EnvironmentContractVersion);
        var entry = Entry(key, now.AddHours(-2));
        var mode = ReviewBaselineModes.TestFailures;
        entry = variant switch
        {
            "same key" => entry,
            "other repository" => entry with { RepositoryId = "other-repo" },
            "other baseline" => entry with { BaselineSha = new string('b', 40) },
            "other command" => entry with { CommandHash = "other-command" },
            "other toolchain" => entry with { ToolchainFingerprint = "other-toolchain" },
            "other declaration" => entry with { DeclaredEnvironmentDigest = "other-declaration" },
            "old environment contract" => entry with { DeclaredEnvironmentDigest = null, EnvironmentContractVersion = 0 },
            "other environment contract" => entry with { EnvironmentContractVersion = key.EnvironmentContractVersion + 1 },
            "missing envelope" => entry with { Envelope = null },
            "wrong measured declaration" => entry with
                { Envelope = entry.Envelope! with { DeclaredEnvironmentDigest = "candidate-declaration" } },
            "older parser" => entry with { ParserVersion = 2 },
            "parser version 3" => entry with { ParserVersion = 3 },
            "expired" => entry with { CreatedAt = now.AddHours(-25) },
            "wrong mode" => entry with { BaselineMode = ReviewBaselineModes.ExitStatus },
            // AGT-3089: "The argument ... is invalid" exited 1 and ran no test.
            "test-failures exit 1 without failures" => entry with { ExitCode = 1, Failures = [] },
            "test-failures exit 0 without failures" => entry with { ExitCode = 0, Failures = [] },
            "test-failures exit 0 with zero tests" => entry with
            {
                ExitCode = 0,
                Failures = [],
                StdOut = "Passed! - Failed: 0, Passed: 0, Skipped: 0, Total: 0",
            },
            "test-failures exit 0 with test summary" => entry with
            {
                ExitCode = 0,
                Failures = [],
                StdOut = "Passed! - Failed: 0, Passed: 12, Skipped: 0, Total: 12",
            },
            "test-failures exit 1 with wrapper only" => entry with
            {
                Failures = ["npm script test"],
                StdOut = "npm ERR! test failed",
            },
            "exit-status exit 1" => entry with
            {
                BaselineMode = mode = ReviewBaselineModes.ExitStatus,
                ExitCode = 1,
                Failures = [],
            },
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null),
        };

        Assert.Equal(
            reusable,
            ReviewBaselineResultCache.IsReusable(entry, key, CurrentParserVersion, mode, now));
    }

    [Fact]
    public void Baseline_cache_path_binds_declaration_and_environment_contract()
    {
        var key = new ReviewBaselineCacheKey("repo", new string('a', 40), "command", "toolchain",
            "healthy-digest", ReviewBaselineResultCache.EnvironmentContractVersion);
        var path = ReviewBaselineResultCache.EntryPath(_root, key);

        Assert.NotEqual(path, ReviewBaselineResultCache.EntryPath(_root,
            key with { DeclaredEnvironmentDigest = "broken-digest" }));
        Assert.NotEqual(path, ReviewBaselineResultCache.EntryPath(_root,
            key with { EnvironmentContractVersion = 0 }));
    }

    [Fact]
    public async Task Baseline_cache_prune_drops_results_the_integration_branch_no_longer_contains()
    {
        var now = new DateTime(2026, 9, 15, 20, 0, 0, DateTimeKind.Utc);
        var root = Path.Combine(_root, "baseline-cache");
        var onBranch = new ReviewBaselineCacheKey("repo", new string('a', 40), "command", "toolchain",
            TestEnvelope.DeclaredDigest(TestEnvelope.EmptyEnvironment), ReviewBaselineResultCache.EnvironmentContractVersion);
        var rebasedAway = onBranch with { BaselineSha = new string('b', 40) };
        var stale = onBranch with { BaselineSha = new string('c', 40) };
        await ReviewBaselineResultCache.WriteAsync(
            ReviewBaselineResultCache.EntryPath(root, onBranch), Entry(onBranch, now.AddHours(-1)), default);
        await ReviewBaselineResultCache.WriteAsync(
            ReviewBaselineResultCache.EntryPath(root, rebasedAway), Entry(rebasedAway, now.AddHours(-1)), default);
        await ReviewBaselineResultCache.WriteAsync(
            ReviewBaselineResultCache.EntryPath(root, stale),
            Entry(stale, now.AddHours(-25)),
            default);

        var result = await ReviewBaselineResultCache.PruneAsync(
            root,
            "repo",
            (sha, _) => Task.FromResult(!sha.Equals(rebasedAway.BaselineSha, StringComparison.Ordinal)),
            now,
            _ => { },
            default);

        Assert.Equal(new ReviewBaselineCachePruneResult(3, 1, 1, 0), result);
        Assert.True(File.Exists(ReviewBaselineResultCache.EntryPath(root, onBranch)));
        Assert.False(File.Exists(ReviewBaselineResultCache.EntryPath(root, rebasedAway)));
        Assert.False(File.Exists(ReviewBaselineResultCache.EntryPath(root, stale)));
    }
}
