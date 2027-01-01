using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

public sealed record RemoteQueueStarvationItem
{
    public string TaskKey { get; init; } = "";
    public string TaskId { get; init; } = "";
    public string ProjectName { get; init; } = "";
    public string Title { get; init; } = "";
    public DateTime EnteredLaneAt { get; init; }
    public RemoteDispatchRejection? LastRejection { get; init; }
    public string? BlockReasonCode { get; init; }
    public string? BlockReason { get; init; }
    /// <summary>
    /// AGT-4815: the claim skips this card for a refusal that holds on the next
    /// poll while free slots exist and a claimable card waits.
    /// </summary>
    public bool ClaimSkipped { get; init; }
    /// <summary>
    /// AGT-4815: for a claimable card that waits while free slots exist, the
    /// skipped cards of its project the claim passes over. Empty otherwise.
    /// </summary>
    public IReadOnlyList<string> WaitsBehind { get; init; } = [];
}

public sealed record RemoteQueueStarvationSnapshot
{
    public bool Active { get; init; }
    public int WaitingTaskCount { get; init; }
    public int AvailableSlots { get; init; }
    public int ThresholdMinutes { get; init; }
    public bool ClaimProgressStalled { get; init; }
    public DateTime? LastSuccessfulClaimAt { get; init; }
    public bool HasRejections { get; init; }
    public int BuildProfileGateBlockedTaskCount { get; init; }
    public DateTime? OldestEnteredLaneAt { get; init; }
    public DateTime ObservedAt { get; init; }
    public IReadOnlyList<RemoteQueueStarvationItem> Items { get; init; } = [];
    /// <summary>AGT-4815: keys of the returned cards the claim skips while a claimable card waits.</summary>
    public IReadOnlyList<string> ClaimSkippedTaskKeys { get; init; } = [];
    /// <summary>Acute signal: <c>limited</c>, <c>paused</c>, <c>stalled</c>, or null.</summary>
    public string? Signal { get; init; }
    public IReadOnlyList<ProviderLimitStatus> ProviderLimits { get; init; } = [];
    public IReadOnlyList<RunnerPickupPause> PickupPauses { get; init; } = [];
    /// <summary>AGT-3948: coding hosts whose provider-auth binding is latched indeterminate.</summary>
    public IReadOnlyList<ProviderAuthLatch> ProviderAuthLatches { get; init; } = [];
    /// <summary>AGT-3948: what the operator does about <see cref="ProviderAuthLatches"/>; null without one.</summary>
    public string? OperatorAction { get; init; }
}

public sealed record RunnerPickupPause(
    string ProjectName,
    string Reason,
    DateTime? PausedAt,
    DateTime? AutoResumeAt);

/// <summary>
/// AGT-4815: claim refusals whose cause holds on the next poll of the same
/// runner. The claim scan skips such a card and offers the next one; the
/// watchdog names it when a claimable card waits while free slots exist.
/// </summary>
public static class RemoteClaimDurableRefusal
{
    public const string LinkedIntegrationConflict = "linked-integration-conflict";
    public const string HostCapabilityMissing = "host-capability-missing";
    public const string LeaseAcquireRefused = "lease-acquire-refused";
    /// <summary>The reason prefix of a lease acquire the attempt authority or the conflict owner holds.</summary>
    public const string HeldPrefix = "Lease acquire refused: Held:";

    public static bool Is(RemoteDispatchRejection? rejection) => rejection is not null
        && (rejection.Code is LinkedIntegrationConflict or HostCapabilityMissing
            || rejection.Code == LeaseAcquireRefused
            && rejection.Reason.StartsWith(HeldPrefix, StringComparison.Ordinal));
}

/// <summary>Pure policy for the ready-queue starvation watchdog.</summary>
public static class RemoteQueueStarvationPolicy
{
    internal const string RunnerClaimHold = "runner-claim-hold";

    /// <summary>
    /// AGT-4815: how long an unrefused Ready card may wait beside skipped cards
    /// before it counts as passed over. Runners poll every few seconds.
    /// </summary>
    public static readonly TimeSpan ClaimableGrace = TimeSpan.FromMinutes(2);

    public static RemoteQueueStarvationSnapshot Evaluate(
        DateTime now,
        TimeSpan threshold,
        IEnumerable<TaskInfo> tasks,
        Func<string, ProjectSettings> projectSettings,
        TaskReferenceIndex references,
        IEnumerable<ClientIdentity> runners,
        bool allowsLocalCoding = false,
        bool denyAllLocalRuns = false,
        IReadOnlyDictionary<string, TaskIntegrationStatus>? integration = null,
        Func<string, RunnerClaimHoldDto?>? claimHoldForRunner = null,
        Func<string, RunnerBindingBlock?>? bindingBlockForProject = null)
    {
        var liveRunners = runners
            .Where(runner => RemoteRunnerLiveness.IsLive(runner, now))
            .ToList();
        var admittingRunners = liveRunners.Where(runner => runner.DrainRequestedAt is null)
            .Select(runner => (Runner: runner, Hold: claimHoldForRunner?.Invoke(runner.Id)))
            .ToArray();
        var availableSlots = admittingRunners.Where(entry => entry.Hold is null)
            .Sum(entry => Math.Max(0, entry.Runner.RunnerAvailableSlots ?? 0));
        var heldRunners = admittingRunners.Where(entry => entry.Hold is not null).ToArray();

        string? DescribeHostHolds(TaskInfo task)
        {
            var settings = projectSettings(task.ProjectName);
            var held = heldRunners.Where(entry => ProjectExecutionPolicy.IsAssignedRemote(
                settings, entry.Runner.Id, entry.Runner.DisplayName))
                .Select(entry => $"{entry.Runner.DisplayName} {entry.Hold!.Code} since {entry.Hold.Since:O}: {entry.Hold.Reason}")
                .ToArray();
            return held.Length == 0 ? null : string.Join(", ", held);
        }
        var lastSuccessfulClaimAt = liveRunners
            .Where(runner => runner.RunnerLastClaimAt is not null)
            .Select(runner => runner.RunnerLastClaimAt!.Value.ToUniversalTime())
            .OrderByDescending(claimedAt => claimedAt)
            .Cast<DateTime?>()
            .FirstOrDefault();

        var routedReadyTasks = tasks
            // AGT-4782: a parked card waits by the operator's choice, not for a runner.
            .Where(task => task.State == TaskStates.Ready && !task.Fixture && task.OperatorPark is null)
            .Where(task =>
            {
                var settings = projectSettings(task.ProjectName);
                var location = ProjectExecutionPolicy.ResolveExecutionLocation(settings);
                return (location != ExecutionLocations.Local
                        || !allowsLocalCoding
                           && (denyAllLocalRuns || WorktreeRunPolicy.RequiresWorktree(task.Mode)))
                       && ProjectExecutionPolicy.AllowsAutomaticPickup(settings)
                       && AgentTypes.IsAutoPickupEligible(task.Agent)
                       && !TaskSlugs.IsHumanDecisionNeeded(task.Id)
                       && (!settings.IntakeEnabled.GetValueOrDefault()
                           || task.Phase == LifecyclePhases.IntakePassed)
                       && !BriefCheckGate.Holds(task)
                       && !references.EvaluateWaitsOn(task, integration, settings.IntegrationBranch).Blocked;
            })
            .ToList();
        var oldestEligibleAt = routedReadyTasks
            .Select(task => task.EnteredLaneAt.ToUniversalTime())
            .OrderBy(enteredAt => enteredAt)
            .Cast<DateTime?>()
            .FirstOrDefault();
        var progressReferenceAt = lastSuccessfulClaimAt ?? oldestEligibleAt;
        var claimProgressStalled = progressReferenceAt is { } referenceAt
                                   && now - referenceAt >= threshold;

        // AGT-5675: the claim passes over these projects without a refusal.
        var bindingBlocks = routedReadyTasks.Select(task => task.ProjectName).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(project => project, project => bindingBlockForProject?.Invoke(project), StringComparer.OrdinalIgnoreCase);
        var candidates = routedReadyTasks
            .Select(task => (Task: task, Gate: BuildProfileGate.Evaluate(
                projectSettings(task.ProjectName).BuildProfile), Binding: bindingBlocks[task.ProjectName],
                LocalPlacementBlocked: ProjectExecutionPolicy.ResolveExecutionLocation(projectSettings(task.ProjectName))
                    == ExecutionLocations.Local && !allowsLocalCoding
                    && (denyAllLocalRuns || WorktreeRunPolicy.RequiresWorktree(task.Mode))))
            .ToList();
        // AGT-4815: a card the claim skips for a refusal that holds, beside a
        // claimable card that has waited past the grace while slots are free,
        // is acute before the age threshold: the claim should offer the card behind.
        List<TaskInfo> skipped = availableSlots > 0
            ? candidates.Where(candidate => candidate.Binding is null
                    && RemoteClaimDurableRefusal.Is(candidate.Task.RemoteDispatchRejection))
                .Select(candidate => candidate.Task).ToList()
            : [];
        var claimable = candidates
            .Where(candidate => skipped.Count > 0
                && candidate.Gate.AllowsPickup && !candidate.LocalPlacementBlocked && candidate.Binding is null
                && candidate.Task.RemoteDispatchRejection is null
                && now - candidate.Task.EnteredLaneAt.ToUniversalTime() >= ClaimableGrace)
            .Select(candidate => candidate.Task.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (claimable.Count == 0) skipped = [];
        var skippedIds = skipped.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> SkippedIn(string project) => skipped
            .Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase))
            .OrderBy(task => task.Order).ThenBy(task => task.EnteredLaneAt)
            .Select(task => task.Key ?? task.TaskKey ?? task.Id)
            .ToArray();

        var items = candidates
            .Where(candidate => !candidate.Gate.AllowsPickup
                           || candidate.LocalPlacementBlocked
                           || candidate.Binding is not null
                           || candidate.Task.RemoteDispatchRejection is not null
                           || claimable.Contains(candidate.Task.Id)
                           || (claimProgressStalled
                               && now - candidate.Task.EnteredLaneAt.ToUniversalTime() >= threshold))
            .OrderBy(candidate => candidate.Task.EnteredLaneAt)
            .Select(candidate =>
            {
                var item = new RemoteQueueStarvationItem
                {
                    TaskKey = candidate.Task.Key ?? candidate.Task.TaskKey ?? candidate.Task.Id,
                    TaskId = candidate.Task.Id,
                    ProjectName = candidate.Task.ProjectName,
                    Title = candidate.Task.Title,
                    EnteredLaneAt = candidate.Task.EnteredLaneAt,
                    LastRejection = candidate.Task.RemoteDispatchRejection,
                    BlockReasonCode = candidate.LocalPlacementBlocked ? RemoteExecutionRequirement.Code
                        : candidate.Binding is not null ? PickupHoldMechanisms.RunnerProjectBinding
                        : !candidate.Gate.AllowsPickup ? "build-profile-gate"
                        : candidate.Task.RemoteDispatchRejection is { Code: "host-disk-pressure" } disk ? disk.Code
                        : candidate.Task.RemoteDispatchRejection is { IsCompletionPending: true } completion ? completion.Code : null,
                    BlockReason = candidate.LocalPlacementBlocked
                        ? $"Project {candidate.Task.ProjectName} is placed at local execution, but local agent execution is disabled on this orchestrator."
                        : candidate.Binding is { } binding ? binding.Reason
                        : !candidate.Gate.AllowsPickup ? candidate.Gate.Reason
                        : candidate.Task.RemoteDispatchRejection is { Code: "host-disk-pressure" } pressure ? pressure.Reason
                        : candidate.Task.RemoteDispatchRejection is { IsCompletionPending: true } pending ? $"{pending.Code}: {pending.Reason}" : null,
                    ClaimSkipped = skippedIds.Contains(candidate.Task.Id),
                    WaitsBehind = claimable.Contains(candidate.Task.Id) ? SkippedIn(candidate.Task.ProjectName) : [],
                };
                if (item.BlockReason is null && item.LastRejection is null && item.WaitsBehind.Count == 0
                    && DescribeHostHolds(candidate.Task) is { } reason)
                    return item with { BlockReasonCode = RunnerClaimHold, BlockReason = reason };
                return item;
            })
            .ToList();
        var hasRejections = items.Any(item => item.LastRejection is not null);

        return new RemoteQueueStarvationSnapshot
        {
            Active = items.Count > 0
                     && (availableSlots > 0 || items.Any(item =>
                         item.BlockReasonCode is "build-profile-gate" or RemoteExecutionRequirement.Code or RunnerClaimHold
                             or PickupHoldMechanisms.RunnerProjectBinding)),
            WaitingTaskCount = items.Count,
            AvailableSlots = availableSlots,
            ThresholdMinutes = Math.Max(1, (int)Math.Ceiling(threshold.TotalMinutes)),
            ClaimProgressStalled = claimProgressStalled,
            LastSuccessfulClaimAt = lastSuccessfulClaimAt,
            HasRejections = hasRejections,
            BuildProfileGateBlockedTaskCount = items.Count(item =>
                string.Equals(item.BlockReasonCode, "build-profile-gate", StringComparison.Ordinal)),
            OldestEnteredLaneAt = items.FirstOrDefault()?.EnteredLaneAt,
            ObservedAt = now,
            Items = items,
            ClaimSkippedTaskKeys = SkippedTaskKeys(items),
            Signal = items.Count > 0 ? "stalled" : null,
        };
    }

    internal static IReadOnlyList<string> SkippedTaskKeys(IEnumerable<RemoteQueueStarvationItem> items)
        => items.Where(item => item.ClaimSkipped).Select(item => item.TaskKey).ToArray();
}

/// <summary>
/// AGT-3948: names a latched provider-auth binding on the Ready cards its
/// refusal blocks, so the watchdog reports the cause and the restart instead of
/// a bare capability mismatch.
/// </summary>
public static class RemoteQueueStarvationLatchOverlay
{
    public static RemoteQueueStarvationSnapshot Apply(
        RemoteQueueStarvationSnapshot snapshot, IReadOnlyList<ProviderAuthLatch> latches)
    {
        var coding = latches.Where(latch => latch.Role == "coding").ToArray();
        if (coding.Length == 0) return snapshot;
        // The refusing runner's own latch first; any latched host otherwise.
        ProviderAuthLatch? Blocking(RemoteQueueStarvationItem item)
            => item.BlockReasonCode is null && item.LastRejection is { } rejection
                ? coding.Where(latch => rejection.Capability == latch.CapabilityKey
                        || rejection.Reason.Contains($"'{latch.CapabilityKey}'", StringComparison.Ordinal))
                    .OrderByDescending(latch => latch.RunnerId == rejection.RunnerId)
                    .FirstOrDefault()
                : null;
        var items = snapshot.Items
            .Select(item => Blocking(item) is { } latch
                ? item with
                {
                    BlockReasonCode = ProviderAuthLatchPolicy.Cause,
                    BlockReason = ProviderAuthLatchPolicy.Describe(latch),
                }
                : item)
            .ToArray();
        return snapshot with
        {
            Items = items,
            ProviderAuthLatches = coding,
            OperatorAction = ProviderAuthLatchPolicy.OperatorActions(coding),
        };
    }
}

/// <summary>
/// Pure server projection that overlays provider and pickup admission state on
/// the queue watchdog. Provider limits and breaker pauses are acute even when
/// there is no Ready-card starvation row to display.
/// </summary>
public static class RemoteQueueStarvationVisibility
{
    public static RemoteQueueStarvationSnapshot Project(
        RemoteQueueStarvationSnapshot snapshot,
        IReadOnlyList<RemoteQueueStarvationItem> visibleItems,
        IReadOnlyList<ProjectRunnerStatus> visibleStatuses)
    {
        var providerLimits = visibleStatuses
            .SelectMany(project => project.ProviderLimits)
            .GroupBy(limit => limit.CliType, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(limit => limit.LimitedUntil).First())
            .OrderBy(limit => limit.CliType, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var pickupPauses = visibleStatuses
            .Where(project => string.Equals(project.ModeSource, "circuit-breaker", StringComparison.OrdinalIgnoreCase))
            .Where(project => project.Mode is "manual" or "paused")
            .Select(project => new RunnerPickupPause(
                project.ProjectName,
                project.BreakerReason ?? project.ModeReason ?? "infra circuit breaker",
                project.ModeChangedAt,
                project.BreakerCooldownUntil))
            .ToList();
        var signal = providerLimits.Count > 0
            ? "limited"
            : pickupPauses.Count > 0
                ? "paused"
                : visibleItems.Count > 0 ? "stalled" : null;

        return snapshot with
        {
            Active = providerLimits.Count > 0
                     || pickupPauses.Count > 0
                     || (visibleItems.Count > 0
                         && (snapshot.AvailableSlots > 0 || visibleItems.Any(item =>
                             item.BlockReasonCode is "build-profile-gate" or PickupHoldMechanisms.RunnerProjectBinding))),
            WaitingTaskCount = visibleItems.Count,
            HasRejections = visibleItems.Any(item => item.LastRejection is not null),
            BuildProfileGateBlockedTaskCount = visibleItems.Count(item =>
                string.Equals(item.BlockReasonCode, "build-profile-gate", StringComparison.Ordinal)),
            OldestEnteredLaneAt = visibleItems.FirstOrDefault()?.EnteredLaneAt,
            Items = visibleItems,
            ClaimSkippedTaskKeys = RemoteQueueStarvationPolicy.SkippedTaskKeys(visibleItems),
            Signal = signal,
            ProviderLimits = providerLimits,
            PickupPauses = pickupPauses,
        };
    }
}

/// <summary>
/// Detects remote Ready cards that stop making progress while a live Runner
/// continues to report free capacity. Acute transitions are visible both to
/// the board endpoint and as warning-level structured events.
/// </summary>
public sealed class RemoteQueueStarvationWatchdog : BackgroundService
{
    public const int DefaultThresholdMinutes = 30;
    public const int DefaultIntervalSeconds = 30;

    private readonly TaskScannerService _scanner;
    private readonly ProjectSettingsService _settings;
    private readonly ClientIdentityStore _clients;
    private readonly IConfiguration _configuration;
    private readonly ILogger<RemoteQueueStarvationWatchdog> _logger;
    private readonly TaskRunnerService? _runner;
    private readonly TaskListGitProjectionCache? _dependencyGitProjection;
    private readonly V1ReviewExecutorRegistry? _executors;
    private readonly RemoteClaimDecisionLog? _claimDecisions;
    private readonly object _gate = new();
    private RemoteQueueStarvationSnapshot _current = new() { ObservedAt = DateTime.UtcNow };
    private string? _warningSignature;
    private DateTime? _lastWarningAt;

    public RemoteQueueStarvationWatchdog(
        TaskScannerService scanner,
        ProjectSettingsService settings,
        ClientIdentityStore clients,
        IConfiguration configuration,
        ILogger<RemoteQueueStarvationWatchdog> logger,
        TaskRunnerService? runner = null,
        TaskListGitProjectionCache? dependencyGitProjection = null,
        V1ReviewExecutorRegistry? executors = null,
        RemoteClaimDecisionLog? claimDecisions = null)
    {
        _executors = executors;
        _claimDecisions = claimDecisions;
        _scanner = scanner;
        _settings = settings;
        _clients = clients;
        _configuration = configuration;
        _logger = logger;
        _runner = runner;
        _dependencyGitProjection = dependencyGitProjection;
    }

    public RemoteQueueStarvationSnapshot Current
    {
        get { lock (_gate) return _current; }
    }

    public RemoteQueueStarvationSnapshot Refresh(DateTime? nowUtc = null)
    {
        var now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        var thresholdMinutes = Math.Clamp(
            _configuration.GetValue<int?>("RemoteQueueStarvation:ThresholdMinutes")
            ?? DefaultThresholdMinutes,
            1,
            24 * 60);
        var snapshot = _scanner.GetLiveSnapshotWithReferenceIndex();
        var targets = snapshot.References.DependencyTargets(snapshot.Live.Where(task => task.State == TaskStates.Ready));
        var integration = _dependencyGitProjection?.ReadDependencyIntegration(targets);
        var next = RemoteQueueStarvationPolicy.Evaluate(
            now,
            TimeSpan.FromMinutes(thresholdMinutes),
            // AGT-5281: a card its paused goal holds waits by the owner's choice, not for a runner.
            snapshot.Live.Where(task => _runner?.GoalPickup(task)?.Admit != false),
            _settings.Get,
            snapshot.References,
            _clients.ListAll(),
            _runner?.AllowsLocalCoding == true,
            SecurityProfiles.IsNetworked(_configuration),
            integration,
            id => _executors?.CurrentClaimHold(id, now),
            project => _runner?.RunnerBinding(project));
        if (_executors is not null)
            next = RemoteQueueStarvationLatchOverlay.Apply(next,
                ProviderAuthLatchPolicy.Detect(_executors.ListCapabilitySnapshots(), now));

        lock (_gate)
        {
            PublishLogTransition(_current, next, now);
            _current = next;
            return _current;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        RefreshSafely();
        var intervalSeconds = Math.Clamp(
            _configuration.GetValue<int?>("RemoteQueueStarvation:IntervalSeconds")
            ?? DefaultIntervalSeconds,
            5,
            15 * 60);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                RefreshSafely();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("remote-ready-starvation-watchdog-stopped");
        }
    }

    private void RefreshSafely()
    {
        try
        {
            Refresh();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "remote-ready-starvation-watchdog-failed");
        }
    }

    internal void PublishLogTransition(
        RemoteQueueStarvationSnapshot previous,
        RemoteQueueStarvationSnapshot next,
        DateTime now)
    {
        if (!next.Active)
        {
            if (previous.Active)
            {
                _logger.LogInformation("remote-ready-starvation-recovered");
                _claimDecisions?.StarvationRecovered();
            }
            _warningSignature = null;
            _lastWarningAt = null;
            return;
        }

        var signature = string.Join(',', next.Items.Select(item => item.BlockReasonCode == RemoteQueueStarvationPolicy.RunnerClaimHold
            ? $"{item.TaskKey}:{item.BlockReasonCode}" : $"{item.TaskKey}:{item.BlockReasonCode}:{item.BlockReason}"));
        var repeatDue = _lastWarningAt is null || now - _lastWarningAt >= TimeSpan.FromMinutes(30);
        if (string.Equals(signature, _warningSignature, StringComparison.Ordinal) && !repeatDue)
            return;

        _logger.LogWarning(
            "remote-ready-starvation waitingTasks={WaitingTaskCount} availableSlots={AvailableSlots} oldestEnteredLaneAt={OldestEnteredLaneAt} lastSuccessfulClaimAt={LastSuccessfulClaimAt} rejectedTasks={RejectedTaskCount} skippedTasks={SkippedTasks} causes={Causes} operatorAction={OperatorAction}",
            next.WaitingTaskCount,
            next.AvailableSlots,
            next.OldestEnteredLaneAt,
            next.LastSuccessfulClaimAt,
            next.Items.Count(item => item.LastRejection is not null),
            next.ClaimSkippedTaskKeys.Count == 0 ? "none" : string.Join(',', next.ClaimSkippedTaskKeys),
            RemoteQueueStarvationCauses.Describe(next.Items),
            next.OperatorAction ?? "none");
        _claimDecisions?.Starvation(next.WaitingTaskCount, next.AvailableSlots,
            next.Items.Select(item => new RemoteClaimStarvationCause(item.ProjectName, item.TaskKey,
                RemoteQueueStarvationCauses.Cause(item))).ToArray(), next.OperatorAction);
        _warningSignature = signature;
        _lastWarningAt = now;
    }
}

/// <summary>
/// AGT-4692: the <c>causes=</c> field of the starvation line. Every waiting
/// card names its cause: a block reason when one is set, otherwise the last
/// runner refusal (for example <c>quota-wait codex Weekly</c>), otherwise that
/// no claim has refused it yet, so a quiet stall no longer reads as a dead runner.
/// </summary>
public static class RemoteQueueStarvationCauses
{
    public const string NoRefusalRecorded = "no claim refusal recorded";

    public static string Describe(IEnumerable<RemoteQueueStarvationItem> items)
        => string.Join("; ", items.Select(item => $"{item.TaskKey}: {Cause(item)}"));

    public static string Cause(RemoteQueueStarvationItem item)
    {
        if (item.BlockReason is not null)
            return item.ClaimSkipped ? $"{SkippedByClaim}, {item.BlockReason}" : item.BlockReason;
        if (item.LastRejection is not { } rejection)
            return item.WaitsBehind.Count > 0
                ? $"claimable, not offered while the claim skips {string.Join(", ", item.WaitsBehind)}"
                : NoRefusalRecorded;
        var cause = rejection.IsQuotaWait ? $"{rejection.Cause} ({rejection.Reason})" : $"{rejection.Code}: {rejection.Reason}";
        return item.ClaimSkipped ? $"{SkippedByClaim}, {cause}" : cause;
    }

    /// <summary>AGT-4815: prefix of the cause of a card the claim skips while a claimable card waits.</summary>
    public const string SkippedByClaim = "skipped by the claim";
}

public static class RemoteQueueStarvationEndpoints
{
    public static void MapRemoteQueueStarvationEndpoints(this WebApplication app)
    {
        app.MapGet("/api/runner/queue-starvation", (
            HttpContext context,
            RemoteQueueStarvationWatchdog watchdog,
            ProjectRegistry projects,
            TaskRunnerService runner) =>
        {
            var snapshot = watchdog.Refresh();
            var status = runner.GetStatus();
            var human = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal;
            bool CanSee(string project) => human is null
                || ProjectAccessAuthorization.Allows(human.User, project, projects);

            var visibleItems = snapshot.Items
                .Where(item => CanSee(item.ProjectName))
                .ToList();
            var visibleStatuses = status.Projects.Values
                .Where(project => CanSee(project.ProjectName))
                .ToList();
            return Results.Ok(RemoteQueueStarvationVisibility.Project(snapshot, visibleItems, visibleStatuses));
        });
    }
}
