using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-4753: key composition and the pure reuse, publish and summary rules.</summary>
public sealed class ReviewVerifyReceiptPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
    private static readonly ReviewVerifyReceiptKeyDto Key = new(
        "github.com/example/repo", new string('a', 40), "build", "command", "toolchain", "linux-x64");

    [Theory]
    [InlineData("repository")]
    [InlineData("tree")]
    [InlineData("step")]
    [InlineData("command")]
    [InlineData("toolchain")]
    [InlineData("host class")]
    public void Every_key_member_changes_the_digest(string member)
    {
        var changed = member switch
        {
            "repository" => Key with { RepositoryId = "github.com/example/other" },
            "tree" => Key with { TreeHash = new string('b', 40) },
            "step" => Key with { StepId = "release-build" },
            "command" => Key with { CommandDigest = "command-with-other-arguments" },
            "toolchain" => Key with { ToolchainDigest = "other-sdk" },
            "host class" => Key with { HostClass = "linux-arm64" },
            _ => throw new ArgumentOutOfRangeException(nameof(member), member, null),
        };

        Assert.NotEqual(Key.Digest(), changed.Digest());
    }

    [Fact]
    public void The_tree_hash_case_does_not_change_the_key()
    {
        var lower = Key with { TreeHash = "abcdef" + new string('0', 34) };
        Assert.Equal(lower.Digest(), (lower with { TreeHash = lower.TreeHash.ToUpperInvariant() }).Digest());
        Assert.Equal(Key.Digest(), (Key with { }).Digest());
    }

    [Theory]
    [InlineData("same key", true)]
    [InlineData("other tree", false)]
    [InlineData("other toolchain", false)]
    [InlineData("red result", false)]
    [InlineData("expired", false)]
    [InlineData("malformed tree", false)]
    public void Reuse_decision_matrix(string variant, bool reusable)
    {
        var receipt = Receipt(Key);
        var (offered, wanted) = variant switch
        {
            "same key" => (receipt, Key),
            "other tree" => (receipt, Key with { TreeHash = new string('b', 40) }),
            "other toolchain" => (receipt, Key with { ToolchainDigest = "other-sdk" }),
            "red result" => (receipt with { ExitCode = 1 }, Key),
            "expired" => (receipt with { ExpiresAt = Now.AddTicks(-1) }, Key),
            "malformed tree" => (receipt with { Key = Key with { TreeHash = "not-a-tree" } },
                Key with { TreeHash = "not-a-tree" }),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null),
        };

        Assert.Equal(reusable, ReviewVerifyReceiptPolicy.IsReusable(offered, wanted, Now));
    }

    [Fact]
    public void Only_executed_candidate_tool_results_with_their_own_exit_code_are_published()
    {
        var commands = new[]
        {
            Evidence("green", 0),
            Evidence("red", 1),
            Evidence("missing-tool", 127),
            Evidence("killed", 0) with { Signal = "stalled" },
            Evidence("no-key", 0) with { VerifyReceipt = null },
            Evidence("reused", 0, reusedFrom: "attempt-old"),
            Evidence("aspect", 0) with { ExecutionKind = ReviewCommandKinds.AgentAspect },
            Evidence("repeat", 0) with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat" },
            Evidence("merged", 0) with { MergedTestRun = new(["merged", "merged-sibling"], "filter") },
            Evidence("flaky-pass", 0) with { RetryPerformed = true, FlakyQuarantinedFailures = ["T.Flaky"] },
        };

        var published = ReviewVerifyReceiptPolicy.PublishableResults(commands);

        Assert.Equal(["green", "red", "merged"], published.Select(result => result.Key.StepId));
        Assert.Equal(90_000, published[0].DurationMs);
        // A combined test run's time is shared between the steps it covered.
        Assert.Equal(45_000, published[2].DurationMs);
    }

    [Fact]
    public void The_summary_names_each_reused_command_and_the_minutes_it_saved()
    {
        var commands = new[]
        {
            Evidence("build", 0, reusedFrom: "attempt-a", originalMs: 900_000, redRuns: 1),
            Evidence("release-build", 0, reusedFrom: "attempt-a", originalMs: 905_500),
            Evidence("lint", 0),
            Evidence("test", 1, contradicts: "attempt-a"),
            Evidence("killed", 137, contradicts: "attempt-a"),
        };

        var summary = ReviewVerifyReceiptPolicy.Summarize(commands)!;

        Assert.Equal(["build", "release-build"], summary.Reused.Select(item => item.StepId));
        Assert.Equal("attempt-a", summary.Reused[0].SourceAttemptId);
        Assert.Equal("review-host-a", summary.Reused[0].SourceHostId);
        Assert.Equal(1, summary.Reused[0].RecordedRedRuns);
        Assert.Equal(1805, summary.SavedSeconds);
        Assert.Equal(new ReviewVerifyReceiptConflictNoteDto("test", "attempt-a", 1), Assert.Single(summary.Conflicts));
        Assert.Null(ReviewVerifyReceiptPolicy.Summarize([Evidence("lint", 0)]));
    }

    [Fact]
    public void Aspects_and_required_test_controls_are_never_reused()
    {
        Assert.True(ReviewVerifyReceiptReuse.IsEligible(new("build", "build-tests", "sh", ["-c", "true"])));
        Assert.False(ReviewVerifyReceiptReuse.IsEligible(new("aspect", "code-quality", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect)));
        Assert.False(ReviewVerifyReceiptReuse.IsEligible(new("required", "build-tests", "dotnet", ["test"],
            RequiredTests: new ReviewTestSelectionDto("FullyQualifiedName~X", ["X"]))));
    }

    [Fact]
    public void Preparation_is_skipped_only_when_every_pending_tool_step_is_reused()
    {
        ReviewCommandDto[] pending = [new("build", "build-tests", "sh", []), new("lint", "lint", "sh", [])];

        Assert.True(ReviewVerifyReceiptReuse.MaySkipPreparation(pending, ["build", "lint"]));
        Assert.False(ReviewVerifyReceiptReuse.MaySkipPreparation(pending, ["build"]));
        Assert.False(ReviewVerifyReceiptReuse.MaySkipPreparation([], []));
    }

    [Fact]
    public void A_build_stays_executed_while_its_no_build_test_executes()
    {
        var build = new ReviewCommandDto("verify-1", "build-tests", "sh", ["-lc", "dotnet build"]);
        var test = new ReviewCommandDto("verify-2", "build-tests", "sh", ["-lc", "dotnet test --no-build"]);
        var lint = new ReviewCommandDto("verify-3", "lint", "sh", ["-lc", "npm run lint"]);
        var plan = new ReviewPlanDto([build, test, lint], ["build-tests", "lint"]);

        Assert.Equal(
            ["verify-3"],
            ReviewVerifyReceiptReuse.WithoutBuildsOfExecutedTests(plan.Commands, plan, ["verify-1", "verify-3"]));
        Assert.Equal(
            ["verify-1", "verify-2", "verify-3"],
            ReviewVerifyReceiptReuse.WithoutBuildsOfExecutedTests(
                plan.Commands, plan, ["verify-1", "verify-2", "verify-3"]));
    }

    [Fact]
    public void Earlier_plans_keep_the_comparison_kind_and_dependency_marks()
    {
        var build = new ReviewCommandDto("compile", "build-tests", "sh", ["-lc", "custom build"],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus);
        var suite = new ReviewCommandDto("suite", "build-tests", "sh", ["-lc", "custom suite"],
            CompareToBaseline: true);
        IReadOnlyList<ReviewCommandDto> Replay(ReviewCommandDto test)
            => ReviewToolStepDependencies.PrerequisiteBuilds(new ReviewPlanDto([build, test], ["build-tests"]), test);

        Assert.Same(build, Assert.Single(Replay(suite)));
        Assert.Empty(Replay(suite with { DependsOn = [] }));
        Assert.Same(build, Assert.Single(Replay(suite with { DependsOn = ["missing"] })));
    }

    [Theory]
    [InlineData("dotnet test App.csproj", true)]
    [InlineData("dotnet test App.csproj --no-build", false)]
    [InlineData("npm test", false)]
    [InlineData("npx ng test", false)]
    [InlineData("bash ci.sh", false)]
    public void Only_a_self_building_test_can_skip_declared_builds(string invocation, bool selfBuilding)
    {
        var compile = new ReviewCommandDto("compile", "build-tests", "sh", ["-lc", "custom"])
            { VerifyKind = "Build", DependsOn = [] };
        var bundle = compile with { StepId = "bundle", DependsOn = ["compile"] };
        var other = compile with { StepId = "other", DependsOn = [] };
        var test = new ReviewCommandDto("suite", "build-tests", "sh", ["-lc", invocation], DependsOn: ["bundle"])
            { VerifyKind = "Test" };
        IReadOnlyList<ReviewCommandDto> Replay(ReviewCommandDto suite)
            => ReviewToolStepDependencies.PrerequisiteBuilds(
                new ReviewPlanDto([compile, other, bundle, suite], ["build-tests"]), suite);

        Assert.Empty(Replay(test with { DependsOn = [] }));
        var builds = Replay(test);
        if (selfBuilding) Assert.Empty(builds);
        else Assert.Equal([compile, bundle], builds);
        Assert.Empty(Replay(test with { VerifyKind = "Lint" }));
        Assert.Empty(Replay(test with
        {
            FileName = "dotnet", Arguments = ["test", "App.csproj"],
        }));
    }

    private static ReviewVerifyReceiptDto Receipt(ReviewVerifyReceiptKeyDto key)
        => new(key, 0, 60_000, Now.AddHours(-1), Now.AddHours(-1).AddMinutes(1), "out", "err",
            new string('c', 40), "attempt-a", "review-executor-a", "review-host-a", Now.AddHours(-1), Now.AddDays(13));

    private static ReviewCommandEvidenceDto Evidence(
        string stepId,
        int exitCode,
        string? reusedFrom = null,
        long originalMs = 0,
        int redRuns = 0,
        string? contradicts = null)
        => new ReviewCommandEvidenceDto(
            stepId, "build-tests", "sh", ["-c", stepId], new string('c', 40), new string('c', 40), new string('a', 40),
            Now, Now.AddSeconds(90), exitCode, null, "out-" + stepId, "err-" + stepId)
        {
            VerifyReceipt = new ReviewCommandVerifyReceiptDto(
                Key with { StepId = stepId }, reusedFrom, reusedFrom is null ? null : "review-executor-a",
                reusedFrom is null ? null : "review-host-a", originalMs, redRuns, contradicts),
        };
}
