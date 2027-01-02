using AgentStudio.Projects;
using AgentStudio.Review;
using AgentStudio.Tokens;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5867: one read for the six figures of Overview. It asks the services of the tabs and starts no Git
/// process and no model call. A Git fact that is not stored yet is queued, and its figure stays null.
/// </summary>
public sealed class CardFiguresReader(GitCardFactReader git, ProjectSettingsService settings, CardTestsReader tests,
    CardDeliveryReader deliveries, CardCostService costs, ProjectCycleTimeService cycleTime)
{
    /// <param name="integration">The published Git verdict of the card; null before the first Git read.</param>
    /// <param name="withCost">False for a session that may not read the usage of a card.</param>
    internal (CardFiguresResponse Figures, GitPublishedFacts? Facts, bool Warming) Read(TaskInfo card, string projectId,
        TaskIntegrationStatus? integration, bool withCost)
    {
        var facts = TaskGitFactReads.Facts(git, card, settings);
        TaskChangeFiles? files = null;
        var warming = facts is null;
        if (facts is not null)
        {
            var misses = new List<GitFactWork>();
            if (TaskGitFactReads.Change(card, facts, misses) is { } change)
                files = TaskGitFactReads.ChangeFiles(git, facts, change, misses);
            warming = TaskGitFactReads.Queue(git, card, misses);
        }
        var (tested, _, testsWarming) = tests.Read(card);
        var figures = CardFiguresPolicy.Figures(warming ? null : new(files), testsWarming ? null : tested,
            deliveries.Read(card, projectId, integration), withCost ? costs.ReadFigure(card) : null,
            cycleTime.BuildTask(card.ProjectName, card.Id)?.Response?.Phases);
        return (figures, facts, warming || testsWarming);
    }
}
