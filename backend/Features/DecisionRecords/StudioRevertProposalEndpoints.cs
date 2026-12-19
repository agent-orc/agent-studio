using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using System.Text.Json;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// AGT-4980: <c>POST /api/decision-records/{id}/revert</c>, the answer to a revert proposal of the
/// Organisation department (owner decision E59). Only the addressee answers: the Owner, or the team
/// top the proposal names while it still holds <c>team.edit</c>. The department itself, or any other
/// team member, is refused; it never reverts by itself.
/// </summary>
internal static class StudioRevertProposalEndpoints
{
    internal static void MapStudioRevertProposalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/decision-records/{id}/revert", (string id, RevertDecisionRequest request, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects, AccessSecurityStore security, TimeProvider clock,
            TeamMemberActivationStore activations, TeamDefinitionEditor editor, TeamChangeLog changes, StudioDataRepository data,
            TeamRetirements retirements) =>
            AccessSecurityEndpoints.Execute(() => Decide(id, request, context, store, projects, security, clock,
                activations, editor, changes, data, retirements)))
            .RequirePermission(IamPermissions.WorkspaceAdminister)
            // A team top's session reaches the handler, which checks the addressee and the current grant.
            .WithMetadata(new TeamDelegation(TeamAuthority.Edit));
    }

    private static IResult Decide(string id, RevertDecisionRequest request, HttpContext context, StudioDecisionStore store,
        ProjectRegistry projects, AccessSecurityStore security, TimeProvider clock, TeamMemberActivationStore activations,
        TeamDefinitionEditor editor, TeamChangeLog changes, StudioDataRepository data, TeamRetirements retirements)
    {
        if (store.Read(id) is not { } record || !StudioDecisionEndpoints.CanReadProject(context, record.Project, projects)
            || record.Timeline[0].RevertProposal is not { } proposal)
            return Results.NotFound();
        var choice = request.Choice?.Trim();
        var reason = request.Reason?.Trim().ReplaceLineEndings("\n");
        if (choice is not ("revert" or "keep") || reason is { Length: > 1600 } || reason?.Contains('\0') == true)
            return Results.BadRequest(new { error = "invalid-revert-decision",
                message = "Choose revert or keep and write a reason of up to 1,600 characters." });
        if (record.Status != StudioDecisionStatuses.Open)
            return Results.Conflict(new { error = "revert-decided", message = "This revert proposal is already decided." });

        if (Actor(context, proposal, security, activations, data) is not { } actor)
            return Results.Json(new { error = "revert-not-addressee",
                message = "Only the Owner or the team top this proposal is addressed to can decide it." }, statusCode: 403);
        var now = clock.GetUtcNow().UtcDateTime;
        var text = string.IsNullOrEmpty(reason) ? null : reason;
        var decider = new StudioDecisionDecider(actor.Kind, actor.Identity, choice, now);

        if (choice == "revert" && proposal.Action == StudioRevertActions.UndoTeamChange)
        {
            if (store.Read(proposal.ChangeDecisionId) is not { } change || change.Timeline[0].TeamChange is not { } teamChange)
                return Results.Conflict(new { error = "revert-change-missing", message = "The change record of this proposal is missing." });
            // The undo of AGT-4971 marks the change record first; a failure after it is decided by the
            // department's next run, which finds the change undone.
            if (change.Status != StudioDecisionStatuses.Overridden || change.Choice != "undo")
            {
                var undo = new StudioDecisionStep("revert", now, StudioDecisionStatuses.Overridden, "undo",
                    text ?? "Reverted on the Organisation department's proposal " + record.Id + ".", [decider],
                    OverrideReference: "revert:" + record.Id);
                bool undone;
                lock (changes.Gate)
                    undone = store.Override(change, change.Timeline.Count, undo, [],
                        () => UndoTeamChange(change.Id, teamChange, actor, editor, retirements));
                if (!undone)
                    return Results.Conflict(new { error = "decision-changed", message = "The change record changed. Reload it and decide again." });
            }
        }
        else if (choice == "revert")
        {
            // Other kinds return to the earlier version through the object's own save, which writes its change record.
            if (proposal.RestoreVersion is not { } version || !store.IsCurrentVersion(proposal.ObjectKind, proposal.ObjectId, version))
                return Results.Conflict(new { error = "revert-restore-first",
                    message = $"Make version {proposal.RestoreVersion} of {StudioChanges.Label(proposal.ObjectKind)} {proposal.ObjectId} current again in its editor, then decide." });
        }

        var step = new StudioDecisionStep(StudioChangeWatch.RevertDecisionKind, now, StudioDecisionStatuses.Decided, choice,
            text ?? (choice == "revert" ? "Reverted the change." : "Kept the change."), [decider]);
        return store.DecideRevert(record, step)
            ? Results.Ok(store.Read(record.Id))
            : Results.Conflict(new { error = "revert-decided", message = "This revert proposal is already decided." });
    }

    /// <summary>The Owner decides every proposal; a team member session only the one addressed to it as team top.</summary>
    private static TeamActor? Actor(HttpContext context, StudioRevertProposal proposal, AccessSecurityStore security,
        TeamMemberActivationStore activations, StudioDataRepository data)
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal
            { Origin: ServiceAccountOrigins.TeamMember, CreatedBy: { } sponsor, TeamMemberId: { } key } account)
        {
            if (proposal.AddresseeKind != StudioChangeActorKinds.TeamMember
                || StudioVersionIdentity.TeamScopeOf(proposal.Team) is not { } scope
                || account.TeamMemberWorkspaceId != scope.WorkspaceId
                || activations.FindByRecordKey(scope.WorkspaceId, key)?.InstanceId is not { } instance
                || proposal.Addressee != "team-member:" + instance)
                return null;
            var definition = TeamDefinitionEditor.Definition(data.ReadSnapshot(refreshRemote: false), scope);
            var actor = new TeamActor(sponsor, account.AccountName, instance);
            TeamAuthority.Require(actor, definition, TeamDefinitionValidator.Members(activations, scope.WorkspaceId), TeamAuthority.Edit);
            return actor;
        }
        return StudioDecisionContext.Owner(context, security) is { } owner ? TeamActor.Owner(owner) : null;
    }

    /// <summary>The undo of AGT-4971 for a hire, retirement or team edit.</summary>
    internal static void UndoTeamChange(string decisionId, StudioTeamChange teamChange, TeamActor actor,
        TeamDefinitionEditor editor, TeamRetirements retirements)
    {
        var scope = new TeamScope(teamChange.WorkspaceId, teamChange.ProjectId);
        if (teamChange.Action == "edit")
        {
            editor.Restore(scope, teamChange, actor);
            return;
        }
        var before = teamChange.Action == "retire"
            ? teamChange.Before?.Deserialize<TeamRetirementSnapshot>(TeamDefinition.Json) : null;
        // AGT-4984: undoing a retirement also restores the team files its handover rewrote.
        retirements.Undo(teamChange, before, actor, decisionId);
    }
}
