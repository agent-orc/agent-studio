using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.TeamMembers;
using AgentStudio.Security;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Orchestrator;
using AgentStudio.Tasks;

namespace AgentStudio.DecisionRecords;

internal static class StudioDecisionEndpoints
{
    private const string Prefix = "/api/decision-records";

    internal static bool Owns(string path) => path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);

    internal static void MapStudioDecisionEndpoints(this IEndpointRouteBuilder app)
    {
        var records = app.MapGroup(Prefix);
        records.MapGet("/team-changes", (HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, AccessSecurityStore security) =>
        {
            var owner = StudioDecisionContext.Owner(context, security) is not null;
            return Results.Ok(TeamEntries(context, store, projects, owner));
        }).RequirePermission(IamPermissions.ProjectRead);

        // AGT-4976: the decision log filter "Changes": change and team-change records, newest first.
        records.MapGet("/changes", (string? kind, int? days, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects) =>
        {
            var through = DateTime.UtcNow.AddMinutes(1);
            return Results.Ok(store.Changes(through.AddDays(-Math.Clamp(days ?? 90, 1, 3650)), through)
                .Where(entry => (kind is null || entry.Change?.ObjectKind == kind)
                    && CanReadProject(context, entry.ProjectId, projects))
                .Take(500));
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapPost("/{id}/seen", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, AccessSecurityStore security) =>
        {
            if (StudioDecisionContext.Owner(context, security) is null) return Results.StatusCode(403);
            if (store.Read(id) is not { } record || !CanRead(context, record, projects) || !IsTopChange(record))
                return Results.NotFound();
            store.SeeTeamChange(record.Id);
            return Results.NoContent();
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        records.MapPost("/{id}/approve-team-hire", (string id, ApproveTeamHireRequest? request, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, AccessSecurityStore security, TeamHiring hiring) => AccessSecurityEndpoints.Execute(() =>
        {
            if (StudioDecisionContext.Owner(context, security) is not { } owner) return Results.StatusCode(403);
            if (store.Read(id) is not { } record || !CanRead(context, record, projects) || record.Timeline[0].TeamHireApproval is null)
                return Results.NotFound();
            return Results.Ok(hiring.Approve(record, owner, request?.Reason));
        })).RequirePermission(IamPermissions.WorkspaceAdminister);

        records.MapGet("/citations", (string kind, string key, string? project, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects) =>
        {
            if (kind is not ("document" or "rule" or "note") || string.IsNullOrWhiteSpace(key)
                || (kind != "note" && string.IsNullOrWhiteSpace(project))
                || (project is not null && string.IsNullOrWhiteSpace(project)))
                return Results.BadRequest(new { error = "invalid-decision-source" });
            if (project is not null && !CanReadProject(context, store.ProjectKey(project), projects))
                return Results.NotFound();
            return Results.Ok(store.ListCiting(kind, key, project)
                .Where(record => CanRead(context, record, projects))
                .Select(record => new { record.Id, record.Question }));
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}/cost", async (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, StudioDecisionCostService costs, CancellationToken ct) =>
        {
            if (store.Read(id) is not { } record || !CanRead(context, record, projects))
                return Results.NotFound();
            var cost = await costs.ReadAsync(record, project => CanReadProject(context, project, projects), ct);
            return cost is null ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok(cost);
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}/context", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, WorkspaceRegistry workspaces, MagazineStore magazine, AccessSecurityStore security) =>
            store.Read(id) is { } record && CanRead(context, record, projects)
                ? Results.Ok(StudioDecisionContext.Read(record, context, security, projects, workspaces, magazine))
                : Results.NotFound()).RequirePermission(IamPermissions.ProjectRead);

        records.MapPost("/{id}/override", (string id, DecisionOverrideRequest request, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects, AccessSecurityStore security, TimeProvider clock,
            TeamMemberActivationStore activations, TeamDefinitionEditor editor, TeamChangeLog changes, TeamRetirements retirements) =>
            AccessSecurityEndpoints.Execute(() => Override(id, request, context, store, projects, security, clock,
                activations, editor, changes, retirements)))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        records.MapPost("/{id}/resolve-chat-proposal", (string id, ResolveChatProposalRequest request,
            HttpContext context, StudioDecisionStore store, ProjectRegistry projects, AccessSecurityStore security, TimeProvider clock) =>
        {
            if (StudioDecisionContext.Owner(context, security) is not { } owner) return Results.StatusCode(403);
            if (store.Read(id) is not { } record || !CanRead(context, record, projects)
                || record.Timeline[0].ChatProposal is not { Mode: TeamDecisionRight.OwnerOnly } proposal)
                return Results.NotFound();
            // A presentation proposal can be rejected here, also when its chat has no block for it any more.
            if (ChatActionKinds.IsConfigurationChange(proposal.Kind)
                && !(proposal.Kind == ChatActionKinds.MemberPresentationSet && request.Choice == "reject"))
                return Results.Conflict(new { error = "chat-preview-required", message = "Decide this change in the chat with its impact preview." });
            if (!record.Options.Any(option => option.Id == request.Choice))
                return Results.BadRequest(new { error = "invalid-decision-choice" });

            var presentation = proposal.Kind == ChatActionKinds.MemberPresentationSet;
            using var claim = presentation ? store.TryClaimPresentation(record.Id) : null;
            if (presentation && claim is null)
                return Results.Conflict(new { error = "decision-changed", message = "Approval is running for this proposal." });

            store.ResolveOpen(id, StudioDecisionWriter.Step("chat-proposal-" + request.Choice,
                clock.GetUtcNow().UtcDateTime, request.Choice, null, "human:" + owner.User.Id, "owner"));
            var settled = store.Read(id)!;
            return settled.Choice == request.Choice ? Results.Ok(settled)
                : Results.Conflict(new { error = "decision-changed", message = "This decision already has an outcome." });
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        // AGT-5580: the chat proposal of a decision, so the Owner can approve it outside the chat too.
        records.MapGet("/{id}/chat-proposal", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, AccessSecurityStore security, TaskScannerService scanner, ChatActionService actions) =>
        {
            if (StudioDecisionContext.Owner(context, security) is null) return Results.StatusCode(403);
            return store.Read(id) is { } record && CanRead(context, record, projects)
                && record.Timeline[0].ChatProposal is { Kind: ChatActionKinds.MemberPresentationSet } link
                && OrchestratorContextKey.TryParse(link.ContextKey, out var key)
                && scanner.GetWatchPaths().FirstOrDefault(entry => entry.Name == key.ProjectId) is { } entry
                && actions.Find(entry.Path, link.ContextKey, link.ProposalId) is { } proposal
                    ? Results.Ok(proposal) : Results.NotFound();
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        // AGT-4975: each listed version then and today, marked when it changed since.
        records.MapGet("/{id}/versions", (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, StudioVersionReader versions) =>
            store.Read(id) is { } record && CanRead(context, record, projects)
                ? Results.Ok(versions.Compare(record.Versions)
                    .Where(entry => StudioVersionEndpoints.CanRead(context, entry.Kind, entry.Id, projects)))
                : Results.NotFound()).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}", (string id, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
            store.Read(id) is { } record && CanRead(context, record, projects)
                ? Results.Ok(record) : Results.NotFound())
            .RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/", (string place, string key, string? entryId, string? project, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
            place is not ("card" or "team-member" or "document" or "dossier") || string.IsNullOrWhiteSpace(key)
                || entryId is not null && (place != "dossier" || string.IsNullOrWhiteSpace(entryId))
                || project is not null && (place != "dossier" || string.IsNullOrWhiteSpace(project))
                ? Results.BadRequest(new { error = "invalid-decision-place" })
                : Results.Ok(store.List(place, key, entryId, project).Where(record => CanRead(context, record, projects))))
            .RequirePermission(IamPermissions.ProjectRead);
    }

    internal sealed record ResolveChatProposalRequest(string? Choice);

    private static IResult Override(string id, DecisionOverrideRequest request, HttpContext context,
        StudioDecisionStore store, ProjectRegistry projects, AccessSecurityStore security, TimeProvider clock,
        TeamMemberActivationStore activations, TeamDefinitionEditor editor, TeamChangeLog changes, TeamRetirements retirements)
    {
        if (StudioDecisionContext.Owner(context, security) is not { } owner)
            return Results.Json(new { error = "owner-required", message = "Only the Owner can override a decision." }, statusCode: 403);
        if (store.Read(id) is not { } record || !CanRead(context, record, projects))
            return Results.NotFound();
        // AGT-4980: a revert proposal is answered by its addressee through its own route, which also reverts.
        if (record.Timeline[0].RevertProposal is not null)
            return Results.BadRequest(new { error = "revert-proposal-route",
                message = "Answer a revert proposal with revert or keep on the proposal." });

        if (record.Timeline[0].AcceptanceGrounds is not null)
            return Results.Conflict(new { error = "acceptance-card-decision",
                message = "Decide acceptance on the linked card so the recorded outcome follows the actual delivery." });

        var choice = request.Choice?.Trim();
        var reason = request.Reason?.Trim().ReplaceLineEndings("\n");
        if (request.ExpectedSteps < 1 || string.IsNullOrEmpty(choice) || choice.Length > 300 || choice.Any(char.IsControl)
            || string.IsNullOrEmpty(reason) || reason.Length > 1600 || reason.Contains('\0')
            || reason.Split('\n').Any(line => line.StartsWith("## N-", StringComparison.Ordinal))
            || record.Options.Count > 0 && !record.Options.Any(option => option.Id == choice))
            return Results.BadRequest(new { error = "invalid-decision-override",
                message = "Choose a valid outcome and write a reason of up to 1,600 characters." });

        var design = record.Timeline[0].DesignGrounds;
        var ownerEscalation = record.EscalatedToOwner();
        if (record.Timeline.Count == request.ExpectedSteps
            && (record.Status == StudioDecisionStatuses.Open && !ownerEscalation || record.Choice == choice))
            return Results.Conflict(new { error = "decision-override-unavailable", message = "A settled decision needs a different outcome." });

        var ruleId = request.RuleId?.Trim();
        if (design is not null && choice == DesignReviewDecisions.Waive
            && !DesignReviewDecisions.ValidWaiver(design, ruleId, reason))
            return Results.BadRequest(new { error = "invalid-design-waiver",
                message = "Choose a rule cited in the decision grounds and write a waiver reason." });

        var workspace = record.Project is { } project ? projects.FindById(project)?.WorkspaceId : null;
        // The Organisation department's expectation and verdict on a change are no verdict to learn from (AGT-4980).
        var recipients = record.Timeline
            .Where(step => step.Kind is not (StudioChangeWatch.ExpectedEffectKind or StudioChangeWatch.VerdictKind))
            .SelectMany(step => step.Deciders)
            .Where(decider => decider.Kind == "team-member" && !decider.Shadow)
            .Select(decider => StudioDecisionContext.MemberKey(decider.Identity))
            .Select(member => workspace is not null && !member.StartsWith("prs_", StringComparison.Ordinal)
                ? activations.FindByRecordKey(workspace, member)?.InstanceId ?? member : member)
            .Distinct(StringComparer.Ordinal).ToArray();
        var now = clock.GetUtcNow().UtcDateTime;
        var step = new StudioDecisionStep("owner-override", now, StudioDecisionStatuses.Overridden, choice, reason,
            [new("owner", "human:" + owner.User.Id, choice, now)],
            OverrideReference: $"override:{request.ExpectedSteps}")
        { RuleId = design is not null && choice == DesignReviewDecisions.Waive ? ruleId : null };
        if (record.Timeline[0].TeamChange is not { } teamChange)
            return Response(store.Override(record, request.ExpectedSteps, step, recipients));
        if (choice != "undo")
            return Results.BadRequest(new { error = "invalid-team-change-override", message = "Choose undo to reverse a team change." });

        lock (changes.Gate)
            return Response(store.Override(record, request.ExpectedSteps, step, recipients,
                () => StudioRevertProposalEndpoints.UndoTeamChange(record.Id, teamChange, TeamActor.Owner(owner), editor, retirements)));

        IResult Response(bool saved) => saved
            ? Results.Ok(store.Read(record.Id))
            : Results.Conflict(new { error = "decision-changed", message = "The decision changed. Reload it before overriding." });
    }

    internal static IReadOnlyList<TeamDecisionEntry> TeamEntries(AccessViewer viewer, StudioDecisionStore store,
        ProjectRegistry projects, bool owner)
    {
        var seen = owner ? store.SeenTeamChanges() : [];
        var team = store.TeamDecisions(approvals: owner)
            .Where(record => CanRead(viewer, record, projects)
                && (record.Timeline[0].TeamChange is not null || record.Status == StudioDecisionStatuses.Open))
            .Select(record =>
            {
                var first = record.Timeline[0];
                return new TeamDecisionEntry(record.Id, record.Question, first.Kind, first.AtUtc,
                    owner && (first.TeamHireApproval is not null || IsTopChange(record) && !seen.Contains(record.Id)),
                    first.TeamChange?.WeeklyCostChangeUsd ?? first.TeamHireApproval?.EstimatedWeeklyUsd ?? 0,
                    first.TeamHireApproval);
            });
        // AGT-4980: a revert proposal stays pinned until its addressee has decided it.
        var reverts = store.RevertProposals().Where(record => CanRead(viewer, record, projects))
            .Select(record => new TeamDecisionEntry(record.Id, record.Question, record.Timeline[0].Kind,
                record.Timeline[0].AtUtc, record.Status == StudioDecisionStatuses.Open, 0, null)
            {
                Status = record.Status,
                AddresseeKind = record.Timeline[0].RevertProposal?.AddresseeKind,
            });
        // AGT-5580: a member's proposal for its own look and voice waits for the Owner alone.
        var own = (owner ? store.ChatProposals(ChatActionKinds.MemberPresentationSet) : [])
            .Where(record => record.Status == StudioDecisionStatuses.Open && CanRead(viewer, record, projects))
            .Select(record => new TeamDecisionEntry(record.Id, record.Question, record.Timeline[0].Kind, record.Timeline[0].AtUtc, true, 0, null)
                { Status = record.Status, AddresseeKind = "owner" });
        var design = (owner ? store.OpenDesignDecisions() : [])
            .Where(record => CanRead(viewer, record, projects)
                && record.Timeline[0].DesignGrounds is { Shadow: false }
                && record.Status == StudioDecisionStatuses.Open && record.EscalatedToOwner())
            .Select(record => new TeamDecisionEntry(record.Id, record.Question, DesignReviewDecisions.GroundsStep,
                record.Timeline[0].AtUtc, true, 0, null)
                { Status = record.Status, AddresseeKind = "owner" });
        return team.Concat(reverts).Concat(own).Concat(design)
            .OrderByDescending(entry => entry.Pinned).ThenByDescending(entry => entry.AtUtc).ToArray();
    }

    internal static bool IsTopChange(StudioDecisionRecord record) =>
        record.Timeline[0] is { TeamChange: not null } step && step.Deciders.Any(decider => decider.Kind == "team-member");

    internal static string? ResolveTrigger(HttpContext context, string? id)
    {
        if (id is null) return null;
        var store = context.RequestServices.GetRequiredService<StudioDecisionStore>();
        var projects = context.RequestServices.GetRequiredService<ProjectRegistry>();
        return store.Read(id) is { } record && CanRead(context, record, projects) ? record.Id : null;
    }

    internal static bool CanRead(AccessViewer viewer, StudioDecisionRecord record, ProjectRegistry projects)
        => CanReadProject(viewer, record.Project, projects);

    internal static bool CanReadProject(AccessViewer viewer, string? project, ProjectRegistry projects)
    {
        if (viewer.Access is { } access)
            return project is not null
                ? access.AllowsProject(IamPermissions.ProjectRead, project)
                : access.Allows(IamPermissions.WorkspaceRead, PermissionTarget.WorkspaceWide);

        return ProjectAccessAuthorization.ShowsProject(viewer, project, projects);
    }
}
