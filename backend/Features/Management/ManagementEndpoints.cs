using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Host;

namespace AgentStudio.Management;

public static class ManagementEndpoints
{
    public static void MapEnvironmentEndpoint(this WebApplication app)
    {
        app.MapGet("/api/v1/management/environment", (
            HttpContext context,
            IConfiguration configuration,
            AgentStudio.Gates.GateSlotUsageTracker gateSlots,
            AgentStudio.Gates.PullGateStore pullGates,
            AgentStudio.Runner.OrchestrationEngineReadiness engine,
            AgentStudio.Runtime.BuildIdentity build) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            InstallationConnectivityManifest? manifest = null;
            var path = configuration[ConnectivityManifestLoader.ManifestPathKey];
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                manifest = InstallationConnectivityManifest.Parse(File.ReadAllText(path));
            var gateHost = configuration["RemoteGate:SshHost"]?.Trim();
            return Results.Ok(new
            {
                controlHost = Environment.MachineName,
                installationId = manifest?.InstallationId,
                mode = manifest?.Mode,
                routes = manifest?.Runners.Select(route => new { route.RunnerId, route.Route }).ToArray(),
                machines = manifest?.Machines,
                gateHost = string.IsNullOrWhiteSpace(gateHost) ? null : gateHost,
                gateSlots = string.IsNullOrWhiteSpace(gateHost) ? null : gateSlots.ReportedOrLocalSnapshot(),
                gateWorkers = pullGates.Hosts(),
                taskServer = new { build.Version, build.Commit },
                engine = new { state = engine.State, lastContact = engine.LastContact, engineId = engine.LastEngineId },
            });
        });
    }

    public static void MapManagementEndpoints(this WebApplication app)
    {
        app.MapGet("/recovery", (HttpContext context) =>
        {
            context.Response.Headers.ContentSecurityPolicy = RecoveryConsole.ContentSecurityPolicy;
            return Results.Content(RecoveryConsole.Html, "text/html");
        });
        var group = app.MapGroup("/api/v1/management");
        group.MapGet("/status", (HttpContext context, ManagementService service, IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(service.Snapshot($"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}"));
        });
        // AGT-3574: backup state for the Operations page and operator agents.
        group.MapGet("/backups", (HttpContext context, StudioBackupService backups, IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            try
            {
                var overview = backups.Overview();
                backups.AuditRead(actor!, BackupAudit.InventoryRead, null, BackupAudit.Succeeded, "Viewed backup inventory.");
                return Results.Ok(overview);
            }
            catch
            {
                backups.AuditRead(actor!, BackupAudit.InventoryRead, null, BackupAudit.Failed, "Backup inventory could not be read.");
                throw;
            }
        });
        group.MapGet("/backups/{id}/contents", (HttpContext context, string id,
            StudioBackupService backups, IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            try
            {
                var contents = backups.ReadContents(id);
                backups.AuditRead(actor!, BackupAudit.ContentsRead, BackupAudit.ArchiveTarget(id),
                    contents is null ? BackupAudit.Failed : BackupAudit.Succeeded,
                    contents is null ? "Archive content list was not found." : "Viewed archive content list.");
                return contents is null ? Results.NotFound() : Results.Ok(contents);
            }
            catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException)
            {
                backups.AuditRead(actor!, BackupAudit.ContentsRead, BackupAudit.ArchiveTarget(id), BackupAudit.Failed, "Archive content list could not be read.");
                return Results.Problem("The archive content list could not be read.", statusCode: 422);
            }
            catch
            {
                backups.AuditRead(actor!, BackupAudit.ContentsRead, BackupAudit.ArchiveTarget(id), BackupAudit.Failed, "Archive content list could not be read.");
                throw;
            }
        });
        group.MapGet("/diagnostics", (HttpContext context, ManagementService service, IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(service.Diagnostics());
        });
        group.MapGet("/remote-hosts", (
            HttpContext context,
            AgentStudio.Review.V1ReviewExecutorRegistry registry,
            AgentStudio.Review.AttemptAuthorityService authority,
            AgentStudio.Review.ReviewClaimUnclaimableLog unclaimable,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            // AGT-3690: the restart history is durable authority state; the
            // registry only knows the newest restart of the current instance.
            // AGT-3840: each role lists the keys claims withhold from it, plus
            // the keys its refused review claims named, so an Online role that
            // cannot take the waiting work says why.
            var pendingAttemptIds = authority.ListPendingReviewAttempts()
                .Select(attempt => attempt.AttemptId)
                .ToHashSet(StringComparer.Ordinal);
            return Results.Ok(registry.ListCapabilitySnapshots()
                .Select(snapshot => authority.ListReviewDaemonRestarts(snapshot.RunnerId) is { Count: > 0 } restarts
                    ? snapshot with { ReviewRestarts = restarts }
                    : snapshot)
                .Select(snapshot => AgentStudio.Runner.HeldCapabilityProjection.Merge(
                        registry.HeldCapabilities(snapshot.RunnerId),
                        unclaimable.ForExecutor(snapshot.RunnerId),
                        registry.RegisteredReviewCapabilities(snapshot.RunnerId, snapshot.InstanceId),
                        pendingAttemptIds) is { Count: > 0 } held
                    ? snapshot with { HeldCapabilities = held }
                    : snapshot)
                .ToArray());
        });
        // AGT-3840: re-probe one capability of one role. The runner refreshes
        // the probe when its next claim answer carries the request.
        group.MapPost("/remote-hosts/{id}/capabilities/reprobe", (
            HttpContext context,
            string id,
            AgentStudio.TaskServer.Contracts.CapabilityReprobeRequest request,
            AgentStudio.Review.V1ReviewExecutorRegistry registry,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            var capability = request.Capability?.Trim();
            if (string.IsNullOrEmpty(capability) || capability.Length > 200 || capability.Any(char.IsWhiteSpace))
                return Results.Json(new { error = "invalid-capability", message = "Name one capability key." },
                    statusCode: 400);
            return registry.RequestReprobe(id, capability) switch
            {
                AgentStudio.Review.V1ReviewExecutorRegistry.ReprobeRequestResult.Queued =>
                    Results.Accepted(value: new { runnerId = id, capability, requested = true }),
                AgentStudio.Review.V1ReviewExecutorRegistry.ReprobeRequestResult.RunnerNotRegistered =>
                    Results.Json(new { error = "runner-not-registered" }, statusCode: 404),
                AgentStudio.Review.V1ReviewExecutorRegistry.ReprobeRequestResult.QueueFull =>
                    Results.Json(new { error = "reprobe-queue-full" }, statusCode: 429),
                _ => Results.Json(new { error = "unknown-capability" }, statusCode: 400),
            };
        });
        group.MapGet("/runner-infrastructure-failures", (
            HttpContext context,
            TaskScannerService scanner,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(scanner.ScanAllJobs()
                .Where(task => task.State == TaskStates.Escalated
                    && task.RemoteClaimFailure is not null)
                .Select(task => new AgentStudio.TaskServer.Contracts.RunnerInfrastructureFailureDto(
                    task.Key ?? task.Id,
                    task.RemoteClaimFailure!.Attempts,
                    task.RemoteClaimFailure.Fingerprint ?? "unknown",
                    task.RemoteClaimFailure.Host ?? "unknown",
                    task.RemoteClaimFailure.Reason)));
        });
        // AGT-2826: one authoritative comparison for Execution Hosts and for the
        // operator-feed alarm, so the page can never disagree with the alarm.
        group.MapGet("/host-releases", async (
            HttpContext context,
            AgentStudio.Runner.HostReleaseDriftWatchdog watchdog,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(await watchdog.RefreshAsync(ct: ct));
        });
        // AGT-3845: the cards a review role graded while it differed from
        // Stable, from the same published projection the card detail reads.
        group.MapGet("/host-releases/off-stable-grades", (
            HttpContext context,
            TaskIndexCache index,
            TaskListGitProjectionCache snapshots,
            AgentStudio.Registry.ProjectRegistry projects,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            var tasks = AgentStudio.Security.ProjectAccessAuthorization.FilterTasks(
                context, index.GetResidentTasks(), projects).ToArray();
            return Results.Ok(AgentStudio.Review.OffStableGradedCards.Collect(tasks,
                snapshots.ReadCacheOnly(tasks).ReviewProjection));
        });
        group.MapGet("/provider-refusals", (
            HttpContext context,
            int? days,
            ProviderRejectionFleetService refusals,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(refusals.Snapshot(days ?? 14));
        });
        group.MapGet("/claim-gate-events", (
            HttpContext context,
            int? days,
            AgentStudio.Review.V1ReviewExecutorRegistry registry,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(registry.ListClaimGateEvents(days ?? 14));
        });
        group.MapGet("/links", (
            HttpContext context,
            LinkSupervisor links,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(links.Snapshot());
        });
        group.MapGet("/remote-hosts/link-health", (
            HttpContext context,
            LinkSupervisor links,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Ok(links.Snapshot());
        });
        group.MapPost("/links/{id}/reconnect", async (
            HttpContext context,
            string id,
            LinkSupervisor links,
            IRunnerLinkAudit audit,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            var result = await links.ReconnectAsync(id, actor!, ct);
            if (result is not null) await audit.ActionAsync(id, "reconnect", actor!, ct);
            return result is null
                ? Results.Json(new { error = "runner-link-not-found" }, statusCode: 404)
                : Results.Ok(result);
        });
        group.MapPost("/remote-hosts/{id}/reconnect", async (
            HttpContext context, string id, LinkSupervisor links, IRunnerLinkAudit audit,
            IConfiguration configuration, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            var result = await links.ReconnectAsync(id, actor!, ct);
            if (result is not null) await audit.ActionAsync(id, "reconnect", actor!, ct);
            return result is null
                ? Results.Json(new { error = "runner-link-not-found" }, statusCode: 404)
                : Results.Ok(result);
        });
        group.MapPost("/links/{id}/pause", async (
            HttpContext context, string id, LinkSupervisor links, IRunnerLinkAudit audit,
            IConfiguration configuration, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            var result = await links.PauseAsync(id, ct);
            if (result is not null) await audit.ActionAsync(id, "pause", actor!, ct);
            return result is null
                ? Results.Json(new { error = "runner-link-not-found" }, statusCode: 404)
                : Results.Ok(result);
        });
        group.MapPost("/links/{id}/resume", async (
            HttpContext context, string id, LinkSupervisor links, IRunnerLinkAudit audit,
            IConfiguration configuration, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            var result = await links.ResumeAsync(id, ct);
            if (result is not null) await audit.ActionAsync(id, "resume", actor!, ct);
            return result is null
                ? Results.Json(new { error = "runner-link-not-found" }, statusCode: 404)
                : Results.Ok(result);
        });
        group.MapPost("/remote-hosts/provider-auth", async (
            HttpContext context,
            ProviderAuthProvisioningRequest request,
            IProviderAuthProvisioner provisioner,
            IProviderRenewalJournal renewal,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            var validation = ProviderAuthProvisioningPolicy.Validate(request);
            if (validation is not null)
                return Results.Json(new { error = "invalid-provider-auth-request", message = validation }, statusCode: 400);
            try
            {
                AgentStudio.TaskServer.Contracts.ProviderRenewalReceiptDto? operation = null;
                if (TaskServerPlaneProxy.IsConfigured(configuration)
                    && !string.IsNullOrWhiteSpace(request.IdempotencyKey))
                {
                    operation = await renewal.BeginAsync(request.RunnerId, "R8", actor!,
                        request.IdempotencyKey, ct);
                    await renewal.AdvanceAsync(operation.OperationId, "preflight", ct);
                    await renewal.AdvanceAsync(operation.OperationId, "awaiting-human", ct);
                    await renewal.AdvanceAsync(operation.OperationId, "staged", ct);
                }
                try
                {
                    var response = await provisioner.ProvisionAsync(request,
                        operation is null ? null : new ProviderAuthRenewalFence(
                            operation.OperationId, operation.ExpectedGeneration), ct);
                    if (operation is not null)
                    {
                        await renewal.AdvanceAsync(operation.OperationId, "installed", ct);
                        response = response with { OperationId = operation.OperationId };
                    }
                    return Results.Ok(response);
                }
                catch
                {
                    if (operation is not null)
                        await renewal.AdvanceAsync(operation.OperationId, "recovery-required", CancellationToken.None);
                    throw;
                }
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    new { error = "invalid-provider-auth-request", message = ex.Message },
                    statusCode: 400);
            }
            catch (ProviderAuthProvisioningException ex)
            {
                return Results.Json(
                    new { error = "provider-auth-provisioning-failed", message = ex.Message },
                    statusCode: 502);
            }
            catch (Exception)
            {
                return Results.Json(new { error = "provider-auth-renewal-unavailable",
                    message = "The durable provider renewal could not complete; inspect the operation receipt before retrying." },
                    statusCode: 503);
            }
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapGet("/remote-hosts/provider-auth-renewals/{operationId}", async (
            HttpContext context, string operationId, string? sshTarget,
            IProviderAuthProvisioner provisioner, IProviderRenewalJournal renewal,
            IConfiguration configuration, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            var receipt = await renewal.GetAsync(operationId, ct);
            if (receipt is null) return Results.NotFound();
            if (receipt.Method == "R8" && receipt.Step is ("installed" or "recovery-required"))
            {
                if (string.IsNullOrWhiteSpace(sshTarget)) return Results.Ok(receipt);
                try
                {
                    var hostResult = await provisioner.FinalizePendingAsync(sshTarget, operationId, ct);
                    if (hostResult is "recovery-required" or "rollback-restored")
                        return Results.Ok(await renewal.AdvanceAsync(operationId, "recovery-required", ct));
                    if (hostResult is not ("verified" or "started")) return Results.Ok(receipt);
                }
                catch (Exception)
                {
                    return Results.Ok(receipt);
                }
            }
            return Results.Ok(await renewal.TryVerifyAsync(receipt, ct));
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapPost("/remote-hosts/{id}/codex-sign-in", (
            HttpContext context,
            IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            return Results.Json(new { error = "codex-sign-in-moved",
                message = "Start Codex device login through the runner-polled device-logins route." },
                statusCode: StatusCodes.Status410Gone);
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapGet("/remote-hosts/{id}/codex-sign-in/{handle}", async (
            HttpContext context,
            string id,
            string handle,
            string? sshTarget,
            CodexSignInCoordinator coordinator,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            var status = await coordinator.GetAsync(id, handle, ct, sshTarget);
            return status is null
                ? Results.Json(
                    new { error = "codex-sign-in-session-not-found", message = "The Codex sign-in session was not found for this host." },
                    statusCode: 404)
                : Results.Ok(status);
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapPost("/remote-hosts/{id}/codex-sign-in/{handle}/cancel", async (
            HttpContext context, string id, string handle, CodexSignInCoordinator coordinator,
            IConfiguration configuration, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            var status = await coordinator.CancelAsync(id, handle, ct);
            return status is null ? Results.NotFound() : Results.Ok(status);
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapPost("/remote-hosts/{id}/claude-sign-in", async (
            HttpContext context,
            string id,
            ClaudeSignInRequest request,
            ClaudeSignInCoordinator coordinator,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out _)) return denied!;
            try
            {
                return Results.Ok(await coordinator.StartAsync(id, request, actor!, ct));
            }
            catch (ClaudeSignInException ex)
            {
                return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.StatusCode);
            }
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapGet("/remote-hosts/{id}/claude-sign-in/{handle}", async (
            HttpContext context,
            string id,
            string handle,
            string? sshTarget,
            ClaudeSignInCoordinator coordinator,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            var status = await coordinator.GetAsync(id, handle, ct, sshTarget);
            return status is null
                ? Results.Json(
                    new { error = "claude-sign-in-session-not-found", message = "The Claude sign-in session was not found for this host." },
                    statusCode: 404)
                : Results.Ok(status);
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapPost("/remote-hosts/{id}/claude-sign-in/{handle}/cancel", async (
            HttpContext context, string id, string handle, ClaudeSignInCoordinator coordinator,
            IConfiguration configuration, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out _, out _)) return denied!;
            var status = await coordinator.CancelAsync(id, handle, ct);
            return status is null ? Results.NotFound() : Results.Ok(status);
        }).RequireStudioRole(StudioRoles.Owner);
        group.MapPost("/commands", (HttpContext context, ManagementCommandRequest request, ManagementService service, IConfiguration configuration) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryAuthorize(context, configuration, out var denied, out var actor, out var role)) return denied!;
            try
            {
                return Results.Ok(service.Execute(
                    request, actor!, role!,
                    context.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? "",
                    context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal));
            }
            catch (ManagementException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode); }
        });
    }

    private static bool TryAuthorize(
        HttpContext context, IConfiguration configuration, out IResult? denied,
        out string? actor, out string? role)
    {
        actor = null;
        role = null;
        if (SecurityProfiles.ActiveProfile(configuration) == SecurityProfiles.Networked)
        {
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal principal)
            {
                denied = Results.Json(
                    new
                    {
                        error = "authentication-required",
                        message = "Sign in with an owner or operator account to manage the Task Server.",
                        loginUrl = "/api/auth/login"
                    },
                    statusCode: StatusCodes.Status401Unauthorized);
                return false;
            }
            actor = principal.User.Id;
            role = principal.User.Role;
            if (role is not (StudioRoles.Owner or StudioRoles.Operator))
            {
                denied = Results.Json(
                    new
                    {
                        error = "management-role-required",
                        message = "Owner or operator role is required for Task Server management."
                    },
                    statusCode: StatusCodes.Status403Forbidden);
                return false;
            }
            denied = null;
            return true;
        }

        var headerClientId = context.Request.Headers["X-Client-Id"].FirstOrDefault();
        var attributedClientId = context.Items["ClientId"]?.ToString();
        var remoteAddress = context.Connection.RemoteIpAddress;
        // TestServer has no network peer and therefore reports no remote
        // address. Kestrel requests must carry an actual loopback address.
        var loopback = remoteAddress is null || System.Net.IPAddress.IsLoopback(remoteAddress);
        if (!loopback
            || !string.Equals(headerClientId, DefaultClientIdentity.Id, StringComparison.Ordinal)
            || !string.Equals(attributedClientId, DefaultClientIdentity.Id, StringComparison.Ordinal))
        {
            denied = Results.Json(
                new
                {
                    error = "local-operator-required",
                    message = "Local Task Server management requires the loopback local-default operator."
                },
                statusCode: StatusCodes.Status401Unauthorized);
            return false;
        }

        actor = DefaultClientIdentity.Id;
        role = StudioRoles.Operator;
        denied = null;
        return true;
    }
}

internal static class RecoveryConsole
{
    /// <summary>
    /// The console is one constant page with an inline script and inline
    /// handlers, so it needs <c>'unsafe-inline'</c>. It may call only the
    /// Studio API; no other content can load into it (AGT-3230).
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; " +
        "img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

    public const string Html = """
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Task Server recovery</title><style>
:root{color-scheme:light dark;font:15px system-ui;--bg:#111827;--card:#1f2937;--fg:#f9fafb;--muted:#9ca3af;--accent:#60a5fa;--bad:#f87171}*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg)}main{padding:2rem;width:100%}header,section{background:var(--card);border:1px solid #374151;border-radius:12px;padding:1rem;margin-bottom:1rem}h1,h2{margin:.2rem 0 1rem}small,.muted{color:var(--muted)}.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(240px,1fr));gap:1rem}dl{display:grid;grid-template-columns:auto 1fr;gap:.5rem}dd{margin:0;text-align:right;overflow-wrap:anywhere}button,input{font:inherit;padding:.65rem;border-radius:7px;border:1px solid #4b5563}button{background:var(--accent);color:#071526;font-weight:700;cursor:pointer}button.danger{background:var(--bad)}button:disabled{opacity:.5}input{background:transparent;color:inherit}.actions{display:flex;flex-wrap:wrap;gap:.5rem}.error{color:var(--bad)}pre{white-space:pre-wrap;overflow-wrap:anywhere} @media(prefers-color-scheme:light){:root{--bg:#f3f4f6;--card:#fff;--fg:#111827;--muted:#4b5563}}
</style></head><body><main><header><h1>Task Server bootstrap and recovery</h1><p class="muted">This console uses the authenticated management API. The operating system service manager owns process start and restart.</p></header>
<section id="auth"><h2>Owner session</h2><div class="actions"><input id="user" placeholder="Username"><input id="password" type="password" placeholder="Password"><button onclick="login()">Login</button><button onclick="bootstrap()">Create first owner</button></div><p id="authResult" class="muted"></p></section>
<section><div class="actions"><button onclick="load()">Refresh authoritative state</button><button onclick="diagnostics()">Recovery diagnostics</button></div><p id="error" class="error"></p></section>
<div class="grid"><section><h2>Health</h2><dl id="health"></dl></section><section><h2>Store</h2><dl id="store"></dl></section><section><h2>Credentials and Runners</h2><div class="actions"><input id="runnerName" placeholder="New Runner name"><button onclick="run('runner-enrollment-create',false,{runnerName:runnerName.value})">Preview enrollment</button></div><div id="runners"></div></section><section><h2>Backup and migration</h2><div id="backup"></div></section></div>
<section><h2>Audited commands</h2><p class="muted">Every button previews first. Confirming requires a second click and a fresh idempotency key.</p><div class="actions" id="actions"></div><pre id="result"></pre></section>
</main><script>
let csrf='';const commands=['backup-create','restore-verify','backup-retention','backup-upload','archive-sweep','orphan-sweep','fixture-sweep','maintenance-enter','maintenance-read-only','maintenance-exit','shutdown-prepare'];
const headers=()=>({'Content-Type':'application/json','X-Client-Id':'local-default',...(csrf?{'X-CSRF-Token':csrf}:{})});
async function call(path,options={}){const r=await fetch(path,{credentials:'same-origin',...options,headers:{...headers(),...(options.headers||{})}});const body=await r.json().catch(()=>({}));if(!r.ok)throw new Error(body.message||body.error||r.statusText);return body}
async function login(){return authenticate('/api/auth/login')}async function bootstrap(){return authenticate('/api/auth/bootstrap')}
async function authenticate(path){try{const body=await call(path,{method:'POST',body:JSON.stringify({username:user.value,password:password.value,displayName:user.value})});csrf=body.csrfToken||body.csrf||'';authResult.textContent='Authenticated. Refreshing management state.';await load()}catch(e){authResult.textContent=e.message}}
function esc(v){return String(v??'-').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]))}
function js(v){return JSON.stringify(String(v)).replace(/[<>&']/g,c=>'\\u'+c.charCodeAt(0).toString(16).padStart(4,'0'))}
function rows(obj,keys){return keys.map(k=>`<dt>${esc(k)}</dt><dd>${esc(obj?.[k])}</dd>`).join('')}
function runnerRow(x){const id=js(x.id);return `<p><b>${esc(x.displayName)}</b><br><small>${esc(x.state)}, last used ${esc(x.lastUsedAt||'never')}, active ${esc(x.activeSlots)}</small><br><button onclick='run("runner-drain",false,{runnerId:${id}})'>Preview drain</button> <button onclick='run("runner-retire",false,{runnerId:${id}})'>Preview retire</button> <button onclick='run("runner-credential-rotate",false,{runnerId:${id}})'>Preview credential rotation</button> <button class="danger" onclick='run("runner-revoke",false,{runnerId:${id}})'>Preview revoke</button></p>`}
async function load(){try{error.textContent='';const s=await call('/api/v1/management/status');health.innerHTML=rows({...s.server,...s.health},['id','url','version','protocolMinimum','protocolMaximum','uptimeSeconds','state','ready']);store.innerHTML=rows(s.store,['sizeBytes','projectCount','taskCount','archivedTaskCount','artifactCount','identityCount'])+`<p>Statistics: ${esc(s.statistics.state)}, refreshed: ${esc(s.statistics.refreshedAt||'pending')}</p>`;runners.innerHTML=(s.runners||[]).map(runnerRow).join('')||'<p>No enrolled Runners.</p>';backup.innerHTML=`<p>Maintenance: <b>${esc(s.maintenance.mode)}</b></p><p>Backups: <b>${esc(s.backups.items.length)}</b>, failure: ${esc(s.backups.lastFailure||'none')}</p><p>Migrations: <b>${esc(s.migrations.length)}</b></p><p>Users: <a href="${esc(s.security.usersUrl)}">${esc(s.security.usersUrl)}</a><br>Runner credentials: <a href="${esc(s.security.runnerCredentialsUrl)}">${esc(s.security.runnerCredentialsUrl)}</a></p>`}catch(e){error.textContent=e.message}}
async function diagnostics(){try{result.textContent=JSON.stringify(await call('/api/v1/management/diagnostics'),null,2)}catch(e){error.textContent=e.message}}
async function run(kind,apply=false,extra={}){try{const key=crypto.randomUUID();const body={kind,dryRun:!apply,confirmation:apply?kind:null,idempotencyKey:key,...extra};const r=await call('/api/v1/management/commands',{method:'POST',headers:{'Idempotency-Key':key},body:JSON.stringify(body)});result.textContent=JSON.stringify(r,null,2);if(!apply){const b=document.createElement('button');b.className='danger';b.textContent=`Confirm ${kind}`;b.onclick=()=>{b.remove();run(kind,true,extra)};actions.appendChild(b)}else await load()}catch(e){error.textContent=e.message}}
commands.forEach(kind=>{const b=document.createElement('button');b.textContent=`Preview ${kind}`;b.onclick=()=>run(kind);actions.appendChild(b)});load();
</script></body></html>
""";
}
