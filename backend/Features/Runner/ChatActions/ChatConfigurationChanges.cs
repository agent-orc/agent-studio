using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

/// <summary>Prepares project-scoped editor requests and sends confirmed changes through the editors' save handlers.</summary>
internal sealed class ChatConfigurationChanges(ProjectRegistry projects, TeamDefinitionEditor teams,
    TeamMemberActivationStore members, GoalService goals, StudioProjectData data)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly JsonSerializerOptions PayloadJson = new(Json)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal ChatActionProposal Prepare(ChatActionProposal proposal, bool directive = false, TeamMemberActivationV1? proposer = null)
    {
        var project = projects.FindByIdOrDisplayName(proposal.Project) ?? throw Invalid("Choose a project for this change.");
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var args = proposal.Args;
        return proposal.Kind switch
        {
            ChatActionKinds.GoalSet => Goal(),
            ChatActionKinds.AgentRuleSet => Rule(),
            ChatActionKinds.MemberModelSet => Model(),
            ChatActionKinds.MemberPresentationSet => Presentation(),
            ChatActionKinds.TeamEdit => Team(),
            _ => throw Invalid("Unknown configuration change."),
        };

        ChatActionProposal PrepareChange(ChangePreviewRequest preview, string effect, string? version, object? normalized = null) =>
            proposal with
            {
                ImpactPreview = JsonSerializer.SerializeToElement(preview with { ChatProposalId = proposal.Id }, Json),
                ChangeBaseVersion = version,
                Effect = effect,
                Args = normalized is null ? args : JsonSerializer.SerializeToElement(normalized, PayloadJson),
            };

        ChatActionProposal Goal()
        {
            var key = Required(args, "goal").ToUpperInvariant();
            var goal = goals.Get(project.Id, key) ?? throw Invalid($"Goal {key} was not found in this project.");
            if (!args.TryGetProperty("changes", out var fields) || fields.ValueKind != JsonValueKind.Object)
                throw Invalid("Name the goal fields to change.");
            var write = fields.Deserialize<SetGoalFieldsRequest>(Json) ?? throw Invalid("Name the goal fields to change.");
            if (!fields.EnumerateObject().Any(field => field.Name != "expectedRevision" && field.Value.ValueKind != JsonValueKind.Null))
                throw Invalid("Name the goal fields to change.");
            return PrepareChange(new(StudioVersionKinds.Goal, project.Id + ":" + key),
                $"Changes goal {key} in {project.DisplayName}.", goal.Revision,
                new { goal = key, changes = write with { ExpectedRevision = null } });
        }

        ChatActionProposal Rule()
        {
            var id = Required(args, "rule");
            var markdown = Required(args, "markdown", trim: false);
            if (PromptRuleCatalogue.Default.ProjectFileError(id, markdown) is { } error) throw Invalid(error);
            var prior = data.ListRules(project).Items.FirstOrDefault(rule => rule.Id == id)
                ?? throw Invalid($"Rule {id} was not found in this project.");
            var path = StudioProjectDataPaths.Rule(project.WorkspaceId, project.Id, id);
            return PrepareChange(new(StudioVersionKinds.Rule, path),
                $"Saves rule {id} for agents in {project.DisplayName}.", prior.Version, new { rule = id, markdown });
        }

        ChatActionProposal Model()
        {
            var member = members.FindInstance(scope.WorkspaceId, Required(args, "member"))
                ?? throw Invalid("The team member was not found.");
            // A model proposal may target a member of this project's team or its workspace team.
            var team = teams.Load(scope, "").Definition;
            if (member.InstanceId is not { } instance || !(team.Members.Contains(instance)
                || (member.Place?.Kind == TeamMemberPlaces.Workspace && teams.Load(scope.Workspace, "").Definition.Members.Contains(instance))))
                throw Invalid("The member does not serve this project.");
            var category = Required(args, "modelCategory");
            if (!TeamMemberModelCategory.IsValid(category)) throw Invalid("Choose a supported model category.");
            return PrepareChange(new(StudioVersionKinds.TeamMember, instance, scope.WorkspaceId,
                    new(ChangeImpactService.Settings, ModelCategory: category)),
                $"Sets {member.Handle} to {category}.", member.ActivationRevision.ToString(CultureInfo.InvariantCulture),
                new { member = instance, modelCategory = category });
        }

        // The member comes from the turn. An argument that names one is refused like every other unknown field.
        ChatActionProposal Presentation()
        {
            var member = proposer?.InstanceId ?? throw Invalid("Only a team member proposes a change of its own look and voice.");
            var request = TeamPresentationProposal.Parse(args);
            var reason = request.Reason?.Trim() is { Length: > 0 and <= TeamPresentationProposal.MaxReason } text ? text
                : throw Invalid($"Give a reason of at most {TeamPresentationProposal.MaxReason} characters.");
            var (target, state) = PresentationTeam(member);
            var settings = state.Definition.MemberSettings?.GetValueOrDefault(member) ?? new TeamMemberSettings();
            var current = settings.Presentation ?? new();
            var next = TeamPresentationProposal.Apply(current, request);
            var changes = TeamPresentationProposal.Changes(current, next);
            if (changes.Count == 0) throw Invalid("Name at least one value that differs from the current one.");
            var draft = state.Definition with
            {
                MemberSettings = new Dictionary<string, TeamMemberSettings>(state.Definition.MemberSettings ?? new Dictionary<string, TeamMemberSettings>())
                    { [member] = settings with { Presentation = next } },
            };
            if (teams.Check(target, draft).Issues.FirstOrDefault(TeamDefinitionValidator.IsError) is { } issue) throw Invalid(issue.Message);
            var raw = JsonSerializer.SerializeToElement(draft, TeamDefinition.Json);
            return PrepareChange(new(StudioVersionKinds.Team, StudioVersionIdentity.TeamId(target),
                    Change: new(ChangeImpactService.Publish, Definition: raw)),
                $"{proposer.Handle} asks to change how it writes and presents itself.", state.Version, new { member, changes }) with { Rationale = reason };
        }

        // The team file that sets the member's presentation today, else the first one that lists the member.
        (TeamScope Scope, TeamEditorState State) PresentationTeam(string member)
        {
            var listed = new[] { scope, scope.Workspace }.Select(team => (Scope: team, State: teams.Load(team, "")))
                .Where(team => team.State.Definition.Members.Contains(member)).ToArray();
            if (listed.Length == 0) throw Invalid("The member does not serve this project.");
            return listed.Where(team => team.State.Definition.MemberSettings?.GetValueOrDefault(member)?.Presentation is not null)
                .Append(listed[0]).First();
        }

        ChatActionProposal Team()
        {
            var state = teams.Load(scope, "");
            TeamDefinition draft;
            string effect;
            if (directive)
            {
                var handle = Required(args, "handle");
                var member = state.Members.FirstOrDefault(member => state.Definition.Members.Contains(member.Id)
                    && (member.Handle == handle || member.PreviousHandles.Contains(handle)))
                    ?? throw Invalid($"{handle} is missing from this project team.");
                var operation = Required(args, "operation");
                var action = Required(args, "action");
                if (action is not ("grant" or "revoke")) throw Invalid("Choose grant or revoke.");
                if (!state.Operations.Any(entry => entry.Id == operation)) throw Invalid($"Unknown team operation '{operation}'.");
                var mode = Optional(args, "mode") ?? (TeamAuthority.IsDelegated(operation)
                    ? TeamDecisionRight.Alone : TeamDecisionRight.OwnerOnly);
                var rights = state.Definition.Rights.Where(right => right.DecisionKind != operation ||
                    !(right.Holder == member.Handle || member.PreviousHandles.Contains(right.Holder))).ToList();
                if (action == "grant") rights.Add(new(operation, mode, member.Handle, scope));
                draft = state.Definition with { Rights = rights };
                effect = action == "grant"
                    ? $"{member.Handle} can then propose {ChatKind(operation)} in project {project.DisplayName} ({mode})."
                    : $"Withdraws {member.Handle}'s {operation} right in project {project.DisplayName}.";
            }
            else
            {
                if (!args.TryGetProperty("definition", out var definition)) throw Invalid("Provide the proposed team definition.");
                draft = TeamDefinition.Parse(definition.GetRawText());
                effect = $"Publishes the proposed team definition for {project.DisplayName}.";
            }
            var raw = JsonSerializer.SerializeToElement(draft, TeamDefinition.Json);
            return PrepareChange(new(StudioVersionKinds.Team, StudioVersionIdentity.TeamId(scope),
                Change: new(ChangeImpactService.Publish, Definition: raw)), effect, state.Version, new { definition = raw });
        }
    }

    internal static HumanPrincipal RequireEditor(HttpContext context, string project, AccessSecurityStore security)
    {
        var owner = StudioDecisionContext.Owner(context, security)
            ?? throw new SecurityOperationException(403, "owner-required", "An owner session is required for this change.");
        if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
            && !access.AllowsProject(IamPermissions.WorkspaceAdminister, project))
            throw new SecurityOperationException(403, "team-editor-required", "This account needs team editor permission.");
        if (!security.ValidateCsrf(owner.Session, context.Request.Headers["X-CSRF-Token"].FirstOrDefault()))
            throw new SecurityOperationException(403, "csrf-required", "Refresh the Studio session and try again.");
        return owner;
    }

    internal static JsonElement? ExpectedPreview(ChatActionProposal proposal) =>
        proposal.ImpactPreview?.Deserialize<ChangePreviewRequest>(Json) is { } request
            ? JsonSerializer.SerializeToElement(request) : null;

    internal IResult Save(HttpContext context, ChatActionProposal proposal, string reason, DateTime now)
    {
        var services = context.RequestServices;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var owner = RequireEditor(context, proposal.Project, security);
        var project = projects.FindByIdOrDisplayName(proposal.Project) ?? throw Invalid("Choose a project for this change.");
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var args = proposal.Args;
        switch (proposal.Kind)
        {
            case ChatActionKinds.GoalSet:
                var fields = args.GetProperty("changes").Deserialize<SetGoalFieldsRequest>(Json)!;
                return GoalEndpoints.Written(goals.SetFromEditor(project.Id, Required(args, "goal"),
                    fields with { ExpectedRevision = proposal.ChangeBaseVersion }, owner.User, reason),
                    project.Id, services.GetRequiredService<ProjectDocsService>());
            case ChatActionKinds.AgentRuleSet:
                return ProjectRuleEndpoints.Write(project, Required(args, "rule"),
                    new(Required(args, "markdown", trim: false), proposal.ChangeBaseVersion), data, owner.User,
                    now, services.GetRequiredService<StudioDecisionStore>(), reason);
            case ChatActionKinds.MemberModelSet:
                return Results.Ok(members.ChangeAttributes(scope.WorkspaceId, Required(args, "member"),
                    new(new(ModelCategory: Required(args, "modelCategory")), reason), owner,
                    int.Parse(proposal.ChangeBaseVersion!, CultureInfo.InvariantCulture)));
            case ChatActionKinds.TeamEdit:
                return PublishTeam(scope, args.GetProperty("definition"));
            case ChatActionKinds.MemberPresentationSet:
                // The Owner approved the definition the preview checked; it applies on that version of the file only.
                var shown = proposal.ImpactPreview!.Value.Deserialize<ChangePreviewRequest>(Json)!;
                try
                {
                    return PublishTeam(StudioVersionIdentity.TeamScopeOf(shown.Id)!, shown.Change!.Definition!.Value);
                }
                catch (SecurityOperationException error) when (error.Code == "team-version-changed")
                {
                    throw new SecurityOperationException(error.Status, error.Code,
                        "The team file changed after this proposal, so nothing was applied. The member can propose the change again.");
                }
            default:
                throw Invalid("Unknown configuration change.");
        }

        IResult PublishTeam(TeamScope team, JsonElement definition)
        {
            var result = teams.Publish(team, new(TeamDefinition.Parse(definition.GetRawText()), proposal.ChangeBaseVersion, reason),
                TeamActor.Owner(owner));
            var errors = result.Issues.Where(TeamDefinitionValidator.IsError).Select(issue => issue.Message).ToArray();
            return errors.Length == 0 ? TeamDefinitionEditorEndpoints.Publication(result)
                : Results.UnprocessableEntity(new { message = string.Join(" ", errors) });
        }
    }

    /// <summary>
    /// When a member proposes a change of its own look and voice, and the values it has now. Null while the
    /// installation does not write them or the team file cannot be read; the member then proposes nothing.
    /// </summary>
    internal string? PresentationInstructions(TeamScope scope, string member)
    {
        if (!teams.WritesPresentation) return null;
        TeamMemberPresentation current;
        try
        {
            current = new TeamMemberSettingLookup(data.Published().Files, scope.WorkspaceId, scope.ProjectId)
                .Find(member, settings => settings.Presentation) ?? new();
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { return null; }
        var values = JsonSerializer.Serialize(new { current.Line, current.Tone, current.Habit, current.AnswerLength }, PayloadJson);
        return $"""
            === YOUR OWN LOOK AND VOICE ===
            You may propose a change of your own line, tone, habit or answer length with one {ChatActionKinds.MemberPresentationSet} action. This is the one action you propose without being asked for an action.
            Propose it only when the Owner asked you for the same kind of change at least three times, for example for more detail. Name those requests in reason.
            The Owner decides every proposal, and nothing changes before. Your grounds show your last proposal and its decision: propose nothing while it is open, or before its noNewProposalBefore.
            Your current values: {values}

            """.ReplaceLineEndings("\n");
    }

    private static string ChatKind(string operation) =>
        ChatActionKinds.MemberOperations.Where(pair => pair.Value == operation).Select(pair => pair.Key).ToArray() is { Length: > 0 } kinds
            ? string.Join(" and ", kinds) : operation;

    private static string? Optional(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string Required(JsonElement args, string name, bool trim = true) =>
        Optional(args, name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? (trim ? value.Trim() : value) : throw Invalid($"Provide {name} for this change.");

    private static SecurityOperationException Invalid(string message) => new(400, "invalid-chat-change", message);
}
