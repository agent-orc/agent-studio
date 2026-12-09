namespace AgentStudio.Registry;

public sealed record SetCodingEmergencyLimitRequest(int? Seconds);

public sealed record SetWorkspaceUsageCalendarRequest(string TimeZone, string WeekStart);
public sealed record SetChatMetadataEnabledRequest(bool? Enabled);

/// <summary>
/// AGT-1812 — read/write surface for per-workspace default orchestrator settings
/// (the workspace tier of the two-tier orchestrator config). The workspace
/// analog of the per-project routes in
/// <c>AgentStudio.Projects.Settings.ProjectSettingsEndpoints</c>: each mutation validates
/// the workspace id against <see cref="WorkspaceRegistry"/> and 404s on an
/// unknown id so a typo fails loud instead of writing orphan settings.
/// </summary>
public static class WorkspaceSettingsEndpoints
{
    public static void MapWorkspaceSettingsEndpoints(this WebApplication app)
    {
        // Current workspace defaults + the platform fallbacks the UI renders as
        // the "inherited" state. Null model / thinkingLevel / autonomyLevel mean
        // "no workspace default set"; the UI shows the platform default greyed.
        app.MapGet("/api/workspaces/{id}/settings", (
            string id, WorkspaceRegistry workspaces, WorkspaceSettingsService settings) =>
        {
            if (workspaces.Find(id) is null)
                return Results.NotFound(new { error = $"Unknown workspaceId '{id}'" });

            var s = settings.Get(id);
            return Results.Ok(new
            {
                orchestratorModel = s.OrchestratorModel,
                chatMetadataEnabled = s.ChatMetadataEnabled ?? true,
                orchestratorThinkingLevel = s.OrchestratorThinkingLevel,
                autonomyLevel = s.AutonomyLevel,
                codingEmergencyLimitSeconds = s.CodingEmergencyLimitSeconds,
                effectiveCodingEmergencyLimitSeconds = AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.Resolve(null, s.CodingEmergencyLimitSeconds).Seconds,
                autoApplyModelMigrations = s.AutoApplyModelMigrations ?? true,
                // Platform fallbacks so the UI can render the effective "inherited"
                // value without hardcoding it or a second round-trip.
                defaultOrchestratorModel = OrchestratorRunner.DefaultModel,
                defaultAutonomyLevel = 2,
                defaultCodingEmergencyLimitSeconds = AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.DefaultSeconds,
                usageTimeZone = s.UsageTimeZone ?? "Etc/UTC",
                usageWeekStart = (s.UsageWeekStart ?? DayOfWeek.Monday).ToString(),
            });
        });

        app.MapPut("/api/workspaces/{id}/chat-metadata", (
            string id, SetChatMetadataEnabledRequest request,
            WorkspaceRegistry workspaces, WorkspaceSettingsService settings) =>
        {
            if (workspaces.Find(id) is null)
                return Results.NotFound(new { error = $"Unknown workspaceId '{id}'" });
            settings.SetChatMetadataEnabled(id, request.Enabled);
            return Results.Ok(new { chatMetadataEnabled = settings.Get(id).ChatMetadataEnabled ?? true });
        });

        app.MapPut("/api/workspaces/{id}/coding-emergency-limit", (
            string id, SetCodingEmergencyLimitRequest request,
            WorkspaceRegistry workspaces, WorkspaceSettingsService settings) =>
        {
            if (workspaces.Find(id) is null) return Results.NotFound(new { error = $"Unknown workspaceId '{id}'" });
            if (request.Seconds is not null && request.Seconds is < 1 or > AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.MaximumSeconds)
                return Results.BadRequest(new { error = "seconds must be between 1 and 604800, or null to inherit." });
            settings.SetCodingEmergencyLimit(id, request.Seconds);
            var resolved = AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.Resolve(null, settings.Get(id).CodingEmergencyLimitSeconds);
            return Results.Ok(new { codingEmergencyLimitSeconds = settings.Get(id).CodingEmergencyLimitSeconds,
                effectiveSeconds = resolved.Seconds, source = resolved.Source });
        });

        app.MapPut("/api/workspaces/{id}/usage-calendar", (
            HttpContext context, string id, SetWorkspaceUsageCalendarRequest request,
            WorkspaceRegistry workspaces, WorkspaceSettingsService settings) =>
        {
            if (context.Items[AgentStudio.Security.AccessSecurityMiddleware.HumanPrincipalItem]
                is AgentStudio.Security.HumanPrincipal human
                && human.User.Role != AgentStudio.Security.StudioRoles.Owner)
                return Results.Forbid();
            if (workspaces.Find(id) is null)
                return Results.NotFound(new { error = $"Unknown workspaceId '{id}'" });
            if (!Enum.TryParse<DayOfWeek>(request.WeekStart, true, out var weekStart)
                || !Enum.IsDefined(weekStart))
                return Results.BadRequest(new { error = "weekStart must be a weekday name." });
            try { settings.SetUsageCalendar(id, request.TimeZone, weekStart); }
            catch (TimeZoneNotFoundException) { return Results.BadRequest(new { error = "Unknown IANA time zone." }); }
            catch (InvalidTimeZoneException) { return Results.BadRequest(new { error = "Invalid IANA time zone." }); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "A time zone is required." }); }
            return Results.Ok(new { timeZone = request.TimeZone, weekStart = weekStart.ToString() });
        });

        // AGT-2716: workspace-wide switch for automatic model-migration
        // application at run admission. Null request body value restores the
        // platform default (on).
        app.MapPut("/api/workspaces/{id}/auto-apply-model-migrations", (
            string id, SetWorkspaceAutoApplyModelMigrationsRequest req,
            WorkspaceRegistry workspaces, WorkspaceSettingsService settings) =>
        {
            if (workspaces.Find(id) is null)
                return Results.NotFound(new { error = $"Unknown workspaceId '{id}'" });

            settings.SetAutoApplyModelMigrations(id, req.Enabled);
            return Results.Ok(new { autoApplyModelMigrations = settings.Get(id).AutoApplyModelMigrations ?? true });
        });

        // Workspace-default orchestrator model (+ optional thinking level). A
        // blank model clears the default so projects fall through to the platform
        // default. Takes effect on the next orchestrator decision without a
        // backend restart (resolved live at the read site).
        app.MapPut("/api/workspaces/{id}/orchestrator-model", (
            string id, SetWorkspaceOrchestratorModelRequest req,
            WorkspaceRegistry workspaces, WorkspaceSettingsService settings) =>
        {
            if (workspaces.Find(id) is null)
                return Results.NotFound(new { error = $"Unknown workspaceId '{id}'" });

            settings.SetOrchestratorModel(id, req.Model, req.ThinkingLevel);
            var s = settings.Get(id);
            return Results.Ok(new
            {
                orchestratorModel = s.OrchestratorModel,
                orchestratorThinkingLevel = s.OrchestratorThinkingLevel,
            });
        });

        // Workspace-default autonomy level (0..4; clamped server-side). Null
        // clears the default so projects fall through to balanced/2.
        app.MapPut("/api/workspaces/{id}/autonomy", (
            string id, SetWorkspaceAutonomyLevelRequest req,
            WorkspaceRegistry workspaces, WorkspaceSettingsService settings) =>
        {
            if (workspaces.Find(id) is null)
                return Results.NotFound(new { error = $"Unknown workspaceId '{id}'" });

            settings.SetAutonomyLevel(id, req.Level);
            return Results.Ok(new { autonomyLevel = settings.Get(id).AutonomyLevel });
        });
    }
}

/// <summary>Body for <c>PUT /api/workspaces/{id}/orchestrator-model</c>.</summary>
public sealed record SetWorkspaceOrchestratorModelRequest
{
    /// <summary>Model id; blank clears the workspace default.</summary>
    public string? Model { get; init; }
    /// <summary>Optional thinking level; null leaves it unchanged, blank clears it.</summary>
    public string? ThinkingLevel { get; init; }
}

/// <summary>Body for <c>PUT /api/workspaces/{id}/autonomy</c>.</summary>
public sealed record SetWorkspaceAutonomyLevelRequest
{
    /// <summary>Autonomy level 0..4; null clears the workspace default.</summary>
    public int? Level { get; init; }
}

/// <summary>Body for <c>PUT /api/workspaces/{id}/auto-apply-model-migrations</c>.</summary>
public sealed record SetWorkspaceAutoApplyModelMigrationsRequest
{
    /// <summary>Null restores the platform default (on).</summary>
    public bool? Enabled { get; init; }
}
