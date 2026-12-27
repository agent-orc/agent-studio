using System.Text;
using AgentStudio.Prompts;
using AgentStudio.Orchestrator;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

/// <summary>
/// The person's click on <c>Continue with @handle</c>: the reply turn whose
/// handover offer the next turn confirms (AGT-5102).
/// </summary>
public sealed record ChatHandoverChoice(string TurnId);

/// <summary>A checked handover block: the offer stored on the reply, or the line that tells the person why none was made.</summary>
internal sealed record ChatHandoverOffer(OrchestratorChatHandoverDto? Offer, string? Refusal);

/// <summary>
/// Handover between team members inside one conversation (AGT-5102, decision
/// TM-D2 option A). A member proposes it in a <c>studio-handover</c> block,
/// the Studio checks the target through the recipient resolver, and the person
/// confirms it with one click; nothing hands over without that click.
/// </summary>
public sealed class ChatHandovers
{
    /// <summary>Turns of the conversation the receiving member reads with the summary.</summary>
    internal const int BriefTurns = 8;

    private readonly ChatRecipientResolver recipients;
    private readonly TeamDefinitionReader teams;

    internal ChatHandovers(ChatRecipientResolver recipients, TeamDefinitionReader teams) =>
        (this.recipients, this.teams) = (recipients, teams);

    /// <summary>The handover contract for a member turn, with the members it may hand over to, related ones first.</summary>
    internal string Instructions(ChatRecipientContext context, TeamMemberActivationV1 member)
    {
        var from = ChatRecipient.FromMember(member).InstanceId;
        var related = teams.HandoffTargets(new TeamScope(context.Project.WorkspaceId, context.Project.Id), from);
        var candidates = ChatRecipientResolver.HandoverCandidates(context, recipients.Members(context), from, related);
        if (candidates.Count == 0) return "";
        var builder = new StringBuilder();
        builder.AppendLf("When another team member should continue this conversation, propose a handover: add one fenced block opened with ```studio-handover holding {\"to\": \"@handle\", \"reason\": \"one sentence\", \"summary\": \"what the next member needs to know\"}. Put it before any studio-notes block.");
        builder.AppendLf($"Members you may hand over to: {string.Join("; ", candidates.Select(candidate =>
            $"{candidate.Handle} ({candidate.Role}{(related.Contains(candidate.InstanceId) ? ", you hand off to this member" : "")})"))}.");
        builder.AppendLf("The person decides whether the conversation moves on. Never claim that it did.");
        return builder.ToString();
    }

    /// <summary>Checks a reply's handover block. A retired target is refused and its successor offered instead.</summary>
    internal ChatHandoverOffer Offer(ChatRecipientContext context, TeamMemberActivationV1 member, ParsedChatHandoverReply parsed) =>
        Offer(context, recipients.Members(context), member, parsed);

    internal static ChatHandoverOffer Offer(ChatRecipientContext context, IReadOnlyList<TeamMemberActivationV1> members,
        TeamMemberActivationV1 member, ParsedChatHandoverReply parsed)
    {
        if (parsed.Error is { } error) return new(null, $"No handover offered: {error}");
        if (parsed.Handover is not { } block) return new(null, null);
        var from = ChatRecipient.FromMember(member);
        var check = ChatRecipientResolver.CheckHandover(context, members, from.InstanceId, block.To);
        if (check.Target is not { } target) return new(null, $"No handover offered: {check.Message}");
        return new(new(from.InstanceId, target.InstanceId, block.Reason, block.Summary)
        {
            FromHandle = from.Handle,
            FromName = from.Name,
            ToHandle = target.Handle,
            ToName = target.Name,
            RetiredHandle = check.Retired?.Handle,
        }, null);
    }

    /// <summary>
    /// Confirms the offer of the conversation's latest answer. The target is checked again, since the
    /// team may have changed after the offer. Returns the recipient of the turn, or the refusal shown on send.
    /// </summary>
    internal (ChatRecipientSelection? Selection, OrchestratorChatHandoverDto? Handover, string? Refusal) Accept(
        ChatRecipientContext? context, IReadOnlyList<OrchestratorChatTurn> priorTurns, ChatHandoverChoice choice) =>
        context is null ? (null, null, "This conversation has no team.")
            : Accept(context, recipients.Members(context), priorTurns, choice);

    internal static (ChatRecipientSelection? Selection, OrchestratorChatHandoverDto? Handover, string? Refusal) Accept(
        ChatRecipientContext context, IReadOnlyList<TeamMemberActivationV1> members,
        IReadOnlyList<OrchestratorChatTurn> priorTurns, ChatHandoverChoice choice)
    {
        var latest = OrchestratorChatService.LatestAnswer(priorTurns);
        if (latest?.Handover is not { } offer || latest.Id != choice.TurnId)
            return (null, null, "This handover offer is no longer open.");
        var target = members.FirstOrDefault(member => (member.InstanceId ?? member.TeamMemberId) == offer.ToInstanceId);
        var check = target?.Handle is { } handle
            ? ChatRecipientResolver.CheckHandover(context, members, offer.FromInstanceId, handle)
            : null;
        if (check?.Target is not { } recipient || recipient.InstanceId != offer.ToInstanceId)
            return (null, null, $"{offer.ToHandle ?? "The member"} can no longer take over this conversation.");
        return (new(new(recipient, "handover", []), target), offer, null);
    }

    /// <summary>What the receiving member reads first: who handed over, why, the summary, and the last turns.</summary>
    internal static string Brief(OrchestratorChatHandoverDto handover, string recentTurns)
    {
        var builder = new StringBuilder();
        builder.AppendLf("=== HANDOVER ===");
        builder.AppendLf($"{handover.FromHandle ?? handover.FromInstanceId} handed this conversation over to you, and the person confirmed it.");
        builder.AppendLf($"Reason: {handover.Reason}");
        if (!string.IsNullOrWhiteSpace(handover.Summary))
        {
            builder.AppendLf("Summary:");
            builder.AppendLf(handover.Summary.Trim());
        }
        if (!string.IsNullOrWhiteSpace(recentTurns))
        {
            builder.AppendLf($"Last {BriefTurns} turns of the conversation:");
            builder.AppendLf(recentTurns);
        }
        builder.AppendLf();
        return builder.ToString();
    }
}
