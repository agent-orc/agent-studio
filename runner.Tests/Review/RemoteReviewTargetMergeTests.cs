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
            var seed = Path.Combine(root.FullName, "seed");
            await GitAsync(root.FullName, "init", "-b", "main", seed);
            await CommitAsync(seed, "base.txt", "merge base");
            await GitAsync(seed, "checkout", "-b", "delivery");
            var delivery = await CommitAsync(seed, conflictPath ?? "product.txt", "delivery");
            await GitAsync(seed, "checkout", "main");
            await CommitAsync(seed, "repaired.txt", "repair lint on the integration target");
            var target = conflictPath is null
                ? await GitAsync(seed, "rev-parse", "HEAD")
                : await CommitAsync(seed, conflictPath, "integration edit");
            var origin = Path.Combine(root.FullName, "origin.git");
            await GitAsync(seed, "clone", "--bare", seed, origin);

            var marker = Path.Combine(root.FullName, "repaired-target-ran");
            var command = new ReviewCommandDto("verify-lint", "lint", PosixShell.RequirePath(),
                ["-c", "test -f repaired.txt && touch \"$1\"", "lint", marker],
                CompareToBaseline: true, BaselineMode: ReviewBaselineModes.ExitStatus);
            var clock = new FakeTimeProvider();
            var now = clock.GetUtcNow().UtcDateTime;
            var subject = new ReviewSubjectDto("subject", "task", "coding-run", TaskServerClient.RepositoryIdentity(origin)!,
                origin, delivery, "refs/heads/delivery", null, null, "coding-host", "policy",
                new ReviewPlanDto([command], ["lint"], IntegrationRef: "refs/heads/main"), now);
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
                WorkDir = Path.Combine(root.FullName, "coding"),
                ReviewWorkDir = Path.Combine(root.FullName, "review"),
                ReviewTempBase = Path.Combine(root.FullName, "t"),
                BaseBranch = "main",
                ClaudeCliBin = "unused",
                TtlSeconds = 120,
                HeartbeatSeconds = 30,
            };
            var workspace = new RemoteReviewWorkspace(options, subject, lease, _ => { },
                utcNow: () => clock.GetUtcNow().UtcDateTime);
            await workspace.PrepareAsync(null!, default);

            var evidence = await workspace.ExecutePlanAsync(default);

            if (conflictPath is not null)
            {
                Assert.Equal(ReviewOutcomeKinds.DeliveryMergeConflict, evidence.Outcome);
                var conflict = Assert.IsType<ReviewTargetMergeConflictDto>(evidence.TargetMergeConflict);
                Assert.Equal(target, conflict.IntegrationTipSha);
                Assert.Equal(conflictPath, Assert.Single(conflict.Files));
                Assert.Equal(target, evidence.Workspace.IntegrationTipSha);
                Assert.Equal(conflict.Summary(), evidence.Summary);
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
