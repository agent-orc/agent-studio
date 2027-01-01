using AgentStudio.Clients;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Shared;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Management;
using AgentStudio.Magazine;

namespace AgentStudio.TeamMembers;

/// <summary>Collects existing facts for the Watcher's team member admission step.</summary>
public sealed class TeamMemberSweepCoordinator
{
    private readonly System.Threading.Channels.Channel<bool> _runRequested =
        System.Threading.Channels.Channel.CreateBounded<bool>(new System.Threading.Channels.BoundedChannelOptions(1)
        { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite });
    private readonly TeamMemberActivationStore _activations;
    private readonly TeamMemberSchedulingService _scheduling;
    private readonly WorkspaceRegistry _workspaces;
    private readonly ProjectRegistry _projects;
    private readonly WorkspaceQuotaService _quotas;
    private readonly OperatorDecisionLog _decisions;
    private readonly AccessSecurityStore _security;
    private readonly ClientIdentityStore _clients;
    private readonly WorkspaceSettingsService _workspaceSettings;
    private readonly StudioBackupService _backups;
    private readonly ControlPlaneAuditMonitor _audit;
    private readonly ILogger<TeamMemberSweepCoordinator> _logger;
    private readonly IModelSelectionService _selection;
    private readonly WeeklyIssueStore _issues;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpClients;
    private readonly V1ReviewExecutorRegistry _executionHosts;
    private readonly FleetDiagnosisGrounds? _fleetGrounds;
    private readonly TeamMemberGoals? _goals;
    private readonly DepartmentSources _departments;
    private readonly TeamMemberCardPlanning? _planning;
    private readonly QuotaStewardRounds? _steward;
    private readonly TeamGrantReview? _grants;
    private readonly ToolUseDigestStore? _toolUseDigests;

    public TeamMemberSweepCoordinator(TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling,
        WorkspaceRegistry workspaces, ProjectRegistry projects, WorkspaceQuotaService quotas,
        OperatorDecisionLog decisions, AccessSecurityStore security, ClientIdentityStore clients,
        IModelSelectionService selection,
        WorkspaceSettingsService workspaceSettings, StudioBackupService backups,
        ControlPlaneAuditMonitor audit, WeeklyIssueStore issues,
        IConfiguration configuration, IHttpClientFactory httpClients, V1ReviewExecutorRegistry executionHosts,
        ILogger<TeamMemberSweepCoordinator> logger, DepartmentSources departments,
        FleetDiagnosisGrounds? fleetGrounds = null, TeamMemberGoals? goals = null, TeamMemberCardPlanning? planning = null,
        QuotaStewardRounds? steward = null, TeamGrantReview? grants = null, ToolUseDigestStore? toolUseDigests = null)
    {
        _activations = activations;
        _scheduling = scheduling;
        _workspaces = workspaces;
        _projects = projects;
        _quotas = quotas;
        _decisions = decisions;
        _security = security;
        _clients = clients;
        _selection = selection;
        _workspaceSettings = workspaceSettings;
        _backups = backups;
        _audit = audit;
        _issues = issues;
        _configuration = configuration;
        _httpClients = httpClients;
        _executionHosts = executionHosts;
        _logger = logger;
        _fleetGrounds = fleetGrounds;
        _goals = goals;
        _departments = departments;
        _planning = planning;
        _steward = steward;
        _grants = grants;
        _toolUseDigests = toolUseDigests;
    }

    /// <summary>
    /// Run now: stores a <c>manual.run</c> request and wakes <see cref="TeamMemberRunNowWorker"/>, or
    /// names why this member cannot run and stores nothing. The scheduler accepts the request whatever
    /// the descriptor's triggers are and closes its window at the request time, so admission, budget and
    /// grants still decide whether the occurrence runs. A repeated request joins the one still waiting to be planned.
    /// </summary>
    internal TeamMemberRunRequest RequestRun(string workspaceId, string teamMemberId, DateTime now)
    {
        if (RunRefusal(workspaceId, teamMemberId, now) is { } reason) return new(reason, null);
        var activation = _activations.FindInstance(workspaceId, teamMemberId)!;
        var request = _scheduling.RequestRun(workspaceId, activation.InstanceId ?? activation.TeamMemberId, now);
        _runRequested.Writer.TryWrite(true);
        return new(null, request);
    }

    /// <summary>Signals that at least one run request was stored since the last read.</summary>
    internal System.Threading.Channels.ChannelReader<bool> RunRequested => _runRequested.Reader;

    /// <summary>The reason why Run now is refused for this member at the moment, or null.</summary>
    internal string? RunRefusal(string workspaceId, string teamMemberId, DateTime now)
    {
        var activation = _activations.FindInstance(workspaceId, teamMemberId);
        var sessions = activation is null
            ? _activations.List(workspaceId).TeamMembers.FirstOrDefault(role => role.Id == teamMemberId)?.Descriptor.Budget.SessionsPerWeek
            : activation.Allowance.SessionsPerWeek;
        if (sessions == 0) return TeamMemberRunReasons.RoleWithoutSessions;
        if (activation is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow, Steering: null }
            || activation.Place is { Kind: TeamMemberPlaces.Project } place && !_projects.List().Any(project =>
                project.Id == place.Id && project.WorkspaceId == workspaceId && !project.Archived))
            return TeamMemberRunReasons.MemberNotRunning;
        if (!GrantLive(workspaceId, activation)) return TeamMemberRunReasons.GrantNotLive;
        var allowance = _scheduling.Budget(workspaceId, now, _quotas.Snapshot(workspaceId).Limits?.ModelTokensPerWeek,
            _activations.Instances(workspaceId)).TeamMembers[activation.InstanceId ?? activation.TeamMemberId];
        return allowance.UsedSessions >= allowance.AllowanceSessions ? TeamMemberRunReasons.AllowanceExhausted : null;
    }

    private bool GrantLive(string workspaceId, TeamMemberActivationV1 activation)
        => (!FleetOperatorPolicy.Is(activation) || !_security.OperatorKillRequested) && activation.Hiring is not { Onboarded: false } &&
            _security.HasLiveTeamMemberGrant(workspaceId, activation.InstanceId ?? activation.TeamMemberId);

    public async Task<IReadOnlyList<TeamMemberOccurrenceReceipt>> SweepAsync(DateTime now,
        IReadOnlyList<AgentStudio.Watcher.WatcherSignalObservation> observations, CancellationToken ct,
        string? onlyWorkspace = null)
    {
        var result = new List<TeamMemberOccurrenceReceipt>();
        var events = _decisions.Read(0, int.MaxValue, e => e.Time >= now - _decisions.Retention).Events;
        IReadOnlyList<TeamMemberTrigger>? wardenFacts = null;
        var outliers = ReadToolUseAlarms(now);
        var (hosts, clients) = await OpenHostsAsync(now, ct);
        foreach (var workspace in _workspaces.List().Where(entry => onlyWorkspace is null || entry.Id == onlyWorkspace))
        {
            // Before admission, so a run recorded since the last sweep keeps its member's grant live.
            try { _grants?.Run(workspace.Id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
            { _logger.LogWarning(ex, "Team grants could not be reviewed in {Workspace}", workspace.Id); }
            var projects = _projects.List().Where(p => p.WorkspaceId == workspace.Id && !p.Archived).ToArray();
            // The Organisation department wakes on its own monthly rhythm without a model (AGT-4965).
            var activations = _activations.Instances(workspace.Id).Where(a => a.Steering is null && !OrganisationDepartment.Is(a)
                && (a.Place?.Kind != TeamMemberPlaces.Project || projects.Any(p => p.Id == a.Place.Id))).ToArray();
            if (activations.Length == 0 && !_scheduling.HasRunRequests(workspace.Id)) continue;
            if (_goals is not null && !_security.OperatorKillRequested)
            {
                foreach (var chief in activations.Where(a => a.RoleId == "chief-of-staff" &&
                    a.State == TeamMemberStates.Active && a.Operations.Contains("card.requeue", StringComparer.Ordinal) &&
                    _security.HasLiveTeamMemberGrant(workspace.Id, a.InstanceId ?? a.TeamMemberId)))
                {
                    try { await _goals.OrderReadyAsync(chief, workspace.Id, ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "Chief of staff could not order Ready by goals in {Workspace}", workspace.Id);
                    }
                }
            }
            var planningReceipts = _scheduling.Receipts(workspace.Id).Where(receipt => receipt.TriggerRefs
                .Any(reference => reference.StartsWith("card.plan:", StringComparison.Ordinal))).ToArray();
            var triggers = activations.ToDictionary(a => a.InstanceId ?? a.TeamMemberId, a =>
            {
                var projectNames = projects.Where(p => TeamMemberGroundsPolicy.AllowsProject(a, p.Id, p.DisplayName))
                    .SelectMany(p => new[] { p.Id, p.DisplayName }).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (FleetOperatorPolicy.Is(a))
                {
                    return (IReadOnlyList<TeamMemberTrigger>)(_fleetGrounds?.Read(workspace.Id, a, projects) ?? [])
                        .Select(source => new TeamMemberTrigger(source.ObservedAtUtc ?? now,
                            FleetOperatorPolicy.DiagnosisTrigger, source.Ref)).ToArray();
                }
                var rows = events.Where(e => e.Project is null || projectNames.Contains(e.Project))
                    .Select(e => new TeamMemberTrigger(e.Time, e.Type, e.Id, Project: e.Project)).ToList();
                if (a.Descriptor.Triggers.Contains(ToolUseOutlierPolicy.EventType) &&
                    TeamMemberOccurrenceService.HoldsToolUseRead(a))
                    rows.AddRange(ToolUseAlarms(outliers, TeamMemberOccurrenceService.EvidenceProjects(projects, a)));
                if (a.Place is { Kind: TeamMemberPlaces.Project } place &&
                    projects.FirstOrDefault(project => project.Id == place.Id && projectNames.Contains(project.Id)) is { } placed)
                    rows.AddRange(_departments.Alarms(a, placed));
                if (PerformanceEngineerRole.Is(a))
                {
                    // The events cover app deploys, which leave the pages of Studio as they are.
                    rows.RemoveAll(row => a.Descriptor.Alarms?.Contains(row.Type, StringComparer.Ordinal) == true);
                    if (_departments.PageDeploy(a, projects.Where(p => projectNames.Contains(p.Id)).ToArray(), now) is { } deploy)
                        rows.Add(deploy);
                }
                if ((a.RoleId ?? a.Descriptor.Id) == "presenter")
                    rows.AddRange(_issues.List(workspace.Id).Where(i => i.PublishedAtUtc >= now.AddDays(-31))
                        .Select(i => new TeamMemberTrigger(i.PublishedAtUtc, "magazine.issue-published", i.Id)));
                // Warden fact probes identify the exact fact in teamMemberFact; they
                // remain model-free and do not turn arbitrary card text into a trigger.
                if (a.Descriptor.Aspect == "operations")
                {
                    rows.AddRange(wardenFacts ??= WardenFacts(now));
                    rows.AddRange(observations.Where(o => projectNames.Contains(o.Project)
                        && o.Details.TryGetValue("teamMemberFact", out _))
                        .Select(o => new TeamMemberTrigger(o.ObservedAtUtc,
                            o.Details["teamMemberFact"], AgentStudio.Watcher.WatcherFingerprint.Compute(o),
                            o.Severity is "Critical" ? 90 : 0, o.Project, IsObservation: true)));
                }
                if ((a.RoleId ?? a.Descriptor.Id) == "improvement-scout")
                    rows.AddRange(observations.Where(o => projectNames.Contains(o.Project)
                        && (o.Severity is "High" or "Critical"))
                        .Select(o => new TeamMemberTrigger(o.ObservedAtUtc, "watcher.material-case",
                            AgentStudio.Watcher.WatcherFingerprint.Compute(o), Project: o.Project, IsObservation: true)));
                if (!planningReceipts.Any(receipt => a.OwnsRecord(receipt.TeamMemberId, receipt.InstanceId))
                    && _planning?.InitialTrigger(a, now) is { } initial) rows.Add(initial);
                // AGT-5247: a team distribution round waiting for the Quota steward runs it once.
                if (_steward?.Trigger(a) is { } round && !_scheduling.Receipts(workspace.Id).Any(receipt =>
                        a.OwnsRecord(receipt.TeamMemberId, receipt.InstanceId) && receipt.TriggerRefs.Contains(round.Ref, StringComparer.Ordinal)))
                    rows.Add(round);
                if (_goals is not null)
                    rows.AddRange(_goals.GoalTriggers(a, projects.Where(p => projectNames.Contains(p.Id)).ToArray(),
                        now, TeamMemberSchedulingService.WorkspaceZone(_workspaceSettings, workspace.Id)));
                return (IReadOnlyList<TeamMemberTrigger>)rows;
            }, StringComparer.Ordinal);
            result.AddRange(Schedule(workspace.Id, now, activations, projects, triggers, hosts, clients,
                client => HasFreeSlot(client, now),
                TeamMemberSchedulingService.WorkspaceZone(_workspaceSettings, workspace.Id),
                formerLeadSessions: _goals?.FormerLeadSessions(workspace.Id, _scheduling.Receipts(workspace.Id),
                    id => _activations.FindByRecordKey(workspace.Id, id))));
        }
        return result;
    }

    /// <summary>
    /// AGT-5544: plans the sessions of the morning round in one workspace and ends the ones whose start time
    /// has passed. It touches no other session, so the round keeps its time while the Watcher is off or busy.
    /// </summary>
    internal async Task SweepRoundsAsync(string workspaceId, DateTime now,
        IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> triggers, CancellationToken ct)
    {
        var (hosts, clients) = await OpenHostsAsync(now, ct);
        var projects = _projects.List().Where(project => project.WorkspaceId == workspaceId && !project.Archived).ToArray();
        var activations = _activations.Instances(workspaceId)
            .Where(activation => triggers.ContainsKey(activation.InstanceId ?? activation.TeamMemberId)).ToArray();
        Schedule(workspaceId, now, activations, projects, triggers, hosts, clients, client => HasFreeSlot(client, now), roundsOnly: true);
    }

    private IReadOnlyList<ToolUseOutlierEvent> ReadToolUseAlarms(DateTime now)
    {
        if (_toolUseDigests is null || MonolithTransitionAdapter.ToolUseRecordingOnly(_toolUseDigests.DeployedAt, now))
            return [];
        try
        {
            return _toolUseDigests.Outliers(TeamMemberSchedulingService.WeekStart(now), now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "Tool-use alarms could not be read. The next sweep will retry.");
            return [];
        }
    }

    internal static IEnumerable<TeamMemberTrigger> ToolUseAlarms(IReadOnlyList<ToolUseOutlierEvent> events,
        IReadOnlyList<ProjectRecord> allowed)
    {
        foreach (var row in events.Where(e => !e.Calibration).DistinctBy(e => e.Ref))
        {
            var project = allowed.FirstOrDefault(p => WatchPathComparison.PathsEqual(p.StorageLocation, row.Project));
            if (project is not null)
                yield return new(row.At, row.Type, row.Ref, Project: project.Id);
        }
    }

    private static bool HasFreeSlot(ClientIdentity client, DateTime now)
        => client.RunnerAvailableSlots is > 0 && client.LastSeenAt > now.AddMinutes(-2);

    private async Task<(IReadOnlyList<RunnerCapabilitySnapshotDto> Hosts, IReadOnlyDictionary<string, ClientIdentity> Clients)>
        OpenHostsAsync(DateTime now, CancellationToken ct)
    {
        var clients = _clients.ListPublished().Where(EligibleClient).ToDictionary(client => client.Id, StringComparer.Ordinal);
        var hosts = clients.Count == 0 ? [] : await CodexExecutionModelCatalogue.ReadHostsAsync(
            _configuration, _httpClients, _executionHosts, ct) ?? [];
        return (hosts.Where(host =>
            clients.ContainsKey(host.RunnerId) && host.Status == "active" && host.LastSeenAt > now.AddMinutes(-3) &&
            host.HostAdmission.AdmissionState == "open").ToArray(), clients);
    }

    internal bool AdmitWaiting(string workspaceId, RunnerCapabilitySnapshotDto host, DateTime now,
        TeamMemberLeaseClaimRequest request)
    {
        var client = _clients.FindPublished(host.RunnerId);
        if (client is null || !EligibleClient(client)) return false;
        var projects = _projects.List().Where(project => project.WorkspaceId == workspaceId && !project.Archived).ToArray();
        var activations = _activations.Instances(workspaceId).Where(activation => activation.Steering is null
            && !OrganisationDepartment.Is(activation)
            && (activation.Place?.Kind != TeamMemberPlaces.Project || projects.Any(project => project.Id == activation.Place.Id)))
            .ToArray();
        var triggers = activations.Where(activation => request.FleetDiagnosisSupported && FleetOperatorPolicy.Is(activation))
            .ToDictionary(activation => activation.InstanceId ?? activation.TeamMemberId,
                activation => (IReadOnlyList<TeamMemberTrigger>)(_fleetGrounds?.Read(workspaceId, activation, projects) ?? [])
                    .Select(source => new TeamMemberTrigger(source.ObservedAtUtc ?? now,
                        FleetOperatorPolicy.DiagnosisTrigger, source.Ref)).ToArray(), StringComparer.Ordinal);
        return Schedule(workspaceId, now, activations, projects, triggers, [host],
            new Dictionary<string, ClientIdentity> { [client.Id] = client }, _ => true,
            retryWaitingOnly: true, routedProviderSupported: request.RoutedProviderSupported, cardPlanningSupported: request.CardPlanningSupported)
            .Any(receipt => receipt.State == TeamMemberOccurrenceStates.Admitted);
    }

    private static bool EligibleClient(ClientIdentity client)
        => client.Kind == ClientIdentityKind.Service && client.DrainRequestedAt is null;

    private IReadOnlyList<TeamMemberOccurrenceReceipt> Schedule(string workspaceId, DateTime now,
        IReadOnlyList<TeamMemberActivationV1> activations, IReadOnlyList<ProjectRecord> projects,
        IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> triggers,
        IReadOnlyList<RunnerCapabilitySnapshotDto> hosts, IReadOnlyDictionary<string, ClientIdentity> clients,
        Func<ClientIdentity, bool> slotAvailable, TimeZoneInfo? zone = null,
        bool retryWaitingOnly = false, bool routedProviderSupported = true, bool cardPlanningSupported = true,
        IReadOnlySet<string>? formerLeadSessions = null, bool roundsOnly = false)
    {
        var quota = _quotas.Snapshot(workspaceId);
        var status = WorkspaceQuotaPolicy.Status(
            new QuotaLimits(quota.Limits?.ModelTokensPerWeek,
                quota.Limits?.ComputeCoreHoursPerWeek, null, quota.Limits?.WeeklyBudgetUsd,
                quota.Limits?.IncludeCacheReads ?? true), quota.Usage);
        return _scheduling.Sweep(workspaceId, now, quota.Limits?.ModelTokensPerWeek,
            activations, triggers, activation =>
            {
                var fleet = FleetOperatorPolicy.Is(activation);
                var scoped = projects.Where(project => TeamMemberGroundsPolicy.AllowsProject(
                    activation, project.Id, project.DisplayName)).ToArray();
                var planning = _planning?.HasPlanningRight(activation) == true;
                var scopedHosts = hosts.Where(host =>
                {
                    if (planning && (!cardPlanningSupported || !CodexExecutionModelCatalogue.SupportsCardPlanning(host, now))) return false;
                    var preflights = clients[host.RunnerId].RunnerProjectPreflights;
                    return scoped.Length == 0 || preflights.Count == 0
                        || scoped.Any(project => preflights.Any(fact => fact.ProjectId == project.Id && fact.Status == "ready"));
                }).ToArray();
                var idleHosts = scopedHosts.Where(host => slotAvailable(clients[host.RunnerId])).ToArray();
                bool Accepts(RunnerCapabilitySnapshotDto host, string cli, string? model)
                    => CodexExecutionModelCatalogue.AcceptsTeamMemberModel(host, cli, model, now, routedProviderSupported);
                ModelSelectionDecision Select(IReadOnlyList<RunnerCapabilitySnapshotDto> candidates)
                    => SelectOccurrenceRoute(_selection, activation, scoped.FirstOrDefault()?.DisplayName,
                        (cli, model) => candidates.Any(host => Accepts(host, cli, model)));
                var route = Select(idleHosts).Result;
                var idle = route.ShouldLaunch
                    ? idleHosts.Where(host => Accepts(host, route.Route.CliType, route.Route.Model))
                        .Select(host => host.RunnerId).ToArray()
                    : [];
                var modelReady = scopedHosts.Length == 0 || route.ShouldLaunch
                    || idleHosts.Length < scopedHosts.Length && Select(scopedHosts).Result.ShouldLaunch;
                return new TeamMemberAdmissionFacts(status, quota.MeterComplete, idle,
                    GrantLive(workspaceId, activation),
                    modelReady, !fleet || now.DayOfWeek == DayOfWeek.Sunday && modelReady);
            }, zone, retryWaitingOnly, formerLeadSessions, roundsOnly);
    }

    internal static ModelSelectionDecision SelectOccurrenceRoute(
        IModelSelectionService selection, TeamMemberActivationV1 activation, string? project,
        Func<string, string?, bool> accepts)
        => selection.Select(new ModelSelectionCall(new SelectionRequest
        {
            Consumer = SelectionConsumers.TeamMember,
            Project = project,
            Pins = activation.BenchmarkSettings is { } bench
                ? new SelectionPins(bench.Cli, bench.Model, bench.Level, SelectionPinMode.Hard)
                : activation.Hiring is { } hire
                ? new SelectionPins("codex", hire.Model, hire.Level, SelectionPinMode.Hard)
                : new SelectionPins(null, null, activation.Descriptor.Model.Thinking),
        }, "team-member-occurrence", HostAccepts: accepts, Preview: true,
            TeamMemberCategory: activation.Settings.Attributes?.ModelCategory ?? activation.Descriptor.Model.CapabilityClass));

    private IReadOnlyList<TeamMemberTrigger> WardenFacts(DateTime now)
    {
        var facts = new List<TeamMemberTrigger>();
        try
        {
            var overview = _backups.Overview();
            foreach (var warning in overview.Warnings)
            {
                var (type, floor) = warning.Code switch
                {
                    "backup-disabled" or "backup-not-configured" or "backup-key-missing" => ("backup.missed", 95),
                    "backup-missing" or "backup-stale" => ("backup.missed", 90),
                    "backup-failed" => ("backup.failed", 90),
                    "verification-failed" or "verification-overdue" => ("restore-test.due", 85),
                    _ => ("", 0),
                };
                if (type.Length > 0) facts.Add(new TeamMemberTrigger(now, type, "backup:" + warning.Code, floor, IsObservation: true));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Team member warden backup fact read failed");
        }
        if (_audit.Integrity.State == ControlPlaneAuditIntegrityStates.Failed)
            facts.Add(new TeamMemberTrigger(now, "audit.chain-broken", "audit:chain-broken", 95, IsObservation: true));
        return facts;
    }
}
