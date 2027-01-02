using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal sealed record TeamChatProposal(string Id, string Kind, JsonElement Args, string Rationale, string Effect);

internal sealed record TeamChatProposalRequest(TeamScope Team, TeamMemberActivationV1 Member, string Operation,
    TeamChatProposal Proposal, string ContextKey, string? CardKey, string RunId, bool Valid);

internal sealed record TeamChatProposalResult(string Mode, string DecisionId, string? LeadHandle = null);

internal interface ITeamChatDecisionCoordinator
{
    IReadOnlySet<string> Reachable(TeamScope team, TeamMemberActivationV1 member, IEnumerable<string> operations);
    TeamChatProposalResult? Propose(TeamChatProposalRequest request);

    /// <summary>The second-opinion giver and dispute decider the team file names for the member (AGT-5103).</summary>
    TeamChatOpinionRelations ReadOpinionRelations(TeamScope team, TeamMemberActivationV1 member);
    /// <summary>The decision record of an exchange: a new one, or the unfinished one of the same question.</summary>
    string? OpenOpinion(TeamChatOpinionRequest request);
    /// <summary>Compares the blind verdicts and asks the named dispute decider once when they differ.</summary>
    Task<TeamDecisionResult> DecideOpinionAsync(TeamChatOpinionRequest request, string decisionId,
        ITeamVerdictRunner runner, CancellationToken ct);
    /// <summary>Records the owner's other choice on the exchange, which gives its members a lesson.</summary>
    bool OverrideOpinion(TeamChatOpinionOverride request);
}

public sealed partial class TeamDecisionCoordinator
{
    internal const string ChatProposal = "team-chat-proposal";
    private readonly object _presentationGate = new();

    IReadOnlySet<string> ITeamChatDecisionCoordinator.Reachable(TeamScope team, TeamMemberActivationV1 member,
        IEnumerable<string> operations)
    {
        var grants = ReadChatTeam(team, member, teams.GrantedOperations);
        return operations.Where(operation => grants?.Contains(operation) == true).ToHashSet(StringComparer.Ordinal);
    }

    TeamChatProposalResult? ITeamChatDecisionCoordinator.Propose(TeamChatProposalRequest request)
    {
        if (!request.Valid) return null;
        var (team, member, operation, proposal, context, card, run, _) = request;
        var source = StudioDecisionWriter.Source(ChatProposal, run, proposal.Id);
        if (records.FindId(source) is { } existing) return ChatResult(records.Read(existing)!);
        if (ChatRight(team, member, operation) is not { } resolution) return null;
        if (proposal.Kind != TeamPresentationProposal.Kind) return Record(resolution);

        // How a member looks and sounds is the Owner's decision, whatever right the team file gives (AGT-5580).
        // The gate keeps two chats of one member from opening a proposal each.
        lock (_presentationGate)
            return TeamPresentationProposal.MayPropose(records.ChatProposals(proposal.Kind, resolution.MemberId), clock.GetUtcNow().UtcDateTime)
                ? Record(resolution with { Right = resolution.Right with { Right = TeamDecisionRight.OwnerOnly } }) : null;

        TeamChatProposalResult Record(TeamResolution resolution)
        {
            var mode = resolution.Right.Right;
            var lead = mode == TeamDecisionRight.UpwardOnly
                ? resolution.ReportsTo ?? resolution.EscalationPath.FirstOrDefault(step => step.Team is not null)?.Id
                : null;
            var leadHandle = lead is null ? null : teams.MemberHandle(team.WorkspaceId, lead);
            if (mode == TeamDecisionRight.UpwardOnly && leadHandle is null) mode = TeamDecisionRight.OwnerOnly;

            var now = clock.GetUtcNow().UtcDateTime;
            StudioDecisionOption[] options = [new("approve", "Approve"), new("reject", "Reject")];
            var step = new StudioDecisionStep(ChatProposal, now, StudioDecisionStatuses.Open, null, proposal.Rationale,
                [new StudioDecisionDecider("team-member", resolution.MemberId, "proposed", now).WithRun(run)])
            {
                TeamDecision = new(run, Proposal, operation, resolution.Right.Right, resolution.TeamVersion, context, run, false)
                {
                    MemberId = resolution.MemberId,
                    Plan = Plan(resolution, options.Select(option => option.Id).ToArray()),
                },
                ChatProposal = new(context, proposal.Id, proposal.Kind, proposal.Args, mode, leadHandle),
            };
            var id = records.Create(source, team.ProjectId, proposal.Effect, options, new()
            {
                CardKeys = card is null ? [] : [card],
                TeamMemberIds = lead is null ? [resolution.MemberId] : [resolution.MemberId, lead],
            }, step)!;
            return ChatResult(records.Read(id)!);
        }
    }

    private static TeamChatProposalResult ChatResult(StudioDecisionRecord record)
    {
        var proposal = record.Timeline[0].ChatProposal!;
        return new(proposal.Mode, record.Id, proposal.LeadHandle);
    }

    private TeamResolution? ChatRight(TeamScope team, TeamMemberActivationV1 member, string operation)
    {
        var resolution = ReadChatTeam(team, member, (scope, id) => teams.Resolve(scope, id, operation));

        // A missing grant resolves to the owner in unattended decision flows. A chat proposal
        // needs a grant to reach any destination, including an explicit referral to the owner.
        return resolution is not null && resolution.Right.Holder != TeamDecisionRight.Owner ? resolution : null;
    }

    private static T? ReadChatTeam<T>(TeamScope team, TeamMemberActivationV1 member, Func<TeamScope, string, T> read)
        where T : class
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        return Read(team) ?? (member.Place?.Kind == TeamMemberPlaces.Workspace && team.ProjectId is not null
            ? Read(team.Workspace) : null);

        T? Read(TeamScope scope)
        {
            try { return read(scope, id); }
            catch (SecurityOperationException ex) when (ex.Code is "team-definition-not-found" or "team-definition-member-not-found")
            {
                return null;
            }
        }
    }
}
