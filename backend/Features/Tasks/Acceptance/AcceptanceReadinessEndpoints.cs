using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>One card of an acceptance-readiness request.</summary>
public sealed record AcceptanceReadinessRequestItem(string JobId, string? Project = null, string? WatchPath = null,
    string? ExpectedOpportunityId = null);

/// <summary>Either the named cards or every Human Review card of <see cref="Project"/>.</summary>
public sealed record AcceptanceReadinessRequest(
    string? Project = null,
    IReadOnlyList<AcceptanceReadinessRequestItem>? Items = null,
    bool IncludeCandidates = false);

/// <summary>
/// AGT-3564 - <c>POST /api/tasks/acceptance-readiness</c> answers, for each
/// Human Review card, what its acceptance would answer now: ready, or which
/// check refuses it and why. The route is a dry run of the completion and
/// changes nothing; it is a POST because the completion checks read Git, and
/// read requests serve published facts only (AGT-3321). Accepting the ready
/// cards goes through the normal batch move, a round through the normal
/// continue route.
/// </summary>
public static class AcceptanceReadinessEndpoints
{
    public const int MaxItems = 500;

    public static void MapAcceptanceReadinessEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/acceptance-readiness", (
            AcceptanceReadinessRequest? req,
            HttpContext context,
            TaskScannerService scanner,
            ProjectRegistry projects,
            AcceptanceReadinessService readiness,
            OperatorDecisionLog events,
            CancellationToken ct) =>
        {
            if (req is null || (req.Items is not { Count: > 0 } && string.IsNullOrWhiteSpace(req.Project)))
                return Results.BadRequest(new { error = "items or project is required" });
            if (req.Items is { Count: > MaxItems })
                return Results.BadRequest(new { error = $"items must contain no more than {MaxItems} entries" });

            if (req.IncludeCandidates)
                return ReadCandidates(req, context, scanner, projects, readiness, events, ct);

            List<TaskInfo> cards;
            if (req.Items is { Count: > 0 } items)
            {
                cards = items
                    .Select(item => string.IsNullOrWhiteSpace(item.JobId) ? null
                        : scanner.FindJob(item.JobId, ResolveWatchPath(projects, item.Project, item.WatchPath)))
                    .OfType<TaskInfo>()
                    .ToList();
            }
            else
            {
                var storage = ResolveWatchPath(projects, req.Project, null);
                if (storage is null)
                    return Results.NotFound(new { error = $"Project '{req.Project}' was not found." });
                cards = scanner.ScanAllJobs()
                    .Where(card => card.State == TaskStates.HumanReview
                        && string.Equals(card.WatchPath, storage, StringComparison.OrdinalIgnoreCase))
                    .Select(card => scanner.FindJob(card.Id, card.WatchPath))
                    .OfType<TaskInfo>()
                    .ToList();
            }

            if (!ProjectAccessAuthorization.AllowsTasks(context, cards.Select(card => card.ProjectName),
                    IamPermissions.ProjectRead, projects))
                return Results.Json(
                    new { error = "project-scope-denied", message = "This account cannot read every task in the request." },
                    statusCode: StatusCodes.Status403Forbidden);

            return Results.Ok(readiness.Evaluate(cards, ct));
        });
    }

    private static IResult ReadCandidates(AcceptanceReadinessRequest request, HttpContext context,
        TaskScannerService scanner, ProjectRegistry projects, AcceptanceReadinessService readiness,
        OperatorDecisionLog events, CancellationToken ct)
    {
        var selected = new List<(TaskInfo Card, string? Expected)>();
        if (request.Items is { Count: > 0 } items)
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var project = item.Project ?? request.Project;
                var storage = ResolveWatchPath(projects, project, project is null ? item.WatchPath : null);
                if ((project is not null || item.WatchPath is not null) && string.IsNullOrWhiteSpace(storage))
                    return Results.NotFound(new { error = "project-not-found" });
                if (storage is not null && !CanRead(storage))
                    return ScopeDenied();

                var card = scanner.FindJob(item.JobId, storage);
                if (card is null)
                {
                    if (storage is null && !ProjectAccessAuthorization.AllowsTasks(context, [null],
                            IamPermissions.ProjectRead, projects))
                        return ScopeDenied();
                    return Results.NotFound(new { error = "task-not-found", item.JobId });
                }
                if (!CanRead(card.WatchPath))
                    return ScopeDenied();
                selected.Add((card, item.ExpectedOpportunityId));
            }
        }
        else
        {
            var storage = ResolveWatchPath(projects, request.Project, null);
            if (storage is null)
                return Results.NotFound(new { error = "project-not-found" });
            if (!CanRead(storage))
                return ScopeDenied();
            selected.AddRange(scanner.ScanAllJobs()
                .Where(card => WatchPathComparison.PathsEqual(card.WatchPath, storage) &&
                    AcceptanceReadinessService.SelectCandidate(card))
                .Select(card => (card, (string?)null)));
        }

        var candidates = selected.Select(item =>
        {
            ct.ThrowIfCancellationRequested();
            var candidate = readiness.EvaluateCandidate(scanner, item.Card, ct);
            var project = projects.FindByStorageLocation(item.Card.WatchPath);
            var observation = project is null ? null : events.FindOpenAcceptanceCandidate(project.Id, candidate.TaskKey);
            return candidate.Revalidate(item.Expected, observation);
        }).ToArray();
        return Results.Ok(new AcceptanceCandidateReport(candidates));

        bool CanRead(string storage) => ProjectAccessAuthorization.AllowsTasks(context,
            [projects.FindByStorageLocation(storage)?.Id], IamPermissions.ProjectRead, projects);
    }

    private static IResult ScopeDenied() => Results.Json(
        new { error = "project-scope-denied", message = "This account cannot read every task in the request." },
        statusCode: StatusCodes.Status403Forbidden);
}
