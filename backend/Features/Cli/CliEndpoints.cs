using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

internal sealed class ModelSelectionServiceEndpoint
{
    internal static ModelSelectionServiceEndpoint Instance { get; } = new();
    private ModelSelectionServiceEndpoint() { }
}

/// <summary>
/// Cross-CLI observability surface: the multi-CLI introspection
/// routes under <c>/api/cli</c> (model catalogs, session
/// usage, quota windows, and the dev-only PTY probe).
/// </summary>
public sealed record ReserveSetting(int Points);

/// <summary>Body for <c>PUT /api/model-selection/policy/quota-distribution</c> (AGT-5246).</summary>
public sealed record QuotaDistributionModeRequest(string? Mode);

/// <summary>Response of <c>GET /api/model-selection/policy/quota-distribution</c> (AGT-5248).</summary>
public sealed record QuotaDistributionModeResponse(string Mode, bool CanChange);

/// <summary>Body for <c>PUT /api/model-selection/policy/provider-preference</c> (AGT-4746).</summary>
public sealed record ProviderPreferenceRequest(string? Provider, DateTimeOffset? Until = null, int? UntilUsedPercent = null,
    IReadOnlyList<string>? Keep = null);

public static class CliEndpoints
{
    public const string ProviderPreferencePath = "/api/model-selection/policy/provider-preference";
    public const string QuotaDistributionModePath = "/api/model-selection/policy/quota-distribution";

    /// <summary>The provider preference with whether it applies now and why it ended.</summary>
    private static object ProviderPreferenceState(ModelSelectionPolicy policy, QuotaService quota, TimeProvider clock)
    {
        var preference = policy.ProviderPreference;
        if (preference is null) return new { preference = (ProviderPreference?)null, active = false, endReason = (string?)null, usedPercent = (double?)null };
        var reading = quota.GetRoutingEvidence(preference.Provider).Snapshot;
        var endReason = ProviderPreferencePolicy.EndReason(preference, clock.GetUtcNow(), reading);
        return new { preference, active = endReason is null, endReason, usedPercent = ProviderPreferencePolicy.MostUsedPercent(reading) };
    }

    private static async Task<IResult> EffectiveRoutes(string? project, string? pipelineType,
        ModelSelectionEffectiveService selection, IHttpClientFactory clients,
        V1ReviewExecutorRegistry registry, TimeProvider time, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(pipelineType) && !AgentStudio.Shared.PipelineTypes.IsValid(pipelineType))
            return Results.BadRequest(new { error = "Unknown pipelineType." });
        var teamMember = await selection.GetTeamMemberAsync(project, clients, registry, time, ct);
        return Results.Ok(new { project, pipelineType, routes = selection.Get(project, pipelineType).Append(teamMember),
            teamMemberCategories = TeamMemberModelCategory.Categories });
    }

    public static void MapCliEndpoints(this WebApplication app)
    {
        var pricing = app.Services.GetRequiredService<ITokenPricing>();
        // ── Multi-CLI endpoints ────────────────────────────────────────

        var cliGroup = app.MapGroup("/api/cli");

        app.MapGet("/api/model-selection", EffectiveRoutes);
        app.MapGet("/api/model-selection/effective", EffectiveRoutes);

        app.MapGet("/api/model-selection/drill", (string? project, string? pipelineType, ModelRoutingDrill drill) =>
            Results.Ok(drill.Run(project, pipelineType)));
        app.MapQuotaPaceEndpoints();
        app.MapClaudeParallelLimitEndpoints();
        app.MapCardMoveEndpoints();
        app.MapFitOutcomeEndpoints();
        cliGroup.MapQuotaChanges();
        app.MapPut("/api/model-selection/policy/reserve", (ReserveSetting setting, ModelSelectionPolicyStore policy) =>
            setting.Points is < 0 or > 50 ? Results.BadRequest(new { error = "Reserve must be between 0 and 50 percentage points." })
                : Results.Ok(policy.SetReserve(setting.Points)));
        // AGT-5248: the mode for the Distribution view, and whether this session may switch it.
        app.MapGet(QuotaDistributionModePath, (ModelSelectionPolicyStore policy, HttpContext context) =>
            Results.Ok(new QuotaDistributionModeResponse(QuotaDistributionSetting.Of(policy.Get()),
                context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
                || access.Allows(IamPermissions.WorkspaceSettingsWrite, PermissionTarget.WorkspaceWide))));
        // AGT-5246: off, shadow, rules or team; the Owner switches it.
        app.MapPut(QuotaDistributionModePath, (QuotaDistributionModeRequest request, ModelSelectionPolicyStore policy,
            HttpContext context, ControlPlaneAuditLog audit) =>
        {
            var mode = request.Mode?.Trim().ToLowerInvariant();
            if (!AgentStudio.OrchestrationDecisions.QuotaDistributionModes.IsValid(mode))
                return Results.BadRequest(new { error = "invalid-quota-distribution-mode",
                    message = "Choose off, shadow, rules or team." });
            var previous = QuotaDistributionSetting.Of(policy.Get());
            var updated = policy.SetQuotaDistributionMode(mode!);
            audit.Append(new(ControlPlaneAuditStreams.Operator, OperatorEndpoints.Actor(context),
                "quota-distribution-mode-set", "applied", "quotaDistribution.mode",
                Details: new { previous, mode }));
            return Results.Ok(updated.QuotaDistribution);
        });
        app.MapGet(RoutePermissionCatalog.ModelSelectionPlanPath, (HttpContext context) =>
            context.Items.ContainsKey(AccessSecurityMiddleware.TaskServerModelRoutingItem)
                ? Results.NoContent() : Results.StatusCode(StatusCodes.Status403Forbidden))
            .WithMetadata(ModelSelectionServiceEndpoint.Instance);
        app.MapPost(RoutePermissionCatalog.ModelSelectionPlanPath, (HttpContext context,
            AgentStudio.TaskServer.Contracts.ModelRouteAdmissionRequest input,
            IModelSelectionService selection, TaskScannerService scanner, AgentStudio.ModelRouting.ModelRoutingPolicyRegistry routing) =>
        {
            if (!context.Items.ContainsKey(AccessSecurityMiddleware.TaskServerModelRoutingItem))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var request = input.Request;
            var task = request.TaskKey is null ? null : scanner.FindJob(request.TaskKey);
            if (task is not null) request = request with { PipelineType = PipelineTypes.Resolve(task), TaskMode = task.Mode };
            if (task?.PinMode == "hard") request = request with
            {
                Pins = request.Pins with { Mode = AgentStudio.TaskServer.Contracts.SelectionPinMode.Hard },
                Continuation = null,
            };
            return Results.Ok(selection.Select(new ModelSelectionCall(request,
                "task-server-claim",
                HostAccepts: (provider, model) => !input.UnavailableProviders.Contains(provider)
                    && input.AcceptedRoutes.Any(route => route.CliType == provider
                        && (string.IsNullOrWhiteSpace(model) || route.Model == model)),
                HostAcceptsFallback: (provider, model) => !input.UnavailableProviders.Contains(provider)
                    && input.AcceptedRoutes.Any(route => route.CliType == provider
                        && (string.IsNullOrWhiteSpace(model) || route.Model == model)),
                CorrectnessFloor: request.Consumer == AgentStudio.TaskServer.Contracts.SelectionConsumers.Coding
                    ? () => routing.CorrectnessFloor(request.TaskType, task?.Title ?? request.TaskTitle, request.TaskPrompt) : null,
                DecisionKey: request.AttemptId, RecordEveryCall: true)).Result);
        }).WithMetadata(ModelSelectionServiceEndpoint.Instance);
        app.MapGet("/api/model-selection/policy", (ModelSelectionPolicyStore policy) => Results.Ok(policy.Get()));
        // AGT-4746: prefer one provider for new and waiting coding cards until a time or a quota level.
        app.MapGet(ProviderPreferencePath, (ModelSelectionPolicyStore policy, QuotaService quota, TimeProvider clock)
            => Results.Ok(ProviderPreferenceState(policy.Get(), quota, clock)));
        app.MapPut(ProviderPreferencePath, (ProviderPreferenceRequest request, HttpContext context,
            ModelSelectionPolicyStore policy, QuotaService quota, TimeProvider clock) =>
        {
            var (preference, error) = ProviderPreferencePolicy.Validate(request?.Provider, request?.Until,
                request?.UntilUsedPercent, request?.Keep, clock.GetUtcNow(), AgentStudio.Tasks.TaskCrudEndpoints.OperatorActor(context));
            if (error is not null) return Results.BadRequest(new { error = "invalid-provider-preference", message = error });
            var previous = policy.Get().ProviderPreference;
            return Results.Ok(new { previous, state = ProviderPreferenceState(policy.SetProviderPreference(preference), quota, clock) });
        });
        app.MapDelete(ProviderPreferencePath, (ModelSelectionPolicyStore policy, QuotaService quota, TimeProvider clock) =>
        {
            var previous = policy.Get().ProviderPreference;
            var current = previous is null ? policy.Get() : policy.SetProviderPreference(null);
            return Results.Ok(new { ended = previous is not null, previous, state = ProviderPreferenceState(current, quota, clock) });
        });
        app.MapPut("/api/model-selection/policy/consumers/{consumer}",
            (string consumer, ConsumerModelPolicy setting, ModelSelectionPolicyStore policy) =>
        {
            if (!policy.Get().Consumers.ContainsKey(consumer))
                return Results.BadRequest(new { error = "Unknown consumer class." });
            if (setting.CostGuardFactor is <= 0)
                return Results.BadRequest(new { error = "costGuardFactor must be positive." });
            if (setting.Primary is { } primary && !CliTypes.IsValid(primary.Cli))
                return Results.BadRequest(new { error = "Primary route has an unknown CLI." });
            if (setting.Fallbacks?.Routes.Any(route => !CliTypes.IsValid(route.Cli)) == true)
                return Results.BadRequest(new { error = "Fallback route has an unknown CLI." });
            if (ModelSelectionPolicyStore.ValidateConsumerCategory(consumer, setting) is { } error)
                return Results.BadRequest(new { error });
            return Results.Ok(policy.SetConsumer(consumer, setting));
        });
        app.MapGet("/api/model-selection/events", (string? provider, string? project,
            string? consumer, string? rule, string? from, string? to, string? cursor,
            string? taskKey, string? eventId, DateTimeOffset? since, DateTimeOffset? until,
            ModelSelectionLedger ledger) =>
            Results.Ok(ledger.Query(provider, project, consumer, rule, from, to, cursor,
                taskKey: taskKey, eventId: eventId, since: since, until: until)));
        app.MapGet("/api/model-selection/active", (ModelSelectionLedger ledger) => Results.Ok(ledger.Active()));
        app.MapPost(RoutePermissionCatalog.ModelSelectionEventsPath, IngestModelSelectionEvent)
            .WithMetadata(ModelSelectionServiceEndpoint.Instance);
        app.MapPost(RoutePermissionCatalog.ModelSelectionExecutionsPath, (HttpContext context,
            ModelRouteExecutionReport report, ModelSelectionLedger ledger, ModelSelectionService selection) =>
        {
            if (!context.Items.ContainsKey(AccessSecurityMiddleware.TaskServerModelRoutingItem))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var result = selection.RecordTaskServerExecution(ledger, report);
            return result == ModelSelectionExecutionStatus.Rejected
                ? Results.UnprocessableEntity(new { error = "Execution assignment does not match the routing decision." })
                : Results.Ok(new { added = result == ModelSelectionExecutionStatus.Recorded });
        }).WithMetadata(ModelSelectionServiceEndpoint.Instance);

        cliGroup.MapGet("/types", () => Results.Ok(CliTypes.All));

        // Per-CLI completion contract: how each backend signals turn
        // completion (native frame -> typed CliRunEvent). Static, derived
        // from the live adapter mappings; the Admin/CLI page renders it so
        // the contract shown is the real one, not a frontend guess.
        cliGroup.MapGet("/contracts", () => Results.Ok(CliCompletionContracts.All));

        cliGroup.MapGet("/{cliType}/models", async (HttpContext context, string cliType, bool? refresh, CliRouter router,
            IConfiguration configuration, IHttpClientFactory clients,
            AgentStudio.Review.V1ReviewExecutorRegistry executionHosts, CancellationToken ct) =>
        {
            if (!CliTypes.IsValid(cliType))
                return Results.BadRequest(new { error = $"Unknown cliType '{cliType}'" });
            var scoped = context.Items[AgentStudio.Security.AccessSecurityMiddleware.RequestAccessItem]
                is AgentStudio.Security.RequestAccess access
                && !access.Allows(AgentStudio.Security.IamPermissions.WorkspaceOperate,
                    AgentStudio.Security.PermissionTarget.WorkspaceWide);
            if (scoped && refresh == true) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (string.Equals(cliType, CliTypes.Codex, StringComparison.OrdinalIgnoreCase))
                return Results.Ok(await CodexExecutionModelCatalogue.GetAsync(configuration, clients, executionHosts, ct));
            if (string.Equals(cliType, CliTypes.Claude, StringComparison.OrdinalIgnoreCase)
                && !HostCliDiscovery.Allowed(configuration))
                return Results.Ok(await CodexExecutionModelCatalogue.GetClaudeAsync(configuration, clients, executionHosts, ct));
            if (scoped)
            {
                // A project member receives a static catalogue. Even a normal
                // model lookup may start a CLI probe when its cache is cold.
                return Results.Ok(cliType.ToLowerInvariant() switch
                {
                    "claude" => ClaudeModelDiscovery.FallbackCatalog("scoped-registry"),
                    _ => new CliModelCatalog { Models = [], Source = "scoped-registry", FetchedAt = DateTime.UtcNow },
                });
            }
            try
            {
                var catalog = await router.Get(cliType).GetModelCatalogAsync(refresh ?? false, ct);
                return Results.Ok(catalog);
            }
            catch (Exception ex)
            {
                // Last-resort guard: discovery (e.g. a CLI's PTY probe) can
                // fail when no cache exists. Return 503 with the reason so the
                // UI can surface "models temporarily unavailable" rather than
                // breaking the whole page on a 500.
                return Results.Json(
                    new { error = ex.Message, cliType },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).WithMetadata(new LocalOperationEffectMetadata())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        cliGroup.MapGet("/model-routing/policy", (
            ModelRoutingPolicyRegistry registry,
            ModelRoutingPolicyStateStore state) =>
        {
            return Results.Ok(new
            {
                version = registry.Policy.Version,
                wikiPath = registry.Policy.WikiPath,
                economyMode = state.EconomyMode,
                economyModeLabel = registry.Policy.EconomyMode.Label,
                tiers = registry.Policy.Tiers,
                taskTypeDefaults = registry.Policy.TaskTypeDefaults,
            });
        });

        // AGT-2716: the migration catalog (version + known-safe "from -> to"
        // model replacements). The card model badge, project pipeline settings,
        // and Workspace CLI Management all look a pinned model id up against
        // this list client-side to decide whether to show "update available" -
        // no per-card backend computation needed.
        cliGroup.MapGet("/model-migrations", (AgentStudio.ModelRouting.ModelMigrationCatalogRegistry registry) =>
        {
            return Results.Ok(new
            {
                version = registry.Catalog.Version,
                wikiPath = registry.Catalog.WikiPath,
                migrations = registry.Catalog.Migrations,
            });
        });

        cliGroup.MapPut("/model-routing/economy-mode", (
            SetModelRoutingEconomyModeRequest request,
            ModelRoutingPolicyStateStore state) =>
            Results.Ok(state.SetEconomyMode(request.EconomyMode)));

        cliGroup.MapGet("/model-routing/recommendation", async (
            string taskType,
            string cliType,
            ModelRoutingPolicyRegistry registry,
            ModelRoutingPolicyStateStore state,
            CliRouter router,
            CancellationToken ct) =>
        {
            if (!TaskTypes.All.Contains(taskType, StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"taskType must be one of {string.Join(", ", TaskTypes.All)}" });
            if (!CliTypes.IsValid(cliType))
                return Results.BadRequest(new { error = $"Unknown cliType '{cliType}'" });
            try
            {
                // AGT-3709: the Create dialog reads this while the operator
                // types; it uses the same bounded catalogue as the create path.
                var catalogue = await RequestPathModelCatalogue.GetAsync(router, cliType, ct);
                return Results.Ok(registry.Recommend(taskType, catalogue, state.EconomyMode));
            }
            catch (Exception ex)
            {
                return Results.Json(
                    new { error = ex.Message, cliType, taskType },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).WithMetadata(new LocalOperationEffectMetadata())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        cliGroup.MapGet("/usage", (CliRouter router, SessionRegistry sessions, TaskRunnerService runners) =>
        {
            // Snapshot the runner's per-project active job so the
            // LinkedJob chip can render `active` (green) when the linked
            // session belongs to the project's currently-running task.
            var status = runners.GetStatus();
            var activeJobByProject = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (name, projectStatus) in status.Projects)
            {
                activeJobByProject[name] = projectStatus.ActiveJobId;
            }
            return Results.Ok(sessions.BuildReport(router, activeJobByProject));
        });

        // ── Quota: per-CLI subscription quota for the right-hand sidesheet ──
        cliGroup.MapGet("/quota", (HttpContext context, QuotaService quota, CancellationToken ct) =>
        {
            var scoped = context.Items[AgentStudio.Security.AccessSecurityMiddleware.RequestAccessItem]
                is AgentStudio.Security.RequestAccess access
                && !access.Allows(AgentStudio.Security.IamPermissions.WorkspaceOperate,
                    AgentStudio.Security.PermissionTarget.WorkspaceWide);
            var report = scoped ? quota.GetCached() : quota.GetWithBackgroundRefresh(ct);
            return Results.Ok(scoped
                ? ScopedQuotaProjection.Redact(report)
                : report);
        }).WithMetadata(new LocalOperationEffectMetadata())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        cliGroup.MapGet("/quota/outlook", (HttpContext context, QuotaService quota,
            CliQuotaCapsService caps, ModelSelectionPolicyStore policy, QuotaHistoryStore history,
            TaskScannerService scanner) =>
        {
            var report = quota.GetCached();
            var scoped = context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
                && !access.Allows(IamPermissions.WorkspaceOperate, PermissionTarget.WorkspaceWide);
            if (scoped) report = ScopedQuotaProjection.Redact(report);
            var medians = QuotaOutlookHistory.Read(history, scanner, report);
            return Results.Ok(QuotaOutlook.Compute(report.Snapshots, caps, policy.Get().ShortStepReservePoints,
                report.At, TimeSpan.FromSeconds(report.TtlSeconds), medians));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        // AGT-3001: recorded series per window plus the burn rate over the last
        // three hours and the forecast time of 100 %. Reads the store only; it
        // never triggers a probe.
        cliGroup.MapGet("/quota/history", (string? cli, int? hours, QuotaHistoryStore history) =>
        {
            if (string.IsNullOrWhiteSpace(cli) || !CliTypes.IsValid(cli))
                return Results.BadRequest(new { error = $"cli must be one of: {string.Join(", ", CliTypes.All)}" });
            var range = hours ?? QuotaHistoryReport.DefaultHours;
            if (range < 1 || range > QuotaHistoryReport.MaxHours)
                return Results.BadRequest(new { error = $"hours must be between 1 and {QuotaHistoryReport.MaxHours}" });

            var cliType = cli.Trim().ToLowerInvariant();
            var now = DateTime.UtcNow;
            var retained = history.Read(cliType, now - QuotaHistoryStore.Retention);
            return Results.Ok(QuotaHistoryReport.Build(cliType, range, retained, now));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        cliGroup.MapPost("/quota/refresh", async (QuotaService quota, CancellationToken ct) =>
        {
            return Results.Ok(await quota.RefreshAllAsync(ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        cliGroup.MapPost("/quota/refresh/{cliType}", async (string cliType, QuotaService quota, CancellationToken ct) =>
        {
            if (!CliTypes.IsValid(cliType))
                return Results.BadRequest(new { error = $"Unknown cliType '{cliType}'" });
            var snap = await quota.RefreshAsync(cliType, ct);
            return snap == null ? Results.NotFound() : Results.Ok(snap);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        // ── Quota caps: per-CLI per-window usage ceilings ──
        // The user uses Claude Code (and others) outside the orchestrator too;
        // these caps stop the runner from burning the last few percent of a
        // 5-hour window or the weekly budget so manual ad-hoc work still has
        // headroom. Default 95% applied when no entry is configured.
        cliGroup.MapGet("/quota/caps", (CliQuotaCapsService caps) =>
        {
            return Results.Ok(new
            {
                defaultCapPct = CliQuotaCapsService.DefaultCapPct,
                caps = caps.GetAll()
            });
        });

        cliGroup.MapPut("/quota/caps", (SetCliQuotaCapRequest req, CliQuotaCapsService caps) =>
        {
            if (string.IsNullOrWhiteSpace(req.CliType) || string.IsNullOrWhiteSpace(req.WindowLabel))
                return Results.BadRequest(new { error = "cliType and windowLabel are required" });
            if (!CliTypes.IsValid(req.CliType))
                return Results.BadRequest(new { error = $"Unknown cliType '{req.CliType}'" });
            if (req.CapPct < 1 || req.CapPct > 100)
                return Results.BadRequest(new { error = "capPct must be between 1 and 100" });

            caps.SetCap(req.CliType, req.WindowLabel, req.CapPct);
            return Results.Ok(new
            {
                defaultCapPct = CliQuotaCapsService.DefaultCapPct,
                caps = caps.GetAll()
            });
        });

        // CodingAgentRunner 0.6.0 wait-on-quota policy. Global defaults are
        // opt-in; individual projects may override them through the project
        // settings endpoint.
        cliGroup.MapGet("/quota/wait-policy", (CliQuotaWaitPolicyService policy) =>
            Results.Ok(policy.GetGlobal()));

        cliGroup.MapPut("/quota/wait-policy", (SetCliQuotaWaitPolicyRequest req, CliQuotaWaitPolicyService policy) =>
        {
            var thresholdMinutes = req.ThresholdMinutes ?? CliQuotaWaitPolicyService.DefaultThresholdMinutes;
            if (thresholdMinutes is < CliQuotaWaitPolicyService.MinThresholdMinutes or > CliQuotaWaitPolicyService.MaxThresholdMinutes)
                return Results.BadRequest(new { error = $"thresholdMinutes must be between {CliQuotaWaitPolicyService.MinThresholdMinutes} and {CliQuotaWaitPolicyService.MaxThresholdMinutes}" });
            return Results.Ok(policy.SetGlobal(req.Enabled ?? CliQuotaWaitPolicyService.DefaultEnabled, thresholdMinutes));
        });

        // Every selectable CLI gets an effective row: the operator's persisted
        // profile when one names a fallback, else the equivalence-catalogue
        // derived pair (AGT-2751). IsFallbackDerived tells the picker whether
        // to render "configured" or "auto (equivalence tier)".
        cliGroup.MapGet("/quota/model-routes", (
            CliQuotaFallbackService routes,
            IModelEquivalenceCatalog catalogue,
            CliFallbackPreferenceService preferences,
            QuotaService quota,
            CliQuotaCapsService caps,
            TaskScannerService scanner,
            ProjectSettingsService projectSettings) =>
        {
            var profiles = CliTypes.All.ToDictionary(
                cli => cli,
                cli => routes.GetEffectiveProfile(cli),
                StringComparer.OrdinalIgnoreCase);
            var table = catalogue.Routes.Select(RouteView).ToList();
            foreach (var profile in routes.GetAll().Values.Where(profile =>
                         !string.IsNullOrWhiteSpace(profile.PrimaryModel)
                         && !string.IsNullOrWhiteSpace(profile.FallbackModel)))
            {
                table.RemoveAll(row =>
                    string.Equals(row.FromCliType, profile.CliType, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(row.FromModel, profile.PrimaryModel, StringComparison.OrdinalIgnoreCase));
                table.Add(OverrideView(pricing, profile));
            }
            foreach (var used in ModelsInUse(scanner, projectSettings))
            {
                if (table.Any(row =>
                        string.Equals(row.FromCliType, used.CliType, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(row.FromModel, used.Model, StringComparison.OrdinalIgnoreCase)
                        && SameThinking(row.FromThinkingLevel, used.ThinkingLevel)))
                    continue;
                var targetCli = used.CliType == CliTypes.Claude ? CliTypes.Codex : CliTypes.Claude;
                var derived = catalogue.TryGetRoute(used.CliType, used.Model, used.ThinkingLevel, targetCli);
                table.Add(derived is null
                    ? UnavailableView(pricing, used.CliType, used.Model, used.ThinkingLevel, catalogue.Version)
                    : RouteView(derived));
            }

            var states = CliTypes.All.ToDictionary(
                cli => cli,
                cli => QuotaState(cli, quota.GetCachedFor(cli), caps, preferences.Get(cli)),
                StringComparer.OrdinalIgnoreCase);
            return Results.Ok(new
            {
                profiles,
                routes = table.OrderBy(row => row.FromCliType).ThenBy(row => row.FromModel),
                catalogueVersion = catalogue.Version,
                states,
                callersCannotReroute = new[]
                {
                    new
                    {
                        caller = "quota-probe",
                        cliType = "provider-native",
                        reason = "Provider quota introspection does not invoke a model and cannot switch CLI families.",
                    },
                },
            });
        });

        cliGroup.MapPut("/quota/fallback-preference", (
            SetCliFallbackPreferenceRequest req,
            CliFallbackPreferenceService preferences,
            QuotaService quota,
            CliQuotaCapsService caps,
            TimeProvider clock) =>
        {
            if (!CliTypes.IsValid(req.CliType))
                return Results.BadRequest(new { error = $"Unknown cliType '{req.CliType}'" });
            var now = clock.GetUtcNow().UtcDateTime;
            var snapshot = quota.GetCachedFor(req.CliType);
            var reset = snapshot?.Windows
                .Where(window => window.ResetAt > now)
                .OrderByDescending(window => (window.UsedPct ?? 0)
                    / Math.Max(1, caps.GetCap(req.CliType, window.Label, snapshot?.SubscriptionKey, window.ResetAt)))
                .ThenBy(window => window.ResetAt)
                .Select(window => window.ResetAt)
                .FirstOrDefault();
            if (req.PreferFallback && reset is null)
                return Results.BadRequest(new { error = "A fresh quota window with a future reset is required." });
            return Results.Ok(preferences.Set(req.CliType, req.PreferFallback, reset));
        });

        cliGroup.MapPut("/quota/model-routes", (SetCliModelRouteRequest req, CliQuotaFallbackService routes) =>
        {
            if (!CliTypes.IsValid(req.CliType))
                return Results.BadRequest(new { error = $"Unknown cliType '{req.CliType}'" });
            if (!string.IsNullOrWhiteSpace(req.FallbackCliType) && !CliTypes.IsValid(req.FallbackCliType))
                return Results.BadRequest(new { error = $"Unknown fallbackCliType '{req.FallbackCliType}'" });
            var saved = routes.Set(new CliModelRouteProfile
            {
                CliType = req.CliType,
                PrimaryModel = req.PrimaryModel,
                PrimaryThinkingLevel = req.PrimaryThinkingLevel,
                FallbackCliType = req.FallbackCliType,
                FallbackModel = req.FallbackModel,
                FallbackThinkingLevel = req.FallbackThinkingLevel,
            });
            return Results.Ok(saved);
        });

        // ── TEMPORARY: PTY slash-command probe for parser development ──
        // Spawns the requested CLI in a scratch dir, sends a slash command,
        // waits for output to settle, returns the ANSI-stripped snapshot.
        // Example: /api/cli/_probe/claude?cmd=/usage
        if (SecurityProfiles.IsLocal(app.Configuration))
        {
            cliGroup.MapGet("/_probe/{cliType}", async (
                string cliType,
                string? cmd,
                string? followUp,
                int? settleMs,
                int? followUpSettleMs,
                CliRouter router,
                CliEnvironment env,
                CancellationToken ct) =>
            {
                if (!CliTypes.IsValid(cliType))
                    return Results.BadRequest(new { error = $"Unknown cliType '{cliType}'" });
                var slashCmd = string.IsNullOrWhiteSpace(cmd) ? "/usage" : cmd!;
                var settle = settleMs ?? 2500;

                var cli = router.Get(cliType);
                var (available, _, resolvedPath) = cli.TestCliPath();
                if (!available)
                    return Results.BadRequest(new { error = $"{cliType} CLI not available" });

                var scratch = Path.Combine(Path.GetTempPath(), "agent-taskboard-probe", cliType);
                Directory.CreateDirectory(scratch);
                try { env.EnsureFolderTrusted(scratch); env.EnsureTerminalSetupAcknowledged("vscode", "vscode-insiders", "windows-terminal"); } catch (Exception __ex) { SilentCatch.Note(__ex, "CliEndpoints:178"); }

                try
                {
                    await using var pty = await PtySession.SpawnAsync(
                        app: resolvedPath,
                        cwd: scratch,
                        extraEnv: CliEnvironment.ProbeEnvironment(),
                        ct: ct,
                        networked: false);
                    await pty.WaitForIdleAsync(idleMs: 1500, timeoutMs: 8000, ct);
                    // For Claude/Codex confirm trust prompt first.
                    if (cliType == "claude")
                        await pty.AcceptClaudeFolderTrustAsync(ct);
                    else if (cliType == "codex")
                    {
                        await pty.SendKeysAsync("1<Enter>", ct);
                        await pty.WaitForIdleAsync(idleMs: 1500, timeoutMs: 8000, ct);
                    }
                    var preLen = pty.SnapshotStripped().Length;
                    await pty.SendKeysAsync(slashCmd + "<Enter>", ct);
                    await pty.WaitForIdleAsync(idleMs: settle, timeoutMs: 12000, ct);
                    if (!string.IsNullOrEmpty(followUp))
                    {
                        await pty.SendKeysAsync(followUp, ct);
                        await pty.WaitForIdleAsync(idleMs: followUpSettleMs ?? 2000, timeoutMs: 10000, ct);
                    }
                    var snap = pty.SnapshotStripped();
                    try { await pty.SendKeysAsync("<Esc>", ct); } catch (Exception __ex) { SilentCatch.Note(__ex, "CliEndpoints:199"); }
                    try { await pty.SendKeysAsync("<Esc>", ct); } catch (Exception __ex) { SilentCatch.Note(__ex, "CliEndpoints:200"); }
                    return Results.Ok(new
                    {
                        cliType,
                        command = slashCmd,
                        followUp,
                        resolvedPath,
                        preCharCount = preLen,
                        snapshotLength = snap.Length,
                        snapshot = snap
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(detail: ex.Message, title: "Probe failed");
                }
            }).WithMetadata(new LocalOperationEffectMetadata())
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);
        }
    }

    private static CliModelRouteView RouteView(ModelEquivalenceRoute route) => new(
        route.FromCliType, route.FromModel, route.FromThinkingLevel,
        route.ToCliType, route.ToModel, route.ToThinkingLevel,
        "catalogue", route.CatalogueVersion,
        route.FromInputPerMTok, route.FromOutputPerMTok,
        route.ToInputPerMTok, route.ToOutputPerMTok,
        route.CapabilityClass,
        true);

    private static CliModelRouteView OverrideView(ITokenPricing pricing, CliModelRouteProfile profile)
    {
        var from = Price(pricing, profile.PrimaryModel);
        var to = Price(pricing, profile.FallbackModel);
        return new CliModelRouteView(
            profile.CliType, profile.PrimaryModel!, profile.PrimaryThinkingLevel,
            profile.FallbackCliType ?? profile.CliType, profile.FallbackModel!, profile.FallbackThinkingLevel,
            "override", null,
            from.Input, from.Output, to.Input, to.Output,
            "operator-override",
            true);
    }

    private static CliModelRouteView UnavailableView(ITokenPricing pricing,
        string cliType, string model, string? thinkingLevel, string version)
    {
        var from = Price(pricing, model);
        return new CliModelRouteView(
            cliType, model, thinkingLevel,
            string.Empty, "wait: no comparable model", null,
            "catalogue", version,
            from.Input, from.Output, null, null,
            "unresolved",
            false);
    }

    private static IReadOnlyList<(string CliType, string Model, string? ThinkingLevel)> ModelsInUse(
        TaskScannerService scanner,
        ProjectSettingsService projectSettings)
    {
        var rows = new List<(string CliType, string Model, string? ThinkingLevel)>();
        foreach (var task in scanner.ScanAllJobs().Where(task =>
                     !string.IsNullOrWhiteSpace(task.Model)
                     && task.State is not TaskStates.Completed and not TaskStates.Archive))
            rows.Add((CliForModel(task.CliType, task.Model!), task.Model!, task.ThinkingLevel));
        foreach (var settings in projectSettings.GetAll().Values)
        {
            Add(settings.OrchestratorModel, settings.OrchestratorThinkingLevel, null);
            if (settings.PipelineSteps is not null)
                foreach (var step in settings.PipelineSteps.Values)
                    Add(step.Model, step.ThinkingLevel, step.CliType);
            if (settings.PipelineStepsByType is not null)
                foreach (var pipeline in settings.PipelineStepsByType.Values)
                    foreach (var step in pipeline.Values)
                        Add(step.Model, step.ThinkingLevel, step.CliType);
        }
        return rows.Distinct().ToArray();

        void Add(string? model, string? thinking, string? cli)
        {
            if (!string.IsNullOrWhiteSpace(model))
                rows.Add((CliForModel(cli, model), model.Trim(), thinking));
        }
    }

    private static string CliForModel(string? configuredCli, string model)
    {
        if (!string.IsNullOrWhiteSpace(configuredCli)) return CliTypes.Normalize(configuredCli);
        var metadata = ModelMetadataRegistry.Find(model);
        return string.Equals(metadata?.Vendor, "anthropic", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
            ? CliTypes.Claude
            : CliTypes.Codex;
    }

    private static IResult IngestModelSelectionEvent(HttpContext context, ModelSelectionEvent entry,
        ModelSelectionLedger ledger, TaskScannerService scanner, ProjectRegistry projects)
    {
        if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Kind)
            || string.IsNullOrWhiteSpace(entry.Consumer))
            return Results.BadRequest(new { error = "Missing selection event fields." });

        var taskServer = context.Items.ContainsKey(AccessSecurityMiddleware.TaskServerModelRoutingItem);
        if (string.Equals(entry.Kind.Trim(), "executed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Kind.Trim(), "started", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (ModelSelectionLedger.IsExecutionEventId(entry.Id) || entry.ExecutionId is not null
            || entry.ExecutionProvider is not null || entry.ProviderFailure || entry.Cause is not null || entry.ExecutorId is not null)
            return Results.BadRequest(new { error = "Execution fields are reserved for the Task Server completion route." });

        if (!taskServer)
        {
            var runner = RunnerProjectBinding.Runner(context);
            if (runner is null) return Results.Unauthorized();
            if (!runner.Scopes.Contains(RunnerScopes.Events)
                || entry.Kind is not ("health-marked" or "waiting")
                || entry.Host is not null && !string.Equals(entry.Host, runner.RunnerId, StringComparison.Ordinal))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var task = entry.TaskKey is null ? null : scanner.FindJob(entry.TaskKey);
            var project = task?.ProjectName ?? entry.Project;
            if (task is not null && entry.Project is not null
                && !ProjectAccessAuthorization.SameProject(task.ProjectName, entry.Project, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var unscopedWait = entry.Kind == "waiting" && entry.TaskKey is null;
            var projectAllowed = project is null
                ? unscopedWait || runner.Projects.Contains(RunnerProjectBinding.AllProjects)
                : RunnerProjectBinding.Allows(runner, project, projects);
            if (!projectAllowed)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            entry = entry with { Host = runner.RunnerId, Project = project };
        }

        return Results.Ok(new { added = ledger.Append(entry), id = entry.Id });
    }

    private static bool SameThinking(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static (decimal? Input, decimal? Output) Price(ITokenPricing pricing, string? model)
    {
        var estimate = pricing.Estimate(model, 0, 0, 0, 0);
        return (estimate.PriceBasis?.InputPerMillion, estimate.PriceBasis?.OutputPerMillion);
    }

    private static object QuotaState(
        string cliType,
        QuotaSnapshot? snapshot,
        CliQuotaCapsService caps,
        CliFallbackPreference preference)
    {
        var cap = caps.Evaluate(snapshot);
        var state = preference.Active
            ? "fallback-preferred"
            : cap.Blocked ? "fallback-active" : "normal";
        return new
        {
            cliType,
            state,
            activeSince = preference.Active ? preference.EnabledAt : cap.Blocked ? snapshot?.FetchedAt : null,
            preferenceExpiresAt = preference.ExpiresAt,
            windows = snapshot?.Windows.Select(window => new
            {
                window.Label,
                window.UsedPct,
                capPct = caps.GetCap(cliType, window.Label, snapshot.SubscriptionKey, window.ResetAt),
                window.ResetAt,
            }).ToArray() ?? [],
        };
    }
}

public sealed record SetCliFallbackPreferenceRequest(
    string CliType,
    bool PreferFallback);

public sealed record CliModelRouteView(
    string FromCliType,
    string FromModel,
    string? FromThinkingLevel,
    string ToCliType,
    string ToModel,
    string? ToThinkingLevel,
    string Source,
    string? CatalogueVersion,
    decimal? FromInputPerMTok,
    decimal? FromOutputPerMTok,
    decimal? ToInputPerMTok,
    decimal? ToOutputPerMTok,
    string CapabilityClass,
    bool Reroutable);
