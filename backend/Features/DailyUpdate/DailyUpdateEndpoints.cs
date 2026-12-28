using System.Globalization;
using AgentStudio.MorningRound;
using AgentStudio.Quota;
using AgentStudio.Security;
using AgentStudio.Speech;

namespace AgentStudio.DailyUpdate;

internal sealed record DailyUpdateTimeRequest(string? Time);

/// <param name="Time">Local wall time <c>HH:mm</c> in <paramref name="TimeZone"/>.</param>
/// <param name="CanEdit">The reader is the Owner, signed in as a person.</param>
internal sealed record DailyUpdateTimeResponse(string Time, string TimeZone, bool CanEdit);

/// <summary>AGT-5594: the episodes of the daily update, their sound, the time they are written, and the switch of a project.</summary>
internal static class DailyUpdateEndpoints
{
    private const string Root = "/api/operator/daily-update";
    private const string TimeFormat = "HH:mm";

    internal static string SoundUrl(string id, int chapter) => $"{Root}/episodes/{id}/chapters/{chapter.ToString(CultureInfo.InvariantCulture)}/sound";

    internal static void AddDailyUpdate(this IServiceCollection registrations, bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<EpisodeFactReader>();
        registrations.AddSingleton<EpisodeStore>();
        registrations.AddSingleton<DailyUpdateService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1451, () => registrations.AddHostedService<DailyUpdateWorker>());
    }

    internal static void MapDailyUpdateEndpoints(this IEndpointRouteBuilder app)
    {
        var episodes = app.MapGroup(Root + "/episodes").RequirePermission(IamPermissions.ProjectRead);

        episodes.MapGet("", (HttpContext context, DailyUpdateService updates, ILogger<DailyUpdateService> logger, CancellationToken ct)
            => Answer(logger, async () => Results.Ok(await updates.ListAsync(context, ct))));

        episodes.MapGet("/{id}", async (string id, HttpContext context, DailyUpdateService updates, CancellationToken ct)
            => await updates.ReadAsync(context, id, ct) is { } episode ? Results.Ok(episode) : UnknownEpisode());

        episodes.MapGet("/{id}/chapters/{chapter:int}/sound", (string id, int chapter, HttpContext context, DailyUpdateService updates, SpeechStore sounds) =>
        {
            if (updates.Sound(context, id, chapter) is not { } sound || sounds.FileOf(sound.Id) is not { } path)
                return Results.NotFound(new { errorCode = "not-found", error = "This chapter has no sound." });
            context.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.File(path, "audio/wav", enableRangeProcessing: true);
        });

        app.MapGet(Root + "/settings", (HttpContext context, DailyUpdateService updates, ILogger<DailyUpdateService> logger)
            => Answer(logger, () => Task.FromResult(Results.Ok(Settings(updates, WorkspaceQuotaEndpoints.Owner(context))))))
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapPut(Root + "/settings", (DailyUpdateTimeRequest request, HttpContext context, DailyUpdateService updates,
            ControlPlaneAuditLog audit, ILogger<DailyUpdateService> logger) => Answer(logger, () =>
        {
            if (!WorkspaceQuotaEndpoints.Owner(context)) return Task.FromResult(SpeechEndpoints.OwnerRequired());
            if (!TimeOnly.TryParseExact(request.Time, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                return Task.FromResult(Results.BadRequest(new { errorCode = "invalid-time", error = "The time is written HH:mm." }));
            Audited(audit, context, "workspace.daily-update-time.set", null,
                new { before = Written(updates.Time().Time), after = Written(time) }, () => updates.SetTime(time));
            return Task.FromResult(Results.Ok(Settings(updates, true)));
        })).RequireStudioRole(StudioRoles.Owner);

        const string switchRoute = "/api/projects/{projectName}/daily-update/setting";
        app.MapGet(switchRoute, (string projectName, HttpContext context, MorningRoundService rounds, DailyUpdateService updates)
            => rounds.FindProject(projectName) is { } project
                ? Results.Ok(new RoundSpeechSettingResponse(updates.Enabled(project), WorkspaceQuotaEndpoints.Owner(context)))
                : UnknownProject(projectName)).RequirePermission(IamPermissions.ProjectRead);

        // The script leaves the installation, so only the Owner decides this, and the decision is recorded.
        app.MapPut(switchRoute, (string projectName, RoundSpeechSettingRequest request, HttpContext context,
            MorningRoundService rounds, DailyUpdateService updates, ControlPlaneAuditLog audit) =>
        {
            if (!WorkspaceQuotaEndpoints.Owner(context)) return SpeechEndpoints.OwnerRequired();
            if (request.Enabled is not { } enabled)
                return Results.BadRequest(new { errorCode = "enabled-required", error = "An enabled value is required." });
            if (rounds.FindProject(projectName) is not { } project) return UnknownProject(projectName);
            Audited(audit, context, "project.daily-update-aloud.set", project.DisplayName,
                new { before = updates.Enabled(project), after = enabled }, () => updates.SetEnabled(project, enabled));
            return Results.Ok(new RoundSpeechSettingResponse(enabled, true));
        }).RequireStudioRole(StudioRoles.Owner);
    }

    private static void Audited(ControlPlaneAuditLog audit, HttpContext context, string action, string? project, object details, Action change)
    {
        var entry = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, TimelineActors.Human(WorkspaceQuotaEndpoints.Actor(context)),
            action, "requested", project, Details: details);
        audit.Append(entry);
        change();
        audit.Append(entry with { Outcome = "applied" });
    }

    private static DailyUpdateTimeResponse Settings(DailyUpdateService updates, bool canEdit)
    {
        var (time, zone) = updates.Time();
        return new(Written(time), zone.Id, canEdit);
    }

    private static string Written(TimeOnly time) => time.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>Stored settings that cannot be read are an error, not the default time.</summary>
    private static async Task<IResult> Answer(ILogger logger, Func<Task<IResult>> read)
    {
        try { return await read(); }
        catch (Exception exception) when (SpeechEndpoints.Unreadable(exception))
        {
            logger.LogError(exception, "daily-update-unreadable");
            return Results.Json(new { errorCode = "daily-update-unreadable", error = "The stored daily update cannot be read or written." },
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static IResult UnknownEpisode() => Results.NotFound(new { errorCode = "not-found", error = "This episode does not exist." });

    private static IResult UnknownProject(string projectName)
        => Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" });
}
