using System.Globalization;

namespace AgentStudio.MorningRound;

internal static class MorningRoundEndpoints
{
    internal static void AddMorningRound(this IServiceCollection registrations, bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<MorningRoundStore>();
        registrations.AddSingleton<MorningRoundService>();
        registrations.AddSingleton<RoundTeamSource>();
        registrations.AddSingleton<RoundDeploySource>();
        registrations.AddSingleton<RoundQualitySource>();
        registrations.AddSingleton<RoundWorkSource>();
        registrations.AddSingleton<RoundQuotaSource>();
        registrations.AddSingleton<RoundReadingCache>();
        registrations.AddSingleton<RoundFigureStore>();
        registrations.AddSingleton<RoundChoiceStore>();
        registrations.AddSingleton<RoundBoardService>();
        registrations.AddSingleton<RoundSpeechSignal>();
        registrations.AddSingleton<RoundSpeechService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1449, () => registrations.AddHostedService<RoundSpeechWorker>());
    }

    internal static void MapMorningRoundEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/projects/{projectName}/morning-round",
            (string projectName, string? date, MorningRoundService rounds, ILogger<MorningRoundService> logger) =>
            {
                DateOnly? day = null;
                if (!string.IsNullOrEmpty(date))
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                        return Results.BadRequest(new { errorCode = "invalid-date", error = "The date is written yyyy-MM-dd." });
                    day = parsed;
                }
                try
                {
                    return rounds.Read(projectName, day) is { } round
                        ? Results.Ok(round)
                        : UnknownProject(projectName);
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "morning-round-unreadable project={Project}", projectName);
                    return Results.Json(new { errorCode = "round-unreadable", error = "The stored morning round cannot be read." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            })
            .RequireStudioRole(StudioRoles.Owner);

        app.MapGet("/api/projects/{projectName}/morning-round/board",
            async (string projectName, HttpContext context, RoundBoardService board) =>
                await board.Read(projectName, context) is { } answer ? Results.Ok(answer) : UnknownProject(projectName))
            .RequireStudioRole(StudioRoles.Owner);

        app.MapPut("/api/projects/{projectName}/morning-round/board/{roleId}/choice",
            (string projectName, string roleId, RoundWidgetChoice? choice, RoundBoardService board, ILogger<RoundBoardService> logger) =>
            {
                try
                {
                    return board.Choose(projectName, roleId, choice) switch
                    {
                        null => Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}' or role '{roleId}'" }),
                        { Refusal: { } refusal } => Results.BadRequest(new { errorCode = refusal.Code, error = refusal.Error }),
                        { Stored: var stored } => Results.Ok(stored),
                    };
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "morning-round-choice-not-stored project={Project} role={Role}", projectName, roleId);
                    return Results.Json(new { errorCode = "choice-not-stored", error = "The choice could not be stored. The earlier one stays." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            })
            .RequireStudioRole(StudioRoles.Owner);
    }

    private static IResult UnknownProject(string projectName)
        => Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" });
}
