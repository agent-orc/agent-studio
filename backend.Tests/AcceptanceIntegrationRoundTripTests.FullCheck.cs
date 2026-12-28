using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    /// <summary>
    /// AGT-5490: the published facts name a full check only when it was green and
    /// its commit contains the delivery. Everything else says nothing.
    /// </summary>
    [Theory]
    [InlineData("green", "publication", false, true)]
    [InlineData("green", "later", false, true)]
    [InlineData("red", "publication", false, false)]
    [InlineData("inconclusive", "publication", false, false)]
    [InlineData(null, "publication", false, false)]
    [InlineData("green", "before", false, false)]
    [InlineData("green", "publication", true, false)]
    [Trait("Category", "MachineBound")]
    public void Full_check_is_named_only_when_green_complete_and_containing_the_delivery(
        string? status, string tested, bool omitsSuites, bool named)
    {
        var before = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
        RunGit(_repo, "checkout", "-q", "-B", "integration", "origin/develop");
        RunGit(_repo, "checkout", "-q", "-b", "delivery");
        File.WriteAllText(Path.Combine(_repo, "delivery.cs"), "// delivery\n");
        RunGit(_repo, "add", ".");
        RunGit(_repo, "commit", "-q", "-m", "delivery");
        var delivered = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "integration");
        RunGit(_repo, "merge", "-q", "--no-ff", "delivery", "-m", "Integrate delivery");
        var publication = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        File.WriteAllText(Path.Combine(_repo, "other.cs"), "// other card\n");
        RunGit(_repo, "add", ".");
        RunGit(_repo, "commit", "-q", "-m", "another card");
        var later = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");

        var runs = new PostMergeRunStore(Path.Combine(_tempDir, "full-check"));
        var deps = Build(delivered, postMergeRuns: runs);
        var project = new ProjectRegistry(deps.Configuration, NullLogger<ProjectRegistry>.Instance)
            .EnsureProjectForStorage(_watchPath, Project, DefaultWorkspace.Id).Id;
        var card = deps.Scanner.FindJob(TaskKey, _watchPath)!;
        TaskIntegrationStatus Published() => deps.Integration.BuildProjectionLookup([card])[card.TaskKey];

        // The first read fills the card memo; a check recorded later must still show.
        Assert.Equal(IntegrationStatuses.Integrated, Published().Status);
        Assert.Null(Published().FullCheck);

        var tip = tested switch { "before" => before, "later" => later, _ => publication };
        var finished = new DateTimeOffset(VerificationFixtureAtUtc);
        if (status is not null)
        {
            var run = new PostMergeRunRecord("full-1", Project, "nightly", tip, null, null, null, 1,
                ["full suite"], [], "running", finished.AddMinutes(-5), null)
            {
                SuiteSelection = new(["backend"], omitsSuites ? ["frontend"] : [], ["fixture"]),
            };
            Assert.NotNull(runs.Record(project, run));
            Assert.NotNull(runs.Record(project, run with
            {
                Status = status, FinishedAtUtc = finished, Verdicts = [new("full suite", status == "green" ? 0 : 1, false)],
            }));
        }

        var expected = named ? new TaskFullCheck("full-1", tip, finished) : null;
        Assert.Equal(expected, Published().FullCheck);
        // The second read answers from the memo.
        Assert.Equal(expected, Published().FullCheck);
    }
}
