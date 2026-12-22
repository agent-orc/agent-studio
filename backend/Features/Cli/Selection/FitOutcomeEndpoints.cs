using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.Cli;

/// <summary>Body for <c>POST /api/quota-distribution/fit-proposals/{id}/accept</c>: the project that receives the table card.</summary>
public sealed record FitProposalAcceptRequest(string? Project);

/// <summary>Body for <c>POST /api/quota-distribution/fit-proposals/{id}/decline</c>.</summary>
public sealed record FitProposalDeclineRequest(string? Reason);

/// <summary>AGT-5249: fit outcomes per fit rule and provider, and the Owner's answer to a fit table proposal.</summary>
public static class FitOutcomeEndpoints
{
    public const string OutcomesPath = "/api/quota-distribution/fit-outcomes";
    /// <summary>The longest period one report reads.</summary>
    internal static readonly TimeSpan MaxRange = TimeSpan.FromDays(400);

    public static void MapFitOutcomeEndpoints(this WebApplication app)
    {
        app.MapGet(OutcomesPath, (string? from, string? to, FitOutcomeService outcomes, TimeProvider clock) =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var end = to is null ? now : Parse(to);
            var start = from is null && end is { } until
                ? new DateTime(until.Year, until.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-2) : from is null ? null : Parse(from);
            if (start is null || end is null || start >= end || end - start > MaxRange)
                return Results.BadRequest(new { error = "invalid-fit-outcome-range",
                    message = "Give from and to as ISO dates or times (UTC), from before to, at most 400 days apart." });
            return Results.Ok(outcomes.Report(start.Value, end.Value));
        }).RequirePermission(IamPermissions.WorkspaceOperate);

        app.MapPost("/api/quota-distribution/fit-proposals/{id}/accept", (string id, FitProposalAcceptRequest request,
            HttpContext context, FitOutcomeService outcomes, AccessSecurityStore security) =>
        {
            if (StudioDecisionContext.Owner(context, security) is not { } owner) return NotOwner();
            if (string.IsNullOrWhiteSpace(request.Project))
                return Results.BadRequest(new { error = "project-required",
                    message = "Name the project whose repository holds the provider fit table." });
            return Answer(outcomes.Accept(id, request.Project.Trim(), owner.User.Id));
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        app.MapPost("/api/quota-distribution/fit-proposals/{id}/decline", (string id, FitProposalDeclineRequest request,
            HttpContext context, FitOutcomeService outcomes, AccessSecurityStore security) =>
        {
            if (StudioDecisionContext.Owner(context, security) is not { } owner) return NotOwner();
            if (request.Reason is { Length: > 1600 })
                return Results.BadRequest(new { error = "invalid-reason", message = "A reason has at most 1,600 characters." });
            return Answer(outcomes.Decline(id, owner.User.Id, request.Reason));
        }).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    /// <summary>An ISO date (<c>2026-12-01</c>, midnight UTC) or time; a time without offset is UTC.</summary>
    internal static DateTime? Parse(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed.UtcDateTime : null;

    private static IResult NotOwner() => Results.Json(new { error = "fit-proposal-owner",
        message = "Only the Owner decides a provider fit table proposal." }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult Answer(FitProposalAnswer answer) => answer.Error switch
    {
        null => Results.Ok(new { record = answer.Record, cardKey = answer.CardKey }),
        "proposal-not-found" or "project-not-found" => Results.NotFound(new { error = answer.Error }),
        "card-not-created" => Results.Problem("The card could not be created. Retry this request."),
        _ => Results.Conflict(new { error = answer.Error, record = answer.Record }),
    };
}
