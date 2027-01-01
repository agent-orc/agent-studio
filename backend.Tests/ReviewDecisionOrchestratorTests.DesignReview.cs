using AgentStudio.DecisionRecords;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public partial class ReviewDecisionOrchestratorTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Design_rule_change_is_recorded_and_a_pass_reaches_human_review_even_when_open(
        bool shadow)
    {
        const string slug = "design-rule-change";
        var repo = SeedCitedReviewRepository(slug, DesignReviewReferences.RulesPath);
        SeedReviewJobWithDone(slug, repository: repo);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            ["DesignReviewDecisions:Mode"] = shadow ? "Shadow" : "Active",
        }).Build();
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var records = new StudioDecisionStore(config, projects);
        var clock = new FakeTimeProvider();
        var coordinator = new TeamDecisionCoordinator(records, null!, clock);
        var decisions = new DesignReviewDecisions(records, coordinator, projects, clock, config, new NoDesignHolder());
        var orchestrator = BuildOrchestratorWithAspects(
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]", repository: repo,
            designDecisions: decisions);

        await orchestrator.TickOnceAsync(_workspace, default);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, slug)));
        var record = Assert.Single(records.List("card", slug));
        Assert.Equal(DesignReviewDecisions.RuleChange, record.Timeline[0].DesignGrounds!.DecisionKind);
        Assert.Equal(shadow, record.Timeline[0].DesignGrounds!.Shadow);
        Assert.Equal(!shadow, record.EscalatedToOwner());
        Assert.Equal(!shadow, DesignReviewDecisions.Blocks(record));
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);
        Assert.Contains("+// Delivery under review.", record.Timeline[0].DesignGrounds!.Diff);
        Assert.Equal(TeamDecisionRight.OwnerOnly, record.Timeline[^1].TeamDecision!.Right);
    }

    private sealed class NoDesignHolder : ITeamVerdictRunner
    {
        public TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct) =>
            throw new InvalidOperationException("The owner-only route cannot start a member call.");
    }
}
