using System.Globalization;
using AgentStudio.MorningRound.Voice;
using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

internal static class MorningRoundEndpoints
{
    internal static void AddMorningRound(this IServiceCollection registrations, bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<MorningRoundStore>();
        registrations.AddSingleton<MorningRoundService>();
        registrations.AddVoiceConversation();
        registrations.AddSingleton<RoundRunStore>();
        registrations.AddSingleton<RoundSkills>();
        registrations.AddSingleton<RoundGrounds>();
        registrations.AddSingleton<RoundSessions>();
        registrations.AddSingleton<IRoundSessions>(services => services.GetRequiredService<RoundSessions>());
        registrations.AddSingleton<MorningRoundRuns>();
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
        {
            // Hosted services stop in reverse order: this one stops after the watcher (1160) and the worker below, which end rounds.
            registrationOrder.Add(1155, () => registrations.AddHostedService(services => services.GetRequiredService<MorningRoundService>()));
            registrationOrder.Add(1449, () => registrations.AddHostedService<MorningRoundWorker>().AddHostedService<RoundSpeechWorker>());
        }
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
                return Respond(projectName, rounds, logger, _ => Results.Ok(rounds.Read(projectName, day)));
            })
            .RequireStudioRole(StudioRoles.Owner);

        var round = app.MapGroup("/api/projects/{projectName}/morning-round").RequireStudioRole(StudioRoles.Owner);

        round.MapGet("/settings", (string projectName, MorningRoundRuns runs, MorningRoundService rounds, ILogger<MorningRoundService> logger) =>
            Respond(projectName, rounds, logger, project => Results.Ok(runs.Settings(project))));

        round.MapPut("/settings", (string projectName, RoundSettingsInput? input, MorningRoundRuns runs, MorningRoundService rounds,
            ILogger<MorningRoundService> logger, CancellationToken ct) =>
            RespondAsync(projectName, rounds, logger, async project => await runs.SaveSettingsAsync(project, input, ct) is { } settings
                ? Results.Ok(settings)
                : Results.BadRequest(new { errorCode = "invalid-settings", error = "Set enabled, days (working or all) and start (06:00, 07:00 or 08:00)." })));

        round.MapPost("/runs/plan", (string projectName, RoundRunRequest? request, MorningRoundRuns runs, MorningRoundService rounds,
            ILogger<MorningRoundService> logger, CancellationToken ct) =>
            RespondAsync(projectName, rounds, logger, async project =>
            {
                var answer = await runs.PlanAsync(project, request, ct);
                return answer.Refusal is null ? Results.Ok(answer.Plan) : Refused(answer);
            }));

        round.MapPost("/runs", (string projectName, RoundRunRequest? request, HttpContext context, MorningRoundRuns runs, MorningRoundService rounds,
            ILogger<MorningRoundService> logger, CancellationToken ct) =>
            RespondAsync(projectName, rounds, logger, async project =>
            {
                var person = (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.Username ?? "Owner";
                var start = await runs.StartAsync(project, request, person, ct);
                return start.Refusal is null ? Results.Json(new { runId = start.RunId }, statusCode: StatusCodes.Status202Accepted) : Refused(start);
            })).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        round.MapGet("/runs", (string projectName, int? limit, MorningRoundRuns runs, MorningRoundService rounds, ILogger<MorningRoundService> logger) =>
            Respond(projectName, rounds, logger, project => Results.Ok(runs.List(project, Math.Clamp(limit ?? 20, 1, 100)))));

        round.MapGet("/skills", (string projectName, RoundSkills skills, MorningRoundService rounds, ILogger<MorningRoundService> logger) =>
            Respond(projectName, rounds, logger, project => Results.Ok(skills.List(project))));

        app.MapGet("/api/projects/{projectName}/morning-round/board",
            async (string projectName, HttpContext context, RoundBoardService board) =>
                await board.Read(projectName, context) is { } answer ? Results.Ok(answer) : Unknown(projectName))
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
        app.MapVoiceConversationEndpoints();
    }

    private static IResult Refused(RoundStart start) => start.Refusal switch
    {
        MorningRoundRuns.OverLimit => Results.Conflict(new
        {
            errorCode = start.Refusal, error = "At least one member has too few weekly tokens for this run.",
            start.Plan!.EstimatedTokens, start.Plan.TokensLeft, start.Plan.InstanceIds, start.Plan.MemberBudgets, start.Plan.RequiresConfirmation,
        }),
        MorningRoundRuns.RunActive => Results.Conflict(new { errorCode = start.Refusal, error = "A run of this project is not finished yet.", runId = start.RunId }),
        MorningRoundRuns.SwitchedOff => Results.Conflict(new { errorCode = start.Refusal, error = "The morning round of this project is switched off." }),
        MorningRoundRuns.NothingToRun => Results.Conflict(new { errorCode = start.Refusal, error = "No member has something new to write." }),
        MorningRoundRuns.NotReady => Results.Json(new { errorCode = start.Refusal, error = "Studio is still loading the cards. Try again in a minute." },
            statusCode: StatusCodes.Status503ServiceUnavailable),
        MorningRoundRuns.UnknownMember => Results.BadRequest(new { errorCode = start.Refusal, error = "Name members that belong to the round of this project." }),
        _ => Results.BadRequest(new { errorCode = start.Refusal, error = "The scope is changed, all or members with at least one instance id." }),
    };

    private static IResult Respond(string projectName, MorningRoundService rounds, ILogger logger, Func<ProjectRecord, IResult> answer)
    {
        try { return rounds.FindProject(projectName) is { } project ? answer(project) : Unknown(projectName); }
        catch (Exception exception) when (IsUnreadable(exception)) { return Unreadable(projectName, logger, exception); }
    }

    private static async Task<IResult> RespondAsync(string projectName, MorningRoundService rounds, ILogger logger, Func<ProjectRecord, Task<IResult>> answer)
    {
        try { return rounds.FindProject(projectName) is { } project ? await answer(project) : Unknown(projectName); }
        catch (Exception exception) when (IsUnreadable(exception)) { return Unreadable(projectName, logger, exception); }
    }

    private static IResult Unknown(string projectName) => Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" });

    private static bool IsUnreadable(Exception exception) => exception is InvalidDataException or IOException or UnauthorizedAccessException;

    private static IResult Unreadable(string projectName, ILogger logger, Exception exception)
    {
        logger.LogError(exception, "morning-round-unreadable project={Project}", projectName);
        return Results.Json(new { errorCode = "round-unreadable", error = "The stored morning round cannot be read." },
            statusCode: StatusCodes.Status500InternalServerError);
    }
}
