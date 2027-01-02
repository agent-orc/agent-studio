using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.Orchestrator;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

public sealed record ChatRecipient(string InstanceId, string Handle, string Name, string Role)
{
    /// <summary>
    /// The route a chat with this member runs on unless the conversation is
    /// switched (AGT-5166): the member's chat model, or the allow-list default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatModelRoute? ChatModel { get; init; }

    /// <summary>The picture the team file sets for the member (AGT-5549); without one the chat shows the monogram.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortraitUrl { get; init; }

    /// <summary>The Agent role behind the title, such as <c>quality-lead</c> (AGT-5860): the card chat picks its recipient by role.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RoleId { get; init; }

    internal static ChatRecipient FromMember(TeamMemberActivationV1 member) =>
        new(member.InstanceId ?? member.TeamMemberId, member.Handle!,
            member.Name ?? member.DisplayName ?? member.Descriptor.Title, member.Descriptor.Title) { RoleId = member.Descriptor.Id };
}

public sealed record ChatRecipientResponse(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ChatRecipient? Recipient,
    string Reason,
    IReadOnlyList<ChatRecipient> Candidates,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatRecipient? Retired = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatRecipient? Successor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AliasOf = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ChatRecipientUnavailable>? Unavailable = null);

/// <summary>
/// A member of the project's team that cannot answer in this context. <see cref="Reason"/> is
/// <c>paused</c>, <c>retired</c>, <c>inactive</c>, <c>out-of-scope</c> (not this project) or
/// <c>not-covering</c> (Active in the project, but its scope does not cover the card or Dossier).
/// </summary>
public sealed record ChatRecipientUnavailable(ChatRecipient Member, string Reason);

/// <summary>
/// The recipient the person chose in the composer for one message. A null
/// <see cref="InstanceId"/> addresses the Studio chat.
/// </summary>
public sealed record ChatRecipientChoice(string? InstanceId);

public sealed record PreviewChatRecipientRequest(string? Text);

/// <summary>
/// The outcome of a handover check: the member the offer goes to, or the refusal code
/// (<c>unknown</c>, <c>same-member</c>, <c>retired</c>, <c>paused</c>, <c>inactive</c>, <c>out-of-scope</c>
/// or <c>not-covering</c>) with its message. <see cref="Retired"/> names the retired member a successor replaces.
/// </summary>
internal sealed record ChatHandoverCheck(ChatRecipient? Target, string? Refusal, string? Message,
    ChatRecipient? Retired = null);

internal sealed record ChatRecipientContext(ProjectRecord Project, string Kind,
    IReadOnlyList<string> Areas, IReadOnlyList<GoalView> Goals);

internal sealed record ChatRecipientSelection(
    ChatRecipientResponse Response, TeamMemberActivationV1? Member = null,
    string? Refusal = null, string? OpeningLine = null)
{
    /// <summary>The second-opinion exchange this member answers for, stored on its reply (AGT-5103).</summary>
    internal ChatOpinionLink? Opinion { get; init; }

    internal static ChatRecipientSelection Studio { get; } = new(new ChatRecipientResponse(null, "studio", []));

    internal OrchestratorChatTurn Decorate(OrchestratorChatTurn reply, string? runId)
    {
        if (OpeningLine is not null)
            reply = reply with { Text = string.IsNullOrEmpty(reply.Text) ? OpeningLine : $"{OpeningLine}\n\n{reply.Text}" };
        return Response.Recipient is { } member ? reply with
        {
            MemberInstanceId = member.InstanceId,
            MemberHandle = member.Handle,
            MemberName = member.Name,
            MemberRole = member.Role,
            RecipientReason = Response.Reason,
            RunId = runId,
            Opinion = Opinion,
        } : reply;
    }
}

public sealed partial class ChatRecipientResolver(ProjectRegistry projects, TeamMemberActivationStore team,
    TaskScannerService cards, WorkbenchCatalogueService dossiers, GoalService goals, ITeamMemberChatModels chatModels,
    ITeamMemberPresentations presentations)
{
    /// <summary>The chat model the project or workspace team file sets for the member, if any (AGT-5166).</summary>
    internal ChatModelChoice? MemberChatModel(ChatRecipientContext context, string instanceId)
        => chatModels.Find(context.Project.WorkspaceId, context.Project.Id, instanceId);

    /// <summary>The note about the member's wording in the chat, from the same team file lookup (AGT-5549).</summary>
    internal string? StyleNote(ChatRecipientContext context, string instanceId) =>
        presentations.For(context.Project.WorkspaceId, context.Project.Id).StyleNote(instanceId, TeamMemberPlaceOfAnswer.Chat);

    /// <summary>The member pictures for one chat response of a project.</summary>
    internal ChatMemberPortraits Portraits(string projectName, string watchPath) =>
        new((projects.FindByStorageLocation(watchPath) ?? projects.FindByIdOrDisplayName(projectName)) is { } project
            ? () => presentations.For(project.WorkspaceId, project.Id) : null);

    internal ChatRecipientContext? ReadContext(string projectName, string watchPath, OrchestratorContextKey? key)
    {
        var project = projects.FindByStorageLocation(watchPath) ?? projects.FindByIdOrDisplayName(projectName);
        if (project is null || project.Archived || key?.IsGlobal == true) return null;

        var kind = key?.Kind ?? OrchestratorContextKey.ProjectKind;
        var card = key?.TaskKey is { } taskKey ? cards.GetJobDetail(taskKey, watchPath)?.Info : null;
        var dossier = key?.WorkbenchKey is { } dossierKey
            ? dossiers.List(projectName, includeHistory: true)?.Items.FirstOrDefault(item =>
                item.Valid && string.Equals(item.Key, dossierKey, StringComparison.OrdinalIgnoreCase))
            : null;
        var availableGoals = goals.ListForOrdering(project.Id)?.Items ?? [];
        var linkedGoals = availableGoals.Where(goal => !GoalService.IsProposalOnly(goal) && (kind switch
        {
            OrchestratorContextKey.TaskKind => card?.Dossier is { } link && goal.Documents.Any(document =>
                string.Equals(document.EntryPath, link.Path, StringComparison.OrdinalIgnoreCase)),
            OrchestratorContextKey.WorkbenchKind => dossier?.Goals.Contains(goal.Key, StringComparer.Ordinal) == true,
            _ => true,
        })).ToArray();

        // Area ids share the card and Dossier tag lists with facets. Only ids in member scope can match.
        IReadOnlyList<string> areas = card?.Tags is { } tags ? tags : dossier?.Tags ?? [];
        return new(project, kind, areas, linkedGoals);
    }

    internal ChatRecipientSelection Resolve(string text, ChatRecipientContext? context, string? previousMemberId,
        ChatRecipientChoice? choice = null) =>
        context is null ? ChatRecipientSelection.Studio :
            Resolve(text, context, team.List(context.Project.WorkspaceId).Instances, previousMemberId, choice);

    internal static ChatRecipientSelection Resolve(string text, ChatRecipientContext context,
        IReadOnlyList<TeamMemberActivationV1> members, string? previousMemberId, ChatRecipientChoice? choice = null)
    {
        var project = context.Project;
        var (active, covering) = Eligible(context, members);
        var candidates = covering.Select(ChatRecipient.FromMember).ToArray();
        var unavailable = members
            .Where(member => member.Handle is not null && !covering.Contains(member) &&
                (member.Place is not { Kind: TeamMemberPlaces.Project } place || place.Id == project.Id))
            .OrderBy(member => member.Handle, StringComparer.Ordinal)
            .Select(member => new ChatRecipientUnavailable(ChatRecipient.FromMember(member),
                active.Contains(member) ? "not-covering" : Unavailable(member).Reason))
            .ToArray();

        // A choice in the composer is the person's latest explicit act: it wins over handles in the text.
        if (choice is not null)
        {
            if (string.IsNullOrWhiteSpace(choice.InstanceId))
                return new(new(null, "chosen", candidates, Unavailable: unavailable));
            var chosen = members.FirstOrDefault(member => (member.InstanceId ?? member.TeamMemberId) == choice.InstanceId);
            if (chosen is not null && active.Contains(chosen)) return Select(chosen, "chosen");
            var (reason, message) = chosen is null
                ? ("inactive", "The chosen team member is not available.")
                : Unavailable(chosen);
            return new(new(null, reason, candidates, Unavailable: unavailable), Refusal: message);
        }

        foreach (Match match in HandleMention().Matches(text))
        {
            var handle = match.Value;
            var named = members.FirstOrDefault(member => TeamMemberActivationStore.MatchesHandle(member, handle));
            if (named is null) continue;
            var aliasOf = handle.Equals(named.Handle, StringComparison.OrdinalIgnoreCase) ? null : named.Handle;
            if (named.State == TeamMemberStates.Retired)
            {
                var successor = Successor(named, active);
                var recipient = successor is null ? null : ChatRecipient.FromMember(successor);
                var date = named.DeactivatedAt?.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
                var retired = date is null ? $"{handle} is retired" : $"{handle} is retired since {date}";
                var line = $"{retired}; I took over its role.";
                return new(new(recipient, successor is null ? "retired" : "retired-successor",
                    candidates, ChatRecipient.FromMember(named), recipient, aliasOf, unavailable), successor, OpeningLine: line);
            }
            if (!active.Contains(named))
            {
                var (reason, message) = Unavailable(named, handle);
                return new(new(null, reason, candidates, AliasOf: aliasOf, Unavailable: unavailable), Refusal: message);
            }
            return Select(named, aliasOf is null ? "handle" : "alias", aliasOf);
        }

        if (previousMemberId is not null && active.FirstOrDefault(member =>
                (member.InstanceId ?? member.TeamMemberId) == previousMemberId) is { } previous)
            return Select(previous, "conversation");
        return covering.Length == 1 ? Select(covering[0], "coverage")
            : new(new(null, covering.Length == 0 ? "studio" : "multiple", candidates, Unavailable: unavailable));

        ChatRecipientSelection Select(TeamMemberActivationV1 member, string reason, string? aliasOf = null) =>
            new(new(ChatRecipient.FromMember(member), reason, candidates, AliasOf: aliasOf, Unavailable: unavailable), member);
    }

    /// <summary>
    /// Checks the target of a member's <c>studio-handover</c> block (AGT-5102): the named member must be
    /// Active in this project, cover the context and differ from the sender. A retired target is refused
    /// and its single Active successor is offered instead when that successor passes the same checks.
    /// </summary>
    internal static ChatHandoverCheck CheckHandover(ChatRecipientContext context,
        IReadOnlyList<TeamMemberActivationV1> members, string fromInstanceId, string to)
    {
        var handle = to.Trim();
        if (!handle.StartsWith('@')) handle = "@" + handle;
        var named = members.FirstOrDefault(member => TeamMemberActivationStore.MatchesHandle(member, handle));
        if (named is null) return new(null, "unknown", $"{handle} is not a member of this team.");

        var (active, covering) = Eligible(context, members);
        bool CanReceive(TeamMemberActivationV1 member) => covering.Contains(member) &&
            (member.InstanceId ?? member.TeamMemberId) != fromInstanceId;
        if (named.State == TeamMemberStates.Retired)
            return Successor(named, active) is { } successor && CanReceive(successor)
                ? new(ChatRecipient.FromMember(successor), null, null, ChatRecipient.FromMember(named))
                : new(null, "retired", $"{handle} is retired.");
        if ((named.InstanceId ?? named.TeamMemberId) == fromInstanceId)
            return new(null, "same-member", $"{handle} is the member answering now.");
        if (!active.Contains(named))
        {
            var (reason, message) = Unavailable(named, handle);
            return new(null, reason, message);
        }
        return CanReceive(named) ? new(ChatRecipient.FromMember(named), null, null)
            : new(null, "not-covering", $"{handle} does not cover this {Noun(context.Kind)}.");
    }

    /// <summary>
    /// The members a handover from <paramref name="fromInstanceId"/> may go to: Active, covering the context,
    /// not the sender. Members the sender <c>hands-off-to</c> come first; no relation is required.
    /// </summary>
    internal static IReadOnlyList<ChatRecipient> HandoverCandidates(ChatRecipientContext context,
        IReadOnlyList<TeamMemberActivationV1> members, string fromInstanceId, IReadOnlySet<string> related) =>
        Eligible(context, members).Covering.Select(ChatRecipient.FromMember)
            .Where(member => member.InstanceId != fromInstanceId)
            .OrderBy(member => related.Contains(member.InstanceId) ? 0 : 1)
            .ThenBy(member => member.Handle, StringComparer.Ordinal)
            .ToArray();

    internal IReadOnlyList<TeamMemberActivationV1> Members(ChatRecipientContext context) =>
        team.List(context.Project.WorkspaceId).Instances;

    /// <summary>Members Active in the project, and those of them whose scope covers the context, by handle.</summary>
    private static (TeamMemberActivationV1[] Active, TeamMemberActivationV1[] Covering) Eligible(
        ChatRecipientContext context, IReadOnlyList<TeamMemberActivationV1> members)
    {
        var project = context.Project;
        var active = members.Where(member => member.State == TeamMemberStates.Active && member.Handle is not null &&
            (member.Place is not { Kind: TeamMemberPlaces.Project } place || place.Id == project.Id) &&
            TeamMemberGroundsPolicy.AllowsProject(member, project.Id, project.DisplayName)).ToArray();
        var covering = active.Where(member => context.Kind == OrchestratorContextKey.ProjectKind ||
            context.Areas.Any(area => TeamMemberGroundsPolicy.AllowsArea(member, area)) ||
            context.Kind == OrchestratorContextKey.WorkbenchKind && context.Goals.Any(goal =>
                goal.OwnerInstanceId is not null && goal.OwnerInstanceId == member.InstanceId))
            .OrderBy(member => member.Handle, StringComparer.Ordinal).ToArray();
        return (active, covering);
    }

    /// <summary>The single Active member of the same place and role that took over from a retired member.</summary>
    private static TeamMemberActivationV1? Successor(TeamMemberActivationV1 retired, IEnumerable<TeamMemberActivationV1> active)
    {
        var successors = active.Where(member => member.Place == retired.Place &&
            (member.RoleId ?? member.Descriptor.Id) == (retired.RoleId ?? retired.Descriptor.Id)).Take(2).ToArray();
        return successors.Length == 1 ? successors[0] : null;
    }

    private static string Noun(string kind) => kind switch
    {
        OrchestratorContextKey.TaskKind => "card",
        OrchestratorContextKey.WorkbenchKind => "Dossier",
        _ => "project",
    };

    /// <summary>Why a member that is not Active in this project cannot answer, and the refusal shown on send.</summary>
    private static (string Reason, string Message) Unavailable(TeamMemberActivationV1 member, string? handle = null)
    {
        handle ??= member.Handle;
        return member.State switch
        {
            TeamMemberStates.Paused => ("paused", $"{handle} is paused."),
            TeamMemberStates.Retired => ("retired", $"{handle} is retired."),
            TeamMemberStates.Active => ("out-of-scope", $"{handle} does not cover this project."),
            _ => ("inactive", $"{handle} is not active."),
        };
    }

    [GeneratedRegex(@"(?<![\w@])@[a-zA-Z0-9][a-zA-Z0-9-]*(?![\w-])", RegexOptions.CultureInvariant)]
    private static partial Regex HandleMention();
}
