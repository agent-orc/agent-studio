using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

internal sealed record DeskStepFact(string Label, string Value);
internal sealed record DeskPersonStep(string Kind, string Status, string Title, string Subject,
    string? Actor, bool CanAct, string? Instruction, OperatorEvidenceLink? Surface,
    string? Request, IReadOnlyList<DeskStepFact> Evidence, string Success, string Recheck);

/// <summary>Installation-configured subjects for a live card handoff. Outcomes are read from their owners.</summary>
internal sealed record DeskTeamMemberRequest(string Project, string Card, string TeamMemberId);
internal sealed record DeskCodingHostRequest(string HostId, string Provider,
    string? Project = null, string? Card = null, string? RunnerId = null, string? ProviderSignInPath = null);

internal sealed class DecisionDeskPersonSteps(IConfiguration configuration, AccessSecurityStore security,
    TeamMemberActivationStore teamMembers, WorkspaceRegistry workspaces, V1ReviewExecutorRegistry executors,
    IHttpClientFactory clients, TimeProvider clock, ILogger<DecisionDeskPersonSteps> logger)
{
    internal const string ApprovalsPath = "/api/auth/iam/operator-approvals";
    private const string Management = "/api/v1/management";
    private const string HostLedger = Management + "/remote-hosts/enrolments";
    private const string HostsPath = Management + "/remote-hosts";
    private const string RunnerLedger = "/api/auth/runners";
    private const string AccessSurface = "/workspace/settings/access";
    private const string HostRunbook = "https://github.com/agent-orc/agent-studio/blob/main/docs/operations/setup/linux-runner-host.md#host-enrolment-and-capacity-record";

    internal const string HostHandoffType = "host-onboarding.requested";
    internal bool UsesStandalone => TaskServerPlaneProxy.IsConfigured(configuration);

    private IEnumerable<DeskCodingHostRequest> CodingHosts()
        => (configuration.GetSection("DecisionDesk:CodingHosts").Get<DeskCodingHostRequest[]>() ?? [])
            .Where(host => host is { HostId.Length: > 0, Provider: "claude" or "codex" });

    public OperatorAttentionResponse StandaloneAttention(HttpContext context)
    {
        if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
            || !access.Allows(IamPermissions.WorkspaceOperate, PermissionTarget.WorkspaceWide))
            return new([], 0);

        var items = CodingHosts().DistinctBy(host => host.HostId).Select(host =>
            new OperatorAttentionItem(HostOccurrence(host.HostId), HostHandoffType, null, null, [],
                "Studio is tracking the configured steps for this coding host.", clock.GetUtcNow().UtcDateTime,
                [], [new("Execution Hosts", HostHref(host.HostId))], $"Onboard {host.HostId}")).ToArray();
        return new(items, items.Length);
    }

    public async Task<DeskPersonStep?> ReadStandaloneHost(HttpContext context, string occurrence, CancellationToken ct)
        => CodingHosts().FirstOrDefault(host => HostOccurrence(host.HostId) == occurrence) is { } host
            ? await Host(IsOwner(context), host, ct) : null;

    private static string HostOccurrence(string hostId) => $"{HostHandoffType}|{hostId}";
    private static string HostHref(string hostId) => "/workspace/settings/environment?host=" + Uri.EscapeDataString(hostId);

    public DeskPersonStep? Approval(HttpContext context, OperatorAttentionItem item)
    {
        if (item.Type != OperatorDecisionTypes.OperatorApprovalPending) return null;
        var approval = security.ListOperatorApprovals().FirstOrDefault(candidate =>
            item.Id == $"{OperatorDecisionTypes.OperatorApprovalPending}|{candidate.Id}");
        if (approval is null) return null;
        var state = OperatorApprovalPolicy.State(approval, clock.GetUtcNow().UtcDateTime);
        var subject = $"{approval.OperationId} · {approval.Id}";
        var link = new OperatorEvidenceLink("Open approval", $"{AccessSurface}?approval={Uri.EscapeDataString(approval.Id)}");
        if (state != OperatorApprovalStates.Pending)
            return Observed("approval", $"Approval {state}", subject, link, [], "Studio read the outcome of this exact approval.", ApprovalsPath);
        return new("approval", "required", "Decide the pending approval", subject, "Owner", IsOwner(context),
            "The Owner approves or rejects this request here in the Decision Desk. A request at level second factor also asks for a verification code or passkey.",
            null, null, [new("Requested at (UTC)", approval.RequestedAt.ToString("u"))],
            "Access records the decision on this approval. An approved request can resume through its original workflow.",
            $"Studio re-reads {ApprovalsPath} for this approval.");
    }

    public async Task<DeskPersonStep?> Card(HttpContext context, ProjectRecord project, string key, CancellationToken ct)
    {
        if (!SecurityProfiles.IsNetworked(configuration)) return null;
        var teamMember = (configuration.GetSection("DecisionDesk:TeamMemberActivations").Get<DeskTeamMemberRequest[]>() ?? [])
            .FirstOrDefault(request => Matches(request.Project, request.Card));
        if (teamMember is not null) return TeamMember(context, project, teamMember.TeamMemberId);

        var host = CodingHosts().FirstOrDefault(request => Matches(request.Project, request.Card));
        return host is null ? null : await Host(IsOwner(context), host, ct);

        bool Matches(string? handle, string? card) => string.Equals(handle, project.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(card, key, StringComparison.OrdinalIgnoreCase);
    }

    private DeskPersonStep? TeamMember(HttpContext context, ProjectRecord project, string id)
    {
        if (workspaces.Find(project.WorkspaceId) is not { } workspace
            || teamMembers.List(workspace.Id).TeamMembers.FirstOrDefault(entry => entry.Id == id) is not { } person)
            return null;
        var subject = $"{person.Title} ({person.Id}) · {workspace.DisplayName} ({workspace.Id})";
        var team = new OperatorEvidenceLink("Open Team", "/workspace/team");
        var read = $"/api/workspaces/{Uri.EscapeDataString(workspace.Id)}/team-members";
        if (person.Activation is { State: TeamMemberStates.Active or TeamMemberStates.Shadow } activation)
            return Observed("team-member-activation", $"Team member {activation.State}", subject, team, [],
                $"Studio read the team member state {activation.State} in Team.", read);
        if (person.Activation is { State: TeamMemberStates.Paused or TeamMemberStates.Retired } unavailable)
            return new("team-member-activation", "waiting", $"Team member {unavailable.State}", subject, null, false, null,
                team, null, [], "Team shows the current team member state.", $"Studio re-reads {read} for this team member.");

        return new("team-member-activation", "required", "Activate a team member", subject, "Owner", IsOwner(context),
            $"In Team for {workspace.DisplayName}, open Manage, select Roles, complete Owner verification by verification code or passkey, and select Activate in workspace beside {person.Title}.",
            team, null, [new("Catalogue revision", person.Revision)],
            "Team shows the new activation in its reported state.", $"Studio re-reads {read} for this team member.");
    }

    // Publication provides the audience and exact public subject. The ledger only corroborates the current step.
    internal async Task<DeskPersonStep?> ReadPublishedHostStep(string occurrence, string subject,
        IReadOnlyList<ProjectRecord> workspaceProjects, CancellationToken ct)
    {
        if (!SecurityProfiles.IsNetworked(configuration)) return null;
        var matches = CodingHosts().Where(host => HostOccurrence(host.HostId) == occurrence
            && subject == $"{host.HostId} · coding"
            && workspaceProjects.Any(project => project.Id == host.Project)).Take(2).ToArray();
        return matches.Length == 1 ? await Host(false, matches[0], ct) : null;
    }

    private async Task<DeskPersonStep> Host(bool isOwner, DeskCodingHostRequest request, CancellationToken ct)
    {
        var standalone = UsesStandalone;
        var hostId = request.HostId;
        var subject = $"{hostId} · coding";
        var hosts = new OperatorEvidenceLink("Open Execution Hosts", HostHref(hostId));
        using var client = standalone ? clients.CreateClient(TaskServerPlaneProxy.ClientName) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            if (client is null)
            {
                var runners = security.ListRunners().Where(runner => runner.RevokedAt is null
                    && runner.RetiredAt is null && (request.RunnerId is null ? runner.Name == hostId : runner.Id == request.RunnerId)
                    && runner.Credentials.Any(credential => credential.RevokedAt is null
                        && (credential.ExpiresAt is null || credential.ExpiresAt > clock.GetUtcNow().UtcDateTime)
                        && RunnerScopes.Minimum.All(scope => credential.Scopes.Contains(scope)))).Take(2).ToArray();
                if (runners.Length == 0)
                    return IssuePrincipal(isOwner, subject, request, standalone: false, null);
                if (runners.Length != 1)
                    return Waiting("host", subject, hosts, "Identify the configured coding runner in Access.", RunnerLedger);
                return Provider(request, runners[0].Id, isOwner, executors.ListCapabilitySnapshots(), hosts, null);
            }

            var runnerId = request.RunnerId ?? hostId;
            var principalId = $"runner:{runnerId}";
            var principals = await Read<List<PrincipalDto>>(Management + "/principals");
            var principal = principals.FirstOrDefault(principal => principal.PrincipalId == principalId
                && principal.RunnerId == runnerId && principal.Kind == TaskServerPrincipalKinds.Runner
                && principal.Role == HostRoles.Coding && principal.RevokedAt is null);
            if (principal is null)
                return IssuePrincipal(isOwner, subject, request, standalone: true, runnerId);
            if (principal.BoundHostId is { } boundHost && boundHost != hostId)
                return Waiting("host", subject, hosts, "The coding principal is bound to another host. Check the configured runner ID.",
                    Management + "/principals");
            var ledger = await Read<List<HostEnrolmentDto>>(HostLedger);
            var enrolment = ledger.FirstOrDefault(entry => entry.HostId == hostId);
            var bound = enrolment is { Status: HostEnrolmentStatuses.Enrolled }
                && enrolment.Roles.Any(role => role.Role == HostRoles.Coding && role.PrincipalId == runnerId);
            if (!bound)
            {
                if (ledger.Any(entry => entry.Status == HostEnrolmentStatuses.Enrolled && entry.HostId != hostId
                    && entry.Roles.Any(role => role.PrincipalId == runnerId)))
                    return Waiting("host", subject, hosts, "Resolve the existing runner binding in the Task Server ledger.", HostLedger);
                var generation = enrolment?.Generation ?? 0;
                var route = $"{HostsPath}/{Uri.EscapeDataString(hostId)}/enrolment";
                return new("host-enrollment", "required", "Enroll the coding host", subject, "Owner with Task Server management access",
                    false, $"Verify a second factor in your Task Server Owner session, then submit the prepared host enrolment record with expectedGeneration {generation} to the Task Server.",
                    new("Open the Linux runner enrolment runbook", HostRunbook), $"PUT {route}",
                    [new("Coding runner binding", runnerId), new("Current generation", generation.ToString(System.Globalization.CultureInfo.InvariantCulture))],
                    "The ledger shows this host and coding principal at the next generation.", $"Studio re-reads {HostLedger}.");
            }

            return Provider(request, runnerId, isOwner, await Read<List<RunnerCapabilitySnapshotDto>>(HostsPath),
                hosts, enrolment!.Generation, standalone: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Decision Desk could not read configured host status ({FailureType}).", ex.GetType().Name);
            return Waiting("host", subject, hosts, "Studio is waiting for the configured Task Server to return host status.",
                "Task Server principal, enrolment and host capability records");
        }

        async Task<T> Read<T>(string path) where T : class
            => await client!.GetFromJsonAsync<T>(path, deadline.Token)
                ?? throw new JsonException("Task Server returned no status.");
    }

    private DeskPersonStep IssuePrincipal(bool isOwner, string subject, DeskCodingHostRequest request, bool standalone, string? runnerId)
    {
        var hostId = request.HostId;
        if (standalone)
        {
            var id = $"runner:{runnerId}";
            var instruction = runnerId == hostId
                ? $"In First-run checklist, open Execution host, enter {hostId}, select Coding, and use your passkey or verification code to issue a one-time join token for the protected installer."
                : $"In your Task Server Owner session, verify a second factor and create a coding runner enrolment with the runner, principal and host IDs shown.";
            return new("runner-principal", "required", "Issue a coding runner principal", subject, "Task Server Owner",
                false, instruction, runnerId == hostId
                    ? new("Open First-run checklist", "/workspace/settings/first-run") : new("Open the Linux runner enrolment runbook", HostRunbook),
                runnerId == hostId ? null : $"POST {Management}/enrolments",
                [new("Runner ID", runnerId!), new("Principal ID", id), new("Host ID", hostId)],
                "The installer exchanges the one-time token and Task Server lists the coding principal.",
                $"Studio re-reads {Management}/principals.");
        }

        var pending = security.ListEnrollments().Any(entry => entry.Name == hostId && entry.UsedAt is null
            && entry.ExpiresAt > clock.GetUtcNow().UtcDateTime && RunnerScopes.Minimum.All(scope => entry.Scopes.Contains(scope)));
        return new("runner-principal", "required", "Issue a coding runner principal", subject, "Owner", isOwner,
            pending
                ? $"Complete the existing one-time enrollment for {hostId} through the protected host receiver."
                : $"In Access, open Runners, choose New enrollment code for {hostId}, select Coding and review, grant project {request.Project}, and complete enrollment through the protected host receiver.",
            new("Open Access", AccessSurface), null, [new("Runner name", hostId), new("Project", request.Project!)],
            "Access lists a dedicated runner ID for this host after the exchange.", $"Studio re-reads {RunnerLedger}.");
    }

    private static DeskPersonStep Provider(DeskCodingHostRequest request, string runnerId, bool isOwner,
        IReadOnlyList<RunnerCapabilitySnapshotDto> snapshots, OperatorEvidenceLink hosts, long? generation,
        bool standalone = false)
    {
        var provider = request.Provider == "claude" ? "Claude" : "Codex";
        var subject = $"{request.HostId} · coding · {provider}";
        var key = CapabilityProtocol.ProviderAuthentication(request.Provider);
        var link = hosts with { Href = hosts.Href + "&capability=" + Uri.EscapeDataString(key) };
        var snapshot = snapshots.FirstOrDefault(row => row.HostId == request.HostId && row.RunnerId == runnerId
            && row.Status == "active" && row.Capabilities.Any(capability => capability.Key == CapabilityProtocol.CodingExecutor));
        var auth = snapshot?.Capabilities.FirstOrDefault(capability => capability.Key == key && capability.IsFresh);
        var evidence = new List<DeskStepFact> { new("Runner ID", runnerId) };
        if (generation is { } current)
            evidence.Add(new("Observed enrollment generation", current.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var renewal = auth is { HealthOutcome: "credential_invalid" }
            or { HealthOutcome: null, Signal: "signed-out", ConsecutiveFailures: >= 2 }
            or { AdvertisedStatus: "ready", Signal: "credentials-expiring", HealthState: "healthy" };
        if (renewal)
        {
            var runnerPolled = request.ProviderSignInPath == "runner-polled" || standalone && request.Provider == "claude";
            var instruction = runnerPolled
                ? $"In First-run checklist, open Provider login on an execution host, select Sign in for {provider} on {request.HostId}, and finish the provider's browser flow."
                : $"On {request.HostId} in Execution Hosts, select Sign in {provider} and finish the provider's browser flow.";
            return new("provider-sign-in", "required", $"Sign in {provider}", subject, "Owner with access to the provider account",
                isOwner, instruction, runnerPolled ? new("Open First-run checklist", "/workspace/settings/first-run") : link,
                null, evidence, "The coding runner reports fresh, healthy authentication backed by a successful provider request.",
                $"Studio re-reads the {provider} capability for this runner on {request.HostId}.");
        }
        if (auth is { HealthOutcome: "healthy", HealthState: "healthy", LastRealSuccessAt: { } at, AdvertisedStatus: "ready" })
            return Observed("provider-sign-in", "Provider sign-in observed", subject, link,
                [.. evidence, new("Last successful provider request (UTC)", at.ToString("u"))],
                $"The coding runner at {request.HostId} reported healthy {provider} authentication.", HostsPath);
        return Waiting("host", subject, link, snapshot is null
            ? "The operator can continue host and slot preparation. Studio is waiting for the enrolled runner's heartbeat."
            : $"The operator can continue host preparation. Studio is waiting for a fresh {provider} authentication result.", HostsPath, evidence);
    }

    private bool IsOwner(HttpContext context)
    {
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
            || context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null
            || context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess { Subject.Kind: not IamPrincipalKind.User })
            return false;
        try { security.RequireTeamMemberOwner(human); return true; }
        catch (SecurityOperationException ex) when (ex.Status == StatusCodes.Status403Forbidden) { return false; }
    }

    private static DeskPersonStep Waiting(string kind, string subject, OperatorEvidenceLink link, string instruction,
        string read, IReadOnlyList<DeskStepFact>? evidence = null)
        => new(kind, "waiting", "Waiting for host status", subject, null, false, instruction, link, null,
            evidence ?? [], "Studio has current status for the configured runner and host.", $"Studio re-reads {read}.");

    private static DeskPersonStep Observed(string kind, string title, string subject, OperatorEvidenceLink link,
        IReadOnlyList<DeskStepFact> evidence, string success, string read)
        => new(kind, "observed", title, subject, null, false, null, link, null, evidence, success, $"Studio re-reads {read}.");
}
