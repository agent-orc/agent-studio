using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal sealed record TeamChatOpinionRelations(string? Giver, string? DisputeDecider);

/// <summary>
/// One second opinion asked in the chat (AGT-5103). <c>QuestionTurnId</c> is the user turn both
/// members answer. <c>ProposalDecisionId</c> names the record the proposal of a member already has.
/// </summary>
internal sealed record TeamChatOpinionRequest(TeamScope Team, TeamMemberActivationV1 Member, string Question,
    string ContextKey, string QuestionTurnId, string? CardKey, IReadOnlyList<StudioDecisionOption> Outcomes,
    string? ProposalDecisionId = null);

internal sealed record TeamChatOpinionOverride(string DecisionId, int ExpectedSteps, string Choice, string Reason, string Owner);

public sealed partial class TeamDecisionCoordinator
{
    internal const string ChatOpinion = "team-chat-opinion";

    // A second opinion on a chat answer applies no effect, so it is no operation a team file grants.
    // Resolve reads the member's relations for it and leaves the right with the owner.
    private const string ChatOpinionKind = "chat.answer";

    TeamChatOpinionRelations ITeamChatDecisionCoordinator.ReadOpinionRelations(TeamScope team, TeamMemberActivationV1 member)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        var resolution = ReadChatTeam(team, member, (scope, member) => teams.Resolve(scope, member, ChatOpinionKind));
        var giver = resolution?.SecondOpinionGiver is { } named && named != id ? named : null;
        var decider = resolution?.DisputeDecider is { } third && third != id && third != giver ? third : null;
        return new(giver, decider);
    }

    string? ITeamChatDecisionCoordinator.OpenOpinion(TeamChatOpinionRequest request)
    {
        if (request.ProposalDecisionId is { } proposal) return records.Read(proposal)?.Id;

        for (var attempt = 1; ; attempt++)
        {
            var source = OpinionSource(request.ContextKey, request.QuestionTurnId, attempt);
            if (records.FindId(source) is { } id)
            {
                var record = records.Read(id)!;
                // Without a second opinion the exchange may be asked again; its record stays as it was.
                if (!OpinionFinished(record)) return id;
                if (OpinionSteps(record).Any(step => step.TeamDecision!.UnavailableRole == SecondOpinion)) continue;
                return null;
            }
            var member = request.Member.InstanceId ?? request.Member.TeamMemberId;
            var now = clock.GetUtcNow().UtcDateTime;
            return records.Create(source, request.Team.ProjectId, request.Question, request.Outcomes, new()
            {
                CardKeys = request.CardKey is null ? [] : [request.CardKey],
                TeamMemberIds = [member],
            }, new(ChatOpinion, now, StudioDecisionStatuses.Open, null, "A second opinion was asked in the chat.", []))!;
        }
    }

    Task<TeamDecisionResult> ITeamChatDecisionCoordinator.DecideOpinionAsync(TeamChatOpinionRequest request,
        string decisionId, ITeamVerdictRunner runner, CancellationToken ct)
    {
        var revision = request.QuestionTurnId;
        var proposal = request.ProposalDecisionId is not null;
        var outcomes = request.Outcomes.Select(option => option.Id).ToArray();
        var decision = new TeamDecisionRequest(decisionId, request.Team, request.Member.InstanceId ?? request.Member.TeamMemberId,
            proposal ? records.Read(decisionId)?.Timeline[0].TeamDecision?.DecisionKind ?? ChatOpinionKind : ChatOpinionKind,
            request.ContextKey, revision, outcomes, null, Shadow: false);
        return DecideAsync(decision, () =>
        {
            var resolution = ReadChatTeam(request.Team, request.Member, (scope, member) => teams.Resolve(scope, member, decision.DecisionKind))
                ?? throw new SecurityOperationException(404, "team-definition-member-not-found",
                    "This team member is missing from the team definition.");
            // The named dispute decider is asked once. Without one, a split goes to the owner.
            return (Plan(resolution, outcomes) with
            {
                Right = TeamDecisionRight.WithSecondOpinion,
                EscalationPath = [TeamDecisionRight.Owner],
                Note = proposal ? null : "A second opinion was asked in the chat.",
                // A supported proposal still waits for the person who approves it.
                AwaitApplication = proposal,
            }, resolution.TeamVersion);
        }, runner, () => revision, null, ct);
    }

    bool ITeamChatDecisionCoordinator.OverrideOpinion(TeamChatOpinionOverride request)
    {
        if (records.Read(request.DecisionId) is not { } record || !OpinionFinished(record)
            || !record.Options.Any(option => option.Id == request.Choice)) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        var recipients = OpinionSteps(record).SelectMany(step => step.Deciders).Where(decider => decider.Kind == "team-member")
            .Select(decider => StudioDecisionContext.MemberKey(decider.Identity)).Distinct(StringComparer.Ordinal).ToArray();
        return records.Override(record, request.ExpectedSteps,
            new("owner-override", now, StudioDecisionStatuses.Overridden, request.Choice, request.Reason,
                [new("owner", request.Owner, request.Choice, now)],
                OverrideReference: "override:" + request.ExpectedSteps.ToString(CultureInfo.InvariantCulture)), recipients);
    }

    internal static string OpinionSource(string contextKey, string questionTurnId, int attempt) =>
        StudioDecisionWriter.Source(ChatOpinion, contextKey, questionTurnId, attempt.ToString(CultureInfo.InvariantCulture));

    /// <summary>The coordinator steps of the exchange, without the proposal step a record may start with.</summary>
    internal static IEnumerable<StudioDecisionStep> OpinionSteps(StudioDecisionRecord record) =>
        record.Timeline.Where(step => step.TeamDecision is { Role: not Proposal });

    internal static bool OpinionFinished(StudioDecisionRecord record) =>
        OpinionSteps(record).Any(step => step.TeamDecision!.Role is Outcome or StaleRevision);
}
