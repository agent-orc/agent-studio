using AgentStudio.Clients;
using AgentStudio.Operator;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Management;
using AgentStudio.Magazine;
using AgentStudio.Runner;

namespace AgentStudio.Personas;

/// <summary>Collects existing facts for the Watcher's persona admission step.</summary>
public sealed class PersonaSweepCoordinator
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PersonaTrigger> _manualRuns = new();
    private readonly PersonaActivationStore _activations;
    private readonly PersonaSchedulingService _scheduling;
    private readonly WorkspaceRegistry _workspaces;
    private readonly ProjectRegistry _projects;
    private readonly WorkspaceQuotaService _quotas;
    private readonly OperatorDecisionLog _decisions;
    private readonly AccessSecurityStore _security;
    private readonly ClientIdentityStore _clients;
    private readonly WorkspaceSettingsService _workspaceSettings;
    private readonly StudioBackupService _backups;
    private readonly ControlPlaneAuditMonitor _audit;
    private readonly ILogger<PersonaSweepCoordinator> _logger;
    private readonly IModelSelectionService _selection;
    private readonly WeeklyIssueStore _issues;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpClients;
    private readonly V1ReviewExecutorRegistry _executionHosts;
    private readonly FleetDiagnosisGrounds? _fleetGrounds;
    private readonly PersonaGoals? _goals;
    private readonly DepartmentSources _departments;

    public PersonaSweepCoordinator(PersonaActivationStore activations, PersonaSchedulingService scheduling,
        WorkspaceRegistry workspaces, ProjectRegistry projects, WorkspaceQuotaService quotas,
        OperatorDecisionLog decisions, AccessSecurityStore security, ClientIdentityStore clients,
        IModelSelectionService selection,
        WorkspaceSettingsService workspaceSettings, StudioBackupService backups,
        ControlPlaneAuditMonitor audit, WeeklyIssueStore issues,
        IConfiguration configuration, IHttpClientFactory httpClients, V1ReviewExecutorRegistry executionHosts,
        ILogger<PersonaSweepCoordinator> logger, DepartmentSources departments,
        FleetDiagnosisGrounds? fleetGrounds = null, PersonaGoals? goals = null)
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
    }

    /// <summary>
    /// Run now: queues a <c>manual.run</c> trigger for the next sweep. The
    /// scheduler accepts it whatever the descriptor's triggers are and closes
    /// its window at the request time, so admission, budget and grants still
    /// decide whether the occurrence runs. Only active and shadow personas run.
    /// </summary>
    public bool RequestRun(string workspaceId, string personaId, DateTime now)
    {
        var activation = _activations.FindInstance(workspaceId, personaId);
        if (activation is not { State: PersonaStates.Active or PersonaStates.Shadow, Steering: null }) return false;
        _manualRuns[workspaceId + ":" + (activation.InstanceId ?? activation.PersonaId)] = new PersonaTrigger(now, PersonaSchedulingService.ManualRunTrigger,
            "run-now:" + Guid.NewGuid().ToString("N"));
        return true;
    }

    /// <summary>The queued run-now trigger the next sweep consumes, if any.</summary>
    public PersonaTrigger? PendingManualRun(string workspaceId, string personaId)
        => _activations.FindInstance(workspaceId, personaId) is { } activation &&
            _manualRuns.TryGetValue(workspaceId + ":" + (activation.InstanceId ?? activation.PersonaId), out var trigger)
            ? trigger : null;

    public async Task<IReadOnlyList<PersonaOccurrenceReceipt>> SweepAsync(DateTime now,
        IReadOnlyList<AgentStudio.Watcher.WatcherSignalObservation> observations, CancellationToken ct)
    {
        var result = new List<PersonaOccurrenceReceipt>();
        var events = _decisions.Read(0, int.MaxValue, e => e.Time >= now - _decisions.Retention).Events;
        IReadOnlyList<PersonaTrigger>? wardenFacts = null;
        var clients = _clients.ListPublished().Where(EligibleClient).ToDictionary(client => client.Id, StringComparer.Ordinal);
        var executionHosts = clients.Count == 0 ? [] : await CodexExecutionModelCatalogue.ReadHostsAsync(
            _configuration, _httpClients, _executionHosts, ct) ?? [];
        var hosts = executionHosts.Where(host =>
            clients.ContainsKey(host.RunnerId) && host.Status == "active" && host.LastSeenAt > now.AddMinutes(-3) &&
            host.HostAdmission.AdmissionState == "open").ToArray();
        foreach (var workspace in _workspaces.List())
        {
            var projects = _projects.List().Where(p => p.WorkspaceId == workspace.Id && !p.Archived).ToArray();
            var activations = _activations.Instances(workspace.Id).Where(a => a.Steering is null
                && (a.Place?.Kind != PersonaPlaces.Project || projects.Any(p => p.Id == a.Place.Id))).ToArray();
            if (activations.Length == 0) continue;
            if (_goals is not null && !_security.OperatorKillRequested)
            {
                foreach (var chief in activations.Where(a => a.RoleId == "chief-of-staff" &&
                    a.State == PersonaStates.Active && a.Operations.Contains("card.requeue", StringComparer.Ordinal) &&
                    _security.HasLivePersonaGrant(workspace.Id, a.InstanceId ?? a.PersonaId)))
                {
                    try { await _goals.OrderReadyAsync(chief, workspace.Id, ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "Chief of staff could not order Ready by goals in {Workspace}", workspace.Id);
                    }
                }
            }
            var triggers = activations.ToDictionary(a => a.InstanceId ?? a.PersonaId, a =>
            {
                var key = workspace.Id + ":" + (a.InstanceId ?? a.PersonaId);
                var projectNames = projects.Where(p => PersonaGroundsPolicy.AllowsProject(a, p.Id, p.DisplayName))
                    .SelectMany(p => new[] { p.Id, p.DisplayName }).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (FleetOperatorPolicy.Is(a))
                {
                    var fleet = (_fleetGrounds?.Read(workspace.Id, a, projects) ?? [])
                        .Select(source => new PersonaTrigger(source.ObservedAtUtc ?? now,
                            FleetOperatorPolicy.DiagnosisTrigger, source.Ref)).ToList();
                    if (_manualRuns.TryGetValue(key, out var fleetManual))
                        fleet.Add(fleetManual);
                    return (IReadOnlyList<PersonaTrigger>)fleet;
                }
                var rows = events.Where(e => e.Project is null || projectNames.Contains(e.Project))
                    .Select(e => new PersonaTrigger(e.Time, e.Type, e.Id, Project: e.Project)).ToList();
                if (a.Place is { Kind: PersonaPlaces.Project } place &&
                    projects.FirstOrDefault(project => project.Id == place.Id && projectNames.Contains(project.Id)) is { } placed)
                    rows.AddRange(_departments.Alarms(a, placed));
                if ((a.RoleId ?? a.Descriptor.Id) == "presenter")
                    rows.AddRange(_issues.List(workspace.Id).Where(i => i.PublishedAtUtc >= now.AddDays(-31))
                        .Select(i => new PersonaTrigger(i.PublishedAtUtc, "magazine.issue-published", i.Id)));
                // Warden fact probes identify the exact fact in personaFact; they
                // remain model-free and do not turn arbitrary card text into a trigger.
                if (a.Descriptor.Aspect == "operations")
                {
                    rows.AddRange(wardenFacts ??= WardenFacts(now));
                    rows.AddRange(observations.Where(o => projectNames.Contains(o.Project)
                        && o.Details.TryGetValue("personaFact", out _))
                        .Select(o => new PersonaTrigger(o.ObservedAtUtc,
                            o.Details["personaFact"], AgentStudio.Watcher.WatcherFingerprint.Compute(o),
                            o.Severity is "Critical" ? 90 : 0, o.Project, IsObservation: true)));
                }
                if ((a.RoleId ?? a.Descriptor.Id) == "improvement-scout")
                    rows.AddRange(observations.Where(o => projectNames.Contains(o.Project)
                        && (o.Severity is "High" or "Critical"))
                        .Select(o => new PersonaTrigger(o.ObservedAtUtc, "watcher.material-case",
                            AgentStudio.Watcher.WatcherFingerprint.Compute(o), Project: o.Project, IsObservation: true)));
                if (_manualRuns.TryGetValue(key, out var manual)) rows.Add(manual);
                return (IReadOnlyList<PersonaTrigger>)rows;
            }, StringComparer.Ordinal);
            result.AddRange(Schedule(workspace.Id, now, activations, projects, triggers, hosts, clients,
                client => client.RunnerAvailableSlots is > 0 && client.LastSeenAt > now.AddMinutes(-2),
                PersonaSchedulingService.WorkspaceZone(_workspaceSettings, workspace.Id)));
            foreach (var activation in activations)
                _manualRuns.TryRemove(workspace.Id + ":" + (activation.InstanceId ?? activation.PersonaId), out _);
        }
        return result;
    }

    internal bool AdmitWaiting(string workspaceId, RunnerCapabilitySnapshotDto host, DateTime now,
        PersonaLeaseClaimRequest request)
    {
        var client = _clients.FindPublished(host.RunnerId);
        if (client is null || !EligibleClient(client)) return false;
        var projects = _projects.List().Where(project => project.WorkspaceId == workspaceId && !project.Archived).ToArray();
        var activations = _activations.Instances(workspaceId).Where(activation => activation.Steering is null
            && (activation.Place?.Kind != PersonaPlaces.Project || projects.Any(project => project.Id == activation.Place.Id)))
            .ToArray();
        var triggers = activations.Where(activation => request.FleetDiagnosisSupported && FleetOperatorPolicy.Is(activation))
            .ToDictionary(activation => activation.InstanceId ?? activation.PersonaId,
                activation => (IReadOnlyList<PersonaTrigger>)(_fleetGrounds?.Read(workspaceId, activation, projects) ?? [])
                    .Select(source => new PersonaTrigger(source.ObservedAtUtc ?? now,
                        FleetOperatorPolicy.DiagnosisTrigger, source.Ref)).ToArray(), StringComparer.Ordinal);
        return Schedule(workspaceId, now, activations, projects, triggers, [host],
            new Dictionary<string, ClientIdentity> { [client.Id] = client }, _ => true,
            retryWaitingOnly: true, routedProviderSupported: request.RoutedProviderSupported)
            .Any(receipt => receipt.State == PersonaOccurrenceStates.Admitted);
    }

    private static bool EligibleClient(ClientIdentity client)
        => client.Kind == ClientIdentityKind.Service && client.DrainRequestedAt is null;

    private IReadOnlyList<PersonaOccurrenceReceipt> Schedule(string workspaceId, DateTime now,
        IReadOnlyList<PersonaActivationV1> activations, IReadOnlyList<ProjectRecord> projects,
        IReadOnlyDictionary<string, IReadOnlyList<PersonaTrigger>> triggers,
        IReadOnlyList<RunnerCapabilitySnapshotDto> hosts, IReadOnlyDictionary<string, ClientIdentity> clients,
        Func<ClientIdentity, bool> slotAvailable, TimeZoneInfo? zone = null,
        bool retryWaitingOnly = false, bool routedProviderSupported = true)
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
                var scoped = projects.Where(project => PersonaGroundsPolicy.AllowsProject(
                    activation, project.Id, project.DisplayName)).ToArray();
                var scopedHosts = hosts.Where(host =>
                {
                    var preflights = clients[host.RunnerId].RunnerProjectPreflights;
                    return scoped.Length == 0 || preflights.Count == 0
                        || scoped.Any(project => preflights.Any(fact => fact.ProjectId == project.Id && fact.Status == "ready"));
                }).ToArray();
                var idleHosts = scopedHosts.Where(host => slotAvailable(clients[host.RunnerId])).ToArray();
                bool Accepts(RunnerCapabilitySnapshotDto host, string cli, string? model)
                    => CodexExecutionModelCatalogue.AcceptsPersonaModel(host, cli, model, now, routedProviderSupported);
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
                return new PersonaAdmissionFacts(status, quota.MeterComplete, idle,
                    (!fleet || !_security.OperatorKillRequested) &&
                        _security.HasLivePersonaGrant(workspaceId, activation.InstanceId ?? activation.PersonaId),
                    modelReady, !fleet || now.DayOfWeek == DayOfWeek.Sunday && modelReady);
            }, zone, retryWaitingOnly);
    }

    internal static ModelSelectionDecision SelectOccurrenceRoute(
        IModelSelectionService selection, PersonaActivationV1 activation, string? project,
        Func<string, string?, bool> accepts)
        => selection.Select(new ModelSelectionCall(new SelectionRequest
        {
            Consumer = SelectionConsumers.Persona,
            Project = project,
            Pins = new SelectionPins(null, null, activation.Descriptor.Model.Thinking),
        }, "persona-occurrence", HostAccepts: accepts, Preview: true,
            PersonaCategory: activation.Settings.Attributes?.ModelCategory ?? activation.Descriptor.Model.CapabilityClass));

    private IReadOnlyList<PersonaTrigger> WardenFacts(DateTime now)
    {
        var facts = new List<PersonaTrigger>();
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
                if (type.Length > 0) facts.Add(new PersonaTrigger(now, type, "backup:" + warning.Code, floor, IsObservation: true));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Persona warden backup fact read failed");
        }
        if (_audit.Integrity.State == ControlPlaneAuditIntegrityStates.Failed)
            facts.Add(new PersonaTrigger(now, "audit.chain-broken", "audit:chain-broken", 95, IsObservation: true));
        return facts;
    }
}
