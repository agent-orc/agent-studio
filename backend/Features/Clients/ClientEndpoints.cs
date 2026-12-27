using AgentStudio.TaskServer.Contracts;


namespace AgentStudio.Clients;

/// <summary>
/// Routes for client identity registration, listing, lookup, and
/// soft-delete. Pairs with <see cref="ClientIdentityStore"/> and the
/// X-Client-Id middleware.
/// </summary>
public static class ClientEndpoints
{
    public static void MapClientEndpoints(this WebApplication app)
    {
        var clients = app.MapGroup("/api/clients");
        app.MapGet("/api/host/filesystems", (ApiHostDiskService disk) => Results.Ok(disk.Snapshot()));

        clients.MapPost("/register", (RegisterClientRequest request, ClientIdentityStore store) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.DisplayName))
            {
                return Results.BadRequest(new { error = "displayName is required" });
            }
            try
            {
                var record = store.Register(request);
                return Results.Ok(ClientSummary.From(record));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        clients.MapGet("/", (
            ClientIdentityStore store,
            ProjectRegistry registry,
            ProjectSettingsService projectSettings,
            HostPreparationPauses pauses) =>
        {
            var projects = registry.List();
            var now = DateTime.UtcNow;
            var summaries = store.ListAll().Select(record =>
            {
                var summary = ClientSummary.From(record) with
                {
                    RunnerProjectPreflights = RemoteProjectClaimabilityPolicy.ProjectForRunner(
                        record,
                        projects,
                        projectSettings,
                        now),
                    CodingPause = pauses.Of(record.Id),
                };
                return summary;
            }).ToList();
            summaries.AddRange(store.ListDiagnostics().Select(DiagnosticSummary));
            return Results.Ok(summaries);
        });

        clients.MapGet("/{id}", (string id, ClientIdentityStore store, TaskScannerService scanner) =>
        {
            var record = store.Find(id);
            if (record is null)
            {
                var diagnostic = store.FindDiagnostic(id);
                if (diagnostic is not null)
                {
                    return Results.Conflict(new
                    {
                        error = "identity-file-corrupt",
                        message = diagnostic.Message,
                        file = diagnostic.FileName,
                        modifiedAt = diagnostic.ModifiedAt,
                        sizeBytes = diagnostic.SizeBytes,
                        detail = diagnostic.Detail,
                        hint = diagnostic.RestoreHint,
                    });
                }
                return Results.NotFound(new { error = "client-not-found" });
            }

            var owned = scanner.ScanAllAutomationJobs()
                .Where(j => string.Equals(j.OwnerClientId, id, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(j => j.LastActivity)
                .ToList();

            var detail = new ClientDetail
            {
                Identity = ClientSummary.From(record),
                OwnedJobCount = owned.Count,
                RecentJobIds = owned.Take(10).Select(j => j.Id).ToList()
            };
            return Results.Ok(detail);
        });

        // Compatibility route: DELETE used to flip kind immediately. Keep the
        // route for older callers, but give it the same graceful semantics as
        // the explicit retire action. Permanent deletion is deliberately only
        // available through DELETE /{id}/permanent after retirement.
        clients.MapDelete("/{id}", (string id, ClientIdentityStore store) =>
        {
            if (string.Equals(id, DefaultClientIdentity.Id, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "default-identity-cannot-be-retired" });
            }
            var updated = store.RequestDrain(id, retireAfterDrain: true);
            return updated is not null
                ? Results.Ok(ClientSummary.From(updated))
                : Results.NotFound(new { error = "client-not-found-or-retired" });
        });

        clients.MapPost("/{id}/drain", (string id, ClientIdentityStore store) =>
        {
            var updated = store.RequestDrain(id, retireAfterDrain: false);
            return updated is null
                ? Results.NotFound(new { error = "client-not-found-or-retired" })
                : Results.Ok(ClientSummary.From(updated));
        });

        // AGT-3647: a deploy drains each host runner, then polls this until the
        // leased attempts it still holds have ended. Resume lifts the drain.
        clients.MapGet("/{id}/drain-status", (
            string id,
            ClientIdentityStore store,
            AgentStudio.Review.AttemptAuthorityService authority,
            AgentStudio.Review.V1ReviewExecutorRegistry registry,
            HostPreparationPauses pauses,
            TimeProvider clock) =>
        {
            var record = store.Find(id);
            if (record is null) return Results.NotFound(new { error = "client-not-found" });
            return Results.Ok(ClientDrainStatus.From(record, authority.ListActiveAttemptsOfExecutor(id)) with
            {
                ClaimHold = registry.CurrentClaimHold(record.Id, clock.GetUtcNow().UtcDateTime),
                CodingPause = pauses.Of(record.Id),
            });
        });

        // AGT-3852: the guided review host update records the switch start on
        // the server, only at the quiet point, so its step survives a reload.
        clients.MapPost("/{id}/deploy-switch", (
            string id,
            ClientIdentityStore store,
            AgentStudio.Review.AttemptAuthorityService authority) =>
        {
            var record = store.Find(id);
            if (record is null) return Results.NotFound(new { error = "client-not-found" });
            var status = ClientDrainStatus.From(record, authority.ListActiveAttemptsOfExecutor(id));
            if (record.DeploySwitchStartedAt is null && !status.Drained)
                return Results.Conflict(new { error = "client-not-drained", status });
            var updated = store.RecordDeploySwitchStart(id);
            return updated is null
                ? Results.Conflict(new { error = "client-not-drained", status })
                : Results.Ok(status with { SwitchStartedAt = updated.DeploySwitchStartedAt });
        });

        // AGT-3930: the guided update's cancel lifts the drain only before the
        // switch. Once a switch start is recorded, only a verified resume may.
        clients.MapPost("/{id}/deploy-cancel", (
            string id,
            ClientIdentityStore store,
            AgentStudio.Review.AttemptAuthorityService authority) =>
        {
            var result = store.CancelDrainBeforeSwitch(id);
            if (result is null) return Results.NotFound(new { error = "client-not-found-retired-or-retiring" });
            var status = ClientDrainStatus.From(result.Record, authority.ListActiveAttemptsOfExecutor(id));
            return result.Refused
                ? Results.Conflict(new { error = "client-switch-started", status })
                : Results.Ok(status);
        });

        clients.MapPost("/{id}/retire", (string id, ClientIdentityStore store) =>
        {
            if (string.Equals(id, DefaultClientIdentity.Id, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "default-identity-cannot-be-retired" });
            var updated = store.RequestDrain(id, retireAfterDrain: true);
            return updated is null
                ? Results.NotFound(new { error = "client-not-found-or-retired" })
                : Results.Ok(ClientSummary.From(updated));
        });

        // The one resume action lifts a drain and ends a pause after failed
        // environment preparations (AGT-5478).
        clients.MapPost("/{id}/resume", (string id, ClientIdentityStore store, HostPreparationPauses pauses,
            HttpContext context) =>
        {
            var updated = store.ResumeDrain(id);
            if (updated is null)
                return Results.NotFound(new { error = "client-not-found-retired-or-retiring" });
            pauses.EndEarly(id, OperatorActorScope.Current?.Actor
                ?? (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.DisplayName
                ?? "The operator");
            return Results.Ok(ClientSummary.From(updated));
        });

        clients.MapPost("/{id}/revive", (string id, ClientIdentityStore store) =>
        {
            var updated = store.Revive(id);
            return updated is null
                ? Results.NotFound(new { error = "client-not-found-or-not-retired" })
                : Results.Ok(ClientSummary.From(updated));
        });

        clients.MapDelete("/{id}/permanent", (
            string id,
            HttpContext context,
            ClientIdentityStore store,
            TaskScannerService scanner,
            RunLeaseService leases,
            AgentMessageBusBridge bus,
            ILogger<ClientIdentityStore> logger) =>
        {
            if (string.Equals(id, DefaultClientIdentity.Id, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "default-identity-cannot-be-deleted" });

            var identity = store.Find(id);
            if (identity is null) return Results.NotFound(new { error = "client-not-found" });

            var attempts = InspectClientAttempts(id, scanner, leases);
            var decision = ClientDeletionPolicy.Evaluate(identity, attempts.HasActiveLease, attempts.HasUnresolvedAttempt);
            if (!decision.Allowed)
            {
                var body = new { error = decision.RefusalCode, message = decision.Message };
                return decision.Refusal == ClientDeletionRefusal.NotRetired
                    ? Results.BadRequest(body)
                    : Results.Conflict(body);
            }

            if (!store.PermanentlyDelete(id))
                return Results.BadRequest(new { error = "client-must-be-retired-before-delete" });

            var actor = context.Request.Headers["X-Client-Id"].ToString();
            logger.LogInformation(
                "client-permanently-deleted id={Id} displayName={DisplayName} actor={Actor}",
                id, identity.DisplayName, string.IsNullOrWhiteSpace(actor) ? "unknown" : actor);
            _ = bus.EmitClientLifecycleAsync(
                id,
                "client-permanently-deleted",
                $"{identity.DisplayName} ({id}) was permanently deleted by {(string.IsNullOrWhiteSpace(actor) ? "unknown" : actor)}.",
                new { actor, displayName = identity.DisplayName });
            return Results.NoContent();
        });

        // Bulk cleanup for retired leftovers (e2e runs leave many behind).
        // A dry run (the default) never mutates state; it only reports which
        // candidates are eligible so an operator can preview before applying.
        clients.MapPost("/retired/purge", (
            PurgeRetiredClientsRequest? request,
            HttpContext context,
            ClientIdentityStore store,
            TaskScannerService scanner,
            RunLeaseService leases,
            AgentMessageBusBridge bus,
            ILogger<ClientIdentityStore> logger) =>
        {
            var prefix = request?.Prefix?.Trim();
            var dryRun = request?.DryRun ?? true;
            var actor = context.Request.Headers["X-Client-Id"].ToString();

            var retired = store.ListAll()
                .Where(client => client.Kind == ClientIdentityKind.Retired)
                .Where(client => !string.Equals(client.Id, DefaultClientIdentity.Id, StringComparison.OrdinalIgnoreCase))
                .Where(client => string.IsNullOrEmpty(prefix)
                    || client.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || client.DisplayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var candidates = new List<PurgeRetiredClientCandidate>(retired.Count);
            var deletedCount = 0;
            foreach (var client in retired)
            {
                var attempts = InspectClientAttempts(client.Id, scanner, leases);
                var decision = ClientDeletionPolicy.Evaluate(client, attempts.HasActiveLease, attempts.HasUnresolvedAttempt);
                var deleted = false;
                if (decision.Allowed && !dryRun && store.PermanentlyDelete(client.Id))
                {
                    deleted = true;
                    deletedCount++;
                    logger.LogInformation(
                        "client-permanently-deleted id={Id} displayName={DisplayName} actor={Actor} via=purge",
                        client.Id, client.DisplayName, string.IsNullOrWhiteSpace(actor) ? "unknown" : actor);
                    _ = bus.EmitClientLifecycleAsync(
                        client.Id,
                        "client-permanently-deleted",
                        $"{client.DisplayName} ({client.Id}) was purged by {(string.IsNullOrWhiteSpace(actor) ? "unknown" : actor)}.",
                        new { actor, displayName = client.DisplayName, via = "purge", prefix });
                }
                candidates.Add(new PurgeRetiredClientCandidate
                {
                    Id = client.Id,
                    DisplayName = client.DisplayName,
                    Eligible = decision.Allowed,
                    RefusalReason = decision.Allowed ? null : decision.RefusalCode,
                    Deleted = deleted,
                });
            }

            return Results.Ok(new PurgeRetiredClientsResponse
            {
                DryRun = dryRun,
                Candidates = candidates,
                DeletedCount = deletedCount,
            });
        });

        clients.MapGet("/{id}/telemetry", (string id, string? window, ClientIdentityStore identities, HostTelemetryStore telemetry) =>
        {
            if (identities.Find(id) is null) return Results.NotFound(new { error = "client-not-found" });
            var selected = window is "1h" or "6h" or "48h" or "14d" ? window : "48h";
            return Results.Ok(telemetry.Query(id, selected));
        });

        clients.MapPost("/{id}/runner-git-capability", (string id, RunnerGitCapabilityRequest? request, HttpContext context, ClientIdentityStore store) =>
        {
            if (request is null || request.Status is not ("ready" or "ready-no-workflow-scope" or "read-only"))
                return Results.BadRequest(new { error = "status must be ready, ready-no-workflow-scope, or read-only" });
            var caller = context.Request.Headers["X-Client-Id"].ToString();
            if (!string.Equals(caller, id, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "runner may only report its own capability" });
            var updated = store.SetRunnerGitCapability(id, request.Status, request.Detail, request.CheckedAt);
            return updated is null ? Results.NotFound(new { error = "client-not-found" }) : Results.Ok(ClientSummary.From(updated));
        });

        // Central host capacity (AGT-2302 / AGT-2376). Capacity is a host fact:
        // one ceiling, one target load, one ramp strategy per execution host,
        // shared by every project that host claims for. Reads stay open like the
        // rest of /api/clients. Confirmed trials use the same capacity writer
        // through the project operator-admission routes.
        clients.MapGet("/{id}/runner-capacity", (string id, ClientIdentityStore store) =>
        {
            var record = store.Find(id);
            return record is null
                ? Results.NotFound(new { error = "client-not-found" })
                : Results.Ok(new
                {
                    id = record.Id,
                    maxParallelism = record.RunnerDesiredMaxParallelism,
                    targetLoadPercent = record.RunnerTargetLoadPercent
                                        ?? HostCapacityPolicy.DefaultTargetLoadPercent,
                    rampStrategy = RunnerRampStrategies.Normalize(record.RunnerRampStrategy),
                    effectiveMaxParallelism = record.RunnerEffectiveMaxParallelism,
                    effectiveMaxParallelismAppliedAt = record.RunnerEffectiveMaxParallelismAppliedAt,
                    updatedAt = record.RunnerCapacityUpdatedAt,
                    claimMaxLoadPerCore = record.RunnerClaimMaxLoadPerCore,
                    claimMaxLoadPerCoreUpdatedAt = record.RunnerClaimMaxLoadPerCoreUpdatedAt,
                });
        });

        clients.MapPut("/{id}/runner-capacity", (string id, SetRunnerCapacityRequest? request, ClientIdentityStore store) =>
        {
            if (request is null) return Results.BadRequest(new { error = "body-required" });
            if (request.MaxParallelism is { } max
                && (max < HostCapacityPolicy.MinMaxParallelism || max > HostCapacityPolicy.MaxMaxParallelism))
            {
                return Results.BadRequest(new
                {
                    error = "invalid-max-parallelism",
                    message = $"maxParallelism must be between {HostCapacityPolicy.MinMaxParallelism} and {HostCapacityPolicy.MaxMaxParallelism}",
                });
            }
            if (request.TargetLoadPercent is { } load
                && (load < HostCapacityPolicy.MinTargetLoadPercent || load > HostCapacityPolicy.MaxTargetLoadPercent))
            {
                return Results.BadRequest(new
                {
                    error = "invalid-target-load-percent",
                    message = $"targetLoadPercent must be between {HostCapacityPolicy.MinTargetLoadPercent} and {HostCapacityPolicy.MaxTargetLoadPercent}",
                });
            }
            if (request.RampStrategy is not null && !RunnerRampStrategies.IsValid(request.RampStrategy))
            {
                return Results.BadRequest(new
                {
                    error = "invalid-ramp-strategy",
                    allowed = RunnerRampStrategies.All,
                });
            }
            var clearThreshold = request.ClearClaimMaxLoadPerCore == true;
            if (clearThreshold && request.ClaimMaxLoadPerCore is not null)
                return Results.BadRequest(new
                {
                    error = "invalid-claim-max-load-per-core",
                    message = "Set claimMaxLoadPerCore or clearClaimMaxLoadPerCore, not both.",
                });
            if (request.ClaimMaxLoadPerCore is { } threshold && !AgentStudio.TaskServer.Contracts.ClaimLoadThresholds.IsValid(threshold))
            {
                return Results.BadRequest(new
                {
                    error = "invalid-claim-max-load-per-core",
                    message = $"claimMaxLoadPerCore must be between {AgentStudio.TaskServer.Contracts.ClaimLoadThresholds.Minimum} and {AgentStudio.TaskServer.Contracts.ClaimLoadThresholds.Maximum}",
                });
            }

            // AGT-4781: the threshold shares this route and its permission with
            // the capacity targets, but a threshold-only change does not touch
            // the capacity revision that capacity trials compare against.
            var changesThreshold = clearThreshold || request.ClaimMaxLoadPerCore is not null;
            var changesCapacity = request.MaxParallelism is not null || request.TargetLoadPercent is not null
                || request.RampStrategy is not null || !changesThreshold;
            ClientIdentity? updated = null;
            if (changesCapacity)
            {
                updated = store.SetRunnerCapacity(
                    id, request.MaxParallelism, request.TargetLoadPercent, request.RampStrategy);
                if (updated is null) return Results.NotFound(new { error = "client-not-found-or-retired" });
            }
            if (changesThreshold)
                updated = store.SetRunnerClaimMaxLoadPerCore(id, clearThreshold ? null : request.ClaimMaxLoadPerCore);
            return updated is null
                ? Results.NotFound(new { error = "client-not-found-or-retired" })
                : Results.Ok(ClientSummary.From(updated));
        });

        // AGT-4781: re-probe one capability of one runner identity from an
        // operator credential. The management route of AGT-3840 lives on the
        // Task Server plane, which bearer credentials never reach; this is the
        // same registry request. The runner refreshes the probe when its next
        // claim answer carries the request.
        clients.MapPost("/{id}/capabilities/reprobe", (
            string id,
            AgentStudio.TaskServer.Contracts.CapabilityReprobeRequest? request,
            AgentStudio.Review.V1ReviewExecutorRegistry registry) =>
        {
            var capability = request?.Capability?.Trim();
            if (string.IsNullOrEmpty(capability) || capability.Length > 200 || capability.Any(char.IsWhiteSpace))
                return Results.BadRequest(new { error = "invalid-capability", message = "Name one capability key." });
            return registry.RequestReprobe(id, capability) switch
            {
                AgentStudio.Review.V1ReviewExecutorRegistry.ReprobeRequestResult.Queued =>
                    Results.Accepted(value: new { runnerId = id, capability, requested = true }),
                AgentStudio.Review.V1ReviewExecutorRegistry.ReprobeRequestResult.RunnerNotRegistered =>
                    Results.NotFound(new { error = "runner-not-registered" }),
                AgentStudio.Review.V1ReviewExecutorRegistry.ReprobeRequestResult.QueueFull =>
                    Results.Json(new { error = "reprobe-queue-full" }, statusCode: 429),
                _ => Results.BadRequest(new { error = "unknown-capability",
                    message = $"{id} does not advertise or hold {capability}." }),
            };
        });

        clients.MapPost("/{id}/runner-project-preflights/invalidate", (string id, ClientIdentityStore store) =>
        {
            var updated = store.InvalidateRunnerProjectPreflightsForHost(id);
            return updated is null
                ? Results.NotFound(new { error = "client-not-found" })
                : Results.Ok(ClientSummary.From(updated));
        });

        // Per-client default CLI + model used when the user creates new tasks
        // (and surfaced into the orchestrator chat prompt so a "create me
        // three tasks" request lands on the user's actual preferences, not a
        // hardcoded fallback). Reads are open; writes require a registered
        // X-Client-Id, same as the rest of /api/.
        clients.MapGet("/{id}/defaults", (string id, ClientIdentityStore store) =>
        {
            var record = store.Find(id);
            if (record is null) return Results.NotFound(new { error = "client-not-found" });
            return Results.Ok(new ClientDefaultsResponse
            {
                Id = record.Id,
                DefaultCliType = record.DefaultCliType,
                DefaultModel = record.DefaultModel,
                DefaultThinkingLevel = record.DefaultThinkingLevel
            });
        });

        clients.MapPut("/{id}/defaults", (string id, SetClientDefaultsRequest? request, ClientIdentityStore store) =>
        {
            if (request is null) return Results.BadRequest(new { error = "body-required" });

            // Empty string clears the corresponding side; null leaves it
            // untouched. The store distinguishes the two via the clear flags.
            var clearCli = request.DefaultCliType is not null && string.IsNullOrWhiteSpace(request.DefaultCliType);
            var clearModel = request.DefaultModel is not null && string.IsNullOrWhiteSpace(request.DefaultModel);
            var clearThinkingLevel = request.DefaultThinkingLevel is not null && string.IsNullOrWhiteSpace(request.DefaultThinkingLevel);

            // Validate the CLI value against the known set if it's a non-empty set.
            string? cli = string.IsNullOrWhiteSpace(request.DefaultCliType) ? null : request.DefaultCliType!.Trim().ToLowerInvariant();
            if (cli is not null && cli is not ("claude" or "codex" or "gemini"))
            {
                return Results.BadRequest(new { error = "invalid-cli-type", allowed = new[] { "claude", "codex", "gemini" } });
            }

            string? model = string.IsNullOrWhiteSpace(request.DefaultModel) ? null : request.DefaultModel!.Trim();
            if (model is { Length: > 200 })
            {
                return Results.BadRequest(new { error = "model-too-long" });
            }

            string? thinkingLevel = string.IsNullOrWhiteSpace(request.DefaultThinkingLevel)
                ? null
                : request.DefaultThinkingLevel!.Trim().ToLowerInvariant();
            if (thinkingLevel is { Length: > 32 })
            {
                return Results.BadRequest(new { error = "thinking-level-too-long" });
            }

            var existing = store.Find(id);
            var normalizedThinkingLevel = thinkingLevel is null
                ? null
                : ModelMetadataRegistry.ResolveThinkingLevel(cli ?? existing?.DefaultCliType, model ?? existing?.DefaultModel, thinkingLevel);

            var updated = store.SetDefaults(id, cli, model, clearCli, clearModel, normalizedThinkingLevel, clearThinkingLevel);
            if (updated is null) return Results.NotFound(new { error = "client-not-found" });

            return Results.Ok(new ClientDefaultsResponse
            {
                Id = updated.Id,
                DefaultCliType = updated.DefaultCliType,
                DefaultModel = updated.DefaultModel,
                DefaultThinkingLevel = updated.DefaultThinkingLevel
            });
        });
    }

    /// <summary>
    /// Scans in-progress tasks for a run lease bound to this client id, the
    /// same technique <see cref="LeaseEndpoints"/> uses to count a host's
    /// occupancy. A still-live lease refuses deletion outright; an expired
    /// but never-released lease is this backend's analogue of the standalone
    /// Task Server's <c>process-unknown</c> lease state (the last known
    /// attempt's process fate was never confirmed).
    /// </summary>
    private static (bool HasActiveLease, bool HasUnresolvedAttempt) InspectClientAttempts(
        string clientId, TaskScannerService scanner, RunLeaseService leases)
    {
        var hasActiveLease = false;
        var hasUnresolvedAttempt = false;
        foreach (var task in scanner.ScanAllJobs())
        {
            if (task.Fixture || task.State != TaskStates.Progress) continue;
            var key = TaskIdentity.AuthorityKey(task);
            if (string.IsNullOrWhiteSpace(key)) continue;
            var inspection = leases.Inspect(key);
            if (inspection.Lease is null) continue;
            var matches = string.Equals(inspection.Lease.ClientId, clientId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(inspection.Lease.RunnerId, clientId, StringComparison.OrdinalIgnoreCase);
            if (!matches) continue;
            if (inspection.State == "active") hasActiveLease = true;
            else if (inspection.State == "expired") hasUnresolvedAttempt = true;
        }
        return (hasActiveLease, hasUnresolvedAttempt);
    }

    private static ClientSummary DiagnosticSummary(ClientIdentityFileDiagnostic diagnostic) => new()
    {
        Id = diagnostic.IdentityId,
        DisplayName = diagnostic.IdentityId,
        Kind = ClientIdentityKinds.Service,
        RegisteredAt = diagnostic.ModifiedAt,
        Notes = diagnostic.RestoreHint,
        IdentityFileError = diagnostic.Message,
        IdentityFileName = diagnostic.FileName,
        IdentityFileModifiedAt = diagnostic.ModifiedAt,
        IdentityFileSizeBytes = diagnostic.SizeBytes,
        IdentityRestoreHint = diagnostic.RestoreHint,
    };
}

/// <summary>
/// AGT-3647: <paramref name="Drained"/> is true once a drain is requested and
/// the runner holds no leased attempt. <paramref name="ReportedActiveSlots"/>
/// is the runner's own last report, shown for comparison.
/// <paramref name="SwitchStartedAt"/> is the recorded deploy switch start (AGT-3852).
/// </summary>
public sealed record ClientDrainStatus(
    string ClientId,
    bool Draining,
    bool Drained,
    DateTime? DrainRequestedAt,
    int ReportedActiveSlots,
    IReadOnlyList<AgentStudio.Shared.ExecutorActiveAttempt> Running,
    DateTime? SwitchStartedAt = null,
    RunnerClaimHoldDto? ClaimHold = null,
    HostCodingPause? CodingPause = null)
{
    public static ClientDrainStatus From(
        ClientIdentity record, IReadOnlyList<AgentStudio.Shared.ExecutorActiveAttempt> running)
    {
        var draining = record.DrainRequestedAt is not null;
        return new ClientDrainStatus(
            record.Id,
            draining,
            draining && running.Count == 0,
            record.DrainRequestedAt,
            record.RunnerActiveSlots ?? 0,
            running,
            draining ? record.DeploySwitchStartedAt : null);
    }
}
