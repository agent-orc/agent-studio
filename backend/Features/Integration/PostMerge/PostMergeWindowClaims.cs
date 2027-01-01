using System.Net.Http.Json;
using AgentStudio.Clients;
using AgentStudio.Shared;
using AgentStudio.Host;
using AgentStudio.Projects;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

internal static class PostMergeWindowClaims
{
    public static string? Instance(HttpContext context) => context.Request.Headers[PostMergeClaimProtocol.InstanceHeader].FirstOrDefault();

    private static string? RunnerId(HttpContext context)
        => RunnerProjectBinding.Runner(context)?.RunnerId
            ?? context.Request.Headers["X-Principal-Consumer-Id"].FirstOrDefault();

    public static async Task<RunnerCapabilitySnapshotDto?> HostAsync(HttpContext context)
    {
        if (RunnerId(context) is not { Length: > 0 } runnerId) return null;
        var services = context.RequestServices;
        var configuration = services.GetRequiredService<IConfiguration>();
        var hosts = TaskServerPlaneProxy.IsConfigured(configuration)
            ? await services.GetRequiredService<IHttpClientFactory>().CreateClient(TaskServerPlaneProxy.ClientName)
                .GetFromJsonAsync<RunnerCapabilitySnapshotDto[]>("/api/v1/management/remote-hosts", context.RequestAborted) ?? []
            : services.GetRequiredService<V1ReviewExecutorRegistry>().ListCapabilitySnapshots();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        return hosts.FirstOrDefault(host => host.RunnerId == runnerId && host.Status == "active"
            && host.LastSeenAt > now.AddMinutes(-3) && (Instance(context) is not { } instance || host.InstanceId == instance));
    }

    /// <summary>
    /// AGT-5701: whether a drain of the calling runner was requested in Studio. The same identities
    /// decide as for a coding claim. An unsecured runner can be registered under a separate client ID.
    /// </summary>
    public static bool IsDrained(HttpContext context)
    {
        var services = context.RequestServices;
        var clientId = context.Items["ClientId"] as string ?? context.Request.Headers["X-Client-Id"].FirstOrDefault();
        return RunnerProjectBinding.Runner(context) is { } secured
                && !services.GetRequiredService<AccessSecurityStore>().RunnerAcceptsClaims(secured.RunnerId)
            || IsDrained(services, RunnerId(context)) || IsDrained(services, clientId);
    }

    private static bool IsDrained(IServiceProvider services, string? id)
        => !string.IsNullOrWhiteSpace(id) && services.GetRequiredService<ClientIdentityStore>().Find(id)
            is { DrainRequestedAt: not null } or { Kind: ClientIdentityKind.Retired };

    public static bool Enabled(RunnerCapabilitySnapshotDto host)
        => host.Capabilities.Any(capability => capability.Key == CapabilityProtocol.CodingExecutor && capability.Identity == "coding")
           && host.Capabilities.Any(capability => capability.Key == CapabilityProtocol.CodingPostMerge
               && capability.IsFresh && capability.AdvertisedStatus == "ready");

    /// <summary>
    /// AGT-4760: the test envelope the host's post-merge capability measured, or null for a runner
    /// that does not report it. AGT-4738: a refusal reason may follow the envelope after a separator.
    /// </summary>
    public static string? AdvertisedEnvelope(RunnerCapabilitySnapshotDto host)
        => host.Capabilities.FirstOrDefault(capability => capability.Key == CapabilityProtocol.CodingPostMerge)?.Detail
            is { } detail && detail.StartsWith(PostMergeEnvironmentFaultPolicy.CapabilityDetailPrefix, StringComparison.Ordinal)
                ? detail[PostMergeEnvironmentFaultPolicy.CapabilityDetailPrefix.Length..]
                    .Split(PostMergeEnvironmentFaultPolicy.CapabilityDetailSeparator, 2)[0] : null;

    /// <summary>
    /// AGT-4760: a host that cannot build the reference envelope only observes and places windows.
    /// Without a measurement its latest receipt in this project decides.
    /// </summary>
    public static bool MayExecute(RunnerCapabilitySnapshotDto host, PostMergeProjectState state)
        => MonolithTransitionAdapter.PostMergeHostMayExecute(AdvertisedEnvelope(host),
            state.Runs.LastOrDefault(run => run.ExecutionHost == host.HostId && run.Envelope is not null)?.Envelope?.CgroupKind);

    public static bool EnvelopeUnavailable(RunnerCapabilitySnapshotDto host)
        => host.Capabilities.Any(capability => capability.Key == CapabilityProtocol.CodingPostMerge
            && capability.AdvertisedStatus == "unavailable");

    public static IResult Refuse(HttpContext context, string reason, int status = StatusCodes.Status409Conflict)
    {
        // Response headers carry ASCII only, and a reason can name a host.
        context.Response.Headers[PostMergeClaimProtocol.RefusalHeader]
            = string.Concat(reason.Select(character => character is >= ' ' and <= '~' ? character : '?'));
        return Results.StatusCode(status);
    }

    public static IResult RefuseClaim(HttpContext context, string reason)
        => Refuse(context, reason, StatusCodes.Status204NoContent);

    public static string GrantRefusal(HttpContext context, PostMergeWindowGrant? grant, DateTimeOffset now)
    {
        if (grant is null) return "No current window grant.";
        if (grant.Lease.ExpiresAtUtc <= now) return "Window grant expired.";
        if (grant.RunnerId != RunnerId(context) || grant.InstanceId != Instance(context))
            return "Window grant belongs to another runner instance.";
        return "Window grant header is missing or stale.";
    }

    public static bool Allows(HttpContext context, ProjectRegistry registry, ProjectRecord project,
        RunnerCapabilitySnapshotDto? host = null)
        => RunnerProjectBinding.Allows(context, project.Id, registry)
           && (host?.ProjectPolicy is not { } policy || policy.AllowAllProjects || policy.AllowedProjectIds.Contains(project.Id));

    public static bool IsLocalManual(HttpContext context)
        => RunnerId(context) is null && Instance(context) is null
           && !SecurityProfiles.IsNetworked(context.RequestServices.GetRequiredService<IConfiguration>())
           && context.Request.Headers["X-Client-Id"].FirstOrDefault() == DefaultClientIdentity.Id;

    public static PostMergeProjectTarget? Target(ProjectRecord project, ProjectSettingsService settings)
    {
        var config = settings.Get(project.DisplayName);
        if (project.Archived || IntegrationTestModes.Resolve(config) != IntegrationTestModes.PostMerge
            || RemoteProjectRepositoryResolver.Resolve(project, config.IntegrationBranch) is not { } repository)
            return null;
        return new(project.Id, project.DisplayName, repository.RepositoryUrl, repository.DefaultBranch);
    }

    public static bool Owns(HttpContext context, PostMergeWindowGrant? grant, DateTimeOffset now)
        => grant is not null && grant.Lease.ExpiresAtUtc > now && grant.RunnerId == RunnerId(context)
           && grant.InstanceId == Instance(context)
           && grant.Lease.Id == context.Request.Headers[PostMergeClaimProtocol.GrantHeader].FirstOrDefault();

    public static async ValueTask<object?> SerializeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var services = context.RequestServices;
        var registry = services.GetRequiredService<ProjectRegistry>();
        var name = context.Request.RouteValues["project"] as string;
        var project = name is null ? null : registry.FindByIdOrDisplayName(name) ?? registry.FindByShortCode(name);
        if (project is null) return Results.NotFound();
        if (!Allows(context, registry, project)) return Results.NotFound();

        var store = services.GetRequiredService<PostMergeRunStore>();
        var guard = store.ClaimLock(project.Id);
        await guard.WaitAsync(context.RequestAborted);
        try { return await next(invocation); }
        finally { guard.Release(); }
    }

    public static ValueTask<object?> AuthorizeWriteAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
        => AuthorizeWriteAsync(invocation, next, requiresExecution: false);

    public static ValueTask<object?> AuthorizeExecutionAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
        => AuthorizeWriteAsync(invocation, next, requiresExecution: true);

    private static async ValueTask<object?> AuthorizeWriteAsync(EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next, bool requiresExecution)
    {
        var context = invocation.HttpContext;
        var services = context.RequestServices;
        var registry = services.GetRequiredService<ProjectRegistry>();
        var name = (string)context.Request.RouteValues["project"]!;
        var project = (registry.FindByIdOrDisplayName(name) ?? registry.FindByShortCode(name))!;
        var store = services.GetRequiredService<PostMergeRunStore>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var grant = store.ReadGrant(project.Id);
        if (Owns(context, grant, now))
        {
            if (requiresExecution && grant!.Lease.PlacementOnly
                && !SettlesActiveRun(context, store, project.Id, grant,
                    invocation.Arguments.OfType<PostMergeRunRecord>().FirstOrDefault()))
                return Refuse(context, "Window grant permits placement only.");
            context.Items[typeof(PostMergeWindowGrant)] = grant;
            return await next(invocation);
        }

        // Existing gate and trusted local manual commands have their own admission.
        // A coding daemon must use a window grant, including during a rolling upgrade.
        if (Instance(context) is not null) return Refuse(context, GrantRefusal(context, grant, now));
        if (IsLocalManual(context) && (grant is null || grant.Lease.ExpiresAtUtc <= now))
            return await next(invocation);
        if (store.Read(project.Id).GateSubjectId is { } subject
            && !invocation.Arguments.OfType<PostMergeRunRecord>().Any(run => run.Id != subject)
            && await HostAsync(context) is { } host && Allows(context, registry, project, host)
            && host.Capabilities.Any(cap => cap.Key == GateCapabilities.Executor && cap.IsFresh)
            && await services.GetRequiredService<IBatchGateSubjectAuthority>().GetAsync(subject, context.RequestAborted) is { } gate
            && gate.Attempts.Any(attempt => attempt.ExecutorId == host.RunnerId && attempt.HostId == host.HostId
                && !GateStates.IsTerminal(attempt.State)))
            return await next(invocation);
        return Results.Conflict();
    }

    /// <summary>AGT-5652: delivering the stored result of an interrupted run needs no execution capacity.</summary>
    private static bool SettlesActiveRun(HttpContext context, PostMergeRunStore store, string projectId,
        PostMergeWindowGrant grant, PostMergeRunRecord? receipt)
    {
        if (receipt is null || !long.TryParse(context.Request.Headers["X-Post-Merge-Fence"].FirstOrDefault(), out var fence))
            return false;
        var custody = store.ReadCustody(projectId);
        return MonolithTransitionAdapter.PostMergeCustodyMaySettleWithoutExecution(receipt, store.Read(projectId).ActiveRun,
            grant.HostId, context.Request.Headers["X-Post-Merge-Owner"].FirstOrDefault(), fence,
            custody?.RunId, custody?.Owner, custody?.Fence ?? 0);
    }

    public static async Task<IResult> ClaimAsync(ProjectRecord project, PostMergeProjectTarget target,
        PostMergeClaimRequest request, RunnerCapabilitySnapshotDto host, PostMergeRunStore store, TimeProvider clock,
        IBatchGateSubjectAuthority gates, HttpContext context, CancellationToken ct)
    {
        if (request.OccupiedSlots < 0 || request.RepositoryUrl != target.RepositoryUrl || request.Branch != target.Branch
            || request.ReadTip is not { Length: 40 } || !request.ReadTip.All(Uri.IsHexDigit)
            || request.LoadPerCore is { } load && (!double.IsFinite(load) || load < 0)
            || request.MaxLoadPerCore is { } limit && !PostMergeClaimProtocol.IsValidLoadLimit(limit))
            return RefuseClaim(context, "Claim does not match the discovered target or probe requirements.");

        var state = store.Read(project.Id);
        var now = clock.GetUtcNow();
        var active = state.ActiveRun;
        var custody = active is null ? null : store.ReadCustody(project.Id);
        var runsCheck = active?.ExecutionHost == host.HostId;
        var recovering = custody is not null && custody.Owner == request.RecoveryOwner && runsCheck;
        var previous = store.ReadGrant(project.Id);
        var live = previous is not null && previous.Lease.ExpiresAtUtc > now;
        var sameInstance = live && previous!.RunnerId == host.RunnerId && previous.InstanceId == host.InstanceId;
        // AGT-5701: before the host admission checks, so a drained runner always gives its dedicated request free.
        var drained = IsDrained(context);
        if (MonolithTransitionAdapter.PostMergeDrainRefusesWindow(drained, runsCheck, sameInstance, recovering))
        {
            store.LeaveWindow(project.Id, host.RunnerId, host.HostId);
            return RefuseClaim(context, PostMergeClaimProtocol.RunnerDrained);
        }

        var occupied = Math.Max(request.OccupiedSlots, host.Telemetry?.ActiveSlots ?? 0);
        var slots = host.EffectiveMaxParallelism ?? host.RoleMaxParallelism ?? 1;
        if (EnvelopeUnavailable(host)) return RefuseClaim(context, PostMergeClaimProtocol.EnvelopeUnavailable);
        if (!Enabled(host) || host.HostAdmission.AdmissionState != "open")
            return RefuseClaim(context, "The coding instance is not open for post-merge work.");

        var mayExecute = MayExecute(host, state);
        // AGT-5583: a dedicated host that cannot execute must not keep the window from the others.
        var dedicated = request.Dedicated && mayExecute && !drained;
        var asked = store.ReadDedicatedRequest(project.Id);
        if (asked is not null && asked.RunnerId != host.RunnerId && IsDrained(context.RequestServices, asked.RunnerId))
        {
            store.LeaveWindow(project.Id, asked.RunnerId, asked.HostId);
            asked = null;
        }
        if (dedicated || asked?.RunnerId == host.RunnerId)
            store.WriteDedicatedRequest(project.Id, asked = dedicated ? new(host.RunnerId, host.HostId, now) : null);
        if (!dedicated && !recovering && asked is not null
            && MonolithTransitionAdapter.PostMergeLeftToDedicatedHost(asked.AskedAtUtc, now))
        {
            store.ObserveDedicatedWait(project.Id, asked.HostId);
            return RefuseClaim(context, PostMergeClaimProtocol.DedicatedHostWait(asked.HostId));
        }

        var maxLoad = request.MaxLoadPerCore ?? PostMergeClaimProtocol.MaxLoadPerCore;
        var codingHasCapacity = !request.PlacementOnly && mayExecute
            && !MonolithTransitionAdapter.PostMergeClaimGateHoldsWindow(host.Telemetry?.ClaimLoadGate, maxLoad)
            && MonolithTransitionAdapter.PostMergeHostHasCapacity(occupied, slots, request.LoadPerCore, maxLoad);
        var canObserveAndPlace = !codingHasCapacity
            && (request.PlacementOnly || recovering || (await gates.PostMergeHostsAsync(ct)).Gate);
        var mayObserveAndPlace = canObserveAndPlace && (!sameInstance || previous!.Lease.PlacementOnly);
        var replaceable = active is null || MonolithTransitionAdapter.PostMergeCustodyMayReplace(
            active.StartedAtUtc, active.Kind, custody?.ExpiresAtUtc, now);
        if (!MonolithTransitionAdapter.PostMergeMayClaimWindow(live, sameInstance, recovering, replaceable,
            codingHasCapacity, mayObserveAndPlace))
            return RefuseClaim(context, live && !sameInstance ? "Window grant belongs to another runner instance."
                : !replaceable && !recovering ? "An active run still holds window custody."
                : "No post-merge execution or placement capacity.");

        var lease = new PostMergeGrant(sameInstance ? previous!.Lease.Id : Guid.NewGuid().ToString("N"),
            now + PostMergeClaimProtocol.GrantDuration)
        {
            PlacementOnly = sameInstance ? previous!.Lease.PlacementOnly : !codingHasCapacity,
        };
        store.WriteGrant(project.Id, new(host.RunnerId, host.InstanceId, host.HostId, lease));
        return Results.Ok(lease);
    }
}
