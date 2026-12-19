using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>Body of <c>POST /api/workspaces/{id}/team-members/operator-brief</c>: reviewed OP-04 receipts for one night.</summary>
public sealed record OperatorBriefPublishRequest(
    DateTime WindowStartUtc, DateTime WindowEndUtc,
    IReadOnlyList<OperatorBriefDecision>? Decisions, IReadOnlyList<OperatorBriefAction>? Actions,
    OperatorBriefFacts? Facts, bool ModelDenied = false, string? Family = null, string? Provenance = null);

/// <summary>
/// Production path of the operator decision-brief: the workspace's fleet-operator team member posts the
/// night's reviewed receipts (adapter-produced or manually entered); the brief is rendered for the
/// projects the caller may read, published to <c>workspace:{id}</c> under <c>operator-night-yyyy-MM-dd</c>
/// with If-Match, and its article ref is saved as the team member report the team issue composes from.
/// </summary>
public static class OperatorBriefEndpoints
{
    public static void Map(RouteGroupBuilder teamMembers)
        => teamMembers.MapPost("/operator-brief", (string id, OperatorBriefPublishRequest request, HttpContext context,
            AccessSecurityStore security, MagazineStore magazine, TeamMemberReportStore reports,
            ProjectRegistry projects, WorkspaceRegistry workspaces, TeamMemberGoals goals) =>
        {
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not ServiceAccountPrincipal principal)
                return MagazineEndpoints.Error(StatusCodes.Status403Forbidden, "operator-brief-forbidden",
                    "Only the workspace's fleet-operator team member publishes its night brief.");
            var resolved = MagazineAccess.Resolve(context, "workspace:" + id, IamPermissions.MagazineWrite, projects, workspaces);
            if (resolved.Scope is not { } scope) return resolved.Refusal!;
            var access = context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess;
            var audience = projects.List().Where(project => !project.Archived
                    && string.Equals(project.WorkspaceId, scope.Id, StringComparison.OrdinalIgnoreCase)
                    && (access is null || access.AllowsProject(IamPermissions.MagazineRead, project.Id)))
                .Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
            var authorization = new OperatorBriefAuthorization(principal.ActorId,
                security.FleetOperatorOperations(principal.AccountId, scope.Id!), MayWriteMagazine: true);
            try
            {
                var input = new OperatorBriefInput(scope.Id!, request.WindowStartUtc, request.WindowEndUtc,
                    request.Decisions ?? [], request.Actions ?? [], request.Facts ?? OperatorBriefFacts.None, request.ModelDenied);
                var brief = OperatorDecisionBrief.Render(input, audience,
                    new OperatorBriefFilter(request.Family, request.Provenance),
                    decision => goals.GoalsForSources(decision.ProjectId, decision.Sources));
                var result = PublishAndRecord(scope, input, brief, authorization, magazine, reports, principal, DateTime.UtcNow);
                return Results.Ok(result);
            }
            catch (ArgumentException error)
            {
                return MagazineEndpoints.Error(StatusCodes.Status400BadRequest, "operator-brief-invalid", error.Message);
            }
            catch (MagazineException error)
            {
                return Results.Json(new { error = error.Code, message = error.Message, currentRevision = error.CurrentRevision },
                    statusCode: error.Status);
            }
        }).RequirePermission(IamPermissions.MagazineWrite);

    public sealed record Result(string Outcome, string ReportRef, MagazineArticle Article, TeamMemberReportRecordV1 Report);

    /// <summary>
    /// Publishes first, then records the report and weekly aggregate for the stored revision. A retry
    /// after a failure between the steps finds the article unchanged and records the same revision again;
    /// both records are keyed by that revision, so nothing is counted twice.
    /// </summary>
    internal static Result PublishAndRecord(MagazineScope scope, OperatorBriefInput input, OperatorBriefDocument brief,
        OperatorBriefAuthorization authorization, MagazineStore magazine, TeamMemberReportStore reports,
        ServiceAccountPrincipal principal, DateTime now)
    {
        var (article, outcome) = new OperatorBriefPublisher(magazine).Publish(scope, brief, authorization);
        var reportRef = OperatorDecisionBrief.ReportRef(scope, brief.Slug, article.CurrentRevision);
        var receipt = new TeamMemberOccurrenceReceipt($"operator-brief:{brief.Slug}@{article.CurrentRevision}",
            scope.Id!, principal.TeamMemberId ?? FleetOperatorPolicy.RoleId, FleetOperatorPolicy.RoleId, "1",
            input.WindowEndUtc, now, "completed", null, [reportRef], null);
        var report = reports.SaveCompleted(scope.Id!, TeamMemberReportStore.BuildOperatorBrief(receipt, brief, reportRef, now));
        reports.FoldOperatorWeek(scope.Id!, weeks => OperatorWeeklyAggregates.Fold(weeks, input, brief, reportRef));
        return new Result(outcome, reportRef, article, report);
    }
}
