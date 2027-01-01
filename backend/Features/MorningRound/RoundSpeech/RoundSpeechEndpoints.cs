using AgentStudio.Quota;
using AgentStudio.Security;
using AgentStudio.Speech;

namespace AgentStudio.MorningRound;

internal sealed record RoundSpeechSettingRequest(bool? Enabled);

/// <param name="CanEdit">The reader is the Owner, signed in as a person.</param>
internal sealed record RoundSpeechSettingResponse(bool Enabled, bool CanEdit);

/// <summary>AGT-5606: the sound of the newest round, and the project setting "Read the morning round aloud".</summary>
internal static class RoundSpeechEndpoints
{
    private const string Route = "/api/projects/{projectName}/morning-round/speech";

    internal static void MapRoundSpeechEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Route, async (string projectName, RoundSpeechService speech, RoundSpeechSignal signal,
            ILogger<RoundSpeechService> logger, CancellationToken ct) =>
        {
            try
            {
                if (await speech.ReadAsync(projectName, ct) is not { } answer) return UnknownProject(projectName);
                // A new voice in the team file leaves sounds to prepare; the page that waits for them starts the pass.
                if (answer.State == RoundSpeechState.Preparing) signal.Wake();
                return Results.Ok(answer);
            }
            catch (Exception exception) when (SpeechEndpoints.Unreadable(exception)) { return SpeechEndpoints.BudgetUnreadable(logger, exception); }
        }).RequireStudioRole(StudioRoles.Owner);

        app.MapGet(Route + "/setting", (string projectName, HttpContext context, MorningRoundService rounds, RoundSpeechService speech)
            => rounds.FindProject(projectName) is { } project
                ? Results.Ok(new RoundSpeechSettingResponse(speech.Enabled(project), WorkspaceQuotaEndpoints.Owner(context)))
                : UnknownProject(projectName)).RequirePermission(IamPermissions.ProjectRead);

        // The texts leave the installation, so only the Owner decides this, and the decision is recorded.
        app.MapPut(Route + "/setting", (string projectName, RoundSpeechSettingRequest request, HttpContext context,
            MorningRoundService rounds, RoundSpeechService speech, RoundSpeechSignal signal, ControlPlaneAuditLog audit) =>
        {
            if (!WorkspaceQuotaEndpoints.Owner(context)) return SpeechEndpoints.OwnerRequired();
            if (request.Enabled is not { } enabled)
                return Results.BadRequest(new { errorCode = "enabled-required", error = "An enabled value is required." });
            if (rounds.FindProject(projectName) is not { } project) return UnknownProject(projectName);
            var entry = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, TimelineActors.Human(WorkspaceQuotaEndpoints.Actor(context)),
                "project.morning-round-speech.set", "requested", project.DisplayName,
                Details: new { before = speech.Enabled(project), after = enabled });
            audit.Append(entry);
            speech.SetEnabled(project, enabled);
            audit.Append(entry with { Outcome = "applied" });
            if (enabled) signal.Wake();
            return Results.Ok(new RoundSpeechSettingResponse(enabled, true));
        }).RequireStudioRole(StudioRoles.Owner);
    }

    private static IResult UnknownProject(string projectName)
        => Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" });
}
