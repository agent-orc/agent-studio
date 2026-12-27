using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5335: the host-failure checks of the first run also cover the baseline
/// run, the missing-report retry and the baseline store.
/// </summary>
public sealed partial class RemoteReviewWorkspaceBaselineCacheTests : RemoteReviewWorkspaceTests
{
    [Fact]
    public async Task Baseline_that_loses_its_tmp_mount_is_a_host_failure_and_is_not_stored()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = ExitStatusBuild($"printf '{TmpTeardownSignature}\\n' >&2; exit 1");
        var (workspace, _) = Workspace("attempt-lost-tmp", subjectSha, [command], 26610,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ReviewInfraAttributionPolicy.TmpMountTornDownClassification, exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence!.Outcome);
        Assert.Contains("Baseline review command 'verify-build'", exception.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Stored_baseline_with_tmp_teardown_mark_is_not_reused_and_a_broken_build_still_blocks()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var marker = Path.Combine(_root, "merge-base-red");
        await File.WriteAllTextAsync(marker, "red");
        var command = ExitStatusBuild($"if [ -f '{marker}' ]; then exit 1; fi; exit 0");
        var first = Workspace("attempt-red-fill", subjectSha, [command], 26620,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main").Workspace;
        await first.PrepareAsync(null!, default);
        await first.ExecutePlanAsync(default);
        await first.CleanupAsync();
        // An entry stored before AGT-5335 from a run that lost /tmp.
        foreach (var path in Directory.EnumerateFiles(first.BaselineCacheRoot, "*.json", SearchOption.AllDirectories))
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            node["StdErr"] = TmpTeardownSignature;
            File.WriteAllText(path, node.ToJsonString());
        }
        File.Delete(marker);

        var second = Workspace("attempt-red-reuse", subjectSha, [command], 26630,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main").Workspace;
        await second.PrepareAsync(null!, default);
        var evidence = await second.ExecutePlanAsync(default);

        var candidate = CandidateVerification(evidence);
        Assert.False(candidate.BaselineCacheHit);
        Assert.Equal(0, candidate.BaselineExitCode);
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("block", Assert.Single(evidence.Verdicts).Status);
    }

    [Fact]
    public void Baseline_cache_rejects_exit_status_entries_with_a_host_failure_mark()
    {
        // clock-independent: IsReusable receives this instant as its "now".
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        var key = new ReviewBaselineCacheKey("repo", new string('a', 40), "command", "toolchain",
            TestEnvelope.DeclaredDigest(TestEnvelope.EmptyEnvironment), ReviewBaselineResultCache.EnvironmentContractVersion);
        var red = Entry(key, now.AddHours(-1)) with
        {
            BaselineMode = ReviewBaselineModes.ExitStatus,
            ExitCode = 1,
            Failures = [],
            StdOut = "error CS1002: ; expected",
            StdErr = string.Empty,
        };

        Assert.True(ReviewBaselineResultCache.IsReusable(
            red, key, CurrentParserVersion, ReviewBaselineModes.ExitStatus, now));
        Assert.False(ReviewBaselineResultCache.IsReusable(
            red with { StdErr = TmpTeardownSignature }, key, CurrentParserVersion, ReviewBaselineModes.ExitStatus, now));
        Assert.False(ReviewBaselineResultCache.IsReusable(
            red with { ExitCode = 127 }, key, CurrentParserVersion, ReviewBaselineModes.ExitStatus, now));
    }

    [Theory]
    [InlineData("printf '" + TmpTeardownSignature + "\\n' >&2; exit 1", "TmpMountTornDown")]
    [InlineData("exit 127", "ToolUnavailable")]
    public async Task Report_retry_that_fails_for_a_host_reason_does_not_block(string retryScript, string classification)
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/host-retry", "backend.Tests.csproj", "<Project />");
        var marker = Path.Combine(_root, "first-run-done");
        var command = BaselineCommand(
            $"if [ -f '{marker}' ]; then {retryScript}; fi; touch '{marker}'; printf 'custom check passed\\n'",
            reportPassingTest: false);
        var (workspace, _) = Workspace("attempt-host-retry-" + classification, subjectSha, [command], 26640,
            resultRef: "refs/heads/task/host-retry", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(classification, exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence!.Outcome);
        Assert.Contains("Review report retry 'verify-2'", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(exception.Evidence.Verdicts, verdict => verdict.Status == "block");
    }

    [Fact]
    public async Task Broken_build_against_a_green_baseline_still_blocks()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = ExitStatusBuild("exit 0");
        var (workspace, _) = Workspace("attempt-broken-build", subjectSha, [command], 26660,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("block", Assert.Single(evidence.Verdicts).Status);
        Assert.Single(Directory.EnumerateFiles(workspace.BaselineCacheRoot, "*.json", SearchOption.AllDirectories));
    }
}

public abstract partial class RemoteReviewWorkspaceTests
{
    private protected const string TmpTeardownSignature =
        // No apostrophe: the signature is printed inside single shell quotes.
        "MSB1025: Startup of the MSBuild node communication pipe failed: " +
        "SocketException (99): Cannot assign requested address";

    private protected static ReviewCommandDto ExitStatusBuild(string baselineScript)
        => new("verify-build", "build", PosixShell.RequirePath(),
            ["-c", $"case \"$PWD\" in *baseline-*) {baselineScript};; esac; " +
                   "if grep -q subject product.txt; then echo 'error CS1002: ; expected'; exit 1; fi"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus);
}
