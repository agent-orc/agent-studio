using AgentStudio.Projects;

namespace AgentStudio.MorningRound.Voice;

/// <summary>
/// Voice conversation in the morning round (AGT-5520) and on the phone (AGT-5595). The setting lies with the project settings of this server;
/// a project without a value has it off. Only the Owner, as a person, changes it and starts a conversation.
/// </summary>
internal static class VoiceConversationEndpoints
{
    private const string SettingRoute = "/api/projects/{projectName}/voice-conversation";

    internal static void AddVoiceConversation(this IServiceCollection registrations)
    {
        registrations.AddSingleton<GeminiLiveTokens>();
        registrations.AddSingleton<VoiceSessionService>();
        registrations.AddHttpClient(GeminiLiveTokens.ClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.MaxResponseContentBufferSize = 256 * 1024;
            })
            // A followed redirect would carry the key to another address, and the default loggers can write headers.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
    }

    internal static void MapVoiceConversationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(SettingRoute, async (string projectName, HttpContext context, TaskScannerService scanner, ProjectSettingsService settings,
                VoiceSessionService voice, IConfiguration config, AccessSecurityStore security, CancellationToken ct) =>
            Find(scanner, projectName) is { } entry
                ? Results.Ok(new VoiceConversationResponse(settings.Get(entry.Name).VoiceConversation,
                    await voice.KeyStoredAsync(ct), IsOwner(context, config, security)))
                : UnknownProject(projectName))
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapPut(SettingRoute, async (string projectName, SetVoiceConversationRequest request, HttpContext context, TaskScannerService scanner,
            ProjectSettingsService settings, VoiceSessionService voice, IConfiguration config, AccessSecurityStore security,
            ControlPlaneAuditLog audit, CancellationToken ct) =>
        {
            if (!IsOwner(context, config, security)) return OwnerRequired();
            if (request.Enabled is not { } enabled)
                return Results.BadRequest(new { errorCode = "enabled-required", error = "An enabled value is required." });
            if (Find(scanner, projectName) is not { } entry) return UnknownProject(projectName);
            var record = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator,
                TimelineActors.Human(AccessSecurityEndpoints.FindHuman(context, security)?.User.Id ?? "local-operator"),
                "project.voice-conversation.set", "requested", entry.Name,
                Details: new { before = settings.Get(entry.Name).VoiceConversation, after = enabled });
            audit.Append(record);
            settings.SetVoiceConversation(entry.Name, enabled);
            audit.Append(record with { Outcome = "applied" });
            return Results.Ok(new VoiceConversationResponse(enabled, await voice.KeyStoredAsync(ct), CanEdit: true));
        }).RequireStudioRole(StudioRoles.Owner);

        app.MapPost("/api/projects/{projectName}/morning-round/voice-session", async (string projectName, StartVoiceSessionRequest request,
            HttpContext context, TaskScannerService scanner, VoiceSessionService voice, IConfiguration config, AccessSecurityStore security,
            CancellationToken ct) =>
        {
            // The answer holds the token, which must not stay in a cache.
            context.Response.Headers.CacheControl = "no-store";
            if (!IsOwner(context, config, security)) return OwnerRequired();
            if (Find(scanner, projectName) is not { } entry) return UnknownProject(projectName);
            var start = await voice.StartAsync(entry.Name, entry.Path, request, ct);
            return Results.Json(start.Session ?? (object)new { errorCode = start.Code, error = start.Error }, statusCode: start.StatusCode);
        }).RequireStudioRole(StudioRoles.Owner).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
    }

    /// <summary>The Owner as a person. In the local profile nobody signs in and the workstation's user is the Owner.</summary>
    private static bool IsOwner(HttpContext context, IConfiguration config, AccessSecurityStore security) =>
        PersonCaller.Is(context, config) && (SecurityProfiles.IsLocal(config)
            || AccessSecurityEndpoints.FindHuman(context, security) is { } human && security.IsActiveOwner(human.User.Id));

    private static WatchPathEntry? Find(TaskScannerService scanner, string projectName) =>
        scanner.GetWatchPaths().FirstOrDefault(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));

    private static IResult OwnerRequired() => Results.Json(
        new { errorCode = "owner-required", error = "Only the Owner uses the voice conversation, signed in as a person." },
        statusCode: StatusCodes.Status403Forbidden);

    private static IResult UnknownProject(string projectName) =>
        Results.NotFound(new { errorCode = "not-found", error = $"Unknown project '{projectName}'" });
}
