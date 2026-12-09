using AgentStudio.Clients;
using AgentStudio.Operator;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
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
    private readonly TaskScannerService _scanner;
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

    public PersonaSweepCoordinator(PersonaActivationStore activations, PersonaSchedulingService scheduling,
        WorkspaceRegistry workspaces, ProjectRegistry projects, WorkspaceQuotaService quotas,
        OperatorDecisionLog decisions, AccessSecurityStore security, ClientIdentityStore clients,
        TaskScannerService scanner, IModelSelectionService selection,
        WorkspaceSettingsService workspaceSettings, StudioBackupService backups,
        ControlPlaneAuditMonitor audit, WeeklyIssueStore issues,
        IConfiguration configuration, IHttpClientFactory httpClients, V1ReviewExecutorRegistry executionHosts,
        ILogger<PersonaSweepCoordinator> logger, FleetDiagnosisGrounds? fleetGrounds = null)
    {
        _activations = activations;
        _scheduling = scheduling;
        _workspaces = workspaces;
        _projects = projects;
        _quotas = quotas;
        _decisions = decisions;
        _security = security;
        _clients = clients;
        _scanner = scanner;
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
        var events = _decisions.Read(0, 10_000, _ => true).Events;
        IReadOnlyList<PersonaTrigger>? wardenFacts = null;
        var tasks = _scanner.GetResidentIdentityFacts();
        var hosts = _clients.ListPublished().Where(host => host.Kind == ClientIdentityKind.Service
            && host.RunnerAvailableSlots is > 0 && host.DrainRequestedAt is null
            && host.LastSeenAt is { } seen && now - seen < TimeSpan.FromMinutes(2)).ToArray();
        var executionHosts = hosts.Length == 0 ? [] :
            await CodexExecutionModelCatalogue.ReadHostsAsync(_configuration, _httpClients, _executionHosts, ct) ?? [];
        foreach (var workspace in _workspaces.List())
        {
            var projects = _projects.List().Where(p => p.WorkspaceId == workspace.Id && !p.Archived).ToArray();
            var activations = _activations.Instances(workspace.Id).Where(a => a.Steering is null
                && (a.Place?.Kind != PersonaPlaces.Project || projects.Any(p => p.Id == a.Place.Id))).ToArray();
            if (activations.Length == 0) continue;
            var quota = _quotas.Snapshot(workspace.Id);
            var personaQuotaStatus = WorkspaceQuotaPolicy.Status(
                new QuotaLimits(quota.Limits?.ModelTokensPerWeek,
                    quota.Limits?.ComputeCoreHoursPerWeek, null, quota.Limits?.WeeklyBudgetUsd,
                    quota.Limits?.IncludeCacheReads ?? true), quota.Usage);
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
                var rows = events.Where(e => e.Time >= now.AddHours(-24)
                    && (e.Project is null || projectNames.Contains(e.Project)))
                    .Select(e => new PersonaTrigger(e.Time, e.Type, e.Id)).ToList();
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
                            o.Severity is "Critical" ? 90 : 0)));
                }
                if ((a.RoleId ?? a.Descriptor.Id) == "improvement-scout")
                    rows.AddRange(observations.Where(o => projectNames.Contains(o.Project)
                        && (o.Severity is "High" or "Critical"))
                        .Select(o => new PersonaTrigger(o.ObservedAtUtc, "watcher.material-case",
                            AgentStudio.Watcher.WatcherFingerprint.Compute(o))));
                if (_manualRuns.TryGetValue(key, out var manual)) rows.Add(manual);
                return (IReadOnlyList<PersonaTrigger>)rows;
            }, StringComparer.Ordinal);
            var zoneId = _workspaceSettings.Get(workspace.Id).UsageTimeZone;
            TimeZoneInfo zone;
            try { zone = string.IsNullOrWhiteSpace(zoneId) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
            catch (TimeZoneNotFoundException) { zone = TimeZoneInfo.Utc; }
            result.AddRange(_scheduling.Sweep(workspace.Id, now, quota.Limits?.ModelTokensPerWeek,
                activations, triggers, activation =>
                {
                    var fleet = FleetOperatorPolicy.Is(activation);
                    var scoped = projects.Where(p => PersonaGroundsPolicy.AllowsProject(activation, p.Id, p.DisplayName)).ToArray();
                    var scopedHosts = hosts.Where(h => scoped.Length == 0 || h.RunnerProjectPreflights.Count == 0
                        || scoped.Any(p => h.RunnerProjectPreflights.Any(f => f.ProjectId == p.Id && f.Status == "ready")))
                        .ToArray();
                    var project = scoped.FirstOrDefault()?.DisplayName;
                    ClientIdentity[] EligibleHosts(SelectionRoute? selected) => selected?.Model is { } model
                        ? scopedHosts.Where(h => executionHosts.Any(host => host.RunnerId == h.Id
                            && CanRunOccurrence(host, model, now))).ToArray()
                        : [];
                    bool RouteReady(SelectionRoute? selected, ClientIdentity[] acceptedHosts)
                        => selected is not null && (scopedHosts.Length == 0 || acceptedHosts.Length > 0);
                    var route = SelectOccurrenceRoute(_selection, activation, project);
                    var eligible = EligibleHosts(route);
                    var readyTasks = tasks.Where(t => t.State == TaskStates.Ready && scoped.Any(p =>
                        p.DisplayName.Equals(t.ProjectName, StringComparison.OrdinalIgnoreCase))).ToArray();
                    bool Serves(ClientIdentity host, TaskInfo task) => host.RunnerProjectPreflights.Count == 0
                        || scoped.Any(p => p.DisplayName.Equals(task.ProjectName, StringComparison.OrdinalIgnoreCase)
                            && host.RunnerProjectPreflights.Any(f => f.ProjectId == p.Id && f.Status == "ready"));
                    var idle = eligible.Where(h => !readyTasks.Any(t => Serves(h, t))).Select(h => h.Id).ToArray();
                    var ready = fleet ? tasks.Any(t => t.State == TaskStates.Ready && !t.Fixture && projects.Any(p =>
                            WatchPathComparison.PathsEqual(p.StorageLocation, t.WatchPath)))
                        : idle.Length == 0 && eligible.Any(h => readyTasks.Any(t => Serves(h, t)));
                    var investigationRoute = fleet && now.DayOfWeek == DayOfWeek.Sunday
                        ? SelectOccurrenceRoute(_selection, activation, project, investigation: true)
                        : null;
                    var investigationHosts = fleet ? EligibleHosts(investigationRoute) : [];
                    return new PersonaAdmissionFacts(personaQuotaStatus, quota.MeterComplete, idle, ready,
                        (!fleet || !_security.OperatorKillRequested) && _security.HasLivePersonaGrant(workspace.Id, activation.InstanceId ?? activation.PersonaId),
                        RouteReady(route, eligible),
                        !fleet || RouteReady(investigationRoute, investigationHosts),
                        fleet ? investigationHosts.Select(h => h.Id).ToArray() : null);
                }, zone));
            foreach (var activation in activations)
                _manualRuns.TryRemove(workspace.Id + ":" + (activation.InstanceId ?? activation.PersonaId), out _);
        }
        return result;
    }

    internal static bool CanRunOccurrence(RunnerCapabilitySnapshotDto host, string model, DateTime now)
        => host.HostAdmission.AdmissionState == "open"
            && CodexExecutionModelCatalogue.AcceptsClaudeModel(host, model, now);

    internal static SelectionRoute? SelectOccurrenceRoute(
        IModelSelectionService selection, PersonaActivationV1 activation, string? project, bool investigation = false)
    {
        var fleet = FleetOperatorPolicy.Is(activation);
        var frontier = activation.Descriptor.Model.CapabilityClass == "frontier";
        var standard = ModelSelectionPolicy.DefaultPersona.Primary!;
        var result = selection.Select(new ModelSelectionCall(new SelectionRequest
        {
            Consumer = SelectionConsumers.Persona,
            Project = project,
            IsExplicitPin = fleet || frontier,
            Pins = fleet
                ? new SelectionPins(CliTypes.Claude, FleetOperatorPolicy.Model(investigation), "low")
                : new SelectionPins(CliTypes.Claude,
                    frontier ? ModelFamilyResolver.Resolve(ModelFamilies.ClaudeOpus) : standard.Model,
                    frontier ? activation.Descriptor.Model.Thinking : standard.Thinking),
        }, "persona-occurrence", HostAccepts: (cli, _) => cli == CliTypes.Claude, Preview: true)).Result;
        return result.ShouldLaunch && result.Route.CliType == CliTypes.Claude ? result.Route : null;
    }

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
                if (type.Length > 0) facts.Add(new PersonaTrigger(now, type, "backup:" + warning.Code, floor));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Persona warden backup fact read failed");
        }
        if (_audit.Integrity.State == ControlPlaneAuditIntegrityStates.Failed)
            facts.Add(new PersonaTrigger(now, "audit.chain-broken", "audit:chain-broken", 95));
        return facts;
    }
}
