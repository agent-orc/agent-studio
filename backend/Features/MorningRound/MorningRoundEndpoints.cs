using System.Globalization;

namespace AgentStudio.MorningRound;

internal static class MorningRoundEndpoints
{
    internal static void AddMorningRound(this IServiceCollection registrations, bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<MorningRoundStore>();
        registrations.AddSingleton<MorningRoundService>();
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
                        : Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" });
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "morning-round-unreadable project={Project}", projectName);
                    return Results.Json(new { errorCode = "round-unreadable", error = "The stored morning round cannot be read." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            })
            .RequireStudioRole(StudioRoles.Owner);
    }
}
