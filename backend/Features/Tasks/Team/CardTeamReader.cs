using AgentStudio.DecisionRecords;
using AgentStudio.MorningRound;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.TeamMembers;
using AgentStudio.Tokens;

namespace AgentStudio.Tasks;

/// <summary>Reads the facts behind <see cref="CardTeamResponse"/> (AGT-5870). It starts no Git process and no model call.</summary>
public sealed class CardTeamReader(CardConditionStore conditions, CardDeliveryReader deliveries, CardCostService costs,
    TeamMemberActivationStore activations, ITeamMemberPresentations presentations, StudioDecisionStore decisions)
{
    /// <param name="integration">The published Git verdict of the card; null before the first Git read.</param>
    /// <param name="withCost">False for a session that may not read the usage of a card.</param>
    internal CardTeamResponse Read(TaskInfo card, ProjectRecord project, TaskIntegrationStatus? integration, bool withCost, bool mayCheck)
    {
        var verdicts = CardReviewVerdicts.Read(card);
        var rounds = verdicts.Select(CardStatementPolicy.Round).ToArray();
        var answers = conditions.Read(card, verdicts);
        var instances = activations.Instances(project.WorkspaceId);
        var looks = presentations.For(project.WorkspaceId, project.Id);

        var statements = new List<CardStatement>();
        Add(RoundTeam.QualityLead, _ => CardStatementPolicy.Quality(rounds, answers));
        CardTeamRecommendation? recommendation = null;
        Add(RoundTeam.ReviewLead, member =>
        {
            var verdict = AcceptanceVerdict(card, RoundTeam.InstanceOf(member), verdicts.LastOrDefault()?.FinishedAt);
            if (verdict is not null)
                recommendation = new(RoundTeam.InstanceOf(member), NameOf(member), verdict.Choice, verdict.At);
            return CardStatementPolicy.Review(rounds, verdict);
        });
        Add(RoundTeam.ReleaseManager, _ => CardStatementPolicy.Release(deliveries.Read(card, project.Id, integration)));
        if (withCost)
            Add(RoundTeam.CostController, _ => CardStatementPolicy.Cost(costs.ReadFigure(card), costs.ReadMedian(card), CardCostService.ComparedDays));
        return CardStatementPolicy.WithRevision(new("", statements, recommendation, answers, rounds, mayCheck));

        void Add(string role, Func<TeamMemberActivationV1, CardStatementPolicy.Words> words)
        {
            if (RoundTeam.MemberOf(role, project.Id, instances) is { } member)
                statements.Add(CardStatementPolicy.Statement(role, role == RoundTeam.ReviewLead ? "Review lead" : member.Descriptor.Title, RoundTeam.InstanceOf(member), NameOf(member),
                    looks.View(RoundTeam.InstanceOf(member))?.PortraitUrl, words(member)));
        }
    }

    internal static string NameOf(TeamMemberActivationV1 member) => member.Name ?? member.DisplayName ?? member.Descriptor.Title;

    /// <summary>The latest verdict of the member on this card. One given before the latest review answers an older delivery.</summary>
    private CardStatementPolicy.Verdict? AcceptanceVerdict(TaskInfo card, string memberId, DateTimeOffset? reviewedAt)
        => decisions.List("card", card.Key ?? card.Id)
            .Where(record => record.Timeline[0].AcceptanceGrounds is { } grounds && grounds.TaskId == card.Id
                && WatchPathComparison.PathsEqual(grounds.WatchPath, card.WatchPath)
                && record.Timeline.All(step => step.Kind != "acceptance-superseded"))
            .SelectMany(record => record.Timeline)
            .Where(step => step.TeamDecision is { Role: TeamDecisionCoordinator.First or TeamDecisionCoordinator.SecondOpinion } team
                && team.MemberId == memberId && step.Choice is AcceptanceTeamDecisions.Accept or AcceptanceTeamDecisions.Reject)
            .Select(step => new CardStatementPolicy.Verdict(step.Choice!, step.Reasons ?? "",
                new DateTimeOffset(DateTime.SpecifyKind(step.AtUtc, DateTimeKind.Utc))))
            .Where(verdict => reviewedAt is null || verdict.At >= reviewedAt).MaxBy(verdict => verdict.At);
}
