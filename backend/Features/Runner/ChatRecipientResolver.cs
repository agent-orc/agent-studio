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
    internal static ChatRecipient FromMember(TeamMemberActivationV1 member) =>
        new(member.InstanceId ?? member.TeamMemberId, member.Handle!,
            member.Name ?? member.DisplayName ?? member.Descriptor.Title, member.Descriptor.Title);
}

public sealed record ChatRecipientResponse(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ChatRecipient? Recipient,
    string Reason,
    IReadOnlyList<ChatRecipient> Candidates,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatRecipient? Retired = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatRecipient? Successor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AliasOf = null);

public sealed record PreviewChatRecipientRequest(string? Text);

internal sealed record ChatRecipientContext(ProjectRecord Project, string Kind,
    IReadOnlyList<string> Areas, IReadOnlyList<GoalView> Goals);

internal sealed record ChatRecipientSelection(
    ChatRecipientResponse Response, TeamMemberActivationV1? Member = null,
    string? Refusal = null, string? OpeningLine = null)
{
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
        } : reply;
    }
}

public sealed partial class ChatRecipientResolver(ProjectRegistry projects, TeamMemberActivationStore team,
    TaskScannerService cards, WorkbenchCatalogueService dossiers, GoalService goals)
{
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

    internal ChatRecipientSelection Resolve(string text, ChatRecipientContext? context, string? previousMemberId) =>
        context is null ? ChatRecipientSelection.Studio :
            Resolve(text, context, team.List(context.Project.WorkspaceId).Instances, previousMemberId);

    internal static ChatRecipientSelection Resolve(string text, ChatRecipientContext context,
        IReadOnlyList<TeamMemberActivationV1> members, string? previousMemberId)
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
        var candidates = covering.Select(ChatRecipient.FromMember).ToArray();

        foreach (Match match in HandleMention().Matches(text))
        {
            var handle = match.Value;
            var named = members.FirstOrDefault(member => TeamMemberActivationStore.MatchesHandle(member, handle));
            if (named is null) continue;
            var aliasOf = handle.Equals(named.Handle, StringComparison.OrdinalIgnoreCase) ? null : named.Handle;
            if (named.State == TeamMemberStates.Retired)
            {
                var successors = active.Where(member => member.Place == named.Place &&
                    (member.RoleId ?? member.Descriptor.Id) == (named.RoleId ?? named.Descriptor.Id)).Take(2).ToArray();
                var successor = successors.Length == 1 ? successors[0] : null;
                var recipient = successor is null ? null : ChatRecipient.FromMember(successor);
                var date = named.DeactivatedAt?.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
                var retired = date is null ? $"{handle} is retired" : $"{handle} is retired since {date}";
                var line = $"{retired}; I took over its role.";
                return new(new(recipient, successor is null ? "retired" : "retired-successor",
                    candidates, ChatRecipient.FromMember(named), recipient, aliasOf), successor, OpeningLine: line);
            }
            if (!active.Contains(named))
            {
                var (reason, message) = named.State switch
                {
                    TeamMemberStates.Paused => ("paused", $"{handle} is paused."),
                    TeamMemberStates.Active => ("out-of-scope", $"{handle} does not cover this project."),
                    _ => ("inactive", $"{handle} is not active."),
                };
                return new(new(null, reason, candidates, AliasOf: aliasOf), Refusal: message);
            }
            return Select(named, aliasOf is null ? "handle" : "alias", aliasOf);
        }

        if (previousMemberId is not null && active.FirstOrDefault(member =>
                (member.InstanceId ?? member.TeamMemberId) == previousMemberId) is { } previous)
            return Select(previous, "conversation");
        return covering.Length == 1 ? Select(covering[0], "coverage")
            : new(new(null, covering.Length == 0 ? "studio" : "multiple", candidates));

        ChatRecipientSelection Select(TeamMemberActivationV1 member, string reason, string? aliasOf = null) =>
            new(new(ChatRecipient.FromMember(member), reason, [], AliasOf: aliasOf), member);
    }

    [GeneratedRegex(@"(?<![\w@])@[a-zA-Z0-9][a-zA-Z0-9-]*(?![\w-])", RegexOptions.CultureInvariant)]
    private static partial Regex HandleMention();
}
