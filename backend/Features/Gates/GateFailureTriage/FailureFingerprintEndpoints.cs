using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// The failure history routes of the monolith authority (AGT-5420). Paths and
/// contracts match the Task Server, so a runner calls either one unchanged.
/// </summary>
public static class FailureFingerprintEndpoints
{
    public static void MapFailureFingerprintEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/failure-fingerprints", (string? fingerprint, DateTime? sinceUtc,
            HttpContext context, LocalFailureFingerprints fingerprints) => Execute(fingerprints, () =>
                Results.Ok(fingerprints.Read(fingerprint, sinceUtc, RunnerProjectBinding.Runner(context), ReadsIds(context)))));
        app.MapPost("/api/v1/failure-fingerprints", (RecordFailureFingerprintRequest request,
            HttpContext context, LocalFailureFingerprints fingerprints) => Execute(fingerprints, () =>
                fingerprints.Record(request, RunnerProjectBinding.Runner(context), ReadsIds(context)) is { } history
                    ? Results.Json(history, statusCode: StatusCodes.Status201Created)
                    : Results.Json(new ApiError("runner-project-denied",
                        "The Runner credential is not bound to the project of this card."),
                        statusCode: StatusCodes.Status403Forbidden)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);
    }

    /// <summary>
    /// A runner compares cards by id. The local profile has no runner
    /// principal, so only a signed-in person reads keys.
    /// </summary>
    private static bool ReadsIds(HttpContext context)
        => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal;

    private static IResult Execute(LocalFailureFingerprints fingerprints, Func<IResult> action)
    {
        if (!fingerprints.Available)
            return Results.Json(new ApiError("not-ready", "The failure fingerprint store requires the installation task repository."),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        try { return action(); }
        catch (ArgumentException exception) { return Results.BadRequest(new ApiError("invalid-request", exception.Message)); }
        catch (FailureFingerprintConflictException exception)
        {
            return Results.Conflict(new ApiError("failure-fingerprint-conflict", exception.Message));
        }
    }
}
