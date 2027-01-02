using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

/// <summary>
/// Owns the installation catalogue, sparse overrides and project-local preferences. Reads
/// resolve inherited settings. Writers publish the complete installation in one replacement.
/// </summary>
public partial class ProjectSettingsService
{
    private readonly LocalStateRoot.Location _localState = LocalStateRoot.Current;
    private readonly ILogger<ProjectSettingsService> _logger;
    private readonly IConfiguration _config;
    private readonly IAtomicJsonFileWriter _fileWriter;
    private readonly object _lock = new();
    private Dictionary<string, ProjectSettings> _cache = new(StringComparer.OrdinalIgnoreCase);
    private long _version;
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public ProjectSettingsService(
        ILogger<ProjectSettingsService> logger,
        IConfiguration config,
        IAtomicJsonFileWriter? fileWriter = null,
        ProjectRegistry? projects = null,
        WorkspaceSettingsService? workspaces = null,
        CliQuotaWaitPolicyService? quota = null,
        IHttpContextAccessor? http = null,
        TimeProvider? clock = null)
    {
        _logger = logger;
        _config = config;
        _projects = projects;
        _workspaces = workspaces;
        _quota = quota;
        _http = http;
        _clock = clock ?? TimeProvider.System;
        _fileWriter = fileWriter ?? new AtomicJsonFileWriter();
    }

    /// <summary>
    /// Monotonic version of the in-memory settings cache: the first load and
    /// every persisted mutation advance it. The board read (AGT-2703) folds it
    /// into its ETag because settings reach the response along two paths the
    /// task index cannot see - lane sort strategies decide the order of every
    /// lane, and the per-project pipeline and benchmark settings decide what
    /// the live-status and better-candidate projections say. Without this
    /// counter a strategy change could stay invisible behind a 304.
    /// </summary>
    public long Version
    {
        get { EnsureLoaded(); lock (_lock) return _version; }
    }

    public ProjectSettings Get(string projectName)
    {
        EnsureLoaded();
        var workspace = WorkspaceFor(projectName);
        lock (_lock) return EffectiveLocked(ResolveAliasLocked(projectName), workspace);
    }

    public Dictionary<string, ProjectSettings> GetAll()
    {
        EnsureLoaded();
        var projects = ProjectNames();
        var workspaces = projects.ToDictionary(name => name, WorkspaceFor, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            return _cache.Keys.Union(projects, StringComparer.OrdinalIgnoreCase).ToDictionary(
                key => key, key => EffectiveLocked(key, workspaces.GetValueOrDefault(key)),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>One-time conversion of old global-default step pins to inheritance.</summary>
    public AgentStudio.Cli.ModelSelectionMigration MigrateModelSelectionSteps(
        IReadOnlyDictionary<string, AgentStudio.Cli.CliModelRouteProfile> oldProfiles)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var inherited = 0;
            var explicitCount = 0;
            var touched = 0;
            foreach (var (project, settings) in _cache.ToArray())
            {
                var changed = false;
                var selection = settings.ModelSelectionOverrides is null
                    ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, ModelSelectionOverride>(settings.ModelSelectionOverrides, StringComparer.OrdinalIgnoreCase);
                Dictionary<string, PipelineStepSetting>? MigrateMap(Dictionary<string, PipelineStepSetting>? source, string pipelineType)
                {
                    if (source is null) return null;
                    var copy = new Dictionary<string, PipelineStepSetting>(source, StringComparer.OrdinalIgnoreCase);
                    foreach (var (stepId, setting) in source)
                    {
                        if (string.IsNullOrWhiteSpace(setting.Model)) continue;
                        var cli = setting.CliType ?? (setting.Model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) ? "codex" : "claude");
                        if (oldProfiles.TryGetValue(cli, out var profile)
                            && string.Equals(setting.Model, profile.PrimaryModel, StringComparison.OrdinalIgnoreCase))
                        {
                            copy[stepId] = setting with
                            {
                                Model = null,
                                CliType = string.Equals(setting.CliType, profile.CliType, StringComparison.OrdinalIgnoreCase)
                                    ? null : setting.CliType,
                                ThinkingLevel = string.Equals(setting.ThinkingLevel, profile.PrimaryThinkingLevel,
                                    StringComparison.OrdinalIgnoreCase) ? null : setting.ThinkingLevel,
                            };
                            inherited++;
                            changed = true;
                        }
                        else
                        {
                            explicitCount++;
                            var consumer = ModelConsumerForStep(stepId);
                            var parent = selection.GetValueOrDefault(consumer) ?? new ModelSelectionOverride();
                            var byType = parent.ByPipelineType is null
                                ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, ModelSelectionOverride>(parent.ByPipelineType, StringComparer.OrdinalIgnoreCase);
                            var typeEntry = byType.GetValueOrDefault(pipelineType) ?? new ModelSelectionOverride();
                            var byStep = typeEntry.ByStep is null
                                ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, ModelSelectionOverride>(typeEntry.ByStep, StringComparer.OrdinalIgnoreCase);
                            byStep[stepId] = new ModelSelectionOverride
                            {
                                Primary = new AgentStudio.TaskServer.Contracts.SelectionRoute(cli, setting.Model, setting.ThinkingLevel),
                                PinMode = setting.PinMode,
                            };
                            byType[pipelineType] = typeEntry with { ByStep = byStep };
                            selection[consumer] = parent with { ByPipelineType = byType };
                            changed = true;
                        }
                    }
                    return copy;
                }
                var flat = MigrateMap(settings.PipelineSteps, PipelineTypes.Task);
                var byType = settings.PipelineStepsByType?.ToDictionary(
                    pair => pair.Key, pair => MigrateMap(pair.Value, pair.Key)!, StringComparer.OrdinalIgnoreCase);
                if (!changed) continue;
                _cache[project] = settings with { PipelineSteps = flat, PipelineStepsByType = byType,
                    ModelSelectionOverrides = selection.Count == 0 ? null : selection };
                touched++;
            }
            if (touched > 0) Persist();
            return new AgentStudio.Cli.ModelSelectionMigration(inherited, explicitCount, _cache.Count, true);
        }
    }

    internal static bool HasModelSelectionOverride(ProjectSettings? settings, string pipelineType, string stepId)
    {
        if (settings?.ModelSelectionOverrides?.GetValueOrDefault(ModelConsumerForStep(stepId)) is not { } consumer)
            return false;
        static bool Configured(ModelSelectionOverride? value) => value is not null &&
            (value.Primary is not null || value.Fallbacks is not null || value.PinMode == "hard");
        var byType = consumer.ByPipelineType?.GetValueOrDefault(PipelineTypes.Normalize(pipelineType));
        var byStep = byType?.ByStep?.GetValueOrDefault(stepId);
        return Configured(consumer) || Configured(byType) || Configured(byStep);
    }

    private static string ModelConsumerForStep(string stepId) =>
        stepId.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase) ? "review-aspect"
        : stepId.Contains("deep-review", StringComparison.OrdinalIgnoreCase) ? "review-deep"
        : stepId.Contains("grade", StringComparison.OrdinalIgnoreCase) ? "review-grade"
        : stepId.Contains("conflict", StringComparison.OrdinalIgnoreCase) ? "merge-resolver"
        : "one-shot";

    public ProjectSettings SetModelSelectionOverride(string projectName, string consumer,
        ModelSelectionOverride? value, string? pipelineType = null)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var stored) ? stored : new ProjectSettings();
            var map = current.ModelSelectionOverrides is null
                ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ModelSelectionOverride>(current.ModelSelectionOverrides, StringComparer.OrdinalIgnoreCase);
            if (pipelineType is null)
            {
                if (value is null) map.Remove(consumer); else map[consumer] = value;
            }
            else
            {
                var parent = map.GetValueOrDefault(consumer) ?? new ModelSelectionOverride();
                var types = parent.ByPipelineType is null
                    ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, ModelSelectionOverride>(parent.ByPipelineType, StringComparer.OrdinalIgnoreCase);
                if (value is null) types.Remove(pipelineType); else types[pipelineType] = value;
                map[consumer] = parent with { ByPipelineType = types.Count == 0 ? null : types };
            }
            _cache[key] = current with { ModelSelectionOverrides = map.Count == 0 ? null : map };
            Persist();
            return _cache[key];
        }
    }

    public ProjectSettings SetModelSelectionStepOverride(string projectName, string pipelineType,
        string stepId, ModelSelectionOverride? value)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var stored) ? stored : new ProjectSettings();
            _cache[key] = WithReviewRouteRevision(WithModelSelectionStepOverride(current, pipelineType, stepId, value), pipelineType, stepId);
            Persist();
            return _cache[key];
        }
    }

    private static ProjectSettings WithModelSelectionStepOverride(ProjectSettings current,
        string pipelineType, string stepId, ModelSelectionOverride? value)
    {
        var consumer = ModelConsumerForStep(stepId);
        var map = current.ModelSelectionOverrides is null
            ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ModelSelectionOverride>(current.ModelSelectionOverrides, StringComparer.OrdinalIgnoreCase);
        var parent = map.GetValueOrDefault(consumer) ?? new ModelSelectionOverride();
        var types = parent.ByPipelineType is null
            ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ModelSelectionOverride>(parent.ByPipelineType, StringComparer.OrdinalIgnoreCase);
        var typeEntry = types.GetValueOrDefault(pipelineType) ?? new ModelSelectionOverride();
        var steps = typeEntry.ByStep is null
            ? new Dictionary<string, ModelSelectionOverride>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ModelSelectionOverride>(typeEntry.ByStep, StringComparer.OrdinalIgnoreCase);
        if (value is null) steps.Remove(stepId); else steps[stepId] = value;
        var updatedType = typeEntry with { ByStep = steps.Count == 0 ? null : steps };
        if (EmptySelectionOverride(updatedType)) types.Remove(pipelineType);
        else types[pipelineType] = updatedType;
        var updatedParent = parent with { ByPipelineType = types.Count == 0 ? null : types };
        if (EmptySelectionOverride(updatedParent)) map.Remove(consumer);
        else map[consumer] = updatedParent;
        return current with { ModelSelectionOverrides = map.Count == 0 ? null : map };
    }

    private static bool EmptySelectionOverride(ModelSelectionOverride value) =>
        value.Primary is null && value.Fallbacks is null && value.PinMode != "hard"
        && value.ByPipelineType is null or { Count: 0 }
        && value.ByStep is null or { Count: 0 };

    public void SetAutoCommit(string projectName, bool enabled)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { AutoCommit = enabled };
            Persist();
        }
    }

    /// <summary>
    /// Replace-all write of this project's additions to the areas registry
    /// (AGT-2803). The product defaults are never stored; an entry that carries
    /// a product id only re-labels that area. Validation belongs to the calling
    /// boundary, which owns the stability rules in
    /// <see cref="AgentStudio.Tags.AreaTaxonomy"/>.
    /// </summary>
    public void SetProjectAreas(string projectName, IReadOnlyList<ProjectAreaSetting> areas)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { Areas = areas.Count == 0 ? null : areas };
            Persist();
        }
    }

    public void SetCrashRecoveryEnabled(string projectName, bool enabled)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with { CrashRecoveryEnabled = enabled },
                nameof(ProjectSettings.CrashRecoveryEnabled));
        }
    }

    public void SetQualityStudioRegistration(string projectName, QualityStudioRegistration registration)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            if (current.QualityStudio == registration && current.QualityStudioRepositoryId == registration.RepositoryId) return;
            _cache[key] = current with { QualityStudio = registration, QualityStudioRepositoryId = registration.RepositoryId };
            Persist();
        }
    }

    public void SetQualityStudioRepositoryId(string projectName, string? repositoryId)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            _cache[key] = current with { QualityStudioRepositoryId = repositoryId };
            Persist();
        }
    }

    public void SetAutomaticFailureContinuationsEnabled(string projectName, bool enabled)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with { AutomaticFailureContinuationsEnabled = enabled },
                nameof(ProjectSettings.AutomaticFailureContinuationsEnabled));
        }
    }

    public void SetReviewRoundBudgets(string projectName, int maxDeliveredReviewRounds, int maxAutoReissueAttempts)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            SaveOwnLocked(key, current with
            {
                MaxDeliveredReviewRounds = Math.Clamp(maxDeliveredReviewRounds, 1, 20),
                MaxAutoReissueAttempts = Math.Clamp(maxAutoReissueAttempts, 0, 20),
            },
                nameof(ProjectSettings.MaxDeliveredReviewRounds), nameof(ProjectSettings.MaxAutoReissueAttempts));
        }
    }

    public void SetCodingEmergencyLimit(string projectName, int? seconds)
    {
        if (seconds is not null && seconds is < 1 or > AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.MaximumSeconds)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            SaveOwnLocked(key, current with { CodingEmergencyLimitSeconds = seconds },
                nameof(ProjectSettings.CodingEmergencyLimitSeconds));
        }
    }

    public void SetStatusCommandInterval(string projectName, int? seconds)
    {
        if (seconds is < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            _cache[key] = current with { StatusCommandIntervalSeconds = seconds };
            Persist();
        }
    }

    /// <summary>AGT-4784: sets or clears (null) the project's human commit co-author.</summary>
    public void SetCommitCoAuthor(string projectName, AgentStudio.TaskServer.Contracts.CommitCoAuthor? coAuthor)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            _cache[key] = current with { CommitCoAuthor = AgentStudio.TaskServer.Contracts.CommitCoAuthor.Normalize(coAuthor) };
            Persist();
        }
    }

    /// <summary>
    /// AGT-3011: pause or resume one operator sweep for one project. The sweep
    /// id is validated by the calling boundary; resuming a sweep that is not
    /// paused is a no-op write.
    /// </summary>
    public void SetOperatorSweepPaused(
        string projectName, string sweep, bool paused, string actor, string? reason, DateTime nowUtc)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var pauses = (current.OperatorSweepPauses ?? [])
                .Where(item => !string.Equals(item.Sweep, sweep, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (paused)
                pauses.Add(new OperatorSweepPause(
                    sweep,
                    nowUtc,
                    string.IsNullOrWhiteSpace(actor) ? "operator" : actor.Trim(),
                    string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()));
            _cache[key] = current with { OperatorSweepPauses = pauses.Count == 0 ? null : pauses };
            Persist();
        }
    }

    public void SetAutoTag(string projectName, bool enabled)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { AutoTag = enabled };
            Persist();
        }
    }

    /// <summary>IP-1: replaces the project's allowed run-target domain suffixes; the caller normalizes them.</summary>
    public void SetRunTargetDomainSuffixes(string projectName, IReadOnlyList<string> suffixes)
    {
        ArgumentNullException.ThrowIfNull(suffixes);
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            _cache[key] = current with { RunTargetDomainSuffixes = suffixes.Count == 0 ? null : suffixes.ToArray() };
            Persist();
        }
    }

    public void SetBatchGate(string projectName, AgentStudio.Shared.BatchGateFormationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid)
            throw new ArgumentException($"Invalid batch gate setting: {options.InvalidField}.", nameof(options));
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            SaveOwnLocked(key, current with { BatchGate = options },
                nameof(ProjectSettings.BatchGate));
        }
    }

    /// <summary>
    /// AGT-3077: records whether the project repository needs a credential to
    /// clone. Null clears the override (public).
    /// </summary>
    public void SetRepositoryVisibility(string projectName, string? visibility)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { RepositoryVisibility = visibility };
            Persist();
        }
    }

    /// <summary>
    /// AGT-2839: may the local integration gate stand on the Remote Review
    /// verdict with the same integration tip and tested tree? Null clears the override and falls
    /// back to <see cref="IntegrationGateReusePolicy.IsEnabled"/>.
    /// </summary>
    public void SetIntegrationGateReviewReuse(string projectName, bool? enabled)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with { IntegrationGateReviewReuse = enabled },
                nameof(ProjectSettings.IntegrationGateReviewReuse));
        }
    }

    /// <summary>
    /// AGT-2794: persists the project's stale-branch sweep mode and per-class
    /// retention overrides. The mode is normalized here so an unknown value can
    /// never enable deletion. Existing mode-only clients preserve the result
    /// window by omitting it.
    /// </summary>
    public void SetBranchSweep(string projectName, BranchSweepSettings sweep)
    {
        EnsureLoaded();
        var normalized = new BranchSweepSettings
        {
            Mode = AgentStudio.Git.BranchSweepModes.Normalize(sweep.Mode),
            TaskRetentionDays = ClampDays(sweep.TaskRetentionDays),
            SalvageRetentionDays = ClampDays(sweep.SalvageRetentionDays),
            QuarantineRetentionDays = ClampDays(sweep.QuarantineRetentionDays),
            AbandonedRetentionDays = ClampDays(sweep.AbandonedRetentionDays),
        };
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var prior = _cache.GetValueOrDefault(key);
            normalized = normalized with { ResultDays = ClampDays(sweep.ResultDays) ?? prior?.BranchSweep?.ResultDays };
            _cache[key] = (prior ?? new ProjectSettings()) with { BranchSweep = normalized };
            try { Persist(requireDurability: true); }
            catch
            {
                if (prior is null) _cache.Remove(key);
                else _cache[key] = prior;
                throw;
            }
        }
        _logger.LogInformation(
            "branch-sweep-settings-updated project={Project} mode={Mode}", projectName, normalized.Mode);
    }

    private static int? ClampDays(int? days)
        => days is null ? null : Math.Clamp(days.Value, 1, 3650);

    public void SetAutoPushStrategy(string projectName, string strategy)
    {
        EnsureLoaded();
        var normalized = AutoPushStrategies.Normalize(strategy);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with { AutoPushStrategy = normalized },
                nameof(ProjectSettings.AutoPushStrategy));
        }
    }

    /// <summary>
    /// ADR-0052: sets the max number of tasks the runner may run concurrently
    /// for this project. Clamped to <c>&gt;= 1</c>; <c>1</c> keeps the runner
    /// sequential.
    /// </summary>
    public void SetMaxParallelism(string projectName, int maxParallelism)
    {
        EnsureLoaded();
        var clamped = maxParallelism < 1 ? 1 : maxParallelism;
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with { MaxParallelism = clamped },
                nameof(ProjectSettings.MaxParallelism));
        }
        _logger.LogInformation("Max parallelism set to {Max} for project {Project}", clamped, projectName);
    }

    public void SetPublishAutomation(string projectName, string targetId, string mode)
    {
        EnsureLoaded();
        var normalized = PublishAutomationModes.Normalize(targetId, mode);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var map = current.PublishAutomation is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(current.PublishAutomation, StringComparer.OrdinalIgnoreCase);
            map[targetId.Trim()] = normalized;
            _cache[key] = current with { PublishAutomation = map };
            Persist();
        }
        _logger.LogInformation(
            "publish-automation-updated project={Project} target={Target} mode={Mode}",
            projectName, targetId, normalized);
    }

    /// <summary>
    /// Legacy assignment helper. A remote runner id implies automatic pickup on
    /// that runner; blank or disabled remote execution resolves to local while
    /// preserving the current pickup mode.
    /// </summary>
    public void SetExecutionRunner(string projectName, string? executionRunner, bool? remoteExecutionEnabled = null)
        => SetExecutionSettings(
            projectName,
            pickupMode: !string.IsNullOrWhiteSpace(executionRunner)
                        && remoteExecutionEnabled != false
                ? PickupModes.Auto
                : null,
            executionLocation: executionRunner,
            remoteExecutionEnabled: remoteExecutionEnabled);

    /// <summary>
    /// Atomically writes pickup intent and execution placement. Null arguments
    /// preserve that dimension. The legacy mirrors remain populated so older
    /// readers keep working while every write persists the canonical fields.
    /// </summary>
    public void SetExecutionSettings(
        string projectName,
        string? pickupMode,
        string? executionLocation,
        bool? remoteExecutionEnabled = null)
    {
        EnsureLoaded();
        if (pickupMode is not null && !PickupModes.IsValid(pickupMode))
            throw new ArgumentException($"Unsupported pickup mode '{pickupMode}'.", nameof(pickupMode));
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = ProjectExecutionPolicy.Migrate(
                _cache.TryGetValue(key, out var s) ? s : new ProjectSettings());
            var resolvedPickup = pickupMode is null
                ? current.PickupMode!
                : PickupModes.Normalize(pickupMode);
            var resolvedLocation = executionLocation is null
                ? current.ExecutionLocation!
                : ExecutionLocations.Normalize(executionLocation);
            var disabledLegacyRunner = remoteExecutionEnabled == false
                                       && ProjectExecutionPolicy.IsLegacyRemoteRunner(executionLocation)
                ? executionLocation!.Trim()
                : null;
            if (remoteExecutionEnabled == false)
                resolvedLocation = ExecutionLocations.Local;
            SaveOwnLocked(key, current with
            {
                PickupMode = resolvedPickup,
                ExecutionLocation = resolvedLocation,
                RunnerMode = pickupMode is null ? current.RunnerMode : PickupModes.ToRunnerMode(resolvedPickup),
                DesiredRunnerMode = pickupMode is null ? current.DesiredRunnerMode : PickupModes.ToRunnerMode(resolvedPickup),
                ExecutionRunner = disabledLegacyRunner
                                  ?? (resolvedLocation == ExecutionLocations.Local ? null : resolvedLocation),
                RemoteExecutionEnabled = resolvedLocation != ExecutionLocations.Local,
            },
                pickupMode is null ? null : nameof(ProjectSettings.PickupMode),
                executionLocation is null && remoteExecutionEnabled != false ? null : nameof(ProjectSettings.ExecutionLocation));
        }
        _logger.LogInformation(
            "project-execution-settings project={Project} pickupMode={PickupMode} executionLocation={ExecutionLocation}",
            projectName, Get(projectName).PickupMode, Get(projectName).ExecutionLocation);
    }

    /// <summary>
    /// Rekeys all settings when editable registry metadata changes a project's
    /// display name. The optional runner update is folded into the same cache
    /// mutation and store write so the project-basics endpoint cannot orphan
    /// the runner assignment (or any other setting) under the old name.
    /// </summary>
    public ProjectSettings RekeyProject(
        string previousProjectName,
        string currentProjectName,
        bool updateExecutionRunner = false,
        string? executionRunner = null,
        bool? remoteExecutionEnabled = null)
    {
        if (string.IsNullOrWhiteSpace(previousProjectName))
            throw new ArgumentException("previousProjectName is required", nameof(previousProjectName));
        if (string.IsNullOrWhiteSpace(currentProjectName))
            throw new ArgumentException("currentProjectName is required", nameof(currentProjectName));

        var previous = previousProjectName.Trim();
        var current = currentProjectName.Trim();
        var runner = string.IsNullOrWhiteSpace(executionRunner) ? null : executionRunner.Trim();
        EnsureLoaded();
        lock (_lock)
        {
            var cacheBefore = new Dictionary<string, ProjectSettings>(_cache, StringComparer.OrdinalIgnoreCase);
            var renamed = !string.Equals(previous, current, StringComparison.Ordinal);
            var hasPrevious = _cache.TryGetValue(previous, out var previousSettings);
            var hasCurrent = _cache.TryGetValue(current, out var currentSettings);
            var settings = hasPrevious
                ? previousSettings!
                : !renamed && hasCurrent
                    ? currentSettings!
                    : new ProjectSettings();

            if (updateExecutionRunner)
            {
                var location = remoteExecutionEnabled == false
                    ? ExecutionLocations.Local
                    : ExecutionLocations.Normalize(runner);
                var pickupMode = location == ExecutionLocations.Local
                    ? ProjectExecutionPolicy.ResolvePickupMode(settings)
                    : PickupModes.Auto;
                settings = settings with
                {
                    PickupMode = pickupMode,
                    ExecutionLocation = location,
                    RunnerMode = PickupModes.ToRunnerMode(pickupMode),
                    DesiredRunnerMode = PickupModes.ToRunnerMode(pickupMode),
                    ExecutionRunner = location == ExecutionLocations.Local ? null : location,
                    RemoteExecutionEnabled = location != ExecutionLocations.Local,
                };
            }

            if (!renamed && !updateExecutionRunner) return settings;

            if (renamed
                && !string.Equals(previous, current, StringComparison.OrdinalIgnoreCase)
                && hasPrevious
                && hasCurrent)
            {
                _logger.LogWarning(
                    "project-settings-rekey-overwrites-stale-target previous={Previous} current={Current}",
                    previous, current);
            }

            if (renamed) _cache.Remove(previous);
            // Remove first so a case-only rename updates the serialized key's
            // casing in a case-insensitive dictionary.
            _cache.Remove(current);
            _cache[current] = settings;
            var priorInstallation = _installation;
            var before = _own;
            _own = new(before, StringComparer.OrdinalIgnoreCase);
            var prior = _own.GetValueOrDefault(previous);
            if (renamed)
            {
                _own.Remove(previous);
                var audit = new Dictionary<string, List<AgentStudio.Deploy.DeployAuditEntry>>(
                    _installation.DeployAudit, StringComparer.OrdinalIgnoreCase);
                if (audit.Remove(previous, out var changes)) audit[current] = changes;
                _installation = _installation with { DeployAudit = audit };
            }
            var pins = _own[current] = prior is null ? new() : new(prior);
            if (updateExecutionRunner)
            {
                pins["executionLocation"] = JsonSerializer.SerializeToElement(settings.ExecutionLocation);
                pins["pickupMode"] = JsonSerializer.SerializeToElement(settings.PickupMode);
            }
            try { PersistStrict(); }
            catch
            {
                _own = before;
                _installation = priorInstallation;
                _cache = cacheBefore;
                throw;
            }

            if (renamed) UpdateAliasesAfterRenameLocked(previous, current);
            _logger.LogInformation(
                "project-settings-rekeyed previous={Previous} current={Current} runnerUpdated={RunnerUpdated}",
                previous, current, updateExecutionRunner);
            return EffectiveLocked(current, null);
        }
    }

    public void SetReviewFollowUp(
        string projectName,
        int maxConcernRounds,
        bool scopedReviewAfterFinding,
        int scopedReviewMaximumDeltaFiles)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            SaveOwnLocked(key, current with
            {
                MaxReviewConcernRounds = Math.Clamp(maxConcernRounds, 0, 10),
                ScopedReviewAfterFinding = scopedReviewAfterFinding,
                ScopedReviewMaximumDeltaFiles = Math.Clamp(scopedReviewMaximumDeltaFiles, 0, 1000),
            },
                nameof(ProjectSettings.MaxReviewConcernRounds), nameof(ProjectSettings.ScopedReviewAfterFinding), nameof(ProjectSettings.ScopedReviewMaximumDeltaFiles));
        }
    }

    public void SetRequireDifferentReviewHost(string projectName, bool required)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            SaveOwnLocked(key, current with { RequireDifferentReviewHost = required },
                nameof(ProjectSettings.RequireDifferentReviewHost));
        }
    }

    /// <summary>
    /// AGT-W57: the cause breaker parameters. They are configuration so an
    /// operator can coarsen or loosen the breaker per project without a deploy.
    /// </summary>
    public ProjectSettings SetCauseBreaker(
        string projectName,
        bool enabled,
        int attemptThreshold,
        int cardThreshold,
        int windowHours)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            var thresholds = AgentStudio.Runner.CauseBreakerPolicy.Clamp(attemptThreshold, cardThreshold, windowHours);
            var updated = current with
            {
                CauseBreakerEnabled = enabled,
                CauseBreakerAttemptThreshold = thresholds.Attempts,
                CauseBreakerCardThreshold = thresholds.Cards,
                CauseBreakerWindowHours = (int)thresholds.Window.TotalHours,
            };
            SaveOwnLocked(key, updated,
                nameof(ProjectSettings.CauseBreakerEnabled), nameof(ProjectSettings.CauseBreakerAttemptThreshold), nameof(ProjectSettings.CauseBreakerCardThreshold), nameof(ProjectSettings.CauseBreakerWindowHours));
            _logger.LogInformation(
                "cause-breaker-settings project={Project} enabled={Enabled} attempts={Attempts} cards={Cards} windowHours={WindowHours}",
                key, enabled, updated.CauseBreakerAttemptThreshold, updated.CauseBreakerCardThreshold,
                updated.CauseBreakerWindowHours);
            return updated;
        }
    }

    /// <summary>
    /// ADR-0052: sets the integration branch parallel task worktrees branch off
    /// and merge back into. Blank reverts to repository <c>origin/HEAD</c>.
    /// </summary>
    public void SetIntegrationBranch(string projectName, string? branch)
    {
        EnsureLoaded();
        var value = string.IsNullOrWhiteSpace(branch) ? string.Empty : branch.Trim();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { IntegrationBranch = value };
            Persist();
        }
        _logger.LogInformation("Integration branch set to {Branch} for project {Project}", value, projectName);
    }

    // Called after the registry checks name ownership. An old runner can still
    // use a rename alias until a new project claims that name.
    internal Action? InitializeRegistration(string projectName, string? branch, bool hosted)
    {
        EnsureLoaded();
        lock (_lock)
        {
            // A previous attempt can leave its first write on disk if compensation
            // failed. Repair it before allowing even a branchless claim to proceed.
            if (_installation.PendingRegistrations?.TryGetValue(projectName, out var pending) == true)
                RestoreRegistrationLocked(projectName, pending);

            var prior = branch is null ? null : ConfigureRepositoryLocked(projectName, branch, hosted, registering: true);
            if (!_aliases.Remove(projectName, out var alias) && prior is null) return null;
            return Restore;

            void Restore()
            {
                lock (_lock)
                {
                    if (prior is not null &&
                        (_installation.PendingRegistrations?.GetValueOrDefault(projectName)?.RegistrationId != prior.RegistrationId
                         || !IsRegistrationPendingOnDisk(projectName, prior.RegistrationId)))
                        return;

                    if (alias is not null) _aliases[projectName] = alias;
                    if (prior is not null) RestoreRegistrationLocked(projectName, prior);
                }
            }
        }
    }

    private void RestoreRegistrationLocked(string projectName, RegistrationDefaults prior)
    {
        var current = _cache.GetValueOrDefault(projectName) ?? new ProjectSettings();
        _cache[projectName] = current with
        {
            IntegrationBranch = prior.Branch,
            RepositoryVisibility = prior.Hosted ? prior.Visibility : current.RepositoryVisibility,
        };
        // Keep the restored values in memory if the write fails. The next claim
        // must retry the durable restore before it can inherit these settings.
        FinishRegistrationLocked(projectName);
    }

    internal void CompleteRegistration(string projectName)
    {
        lock (_lock) FinishRegistrationLocked(projectName);
    }

    private void FinishRegistrationLocked(string projectName)
    {
        var pending = _installation.PendingRegistrations;
        if (pending is null || !pending.Remove(projectName, out var prior)) return;
        try { Persist(requireDurability: true); }
        catch
        {
            pending[projectName] = prior;
            throw;
        }
    }

    internal void ConfigureHostedRepository(string projectName, string integrationBranch)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            ConfigureRepositoryLocked(key, integrationBranch, hosted: true);
        }
    }

    private RegistrationDefaults? ConfigureRepositoryLocked(string key, string branch, bool hosted, bool registering = false)
    {
        var prior = _cache.GetValueOrDefault(key);
        var current = prior ?? new ProjectSettings();
        RegistrationDefaults? restore = null;
        if (registering)
        {
            // Write the undo values atomically with the provisional repository settings.
            restore = new(current.IntegrationBranch, current.RepositoryVisibility, hosted, Guid.NewGuid());
            var pending = _installation.PendingRegistrations ?? new(StringComparer.OrdinalIgnoreCase);
            pending[key] = restore;
            _installation = _installation with { PendingRegistrations = pending };
        }
        _cache[key] = current with
        {
            IntegrationBranch = branch,
            RepositoryVisibility = hosted ? ReviewRepositoryAccessPolicy.PrivateVisibility : current.RepositoryVisibility,
        };
        try { Persist(requireDurability: true); }
        catch
        {
            if (registering) _installation.PendingRegistrations!.Remove(key);
            if (prior is null) _cache.Remove(key);
            else _cache[key] = prior;
            throw;
        }
        return restore;
    }

    /// <summary>
    /// ADR-0052: sets how a finished task branch is folded back into the
    /// integration branch. Unknown values normalize to <c>direct-merge</c>.
    /// </summary>
    public void SetIntegrationStrategy(string projectName, string strategy)
    {
        EnsureLoaded();
        var normalized = IntegrationStrategies.Normalize(strategy);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { IntegrationStrategy = normalized };
            Persist();
        }
        _logger.LogInformation("Integration strategy set to {Strategy} for project {Project}", normalized, projectName);
    }

    /// <summary>
    /// Slice P (ASS-1663): declares (or re-declares) the project's build profile.
    /// Normalizes blank command/path entries away. The first declaration starts
    /// blocked. Editing a previously validated profile preserves its last green
    /// status for a bounded three-run grace window and marks revalidation pending.
    /// Pass a null <paramref name="profile"/> to clear the profile entirely.
    /// </summary>
    public void SetBuildProfile(string projectName, BuildProfile? profile)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { BuildProfile = NormalizeProfile(profile, current.BuildProfile) };
            Persist();
        }
        _logger.LogInformation(
            "Build profile {Action} for project {Project}",
            profile is null ? "cleared" : "declared", projectName);
    }

    /// <summary>
    /// Marks the project's build profile as a validation dry-run in progress. No-op
    /// when the project has no declared profile.
    /// </summary>
    public void MarkBuildProfileValidating(string projectName) =>
        TransitionProfileStatus(projectName, BuildProfileStatuses.Validating, validatedAt: null, error: null);

    /// <summary>
    /// Marks the project's build profile pipeline-ready after a green validation
    /// dry-run (install + build succeeded). Stamps <see cref="BuildProfile.LastValidatedAt"/>
    /// and clears any prior error. No-op when the project has no declared profile.
    /// </summary>
    public void MarkBuildProfileValidated(string projectName) =>
        TransitionProfileStatus(projectName, BuildProfileStatuses.PipelineReady, validatedAt: DateTime.UtcNow, error: null);

    /// <summary>
    /// Marks the project's build profile validation as failed and records a short
    /// reason. The project stays blocked from auto-pickup until it re-validates
    /// green. No-op when the project has no declared profile.
    /// </summary>
    public void MarkBuildProfileValidationFailed(string projectName, string? error) =>
        TransitionProfileStatus(projectName, BuildProfileStatuses.ValidationFailed, validatedAt: null,
            error: string.IsNullOrWhiteSpace(error) ? "validation failed" : error.Trim());

    /// <summary>
    /// Records a green remote Review as validation proof only when the immutable
    /// Review plan carried the current profile's exact fingerprint.
    /// </summary>
    public bool MarkBuildProfileRemotelyValidated(
        string projectName,
        string? profileFingerprint,
        string attemptId,
        string runnerId,
        string resultSha,
        DateTime validatedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(profileFingerprint)) return false;
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var settings) ? settings : new ProjectSettings();
            if (current.BuildProfile is null) return false;
            var currentFingerprint = BuildProfileValidationFingerprint.Create(current.BuildProfile);
            if (!string.Equals(currentFingerprint, profileFingerprint, StringComparison.Ordinal))
                return false;

            _cache[key] = current with
            {
                BuildProfile = current.BuildProfile with
                {
                    Status = BuildProfileStatuses.PipelineReady,
                    LastValidatedAt = validatedAtUtc.ToUniversalTime(),
                    LastValidationError = null,
                    ValidationFingerprint = currentFingerprint,
                    RevalidationPending = false,
                    RevalidationGraceRunsRemaining = 0,
                    LastRemoteValidationAt = validatedAtUtc.ToUniversalTime(),
                    LastRemoteValidationAttemptId = attemptId,
                    LastRemoteValidationRunnerId = runnerId,
                    LastRemoteValidationResultSha = resultSha,
                },
            };
            Persist();
        }
        _logger.LogInformation(
            "Build profile remotely validated for project {Project} by {Runner} in {AttemptId} at {ResultSha}",
            projectName, runnerId, attemptId, resultSha);
        return true;
    }

    public ProjectExecutionDefinitionOverride SetExecutionDefinitionOverride(
        string projectName,
        string definition,
        string justification)
    {
        if (string.IsNullOrWhiteSpace(definition))
            throw new ArgumentException("Execution definition is required.", nameof(definition));
        if (string.IsNullOrWhiteSpace(justification))
            throw new ArgumentException("A justification is required for an execution override.", nameof(justification));
        var parsed = AgentStudio.TaskServer.Contracts.ProjectDefinitionReader.Parse(definition);
        if (!parsed.IsValid)
            throw new ArgumentException(
                "Execution definition is invalid: " + string.Join("; ", parsed.Issues.Select(issue => issue.Message)),
                nameof(definition));
        var value = new ProjectExecutionDefinitionOverride(
            definition.Trim() + Environment.NewLine,
            justification.Trim(),
            DateTime.UtcNow);
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var settings) ? settings : new ProjectSettings();
            _cache[key] = current with { ExecutionDefinitionOverride = value };
            Persist();
        }
        _logger.LogWarning(
            "project-execution-override-set project={Project} justification={Justification}",
            projectName,
            value.Justification);
        return value;
    }

    public void ClearExecutionDefinitionOverride(string projectName)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var settings) ? settings : new ProjectSettings();
            _cache[key] = current with { ExecutionDefinitionOverride = null };
            Persist();
        }
        _logger.LogInformation("project-execution-override-cleared project={Project}", projectName);
    }

    /// <summary>
    /// Charges one successfully admitted coding run against a pending profile's
    /// grace window. Returns the remaining allowance after the charge.
    /// </summary>
    public int? ConsumeBuildProfileRevalidationGraceRun(string projectName)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var settings) ? settings : new ProjectSettings();
            var profile = current.BuildProfile;
            if (profile is not { RevalidationPending: true, RevalidationGraceRunsRemaining: > 0 })
                return null;
            var remaining = profile.RevalidationGraceRunsRemaining - 1;
            _cache[key] = current with
            {
                BuildProfile = profile with { RevalidationGraceRunsRemaining = remaining },
            };
            Persist();
            return remaining;
        }
    }

    private void TransitionProfileStatus(string projectName, string status, DateTime? validatedAt, string? error)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            if (current.BuildProfile is null) return; // nothing to transition
            _cache[key] = current with
            {
                BuildProfile = current.BuildProfile with
                {
                    Status = status,
                    LastValidatedAt = validatedAt ?? current.BuildProfile.LastValidatedAt,
                    LastValidationError = status == BuildProfileStatuses.ValidationFailed ? error : null,
                    ValidationFingerprint = BuildProfileValidationFingerprint.Create(current.BuildProfile),
                    RevalidationPending = false,
                    RevalidationGraceRunsRemaining = 0,
                }
            };
            Persist();
        }
        _logger.LogInformation("Build profile status -> {Status} for project {Project}", status, projectName);
    }

    /// <summary>
    /// Trims blank command/path entries, clamps a non-positive pool size to null,
    /// and applies the bounded revalidation rule.
    /// Returns null when the input is null.
    /// </summary>
    private static BuildProfile? NormalizeProfile(BuildProfile? profile, BuildProfile? previous)
    {
        if (profile is null) return null;

        static IReadOnlyList<string>? Clean(IReadOnlyList<string>? items)
        {
            var list = (items ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .ToList();
            return list.Count == 0 ? null : list;
        }

        var normalized = new BuildProfile
        {
            Stack = string.IsNullOrWhiteSpace(profile.Stack) ? null : profile.Stack.Trim(),
            InstallCmd = string.IsNullOrWhiteSpace(profile.InstallCmd) ? null : profile.InstallCmd.Trim(),
            BuildCmds = Clean(profile.BuildCmds),
            TestCmds = Clean(profile.TestCmds),
            Stages = profile.Stages is { Count: > 0 } ? profile.Stages : null,
            Lockfiles = Clean(profile.Lockfiles),
            InstallCoveredByLockfiles = profile.InstallCoveredByLockfiles,
            PreserveGlobs = Clean(profile.PreserveGlobs),
            PoolSize = profile.PoolSize is > 0 ? profile.PoolSize : null,
            Status = BuildProfileStatuses.Declared,
        };
        var fingerprint = BuildProfileValidationFingerprint.Create(normalized);
        if (previous is null)
            return normalized with { ValidationFingerprint = fingerprint };

        var previousFingerprint = BuildProfileValidationFingerprint.Create(previous);
        if (string.Equals(previousFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return normalized with
            {
                Status = previous.Status,
                LastValidatedAt = previous.LastValidatedAt,
                LastValidationError = previous.LastValidationError,
                ValidationFingerprint = fingerprint,
                RevalidationPending = previous.RevalidationPending,
                RevalidationGraceRunsRemaining = previous.RevalidationGraceRunsRemaining,
                LastRemoteValidationAt = previous.LastRemoteValidationAt,
                LastRemoteValidationAttemptId = previous.LastRemoteValidationAttemptId,
                LastRemoteValidationRunnerId = previous.LastRemoteValidationRunnerId,
                LastRemoteValidationResultSha = previous.LastRemoteValidationResultSha,
            };
        }

        var previouslyValidated = BuildProfileStatuses.Normalize(previous.Status)
                                  == BuildProfileStatuses.PipelineReady;
        return normalized with
        {
            Status = previouslyValidated
                ? BuildProfileStatuses.PipelineReady
                : BuildProfileStatuses.Declared,
            LastValidatedAt = previous.LastValidatedAt,
            ValidationFingerprint = fingerprint,
            RevalidationPending = previouslyValidated,
            RevalidationGraceRunsRemaining = previouslyValidated
                ? previous.RevalidationPending
                    ? Math.Max(0, previous.RevalidationGraceRunsRemaining)
                    : BuildProfile.DefaultRevalidationGraceRuns
                : 0,
            LastRemoteValidationAt = previous.LastRemoteValidationAt,
            LastRemoteValidationAttemptId = previous.LastRemoteValidationAttemptId,
            LastRemoteValidationRunnerId = previous.LastRemoteValidationRunnerId,
            LastRemoteValidationResultSha = previous.LastRemoteValidationResultSha,
        };
    }

    /// <summary>
    /// Persists the runner mode for a project so the auto-pickup toggle survives
    /// a backend restart. Null clears the persisted value (revert to default).
    /// <para>
    /// <paramref name="source"/> is the <c>ClassifyModeSource</c> bucket of the
    /// change (<c>user</c> / <c>circuit-breaker</c> / <c>supervisor</c> /
    /// <c>system</c>). <see cref="ProjectSettings.RunnerMode"/> always mirrors
    /// the live mode (the supervisor meta-cycle reads it for drift detection),
    /// but <see cref="ProjectSettings.DesiredRunnerMode"/> - the value restored
    /// at boot - is only advanced for a <c>user</c>-sourced change. A
    /// system-driven flip (update-quiesce, circuit-breaker pause) therefore
    /// records the manual it imposed without erasing the operator's durable
    /// auto-continuous intent, which is what kept getting clobbered across a
    /// deploy-restart (ASS-1753). Default <c>user</c> preserves the legacy
    /// behaviour for any caller that does not classify its source.
    /// </para>
    /// </summary>
    public void SetRunnerMode(string projectName, string? mode, string source = "user")
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var isUser = string.Equals(source, "user", StringComparison.OrdinalIgnoreCase);
            // Applying an inherited setting can trigger the runner's persistence callback.
            // That acknowledgement must not turn a follower into an override.
            if (!isUser && _own.GetValueOrDefault(key)?.ContainsKey("pickupMode") != true
                && PickupModes.FromRunnerMode(mode) == EffectiveLocked(key, null).PickupMode)
                return;
            // Legacy-record backfill: entries written before DesiredRunnerMode
            // existed carry the operator's intent only in RunnerMode. A
            // system-sourced flip is about to overwrite that mirror — and the
            // boot restore falls back to RunnerMode when DesiredRunnerMode is
            // empty — so without this backfill one transient system flip
            // (CLI-unspawnable pause, circuit breaker) would permanently
            // downgrade the boot mode. Preserve the pre-flip value as the
            // durable intent before the mirror moves.
            var desired = current.DesiredRunnerMode;
            if (!isUser && string.IsNullOrWhiteSpace(desired) && !string.IsNullOrWhiteSpace(current.RunnerMode))
                desired = current.RunnerMode;
            SaveOwnLocked(key, current with
            {
                RunnerMode = mode,
                DesiredRunnerMode = isUser ? mode : desired,
                PickupMode = PickupModes.FromRunnerMode(mode),
            },
                nameof(ProjectSettings.PickupMode));
        }
    }

    /// <summary>
    /// Sets the model the orchestrator uses when deciding on the user's
    /// behalf in auto mode. Null clears (revert to default Opus).
    /// </summary>
    public void SetOrchestratorModel(string projectName, string? model, string? thinkingLevel = null)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var normalizedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
            _cache[key] = current with
            {
                OrchestratorModel = normalizedModel,
                OrchestratorThinkingLevel = thinkingLevel is null
                    ? current.OrchestratorThinkingLevel
                    : (string.IsNullOrWhiteSpace(thinkingLevel)
                        ? null
                        : ModelMetadataRegistry.ResolveThinkingLevel(CliTypes.Claude, normalizedModel, thinkingLevel))
            };
            Persist();
        }
    }

    public void SetChatMetadataEnabled(string projectName, bool? enabled)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            _cache[key] = current with { ChatMetadataEnabled = enabled };
            Persist();
        }
    }

    /// <summary>
    /// ADR-0026: sets the per-project autonomy level for the
    /// orchestrator-prep loop. Accepts <c>0..4</c>; out-of-range values are
    /// clamped to the nearest valid stop. Null clears (revert to the default
    /// balanced level when the setting is read).
    /// </summary>
    /// <summary>
    /// Per-project toggle for the orchestrator-intake loop. When enabled, the
    /// coding runner stops picking up 2-ready cards until intake has marked
    /// them as <c>phase == intake-passed</c>. Default is disabled (null is
    /// treated as false at the read site).
    /// </summary>
    public void SetIntakeEnabled(string projectName, bool? enabled)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { IntakeEnabled = enabled };
            Persist();
        }
        _logger.LogInformation("Intake enabled set to {Enabled} for project {Project}", enabled, projectName);
    }

    /// <summary>AGT-4727: stores the brief check setting; null restores the defaults.</summary>
    public void SetBriefCheck(string projectName, BriefCheckSetting? setting)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with { BriefCheck = setting },
                nameof(ProjectSettings.BriefCheck));
        }
    }

    /// <summary>Stores the project hub-file override; null restores the defaults.</summary>
    public void SetDispatchMode(string projectName, string mode)
    {
        if (mode is not ("off" or "shadow" or "live")) throw new ArgumentException("Unknown dispatch mode.", nameof(mode));
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            _cache[key] = current with { DispatchMode = mode };
            Persist();
        }
    }

    public void SetDispatchHubFiles(string projectName, IReadOnlyList<string>? files)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var value) ? value : new ProjectSettings();
            _cache[key] = current with { DispatchHubFiles = files?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() };
            Persist();
        }
    }

    /// <summary>
    /// DS-0: stores <c>dispatch.overlapWindow</c>. A known window is stored as
    /// chosen; null clears it and the project resolves to
    /// <see cref="OverlapWindows.Default"/> again.
    /// </summary>
    public void SetDispatchOverlapWindow(string projectName, string? window, int? starvationMinutes = null)
    {
        var normalized = window is null ? null : OverlapWindows.Normalize(window)
            ?? throw new ArgumentException($"Unknown overlap window '{window}'.", nameof(window));
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { DispatchOverlapWindow = normalized,
                DispatchOverlapStarvationMinutes = starvationMinutes ?? current.DispatchOverlapStarvationMinutes };
            Persist();
        }
        _logger.LogInformation("Dispatch overlap window set to {Window} for project {Project}",
            normalized ?? $"default ({OverlapWindows.Default})", projectName);
    }

    public void SetAcceptanceRail(string projectName, bool enabled)
        => UpdateStrict(projectName, current => current with { AcceptanceRailMayAccept = enabled }, nameof(ProjectSettings.AcceptanceRailMayAccept));

    public void SetReleaseAfterGreenDeploy(string projectName, bool enabled)
        => UpdateStrict(projectName, current => current with { ReleaseAfterGreenDeploy = enabled }, nameof(ProjectSettings.ReleaseAfterGreenDeploy));

    public void SetVoiceConversation(string projectName, bool enabled)
        => UpdateStrict(projectName, current => current with { VoiceConversation = enabled }, nameof(ProjectSettings.VoiceConversation));

    public void SetReadMorningRoundAloud(string projectName, bool enabled)
        => UpdateStrict(projectName, current => current with { ReadMorningRoundAloud = enabled }, nameof(ProjectSettings.ReadMorningRoundAloud));

    public void SetDailyUpdateAloud(string projectName, bool enabled)
        => UpdateStrict(projectName, current => current with { DailyUpdateAloud = enabled }, nameof(ProjectSettings.DailyUpdateAloud));

    /// <summary>Null removes the measure of success.</summary>
    public void SetSuccessMeasure(string projectName, SuccessMeasure? measure)
        => UpdateStrict(projectName, current => current with { SuccessMeasure = measure });

    /// <summary>Keeps the previous settings when the write fails, and lets the caller see the failure.</summary>
    private void UpdateStrict(string projectName, Func<ProjectSettings, ProjectSettings> update, string? property = null)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var existed = _cache.TryGetValue(key, out var previous);
            var current = previous ?? new ProjectSettings();
            var updated = update(current);
            if (property is not null)
            {
                SaveOwnLocked(key, updated, property);
                return;
            }
            if (updated == current) return;
            _cache[key] = updated;
            try { PersistStrict(); }
            catch
            {
                if (existed) _cache[key] = current;
                else _cache.Remove(key);
                throw;
            }
        }
    }

    public void SetAutonomyLevel(string projectName, int? level)
    {
        EnsureLoaded();
        int? clamped = level is null ? null : Math.Clamp(level.Value, 0, 4);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with { AutonomyLevel = clamped },
                nameof(ProjectSettings.AutonomyLevel));
        }
        _logger.LogInformation("Autonomy level set to {Level} for project {Project}", clamped, projectName);
    }

    /// <summary>
    /// Sets or clears the per-project wait-on-quota overrides. Null fields
    /// inherit the global CLI/quota policy. Thresholds are clamped to the same
    /// bounds as the global setting.
    /// </summary>
    public void SetQuotaWaitPolicy(string projectName, bool? enabled, int? thresholdMinutes)
    {
        EnsureLoaded();
        int? threshold = thresholdMinutes is null
            ? null
            : CliQuotaWaitPolicyService.Clamp(thresholdMinutes.Value);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            SaveOwnLocked(key, current with
            {
                WaitOnQuotaEnabled = enabled,
                WaitOnQuotaThresholdMinutes = threshold,
            },
                nameof(ProjectSettings.WaitOnQuotaEnabled), nameof(ProjectSettings.WaitOnQuotaThresholdMinutes));
        }
        _logger.LogInformation(
            "Project wait-on-quota override set: project={Project} enabled={Enabled} thresholdMinutes={Threshold}",
            projectName, enabled, threshold);
    }

    /// <summary>
    /// Sets the cadence for one analysis-report topic on this project.
    /// Cadences are validated by the caller; null or empty value clears the
    /// entry (revert to "disabled" default). Every project starts with no
    /// schedules so reports never auto-run without an explicit opt-in.
    /// </summary>
    /// <summary>
    /// F35: writes the sort strategy override for a single lane. A null or
    /// empty <paramref name="strategy"/> clears the override (the lane
    /// reverts to <see cref="LaneSortStrategies.GetDefaultForLane"/>).
    /// Invalid strategy ids are rejected by the caller; this method
    /// normalises to ensure only canonical ids land on disk.
    /// </summary>
    public void SetLaneSortStrategy(string projectName, string lane, string? strategy)
    {
        if (string.IsNullOrWhiteSpace(lane)) return;
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var map = current.LaneSortStrategyOverrides is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(current.LaneSortStrategyOverrides, StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(strategy))
            {
                map.Remove(lane.Trim());
            }
            else
            {
                map[lane.Trim()] = LaneSortStrategies.Normalize(strategy);
            }
            _cache[key] = current with { LaneSortStrategyOverrides = map.Count == 0 ? null : map };
            Persist();
        }
    }

    /// <summary>
    /// Upsert the per-project override for one pipeline step
    /// (<see cref="ProjectSettings.PipelineSteps"/>). Null fields inside the
    /// supplied <paramref name="setting"/> stay null (no override on that
    /// dimension). Passing a null <paramref name="setting"/>, or one whose
    /// every field is null, removes the entry so the step reverts to its
    /// built-in defaults.
    /// </summary>
    public void SetPipelineStep(string projectName, string stepId, PipelineStepSetting? setting)
    {
        if (string.IsNullOrWhiteSpace(stepId)) return;
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var map = current.PipelineSteps is null
                ? new Dictionary<string, PipelineStepSetting>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, PipelineStepSetting>(current.PipelineSteps, StringComparer.OrdinalIgnoreCase);

            var normalizedCliType = string.IsNullOrWhiteSpace(setting?.CliType)
                ? null
                : setting!.CliType!.Trim().ToLowerInvariant();
            var normalizedModel = string.IsNullOrWhiteSpace(setting?.Model) ? null : setting!.Model!.Trim();
            var normalizedThinkingLevel = string.IsNullOrWhiteSpace(setting?.ThinkingLevel)
                ? null
                : setting!.ThinkingLevel!.Trim().ToLowerInvariant();
            var normalizedMode = string.IsNullOrWhiteSpace(setting?.Mode) ? null : setting!.Mode!.Trim().ToLowerInvariant();
            var normalizedPrompt = string.IsNullOrWhiteSpace(setting?.Prompt) ? null : setting!.Prompt!.Trim();
            var blockIds = setting?.EnrichmentBlockIds?.Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToList();
            var normalizedCondition = NormalizeCondition(setting?.Condition);
            var isEmpty = setting is null
                || (setting.Enabled is null && setting.NonBlockingReviewer is null && setting.EconomyModel is null && setting.MaxIterations is null && normalizedMode is null && normalizedCliType is null && normalizedModel is null && normalizedThinkingLevel is null && normalizedPrompt is null && normalizedCondition is null && blockIds is not { Count: > 0 });

            if (isEmpty)
            {
                map.Remove(stepId.Trim());
            }
            else
            {
                map[stepId.Trim()] = new PipelineStepSetting
                {
                    Enabled = setting!.Enabled,
                    EconomyModel = setting.EconomyModel,
                    NonBlockingReviewer = setting.NonBlockingReviewer,
                    EnrichmentBlockIds = blockIds is { Count: > 0 } ? blockIds : null,
                    MaxIterations = setting.MaxIterations,
                    Mode = normalizedMode,
                    CliType = normalizedCliType,
                    Model = normalizedModel,
                    ThinkingLevel = normalizedThinkingLevel,
                    PinMode = setting.PinMode,
                    Prompt = normalizedPrompt,
                    PromptBaseDefaultSha = normalizedPrompt is null
                        ? null
                        : setting.PromptBaseDefaultSha,
                    PromptBaseDefaultContent = normalizedPrompt is null
                        ? null
                        : setting.PromptBaseDefaultContent,
                    Condition = normalizedCondition,
                };
            }
            _cache[key] = current with { PipelineSteps = map.Count == 0 ? null : map };
            foreach (var type in PipelineTypes.LegacyCodingTypes)
                _cache[key] = WithReviewRouteRevision(_cache[key], type, stepId);
            Persist();
        }
        _logger.LogInformation("Pipeline step '{StepId}' config updated for project {Project}", stepId, projectName);
    }

    /// <summary>
    /// Upsert one step override inside an explicit pipeline type. This is the
    /// canonical write path for pipeline administration. The flat overload is
    /// retained only for compatibility with older callers and persisted files.
    /// </summary>
    public void SetPipelineStep(
        string projectName,
        string pipelineType,
        string stepId,
        PipelineStepSetting? setting,
        bool synchronizeModelRoute = false,
        bool preserveNonBlockingReviewer = false)
    {
        if (string.IsNullOrWhiteSpace(stepId)) return;
        var type = PipelineTypes.Normalize(pipelineType);
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var existed = _cache.TryGetValue(key, out var stored);
            var current = stored ?? new ProjectSettings();
            if (preserveNonBlockingReviewer && setting is not null)
                setting = setting with
                {
                    NonBlockingReviewer = PipelineTypeSettings.ForType(current, type)?.PipelineSteps?
                        .GetValueOrDefault(stepId)?.NonBlockingReviewer,
                };

            var normalized = NormalizePipelineStepSetting(setting);
            var updated = WithTypedPipelineStep(current, type, stepId, normalized);
            if (synchronizeModelRoute)
            {
                var route = normalized is null || normalized.Model is null && normalized.CliType is null
                    ? null
                    : new ModelSelectionOverride
                    {
                        Primary = new AgentStudio.TaskServer.Contracts.SelectionRoute(
                            normalized.CliType ?? (normalized.Model?.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) == true
                                ? "codex" : "claude"), normalized.Model, normalized.ThinkingLevel),
                        PinMode = normalized.PinMode,
                    };
                updated = WithModelSelectionStepOverride(updated, type, stepId, route);
            }

            updated = WithReviewRouteRevision(updated, type, stepId);
            _cache[key] = updated;
            try { Persist(requireDurability: synchronizeModelRoute); }
            catch
            {
                if (existed) _cache[key] = current;
                else _cache.Remove(key);
                throw;
            }
        }
        _logger.LogInformation(
            "Pipeline step '{StepId}' config updated for project {Project}, type {PipelineType}",
            stepId, projectName, type);
    }

    private static ProjectSettings WithTypedPipelineStep(ProjectSettings current, string type, string stepId,
        PipelineStepSetting? normalized)
    {
        var byType = ClonePipelineStepsByType(current.PipelineStepsByType);
        var source = byType.GetValueOrDefault(type) ?? (type == PipelineTypes.Planning ? null : current.PipelineSteps);
        var map = source is null ? new Dictionary<string, PipelineStepSetting>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, PipelineStepSetting>(source, StringComparer.OrdinalIgnoreCase);

        if (normalized is null)
            map.Remove(stepId.Trim());
        else
            map[stepId.Trim()] = normalized;

        if (map.Count == 0)
            byType.Remove(type);
        else
            byType[type] = map;

        return current with { PipelineStepsByType = byType.Count == 0 ? null : byType };
    }

    /// <summary>
    /// Stores the operator-selected order for configurable pre/post pipeline
    /// steps. Unknown-step validation is done by the endpoint because only the
    /// endpoint has the current catalogue in hand; this method normalizes the
    /// payload to distinct, trimmed ids and clears the setting when empty.
    /// </summary>
    public void SetPipelineStepOrder(string projectName, IReadOnlyList<string>? stepIds)
    {
        EnsureLoaded();
        var normalized = NormalizePipelineStepOrder(stepIds);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { PipelineStepOrder = normalized.Count == 0 ? null : normalized };
            Persist();
        }
        _logger.LogInformation(
            "Pipeline step order updated for project {Project} ({Count} configured ids)",
            projectName, normalized.Count);
    }

    /// <summary>Store the pre/post order for one explicit pipeline type.</summary>
    public void SetPipelineStepOrder(
        string projectName,
        string pipelineType,
        IReadOnlyList<string>? stepIds)
    {
        var type = PipelineTypes.Normalize(pipelineType);
        EnsureLoaded();
        var normalized = NormalizePipelineStepOrder(stepIds);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var byType = current.PipelineStepOrderByType is null
                ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, IReadOnlyList<string>>(
                    current.PipelineStepOrderByType,
                    StringComparer.OrdinalIgnoreCase);
            if (normalized.Count == 0)
                byType.Remove(type);
            else
                byType[type] = normalized;
            _cache[key] = current with
            {
                PipelineStepOrderByType = byType.Count == 0 ? null : byType,
            };
            Persist();
        }
        _logger.LogInformation(
            "Pipeline step order updated for project {Project}, type {PipelineType} ({Count} configured ids)",
            projectName, type, normalized.Count);
    }

    private static Dictionary<string, Dictionary<string, PipelineStepSetting>> ClonePipelineStepsByType(
        IReadOnlyDictionary<string, Dictionary<string, PipelineStepSetting>>? source)
    {
        var result = new Dictionary<string, Dictionary<string, PipelineStepSetting>>(
            StringComparer.OrdinalIgnoreCase);
        if (source is null) return result;
        foreach (var type in source)
        {
            result[type.Key] = new Dictionary<string, PipelineStepSetting>(
                type.Value,
                StringComparer.OrdinalIgnoreCase);
        }
        return result;
    }

    private static PipelineStepSetting? NormalizePipelineStepSetting(PipelineStepSetting? setting)
    {
        var normalizedCliType = string.IsNullOrWhiteSpace(setting?.CliType)
            ? null
            : setting!.CliType!.Trim().ToLowerInvariant();
        var normalizedModel = string.IsNullOrWhiteSpace(setting?.Model) ? null : setting!.Model!.Trim();
        var normalizedThinkingLevel = string.IsNullOrWhiteSpace(setting?.ThinkingLevel)
            ? null
            : setting!.ThinkingLevel!.Trim().ToLowerInvariant();
        var normalizedMode = string.IsNullOrWhiteSpace(setting?.Mode)
            ? null
            : setting!.Mode!.Trim().ToLowerInvariant();
        var normalizedPrompt = string.IsNullOrWhiteSpace(setting?.Prompt) ? null : setting!.Prompt!.Trim();
        var blockIds = setting?.EnrichmentBlockIds?.Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var normalizedCondition = NormalizeCondition(setting?.Condition);
        var isEmpty = setting is null
            || (setting.Enabled is null
                && setting.EconomyModel is null
                && setting.NonBlockingReviewer is null
                && setting.MaxIterations is null
                && normalizedMode is null
                && normalizedCliType is null
                && normalizedModel is null
                && normalizedThinkingLevel is null
                && normalizedPrompt is null
                && normalizedCondition is null
                && blockIds is not { Count: > 0 });
        if (isEmpty) return null;
        return new PipelineStepSetting
        {
            Enabled = setting!.Enabled,
            EconomyModel = setting.EconomyModel,
            NonBlockingReviewer = setting.NonBlockingReviewer,
            EnrichmentBlockIds = blockIds is { Count: > 0 } ? blockIds : null,
            MaxIterations = setting.MaxIterations,
            Mode = normalizedMode,
            CliType = normalizedCliType,
            Model = normalizedModel,
            ThinkingLevel = normalizedThinkingLevel,
            PinMode = setting.PinMode,
            Prompt = normalizedPrompt,
            PromptBaseDefaultSha = normalizedPrompt is null ? null : setting.PromptBaseDefaultSha,
            PromptBaseDefaultContent = normalizedPrompt is null ? null : setting.PromptBaseDefaultContent,
            Condition = normalizedCondition,
        };
    }

    private static IReadOnlyList<string> NormalizePipelineStepOrder(IReadOnlyList<string>? stepIds)
    {
        if (stepIds == null || stepIds.Count == 0) return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>();
        foreach (var id in stepIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var trimmed = id.Trim();
            if (seen.Add(trimmed)) normalized.Add(trimmed);
        }
        return normalized;
    }

    /// <summary>
    /// Canonicalize a step condition for storage. A null/blank/unknown token,
    /// or an explicit <see cref="PipelineStepConditions.Always"/>, collapses to
    /// null ("no override, always run"). Value-bearing tokens keep a trimmed
    /// value; a value-bearing token with no value also collapses to null since
    /// it can never match.
    /// </summary>
    private static PipelineStepCondition? NormalizeCondition(PipelineStepCondition? condition)
    {
        var when = PipelineStepConditions.Normalize(condition?.When);
        if (when is null || when == PipelineStepConditions.Always) return null;

        var value = string.IsNullOrWhiteSpace(condition?.Value) ? null : condition!.Value!.Trim();
        if (PipelineStepConditions.RequiresValue(when) && value is null) return null;

        return new PipelineStepCondition { When = when, Value = PipelineStepConditions.RequiresValue(when) ? value : null };
    }

    /// <summary>
    /// Sets the per-project permission mode for one CLI
    /// (<see cref="ProjectSettings.CliModes"/>). A null / empty / unknown
    /// <paramref name="mode"/> clears the override so the CLI reverts to the
    /// platform default (YOLO) / global config. Invalid CLI ids are ignored.
    /// </summary>
    public void SetCliMode(string projectName, string cliType, string? mode)
    {
        if (!CliTypes.IsValid(cliType)) return;
        EnsureLoaded();
        var cli = CliTypes.Normalize(cliType);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var map = current.CliModes is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(current.CliModes, StringComparer.OrdinalIgnoreCase);

            // Empty/unknown mode clears the override (revert to default). A valid
            // mode is stored canonically so only known ids ever land on disk.
            if (string.IsNullOrWhiteSpace(mode) || !CliPermissionModes.IsValid(mode))
                map.Remove(cli);
            else
                map[cli] = CliPermissionModes.Normalize(mode);

            _cache[key] = current with { CliModes = map.Count == 0 ? null : map };
            Persist();
        }
        _logger.LogInformation("CLI permission mode for {Cli} set to {Mode} for project {Project}",
            cli, string.IsNullOrWhiteSpace(mode) ? "(default)" : CliPermissionModes.Normalize(mode), projectName);
    }

    /// <summary>
    /// Resolves the effective permission mode for one CLI in one project.
    /// Order: explicit per-project override → detected global CLI config →
    /// platform default (YOLO). The returned resolution carries the concrete
    /// flags the driver will inject, so callers (probe endpoint, UI) can show
    /// exactly what a spawn would do.
    /// </summary>
    public CliPermissionResolution ResolveCliMode(string projectName, string? cliType)
    {
        var cli = CliTypes.Normalize(cliType);
        var settings = Get(projectName);

        if (settings.CliModes != null
            && settings.CliModes.TryGetValue(cli, out var configured)
            && CliPermissionModes.IsValid(configured))
        {
            var mode = CliPermissionModes.Normalize(configured);
            return new CliPermissionResolution
            {
                CliType = cli,
                Mode = mode,
                Source = CliPermissionSources.Project,
                Args = CliPermissionFlags.For(GenericCliExecutionService.CarCliTypeFor(cli), mode),
            };
        }

        var global = TryDetectGlobalMode(cli);
        if (global != null)
        {
            return new CliPermissionResolution
            {
                CliType = cli,
                Mode = global,
                Source = CliPermissionSources.Global,
                Args = CliPermissionFlags.For(GenericCliExecutionService.CarCliTypeFor(cli), global),
            };
        }

        return new CliPermissionResolution
        {
            CliType = cli,
            Mode = CliPermissionModes.Yolo,
            Source = CliPermissionSources.Default,
            Args = CliPermissionFlags.For(GenericCliExecutionService.CarCliTypeFor(cli), CliPermissionModes.Yolo),
        };
    }

    /// <summary>
    /// Sets the per-project context mode for one CLI
    /// (<see cref="ProjectSettings.CliContextModes"/>). A null / empty / unknown
    /// <paramref name="mode"/> clears the override so the CLI reverts to the
    /// platform default (CLEAN). Invalid CLI ids are ignored. T1b / ASS-1742.
    /// </summary>
    public void SetCliContextMode(string projectName, string cliType, string? mode)
    {
        if (!CliTypes.IsValid(cliType)) return;
        EnsureLoaded();
        var cli = CliTypes.Normalize(cliType);
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var map = current.CliContextModes is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(current.CliContextModes, StringComparer.OrdinalIgnoreCase);

            // Empty/unknown mode clears the override (revert to default CLEAN). A
            // valid mode is stored canonically so only known ids land on disk.
            if (string.IsNullOrWhiteSpace(mode) || !CliContextModes.IsValid(mode))
                map.Remove(cli);
            else
                map[cli] = CliContextModes.Normalize(mode);

            _cache[key] = current with { CliContextModes = map.Count == 0 ? null : map };
            Persist();
        }
        _logger.LogInformation("CLI context mode for {Cli} set to {Mode} for project {Project}",
            cli, string.IsNullOrWhiteSpace(mode) ? "(default)" : CliContextModes.Normalize(mode), projectName);
    }

    /// <summary>
    /// Resolves the effective context mode for one CLI in one project / task.
    /// Order: explicit per-task override → per-project override → platform
    /// default (CLEAN). The resolution carries whether the CLI can actually
    /// isolate persistent state (<see cref="CliContextModes.SupportsClean"/>);
    /// a clean selection on a shared-only CLI still resolves to clean here but
    /// the adapter runs it shared (and says so in the T1a panel). T1b / ASS-1742.
    /// </summary>
    public CliContextModeResolution ResolveContextMode(string projectName, string? cliType, string? taskOverride = null)
    {
        var cli = CliTypes.Normalize(cliType);
        // Ask CAR about the descriptor that launches the CLI: since CAR 0.9.0
        // an unknown "gemini" reads as Claude there.
        var supported = CliContextModes.SupportsClean(GenericCliExecutionService.CarCliTypeFor(cli));

        if (!string.IsNullOrWhiteSpace(taskOverride) && CliContextModes.IsValid(taskOverride))
            return new CliContextModeResolution
            {
                CliType = cli,
                Mode = CliContextModes.Normalize(taskOverride),
                Source = CliContextModeSources.Task,
                Supported = supported,
            };

        var settings = Get(projectName);
        if (settings.CliContextModes != null
            && settings.CliContextModes.TryGetValue(cli, out var configured)
            && CliContextModes.IsValid(configured))
            return new CliContextModeResolution
            {
                CliType = cli,
                Mode = CliContextModes.Normalize(configured),
                Source = CliContextModeSources.Project,
                Supported = supported,
            };

        return new CliContextModeResolution
        {
            CliType = cli,
            Mode = CliContextModes.Clean,
            Source = CliContextModeSources.Default,
            Supported = supported,
        };
    }

    private static readonly Regex CodexSandboxModeRegex = new(
        "sandbox_mode\\s*=\\s*\"(?<mode>[a-z-]+)\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Best-effort detection of a CLI's persisted global permission mode.
    /// Only Codex stores a parseable mode (<c>sandbox_mode</c> in
    /// <c>~/.codex/config.toml</c>); the other CLIs keep no comparable
    /// file-based posture, so they return null and resolve to the default.
    /// Returns null when nothing is detected.
    /// </summary>
    private static string? TryDetectGlobalMode(string cli)
    {
        if (!string.Equals(cli, CliTypes.Codex, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return null;
            var configPath = Path.Combine(home, ".codex", "config.toml");
            if (!File.Exists(configPath)) return null;

            var match = CodexSandboxModeRegex.Match(File.ReadAllText(configPath));
            if (!match.Success) return null;

            return match.Groups["mode"].Value.ToLowerInvariant() switch
            {
                "danger-full-access" => CliPermissionModes.Yolo,
                "workspace-write" => CliPermissionModes.WorkspaceWrite,
                "read-only" => CliPermissionModes.ReadOnly,
                _ => null,
            };
        }
        catch
        {
            // A missing / unreadable / malformed global config is not an error:
            // we simply fall through to the platform default.
            return null;
        }
    }

    public void SetAnalysisSchedule(string projectName, string topic, string? cadence)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            var map = current.AnalysisSchedules is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(current.AnalysisSchedules, StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(cadence))
            {
                map.Remove(topic.Trim());
            }
            else
            {
                map[topic.Trim()] = cadence.Trim();
            }
            _cache[key] = current with { AnalysisSchedules = map };
            Persist();
        }
    }

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded) return;
            try
            {
                LoadSettings(ResolveStorePath());
                _loaded = true;
            }
            catch (Exception ex)
            {
                _cache.Clear();
                _own.Clear();
                _logger.LogError(ex, "Unable to load project-settings.json.");
                throw;
            }
        }
    }

    /// <summary>
    /// Move the former flat pipeline configuration into all three coding types.
    /// Planning is intentionally not populated. Typed values win when a
    /// partially migrated file contains both shapes.
    /// </summary>
    private bool MigrateLegacyPipelineSettings()
    {
        var changed = false;
        foreach (var project in _cache.Keys.ToList())
        {
            var current = _cache[project];
            if (current.PipelineSteps is null && current.PipelineStepOrder is null) continue;

            var stepsByType = ClonePipelineStepsByType(current.PipelineStepsByType);
            if (current.PipelineSteps is { Count: > 0 } legacySteps)
            {
                foreach (var type in PipelineTypes.LegacyCodingTypes)
                {
                    var merged = new Dictionary<string, PipelineStepSetting>(
                        legacySteps,
                        StringComparer.OrdinalIgnoreCase);
                    if (stepsByType.TryGetValue(type, out var typed))
                    {
                        foreach (var entry in typed)
                            merged[entry.Key] = entry.Value;
                    }
                    stepsByType[type] = merged;
                }
            }

            var orderByType = current.PipelineStepOrderByType is null
                ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, IReadOnlyList<string>>(
                    current.PipelineStepOrderByType,
                    StringComparer.OrdinalIgnoreCase);
            if (current.PipelineStepOrder is { Count: > 0 } legacyOrder)
            {
                foreach (var type in PipelineTypes.LegacyCodingTypes)
                    orderByType.TryAdd(type, legacyOrder.ToArray());
            }

            _cache[project] = current with
            {
                PipelineSteps = null,
                PipelineStepOrder = null,
                PipelineStepsByType = stepsByType.Count == 0 ? null : stepsByType,
                PipelineStepOrderByType = orderByType.Count == 0 ? null : orderByType,
            };
            changed = true;
        }
        return changed;
    }

    private void Persist(bool requireDurability = false)
    {
        // Every mutation funnels through here, so this is the one place that
        // has to move the version. Callers already hold _lock.
        var path = ResolveStorePath();
        try
        {
            WriteInstallation(path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write project-settings.json at {Path}", path);
            if (requireDurability) throw;
        }
    }

    public void SetTestExecution(string projectName, TestExecutionPolicy? policy)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var settings) ? settings : new ProjectSettings();
            _cache[key] = current with { TestExecution = NormalizeTestExecution(policy) };
            Persist();
        }
        _logger.LogInformation("Staged test policy {Action} for project {Project}",
            policy is null ? "cleared" : "updated", projectName);
    }

    public StackedIntegrationQueueSettings SetStackedIntegrationQueue(
        string projectName, StackedIntegrationQueueSettings value)
    {
        if (value.Width is < 1 or > StackedIntegrationQueueSettings.MaxWidth)
            throw new ArgumentOutOfRangeException(nameof(value), "Stacked integration queue width must be between 1 and 64.");
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var prior = _cache.GetValueOrDefault(key);
            _cache[key] = (prior ?? new ProjectSettings()) with { StackedIntegrationQueue = value };
            try { Persist(requireDurability: true); }
            catch
            {
                if (prior is null) _cache.Remove(key);
                else _cache[key] = prior;
                throw;
            }
        }
        return value;
    }

    /// <summary>
    /// AGT-3965: stores <c>testing.strategy</c>. A known strategy is stored as
    /// chosen, fast included, so a later default change does not move it. Null
    /// clears the section, and the project resolves to the default again. The
    /// former <c>perCard</c> and <c>mode</c> values are derived, never stored.
    /// Returns the effective values before and after this mutation, captured
    /// under the settings lock so callers can audit without a separate read.
    /// </summary>
    public (string OldStrategy, string NewStrategy) SetTestingStrategy(string projectName, string? strategy)
    {
        var normalized = strategy is null ? null : TestingStrategies.Normalize(strategy)
            ?? throw new ArgumentException($"Unknown testing strategy '{strategy}'.", nameof(strategy));
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var settings) ? settings : new ProjectSettings();
            var oldStrategy = TestingStrategies.Resolve(EffectiveLocked(key, null));
            SaveOwnLocked(key, current with
            {
                Testing = normalized is null ? null : new ProjectTestingSettings { Strategy = normalized },
            },
                nameof(ProjectSettings.Testing));
            _logger.LogInformation("Testing strategy set to {Strategy} for project {Project}",
                normalized ?? $"default ({TestingStrategies.Default})", projectName);
            return (oldStrategy, TestingStrategies.Resolve(EffectiveLocked(key, null)));
        }
    }

    /// <summary>
    /// AGT-3400 S4: stores <c>review.package</c>. <c>off</c> clears the section,
    /// so a project that never set it keeps byte-identical settings. The caller
    /// accepts only implemented modes.
    /// </summary>
    public void SetReviewPackage(string projectName, string mode)
    {
        var normalized = AgentStudio.TaskServer.Contracts.ReviewPackageModes.Normalize(mode)
            ?? throw new ArgumentException($"Unknown review package mode '{mode}'.", nameof(mode));
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var settings) ? settings : new ProjectSettings();
            _cache[key] = current with
            {
                Review = normalized == AgentStudio.TaskServer.Contracts.ReviewPackageModes.Off
                    ? null : new ProjectReviewSettings { Package = normalized },
            };
            Persist();
            _logger.LogInformation("Review package mode set to {Mode} for project {Project}",
                normalized, projectName);
        }
    }

    /// <summary>
    /// AGT-2749/AGT-2843: per-project override of the build/test gate-run
    /// budget (<see cref="ProjectSettings.BuildTestGateTimeoutSeconds"/>). Null
    /// clears the override so <see cref="AgentStudio.Gates.GateRunBudgetPolicy"/>
    /// sizes the budget from history or the platform default instead.
    /// </summary>
    public void SetBuildTestGateTimeoutSeconds(string projectName, int? seconds)
    {
        EnsureLoaded();
        var clamped = seconds is { } value ? Math.Max(1, value) : (int?)null;
        lock (_lock)
        {
            var key = ResolveAliasLocked(projectName);
            var current = _cache.TryGetValue(key, out var s) ? s : new ProjectSettings();
            _cache[key] = current with { BuildTestGateTimeoutSeconds = clamped };
            Persist();
        }
        _logger.LogInformation(
            "Build/test gate-run budget override set to {Seconds} for project {Project}",
            clamped?.ToString() ?? "cleared", projectName);
    }

    private static TestExecutionPolicy? NormalizeTestExecution(TestExecutionPolicy? policy)
    {
        if (policy is null) return null;
        static IReadOnlyList<string>? Clean(IReadOnlyList<string>? values)
        {
            var cleaned = (values ?? []).Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return cleaned.Count == 0 ? null : cleaned;
        }

        var laneLevels = (policy.LaneLevels ?? new Dictionary<string, string>())
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
            .ToDictionary(pair => pair.Key.Trim(), pair => TestExecutionLevels.Normalize(pair.Value),
                StringComparer.OrdinalIgnoreCase);
        var rules = (policy.ImpactRules ?? [])
            .Select(rule => rule with
            {
                PathPrefixes = Clean(rule.PathPrefixes) ?? [],
                TestCommands = Clean(rule.TestCommands) ?? [],
                Reason = string.IsNullOrWhiteSpace(rule.Reason) ? null : rule.Reason.Trim(),
            })
            .Where(rule => rule.PathPrefixes.Count > 0 && rule.TestCommands.Count > 0)
            .ToList();
        var folderMap = (policy.FolderToTestProjects ?? [])
            .Where(row => !string.IsNullOrWhiteSpace(row.Folder))
            .Select(row => row with
            {
                Folder = row.Folder.Trim().Replace('\\', '/').TrimEnd('/'),
                Module = string.IsNullOrWhiteSpace(row.Module) ? null : row.Module.Trim(),
                TestProjects = Clean(row.TestProjects) ?? [],
            })
            .ToList();
        return policy with
        {
            LaneLevels = laneLevels.Count == 0 ? null : laneLevels,
            ContinuousCommands = Clean(policy.ContinuousCommands),
            ImpactRules = rules.Count == 0 ? null : rules,
            FolderToTestProjects = folderMap.Count == 0 ? null : folderMap,
            MappedSourceRoots = Clean(policy.MappedSourceRoots),
            TestHubHistoryPath = string.IsNullOrWhiteSpace(policy.TestHubHistoryPath)
                ? null : policy.TestHubHistoryPath.Trim(),
        };
    }

    private void PersistStrict()
    {
        var path = ResolveStorePath();
        try
        {
            WriteInstallation(path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write project-settings.json at {Path}", path);
            throw new ProjectPersistenceException(
                $"Could not persist project settings at '{path}'.", ex);
        }
    }

    private string ResolveAliasLocked(string projectName)
    {
        var current = projectName;
        for (var i = 0; i < 16 && _aliases.TryGetValue(current, out var target); i++)
        {
            if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase)) break;
            current = target;
        }
        return current;
    }

    private void UpdateAliasesAfterRenameLocked(string previous, string current)
    {
        if (string.Equals(previous, current, StringComparison.OrdinalIgnoreCase)) return;

        _aliases.Remove(current);
        foreach (var alias in _aliases
                     .Where(pair => string.Equals(pair.Value, previous, StringComparison.OrdinalIgnoreCase))
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _aliases[alias] = current;
        }
        _aliases.Remove(previous);
        _aliases[previous] = current;
    }

    private string ResolveStorePath()
    {
        var taskRepo = _config["TaskRepository"];
        if (!string.IsNullOrWhiteSpace(taskRepo))
            return Path.Combine(taskRepo, "project-settings.json");

        return _localState.Combine("agent-taskboard", "project-settings.json");
    }
}
