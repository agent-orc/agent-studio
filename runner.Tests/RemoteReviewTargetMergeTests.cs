using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RemoteReviewTargetMergeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("product.txt")]
    [InlineData(" ")]
    [InlineData("carriage\rreturn.txt")]
    public async Task Repaired_target_measurement_stops_on_a_conflict_and_verifies_a_clean_merge(string? conflictPath)
    {
        if (OperatingSystem.IsWindows() && conflictPath is " " or "carriage\rreturn.txt") return;

        var root = Directory.CreateTempSubdirectory("review-target-tests-");
        try
        {
            var marker = Path.Combine(root.FullName, "repaired-target-ran");
            var (workspace, _, target) = await ConflictWorkspaceAsync(root.FullName, conflictPath, [LintStep(marker)]);

            var evidence = await workspace.ExecutePlanAsync(default);

            if (conflictPath is not null)
            {
                Assert.Equal(ReviewOutcomeKinds.DeliveryMergeConflict, evidence.Outcome);
                var conflict = Assert.IsType<ReviewTargetMergeConflictDto>(evidence.TargetMergeConflict);
                Assert.Equal(target, conflict.IntegrationTipSha);
                Assert.Equal(conflictPath, Assert.Single(conflict.Files));
                Assert.Equal(target, evidence.Workspace.IntegrationTipSha);
                Assert.StartsWith(conflict.Summary(), evidence.Summary, StringComparison.Ordinal);
                Assert.Empty(evidence.Commands);
                Assert.False(File.Exists(marker));
            }
            else
            {
                Assert.Equal(ReviewOutcomeKinds.IntegrationBranchDefect, evidence.Outcome);
                Assert.Single(evidence.Commands, command => command.WorkspaceRole == "target-merge");
                Assert.DoesNotContain(evidence.Commands, command => command.WorkspaceRole == "target-merge-repeat");
                Assert.True(File.Exists(marker));
            }
            Assert.Empty(Directory.EnumerateDirectories(workspace.AttemptRoot, "target-merge-*"));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>
    /// AGT-5044: AGT-4978, AGT-4984 and AGT-5024 conflicted with develop. The
    /// repaired-target measurement of an earlier red step stopped the plan, so
    /// the required step never ran, and settlement turned the merge round into
    /// "The planned command needs one candidate result."
    /// </summary>
    [Fact]
    public async Task Target_merge_conflict_before_the_required_step_settles_as_merge_round_naming_the_stopping_step()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("review-target-tests-");
        try
        {
            const string testClass = "Example.RequiredTests";
            const string filter = "FullyQualifiedName~" + testClass + ".";
            var required = new ReviewCommandDto("verify-required-7be870d99f20f0949bd02007", "build-tests", "sh",
                ["-lc", $"dotnet test --no-build --filter \"{filter}\""], CompareToBaseline: true,
                BaselineMode: ReviewBaselineModes.TestFailures, RequiredTests: new(filter, [testClass]));
            var lint = LintStep(Path.Combine(root.FullName, "repaired-target-ran"));
            var (workspace, subject, target) = await ConflictWorkspaceAsync(root.FullName, "product.txt", [lint, required]);

            var evidence = await workspace.ExecutePlanAsync(default);

            Assert.Equal(ReviewOutcomeKinds.DeliveryMergeConflict, evidence.Outcome);
            Assert.Empty(evidence.Commands);
            Assert.Contains($"Step '{lint.StepId}' stopped the review", evidence.Summary, StringComparison.Ordinal);
            var report = new ReviewReportRequest("runner", "instance", "lease", 1, "review-report:attempt:1",
                evidence.Outcome, null, evidence.Summary, evidence.Workspace, workspace.EnvironmentEvidence(),
                evidence.Commands, evidence.Artifacts, evidence.Verdicts)
            {
                TargetMergeConflict = evidence.TargetMergeConflict,
            };
            Assert.True(ReviewTargetMergeConflictDto.IsValid(report, subject.Plan));
            Assert.Equal(target, report.TargetMergeConflict!.IntegrationTipSha);

            var settled = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(report, subject.Plan);

            Assert.Same(report, settled);
            // A report the old settlement accepted replays to its original payload.
            var replay = AgentStudio.OrchestrationDecisions.ReviewMeasurementPolicy.NormalizeReport(
                report, subject.Plan, replayInfrastructureOutcome: true);
            Assert.Equal(ReviewOutcomeKinds.ReviewInfra, replay.Outcome);
            Assert.Equal(ReviewRequiredTestPolicy.Incomplete, replay.FailureClassification);
        }
        finally { root.Delete(recursive: true); }
    }

    private static ReviewCommandDto LintStep(string marker)
        => new("verify-lint", "lint", PosixShell.RequirePath(),
            ["-c", "test -f repaired.txt && touch \"$1\"", "lint", marker],
            CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus);

    /// <summary>
    /// A delivery whose lint step is red on the merge base, with a repaired
    /// integration tip; <paramref name="conflictPath"/> also edits that file on the tip.
    /// </summary>
    private static async Task<(RemoteReviewWorkspace Workspace, ReviewSubjectDto Subject, string Target)> ConflictWorkspaceAsync(
        string root, string? conflictPath, IReadOnlyList<ReviewCommandDto> commands)
    {
        var seed = Path.Combine(root, "seed");
        await GitAsync(root, "init", "-b", "main", seed);
        await CommitAsync(seed, "base.txt", "merge base");
        await GitAsync(seed, "checkout", "-b", "delivery");
        var delivery = await CommitAsync(seed, conflictPath ?? "product.txt", "delivery");
        await GitAsync(seed, "checkout", "main");
        await CommitAsync(seed, "repaired.txt", "repair lint on the integration target");
        var target = conflictPath is null
            ? await GitAsync(seed, "rev-parse", "HEAD")
            : await CommitAsync(seed, conflictPath, "integration edit");
        var origin = Path.Combine(root, "origin.git");
        await GitAsync(seed, "clone", "--bare", seed, origin);

        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var subject = new ReviewSubjectDto("subject", "task", "coding-run", TaskServerClient.RepositoryIdentity(origin)!,
            origin, delivery, "refs/heads/delivery", null, null, "coding-host", "policy",
            new ReviewPlanDto(commands, commands.Select(command => command.Aspect).Distinct().ToArray(),
                IntegrationRef: "refs/heads/main"), now);
        var lease = new ReviewLeaseDto("lease", "attempt", subject.SubjectId, "runner", "instance", "host",
            1, now, now.AddMinutes(2), "active", "review-target-f1", 26104);
        var options = new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "runner",
            RunnerName = "runner",
            Hostname = "host",
            BackendName = "remote-review",
            Role = "review",
            WorkDir = Path.Combine(root, "coding"),
            ReviewWorkDir = Path.Combine(root, "review"),
            ReviewTempBase = Path.Combine(root, "t"),
            BaseBranch = "main",
            ClaudeCliBin = "unused",
            TtlSeconds = 120,
            HeartbeatSeconds = 30,
        };
        var workspace = new RemoteReviewWorkspace(options, subject, lease, _ => { },
            utcNow: () => clock.GetUtcNow().UtcDateTime);
        await workspace.PrepareAsync(null!, default);
        return (workspace, subject, target);
    }

    private static async Task<string> CommitAsync(string repo, string file, string content)
    {
        await File.WriteAllTextAsync(Path.Combine(repo, file), content);
        await GitAsync(repo, "add", "--", file);
        await GitAsync(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", content);
        return await GitAsync(repo, "rev-parse", "HEAD");
    }

    private static async Task<string> GitAsync(string repo, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, repo);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut.Trim();
    }
}
