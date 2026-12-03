using AgentStudio.Security;
using AgentStudio.Operator;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>One card the desk asks to preview for a grouped answer (AGT-4309).</summary>
public sealed record DecisionBatchPreviewItem(string JobId, string? Project = null, string? Correlation = null);

public sealed record DecisionBatchPreviewRequest(IReadOnlyList<DecisionBatchPreviewItem>? Items);

/// <summary>
/// One frozen member of a desk batch preview: what the caller may submit
/// (<see cref="Revision"/>, <see cref="ProposedReason"/>) and which owner
/// answers it (<see cref="Authority"/>). The readiness facts are AGT-3564's.
/// </summary>
public sealed record DecisionBatchMember(
    string JobId,
    string Key,
    string Project,
    string WatchPath,
    string Title,
    string State,
    string Revision,
    string DecisionKind,
    string Action,
    string TargetState,
    string RefusalSubtype,
    string Authority,
    string Headline,
    string ProposedReason,
    string? Reservation,
    string? Evidence,
    string? Correlation);

public sealed record DecisionBatchPreview(DateTime CheckedAtUtc, IReadOnlyList<DecisionBatchMember> Members);

/// <summary>Who may answer a previewed member.</summary>
public static class DecisionBatchAuthorities
{
    /// <summary>Every check passes: the ordinary batch move accepts it.</summary>
    public const string Routine = "routine";
    /// <summary>A reasoned exception: only the AGT-4018 operator approval sheet may accept it.</summary>
    public const string ApprovalSheet = "approval-sheet";
    /// <summary>A deploy or a person must act first; no batch answers it.</summary>
    public const string HumanOnly = "human-only";
    /// <summary>A hard refusal (missing proof, batch gate, not integrated, stale): no batch answers it.</summary>
    public const string Refused = "refused";
}

/// <summary>
/// AGT-4309 - maps an AGT-3564 readiness verdict to the path that may answer
/// it. Only a ready Human Review card is routine; a reasoned exception whose
/// override the completion allows goes to the approval sheet; everything else
/// stays out of every batch.
/// </summary>
public static class DecisionBatchPreviewPolicy
{
    public const int MaxItems = 100;

    public static string Authority(string state, AcceptanceReadinessItem readiness)
    {
        if (state != TaskStates.HumanReview) return DecisionBatchAuthorities.Refused;
        return readiness.Readiness switch
        {
            AcceptanceReadinessClasses.Ready => DecisionBatchAuthorities.Routine,
            AcceptanceReadinessClasses.ReviewConcerns or AcceptanceReadinessClasses.IntegratedUnverified
                when readiness.OverrideAllowed => DecisionBatchAuthorities.ApprovalSheet,
            AcceptanceReadinessClasses.WaitingDeploy or AcceptanceReadinessClasses.OwnerDecision
                => DecisionBatchAuthorities.HumanOnly,
            _ => DecisionBatchAuthorities.Refused,
        };
    }

    public static DecisionBatchMember Member(TaskInfo card, string revision, AcceptanceReadinessItem readiness,
        string? correlation)
    {
        var authority = Authority(card.State, readiness);
        return new DecisionBatchMember(
            card.Id, card.Key ?? card.Id, card.ProjectName, card.WatchPath, card.Title, card.State, revision,
            readiness.Readiness, "accept", TaskStates.Completed,
            readiness.Readiness == AcceptanceReadinessClasses.Ready ? "none" : readiness.Stage,
            authority, readiness.Headline,
            authority == DecisionBatchAuthorities.Routine ? "All acceptance checks pass; accepted as delivered." : readiness.Reason,
            readiness.Concern ?? readiness.Missing,
            readiness.ReportRef ?? readiness.LatestResultRef,
            correlation);
    }
}

public static class BatchMoveEndpoints
{
    public static void MapBatchMoveEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/batch-move", async (
            BatchMoveRequest req,
            HttpContext context,
            BatchMoveJobCoordinator jobs,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            OperatorCoordinationStore attention,
            CancellationToken ct) =>
        {
            if (req?.Items is null || req.Items.Count == 0)
                return Results.BadRequest(new { error = "items is required and must contain at least one entry" });
            if (req.Items.Count > 500)
                return Results.BadRequest(new { error = "items must contain no more than 500 entries" });
            if (req.IdempotencyKey is { Length: > 200 })
                return Results.BadRequest(new { error = "idempotencyKey must contain no more than 200 characters" });

            // A batch has one HTTP revision header but may touch many cards.
            // API tokens use the single-card route for each guarded move.
            var service = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal;
            if (service is { Origin: ServiceAccountOrigins.ApiToken })
                return Results.Conflict(new { error = "attention-lease-required",
                    message = "Use a single-card move with attention and If-Match." });

            var projectNames = req.Items
                .Select(item => scanner.FindJob(
                    item.JobId,
                    string.IsNullOrWhiteSpace(item.WatchPath) ? null : item.WatchPath)?.ProjectName)
                .ToArray();
            // Permission-aware per task: the Product role never batch-moves,
            // also not where the caller holds a stronger role elsewhere.
            if (!ProjectAccessAuthorization.AllowsTasks(context, projectNames, IamPermissions.ProjectCardsWrite, projects)
                || projectNames.Any(project => ProjectAccessAuthorization.IsProductRoleIn(context, project)))
            {
                return Results.Json(
                    new { error = "project-scope-denied", message = "This account is not a member of every task in the batch." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var clientId = context.Items["ClientId"] as string
                ?? context.Request.Headers["X-Client-Id"].FirstOrDefault();
            var cause = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal account
                ? account.ActorId
                : TimelineActors.Human(clientId ?? string.Empty);
            // A lost response is resubmitted with the same key: return the job
            // already queued, before the revision check, because its applied
            // members have changed revision by now.
            if (jobs.TryGetIdempotent(cause, req.IdempotencyKey, out var replayed))
                return Results.Accepted($"/api/tasks/batch-move/{replayed!.Id}", replayed);

            // AGT-4309: a previewed member must name a card that exists now with
            // the revision the preview froze. A tampered key or revision refuses
            // the whole request before anything is queued; a change after this
            // point is caught again in the lane lock and skips only that item.
            var stale = req.Items
                .Where(item => item.ExpectedRevision is not null)
                .Select(item => (item, card: scanner.FindJob(item.JobId,
                    string.IsNullOrWhiteSpace(item.WatchPath) ? null : item.WatchPath)))
                .Where(pair => pair.card is null
                    || !string.Equals(OperatorCoordinationStore.Revision(pair.card.FolderPath),
                        pair.item.ExpectedRevision, StringComparison.Ordinal))
                .Select(pair => new { jobId = pair.item.JobId, correlation = pair.item.Correlation,
                    error = pair.card is null ? "member-not-found" : "member-revision-mismatch" })
                .ToArray();
            if (stale.Length > 0)
                return Results.Conflict(new { error = "batch-members-stale",
                    message = "Preview the group again; these members do not match the current cards.", members = stale });

            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem]
                is HumanPrincipal { User.Role: StudioRoles.Owner })
            {
                foreach (var item in req.Items)
                    if (scanner.FindJob(item.JobId, item.WatchPath) is { } card)
                        await attention.OwnerActionAsync(card.TaskKey, card.ProjectName,
                            OperatorEndpoints.Actor(context), ct);
            }

            var (job, _) = jobs.EnqueueOnce(req.Items, projectNames, cause, req.IdempotencyKey);
            return Results.Accepted($"/api/tasks/batch-move/{job.Id}", job);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        // AGT-4309: freeze the members of a desk group. Reads only; the
        // readiness verdict is AGT-3564's completion dry run.
        group.MapPost("/batch-move/preview", (
            DecisionBatchPreviewRequest? req,
            HttpContext context,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            AcceptanceReadinessService readiness,
            CancellationToken ct) =>
        {
            if (req?.Items is not { Count: > 0 } items)
                return Results.BadRequest(new { error = "items is required and must contain at least one entry" });
            if (items.Count > DecisionBatchPreviewPolicy.MaxItems)
                return Results.BadRequest(new { error = $"items must contain no more than {DecisionBatchPreviewPolicy.MaxItems} entries" });

            var cards = new List<(TaskInfo Card, string? Correlation)>();
            foreach (var item in items)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.JobId))
                    return Results.BadRequest(new { error = "every item needs a jobId" });
                var storage = item.Project is null ? null : ResolveWatchPath(projects, item.Project, null);
                if (item.Project is not null && storage is null)
                    return Results.NotFound(new { error = "project-not-found", item.Project });
                var card = scanner.FindJob(item.JobId, storage);
                if (card is null)
                    return Results.NotFound(new { error = "task-not-found", item.JobId });
                cards.Add((card, item.Correlation));
            }
            var projectNames = cards.Select(entry => (string?)entry.Card.ProjectName).ToArray();
            if (!ProjectAccessAuthorization.AllowsTasks(context, projectNames, IamPermissions.ProjectCardsWrite, projects)
                || projectNames.Any(project => ProjectAccessAuthorization.IsProductRoleIn(context, project)))
                return Results.Json(
                    new { error = "project-scope-denied", message = "This account is not a member of every task in the batch." },
                    statusCode: StatusCodes.Status403Forbidden);

            var members = cards
                .DistinctBy(entry => entry.Card.TaskKey, StringComparer.OrdinalIgnoreCase)
                .Select(entry =>
                {
                    ct.ThrowIfCancellationRequested();
                    // Read the revision before the verdict: a write in between
                    // makes the frozen revision stale, never the verdict newer.
                    var revision = OperatorCoordinationStore.Revision(entry.Card.FolderPath);
                    return DecisionBatchPreviewPolicy.Member(entry.Card, revision,
                        readiness.Evaluate(entry.Card, ct), entry.Correlation);
                })
                .ToArray();
            return Results.Ok(new DecisionBatchPreview(DateTime.UtcNow, members));
        });

        group.MapGet("/batch-move/{batchId}", (
            string batchId,
            HttpContext context,
            BatchMoveJobCoordinator jobs,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (!jobs.TryGetProjectNames(batchId, out var projectNames)
                || !jobs.TryGet(batchId, out var job))
            {
                return Results.NotFound(new { error = $"Unknown batch move job '{batchId}'" });
            }

            if (!ProjectAccessAuthorization.AllowsTasks(context, projectNames, projects))
            {
                return Results.Json(
                    new { error = "project-scope-denied", message = "This account is not a member of every task in the batch." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return Results.Ok(job);
        });
    }
}
