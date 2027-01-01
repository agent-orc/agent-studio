using AgentStudio.CliHosting;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// AGT-4234: how much of the coding host a post-merge suite may start beside.
/// The suite runs on the coding host only while at most this share of its
/// coding slots is in use; above it the run waits, also when its window is due,
/// and says so in its waiting reason. Gate capacity (AGT-4075) stays the way a
/// due run avoids waiting on a busy coding host.
/// </summary>
public static class PostMergeCodingShare
{
    public const double MaximumBusyShare = 0.5;

    /// <summary>The waiting reason, or null when the post-merge run may start.</summary>
    public static string? Refusal(int activeSlots, int maxSlots)
    {
        if (maxSlots <= 0 || activeSlots <= maxSlots * MaximumBusyShare) return null;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"coding slots {activeSlots}/{maxSlots} in use, above the post-merge share of {MaximumBusyShare * 100:0}%");
    }
}

/// <summary>
/// AGT-5344: the coding-host conditions a post-merge run waits for, each named
/// with its current value and limit. Share and slot ceiling count only
/// <see cref="CoverageHostLoad.ReservableSlots"/>, the slots of this runner that
/// a reservation can hold. Slots of other runners, reviews and gates on the
/// machine cannot be freed by this host; load and memory guard the machine.
/// </summary>
public static class PostMergeCodingAdmission
{
    public static string? Share(CoverageHostLoad host, int maxSlots, bool requiresEmptyContainer = false)
    {
        var occupied = host.ReservableSlots;
        if (requiresEmptyContainer && !PostMergeSchedulingPolicy.ContainerIdle(occupied))
        {
            var cards = occupied == 1 ? "coding card" : "coding cards";
            return FormattableString.Invariant($"container is busy: {occupied} {cards} running, the check needs an empty container");
        }
        return PostMergeCodingShare.Refusal(occupied, maxSlots);
    }

    /// <summary>Slot ceiling and load, which a due window is promoted past.</summary>
    public static string? SlotsOrLoad(CoverageHostLoad host, int maxSlots,
        double maxLoadPerCore = PostMergeClaimProtocol.MaxLoadPerCore)
    {
        var slots = PostMergeSchedulingPolicy.CodingSlotsFull(host.ReservableSlots, maxSlots)
            ? $"coding slots {host.ReservableSlots}/{maxSlots} in use, no free coding slot" : null;
        var load = PostMergeSchedulingPolicy.LoadAboveLimit(host.LoadPerCore, maxLoadPerCore)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"load/core {host.LoadPerCore:0.00}, above the limit of {maxLoadPerCore:0.00}")
            : null;
        return slots is null || load is null ? slots ?? load : $"{slots}; {load}";
    }

    /// <summary>What a due window waits for, from the host sample its admission was decided on.</summary>
    internal static PostMergeCapacityWait Wait(string? condition, CoverageHostLoad host, int maxSlots, bool memoryRefuses,
        double maxLoadPerCore = PostMergeClaimProtocol.MaxLoadPerCore, bool requiresEmptyContainer = false)
        => new(condition ?? "coding host has no execution capacity",
            OtherRefuses: memoryRefuses || Share(host, maxSlots, requiresEmptyContainer) is not null
                || PostMergeSchedulingPolicy.CodingSlotsFull(host.ReservableSlots, maxSlots),
            LoadRefuses: PostMergeSchedulingPolicy.LoadAboveLimit(host.LoadPerCore, maxLoadPerCore));
}

/// <summary>
/// AGT-5532: the condition a due window waits for, and whether the load refuses it
/// or another condition (slot share, slot ceiling or memory) does.
/// </summary>
internal readonly record struct PostMergeCapacityWait(string Condition, bool OtherRefuses, bool LoadRefuses)
{
    /// <summary>AGT-5652: the interrupted run whose recovery waits, or null for a due window.</summary>
    public string? RecoveryRunId { get; init; }
}

/// <summary>Pulls project-scoped custody before observing or running an after-merge window.</summary>
public sealed class PostMergeHostScheduler(Func<HttpClient> createClient, string stateDirectory,
    Func<int> maxSlots, IReadOnlyList<string> stateDirectories, TimeProvider clock,
    Func<CoverageHostLoad> probeHost, Action<string> log, RunnerOptions? hostOptions = null)
{
    internal Action<string?>? AdmissionChanged { get; init; }
    /// <summary>The reservation's waiting condition, null when no coding capacity is reserved.</summary>
    internal Action<string?>? CodingCapacityReserved { get; init; }
    internal Func<string?>? MemoryRefusal { get; init; }
    internal Func<string, CancellationToken, Task<(int ExitCode, bool TimedOut, string Output)>>? CommandExecutor { get; init; }
    private readonly bool _dedicated = hostOptions?.PostMergeDedicated == true;
    private readonly bool _reservesCodingCapacity = PostMergeSchedulingPolicy.ReservesCodingCapacity(
        hostOptions?.PostMergeDedicated == true, hostOptions?.CheckContainer is not null);
    private readonly double _maxLoadPerCore = hostOptions?.PostMergeMaxLoadPerCore ?? PostMergeClaimProtocol.MaxLoadPerCore;
    private string? _waitingProject;
    private string? _waitingCondition;
    private DateTimeOffset? _reservedSince;
    private DateTimeOffset? _loadWaitSince;
    private string? _yieldedProject;
    private DateTimeOffset? _yieldedAt;
    private readonly object _capacityGate = new();
    private readonly Dictionary<string, string> _refusals = [];
    private readonly object _refusalGate = new();
    /// <summary>The logged reason per project whose interrupted run waits for a coding slot (AGT-5652).</summary>
    private readonly ConcurrentDictionary<string, string> _recoveryWaits = new();
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<PostMergeProjectTarget, DateTimeOffset> _deniedRepositories = [];
    internal static readonly IReadOnlyDictionary<string, string?> GitEnvironment = new Dictionary<string, string?>() { ["GIT_TERMINAL_PROMPT"] = "0" };

    public const int DefaultWindowMinutes = 30;

    private enum ProjectOutcome { None, NightlyCandidate, YieldedToWindow }

    internal static HttpClient CreateClient(RunnerOptions options, string clientId, HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? TaskServerClient.CreateServiceHandler(options), disposeHandler: handler is null)
        {
            BaseAddress = new Uri((options.PostMergeStateUrl ?? options.ServerUrl).TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(2),
        };
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-Principal-Consumer-Id", options.RunnerId);
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-Client-Id", clientId);
        if (options.HostCertificateFile is null && string.IsNullOrWhiteSpace(options.AuthTokenFile) && !string.IsNullOrWhiteSpace(options.AuthToken))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AuthToken);
        return http;
    }

    public static async Task RunForHostAsync(RunnerOptions options, TaskServerClient client,
        Func<int> occupiedSlots, Action<string> log, CancellationToken ct,
        Func<string?>? memoryRefusal = null)
    {
        using var handler = TaskServerClient.CreateServiceHandler(options);
        HttpClient CreateInstanceClient()
        {
            var http = CreateClient(options, client.ClientId, handler);
            http.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, client.RunnerInstanceId);
            return http;
        }
        var parent = Path.GetDirectoryName(Path.GetFullPath(options.StateDir))!;
        IReadOnlyList<string> StateDirectories()
        {
            var configured = (Environment.GetEnvironmentVariable("COVERAGE_RUN_STATE_DIRS") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var siblings = Directory.Exists(parent) ? Directory.GetDirectories(parent) : [];
            var serviceParent = Path.GetDirectoryName(parent);
            var serviceStates = serviceParent is not null && Directory.Exists(serviceParent)
                ? Directory.GetDirectories(serviceParent).Select(directory =>
                    Path.Combine(directory, Path.GetFileName(options.StateDir))).Where(Directory.Exists)
                : [];
            return configured.Concat(siblings).Concat(serviceStates).Append(options.StateDir).Distinct().ToArray();
        }

        var scheduler = new PostMergeHostScheduler(CreateInstanceClient, options.StateDir,
            () => client.HostMaxParallelism, StateDirectories(), TimeProvider.System,
            HostProbe(occupiedSlots, StateDirectories), log, options)
        {
            AdmissionChanged = reason => client.PostMergeAdmissionRefusal = reason,
            CodingCapacityReserved = condition => client.PostMergeReservation = condition,
            MemoryRefusal = memoryRefusal,
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reservationWatch = scheduler.WatchReservationAsync(stop.Token);
        try
        {
            while (!ct.IsCancellationRequested && !IsDrained(options))
            {
                try
                {
                    await scheduler.TickAsync(ct);
                    await Task.Delay(PollInterval, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
                {
                    log($"post-merge discovery failed: {exception.GetType().Name}: {exception.Message}");
                    try { await Task.Delay(PollInterval, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                }
            }
        }
        finally
        {
            stop.Cancel();
            await reservationWatch;
            client.PostMergeReservation = null;
        }
    }

    /// <summary>
    /// The host as a post-merge run sees it: <see cref="CoverageHostLoad.ActiveSlots"/>
    /// counts every slot under the machine's runner state directories, while
    /// <see cref="CoverageHostLoad.CodingSlots"/> holds only this runner's coding
    /// slots, which the coding share and the reservation both cover (AGT-5344).
    /// </summary>
    internal static Func<CoverageHostLoad> HostProbe(Func<int> occupiedSlots, Func<IReadOnlyList<string>> stateDirectories)
        => () =>
        {
            var load = CoverageRunCommand.ProbeHost(stateDirectories());
            var coding = occupiedSlots();
            return load with { ActiveSlots = Math.Max(coding, load.ActiveSlots), CodingSlots = coding };
        };

    /// <summary>
    /// Ends an overdue reservation also while a tick does not return, so a hung
    /// step cannot keep coding capacity reserved (AGT-5237).
    /// </summary>
    internal async Task WatchReservationAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, clock, ct);
                YieldOverdueReservation();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>
    /// AGT-5344: releases a reservation that has kept coding slots closed for
    /// <see cref="PostMergeSchedulingPolicy.CodingReservationBound"/> without its window starting, or that has
    /// waited for the load alone for <see cref="PostMergeSchedulingPolicy.LoadReservationBound"/> (AGT-5532).
    /// The host then takes coding work again until <see cref="PostMergeSchedulingPolicy.YieldEnds"/>; the window
    /// keeps its place first in the poll order and may still start in that time when capacity allows.
    /// </summary>
    internal bool YieldOverdueReservation()
    {
        lock (_capacityGate)
        {
            if (_waitingProject is not { } project || _reservedSince is not { } since) return false;
            var now = clock.GetUtcNow();
            if (PostMergeSchedulingPolicy.ReservationBoundReached(since, _loadWaitSince, now) is not { } bound) return false;
            var condition = _waitingCondition;
            ReleaseReservation(null);
            _yieldedProject = project;
            _yieldedAt = now;
            log(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"post-merge project={project}: coding reservation yielded after {(now - since).TotalMinutes:0} minutes without a start "
                + $"(bound {bound.TotalMinutes:0} minutes), waiting for: {condition}; "
                + $"coding work resumes until {PostMergeSchedulingPolicy.YieldEnds(now):yyyy-MM-ddTHH:mm:ssZ}, the window keeps its place"));
            return true;
        }
    }

    /// <summary>The project whose reservation yielded, while its yield lasts.</summary>
    private string? YieldedProject()
    {
        lock (_capacityGate)
        {
            if (_yieldedAt is { } yieldedAt && clock.GetUtcNow() >= PostMergeSchedulingPolicy.YieldEnds(yieldedAt)) ClearYield(null);
            return _yieldedProject;
        }
    }

    private void ClearYield(string? projectId)
    {
        lock (_capacityGate)
        {
            if (projectId is not null && _yieldedProject != projectId) return;
            _yieldedProject = null;
            _yieldedAt = null;
        }
    }

    /// <summary>Reserves or confirms coding capacity for a window waiting for <paramref name="wait"/>.</summary>
    private void Reserve(string projectId, PostMergeCapacityWait wait)
    {
        lock (_capacityGate)
        {
            if (_waitingProject is null)
            {
                if (YieldedProject() is not null) return;
                _waitingProject = projectId;
                _reservedSince = _reservesCodingCapacity ? clock.GetUtcNow() : null;
            }
            // The current sample counts first: a slot condition that refuses again restarts the load wait.
            if (_waitingProject == projectId)
            {
                _waitingCondition = wait.Condition;
                _loadWaitSince = PostMergeSchedulingPolicy.LoadWaitSince(_loadWaitSince, wait.OtherRefuses, wait.LoadRefuses,
                    clock.GetUtcNow());
            }
            if (YieldOverdueReservation()) return;
            PublishReservation();
        }
    }

    private void PublishReservation() => CodingCapacityReserved?.Invoke(_reservedSince is null ? null : _waitingCondition);

    /// <summary>Releases the reservation now, of any project when <paramref name="projectId"/> is null.</summary>
    private void ReleaseReservation(string? projectId)
    {
        lock (_capacityGate)
        {
            if (_waitingProject is null || projectId is not null && _waitingProject != projectId) return;
            _waitingProject = null;
            _waitingCondition = null;
            _reservedSince = null;
            _loadWaitSince = null;
            CodingCapacityReserved?.Invoke(null);
        }
    }

    internal static bool IsDrained(RunnerOptions options)
        => options.HostAdapter
            ? HostRoleDrainControl.ReadRequest(options.StateDir, "coding") is not null
            : CodingDrainGuard.ReadRequest(options.StateDir) is not null;

    public async Task TickAsync(CancellationToken ct)
    {
        try { await TickProjectsAsync(activeProjectId: null, ct); }
        catch { ReleaseReservation(null); throw; }
        finally
        {
            lock (_capacityGate)
            {
                if (ct.IsCancellationRequested) CodingCapacityReserved?.Invoke(null);
                else PublishReservation();
            }
        }
    }

    private Task<T> Request<T>(Func<CancellationToken, Task<T>> request, CancellationToken ct, TimeSpan? limit = null)
        => PostMergeDeadline.RequestAsync(request, clock, ct, limit);

    private async Task TickProjectsAsync(string? activeProjectId, CancellationToken ct,
        Action? requestWindowCapacity = null, string? activeKind = null)
    {
        if (hostOptions is { } options && (!options.PostMergeEnabled || IsDrained(options)))
        {
            ReleaseReservation(null);
            return;
        }
        using var http = createClient();
        var projects = await Request(token => http.GetFromJsonAsync<PostMergeProjectTarget[]>("api/runner/post-merge/projects", token), ct) ?? [];
        var placementOnly = activeProjectId is not null;
        var nightlyCandidates = new List<PostMergeProjectTarget>();
        if (!placementOnly && _waitingProject is not null && projects.All(project => project.ProjectId != _waitingProject))
            ReleaseReservation(null);
        if (!placementOnly && YieldedProject() is { } yielded && projects.All(project => project.ProjectId != yielded))
            ClearYield(yielded);
        // A yielded window keeps its place among windows. Discovery supplies the
        // cross-project order, and the current grant decides the actual run kind.
        var first = _waitingProject ?? YieldedProject();
        await RunPassAsync(projects.OrderByDescending(project => project.NightlyPriority)
            .ThenByDescending(project => project.ProjectId == first), "window");
        if (!placementOnly && _waitingProject is null && YieldedProject() is null) await RunPassAsync(nightlyCandidates, "nightly");

        async Task RunPassAsync(IEnumerable<PostMergeProjectTarget> targets, string mode)
        {
            foreach (var project in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (hostOptions is { } host && IsDrained(host)) break;
                if (project.ProjectId == activeProjectId) continue;
                try
                {
                    var outcome = await TryRunAsync(project, mode, activeProjectId, activeKind, requestWindowCapacity, ct);
                    if (outcome == ProjectOutcome.YieldedToWindow) break;
                    if (outcome == ProjectOutcome.NightlyCandidate)
                        nightlyCandidates.Add(project);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
                {
                    ReleaseReservation(project.ProjectId);
                    ReportRefusal(project.ProjectId, exception.Message);
                }
                catch (Exception exception)
                {
                    ReleaseReservation(project.ProjectId);
                    log($"post-merge project={project.ProjectId}: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }

    private async Task<ProjectOutcome> TryRunAsync(PostMergeProjectTarget project, string mode, string? activeProjectId,
        string? activeKind, Action? requestWindowCapacity, CancellationToken ct)
    {
        var placementOnly = activeProjectId is not null;
        var activeRunRefusal = placementOnly ? $"run of {activeProjectId} active" : null;
        if (activeKind == "nightly") activeRunRefusal = $"nightly run of {activeProjectId} active";
        if (!System.Text.RegularExpressions.Regex.IsMatch(project.ProjectId, "^PROJ-[0-9]{3,}$"))
            throw new IOException("Post-merge target has an invalid stable project ID.");

        // Each project grant has a dedicated client so concurrent observations, receipts
        // and renewals always carry the grant for the project they address.
        using var http = createClient();
        var checkout = Path.Combine(stateDirectory, "post-merge", project.ProjectId);
        using var output = TextWriter.Synchronized(new HostLogWriter(line => log($"post-merge project={project.ProjectId}: {line}")));
        var progress = new PostMergeRunProgress(Guid.NewGuid().ToString("N"), clock, output.WriteLine);
        var tip = await ProbeRepositoryAsync(project, ct);
        if (tip is null || hostOptions is { } host && IsDrained(host))
        {
            ReleaseReservation(project.ProjectId);
            return ProjectOutcome.None;
        }
        var needsCapacity = false;
        var reservationSkipped = false;
        var overdue = false;
        PostMergeHostJournal? journal = null;
        void ReleaseCapacityReservation() => ReleaseReservation(project.ProjectId);
        PostMergeRunCommand Command(string mode, TextWriter writer)
            => new(new PostMergeRunOptions(project.Project, checkout, http.BaseAddress!.ToString(),
                project.Branch, "origin", "", mode, PostMergeRunPlan.DefaultMaxMerges,
                TimeSpan.FromMinutes(DefaultWindowMinutes), maxSlots(), stateDirectories, false)
            {
                RepositoryUrl = project.RepositoryUrl, RecordSkips = false, UseGateCapacity = true,
                StateProjectId = project.ProjectId,
            }, writer, clock, http, probeHost, hostOptions)
            {
                Progress = progress, ObservedTip = tip, MemoryRefusal = MemoryRefusal, CommandExecutor = CommandExecutor,
                PlacementOnlyReason = activeRunRefusal,
                PriorityNightly = overdue,
                OnRunNeedsCodingCapacity = wait =>
                {
                    if (activeRunRefusal is not null)
                    {
                        reservationSkipped = true;
                        ReleaseCapacityReservation();
                        ReportRefusal(project.ProjectId, $"post-merge waiting: {activeRunRefusal}");
                    }
                    else
                    {
                        needsCapacity = true;
                        if (wait.RecoveryRunId is { } runId) ReportRecoveryWait(project.ProjectId, runId, wait.Condition);
                        Reserve(project.ProjectId, wait);
                    }
                    // A due window can still preempt a nightly run; an interrupted nightly cannot.
                    if (journal?.Started.Kind != "nightly") requestWindowCapacity?.Invoke();
                },
                OnCodingCapacityAcquired = () =>
                {
                    ReleaseCapacityReservation();
                    ClearYield(project.ProjectId);
                },
            };

        var planRefused = hostOptions?.CheckContainer?.RefusedProject == project.ProjectId;
        // The poll can reach the bound before the watchdog. Yield before renewing the dedicated request.
        if (_dedicated) YieldOverdueReservation();
        var dedicated = PostMergeSchedulingPolicy.RequestsDedicatedWindow(
            _dedicated, planRefused, YieldedProject() == project.ProjectId);
        if (activeRunRefusal is not null && dedicated)
            activeRunRefusal = $"{PostMergeClaimProtocol.DedicatedHostWait(hostOptions!.Hostname)}: {activeRunRefusal}";

        var worker = Command(mode, output);
        // Also beside another project's run: the owner lets this host deliver a stored result (AGT-5652).
        journal = worker.RecoveryJournal();
        var nightly = mode == "nightly";
        var recoveryOnly = false;
        if (nightly && journal is not null && journal.Started.Kind != mode) return ProjectOutcome.None;

        var load = probeHost();
        var capacityUnavailable = planRefused
            || PostMergeCodingAdmission.Share(load, maxSlots(), hostOptions?.CheckContainer is not null) is not null
            || PostMergeCodingAdmission.SlotsOrLoad(load, maxSlots(), _maxLoadPerCore) is not null
            || MemoryRefusal?.Invoke() is not null;
        var term = PostMergeLeaseTerm.Send(clock, PostMergeClaimProtocol.GrantDuration);
        using var response = await Request(token => http.PostAsJsonAsync(StateUrl(project.ProjectId) + "/claim",
            new PostMergeClaimRequest(project.RepositoryUrl, project.Branch, tip, load.ReservableSlots,
                load.LoadPerCore, journal?.Owner)
            {
                PlacementOnly = placementOnly || capacityUnavailable,
                MaxLoadPerCore = _maxLoadPerCore, Dedicated = dedicated,
            }, token), ct);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
        {
            if (Refusal(response) is { } refusal) ReportRefusal(project.ProjectId, "claim: " + refusal);
            ReleaseReservation(project.ProjectId);
            return ProjectOutcome.None;
        }
        EnsureAccepted(response, "claim");
        if (!placementOnly) ReportRefusal(project.ProjectId, null);
        var grant = await response.Content.ReadFromJsonAsync<PostMergeGrant>(ct)
            ?? throw new IOException("Post-merge claim response was empty.");

        http.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, grant.Id);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renew = RenewAsync(http, project.ProjectId, term.Until(grant.ExpiresAtUtc), lifetime, progress);
        var executing = false;
        try
        {
            if (placementOnly && !grant.PlacementOnly || hostOptions is not null && IsDrained(hostOptions))
                return ProjectOutcome.None;
            if (!placementOnly && (nightly || PostMergeNightlySchedule.DayHasOpened(clock.GetUtcNow())))
            {
                var state = await Request(token => ReadStateAsync(http, StateUrl(project.ProjectId), token), lifetime.Token)
                    ?? throw new IOException("Post-merge state was unavailable.");
                var schedule = PostMergeNightlySchedule.Decide(state, clock.GetUtcNow());
                overdue = journal is null ? schedule.TakesPriority
                    : journal.Started.Kind == "nightly" && schedule.Overdue && journal.Terminal is null;
                if (overdue)
                {
                    nightly = true;
                    worker = Command("nightly", output);
                }
                else if (nightly)
                {
                    recoveryOnly = !schedule.Eligible;
                    if (recoveryOnly && (journal is null || grant.PlacementOnly)) return ProjectOutcome.None;
                }
            }
            using var yieldToWindow = nightly && !overdue && !grant.PlacementOnly ? new CancellationTokenSource() : null;
            executing = true;
            await ExecuteAsync(lifetime.Token, yieldToWindow);
            executing = false;
            // AGT-5237: the run's end releases its reservation unless the run is waiting for
            // coding capacity again. An interrupted or timed-out run never keeps it.
            if (!needsCapacity || progress.InterruptionReason is not null) ReleaseCapacityReservation();
            if (!needsCapacity && !placementOnly) _recoveryWaits.TryRemove(project.ProjectId, out _);
            if (yieldToWindow?.IsCancellationRequested == true) return ProjectOutcome.YieldedToWindow;
            if (nightly || placementOnly) return ProjectOutcome.None;
            if (journal?.Started.Kind == "nightly")
            {
                // The capacity its recovery waited for is here, so a yield must not hold back the nightly pass.
                if (!grant.PlacementOnly) ClearYield(project.ProjectId);
                // Only an unfinished command needs a second grant outside routine hours.
                return !grant.PlacementOnly && (journal.Terminal is null || PostMergeNightlySchedule.InHours(clock.GetUtcNow()))
                    ? ProjectOutcome.NightlyCandidate : ProjectOutcome.None;
            }
            return PostMergeNightlySchedule.InHours(clock.GetUtcNow())
                ? ProjectOutcome.NightlyCandidate : ProjectOutcome.None;
        }
        finally
        {
            if (executing) ReleaseCapacityReservation();
            if (placementOnly && !reservationSkipped) ReportRefusal(project.ProjectId, null);
            lifetime.Cancel();
            try { await renew; }
            finally
            {
                try
                {
                    using var released = await Request(token => http.PostAsync(StateUrl(project.ProjectId) + "/grant?release=true", null, token),
                        CancellationToken.None, TimeSpan.FromSeconds(10));
                    released.EnsureSuccessStatusCode();
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or TimeoutException)
                { log($"post-merge project={project.ProjectId}: grant release failed, waiting for expiry"); }
            }
        }

        async Task ExecuteAsync(CancellationToken token, CancellationTokenSource? yieldToWindow)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, yieldToWindow?.Token ?? default);
            // The command owns the execution deadline and settles its journal before releasing the checkout.
            var observation = ObserveActiveAsync(deadline.Token);
            Action? yieldNightly = yieldToWindow is null ? null : yieldToWindow.Cancel;
            var otherProjects = grant.PlacementOnly ? Task.CompletedTask
                : ObserveOtherProjectsAsync(project.ProjectId, nightly ? "nightly" : "window", deadline.Token, yieldNightly);
            try
            {
                await worker.ExecuteAsync(deadline.Token, placementOnly: grant.PlacementOnly,
                    deferNightlyRecovery: !nightly, recoveryOnly: recoveryOnly);
            }
            catch (OperationCanceledException) when (yieldToWindow?.IsCancellationRequested == true && !token.IsCancellationRequested)
            {
                log($"post-merge project={project.ProjectId}: nightly yielded coding capacity to a due window");
            }
            finally
            {
                deadline.Cancel();
                await Task.WhenAll(observation, otherProjects);
            }
        }

        async Task ObserveActiveAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(PollInterval, clock, token);
                    if (progress.InterruptionReason is not null) return;
                    log($"post-merge project={project.ProjectId}: {progress.Describe()}");
                    try { await Command("window", TextWriter.Null).ExecuteAsync(token, observeOnly: true); }
                    catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
                    { ReportRefusal(project.ProjectId, exception.Message); }
                    catch (Exception exception) when (!token.IsCancellationRequested)
                    { log($"post-merge project={project.ProjectId}: active window observation failed: {exception.GetType().Name}"); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static string StateUrl(string projectId) => $"api/runner/post-merge/projects/{Uri.EscapeDataString(projectId)}";

    private async Task ObserveOtherProjectsAsync(string activeProjectId, string activeKind, CancellationToken ct, Action? requestWindowCapacity)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, clock, ct);
                if (hostOptions is { } host && IsDrained(host)) return;
                try { await TickProjectsAsync(activeProjectId, ct, requestWindowCapacity, activeKind); }
                catch (Exception exception) when (!ct.IsCancellationRequested
                    && exception is HttpRequestException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
                {
                    log($"post-merge discovery failed: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task RenewAsync(HttpClient http, string projectId, PostMergeLeaseTerm term,
        CancellationTokenSource lifetime, PostMergeRunProgress progress)
    {
        var renewal = new PostMergeRenewal("grant renewal", PollInterval, clock,
            line => log($"post-merge project={projectId}: {line}"), async (limit, token) =>
            {
                var sent = PostMergeLeaseTerm.Send(clock, PostMergeClaimProtocol.GrantDuration);
                using var response = await Request(stop => http.PostAsync(StateUrl(projectId) + "/grant", null, stop), token, limit);
                EnsureAccepted(response, "grant renewal");
                return sent.Until(await ReadExpiryAsync(response, token));
            });
        try { await renewal.RunAsync(term, lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            var reason = $"grant renewal failed: {exception.Message}";
            progress.Interrupt(reason);
            log($"post-merge project={projectId}: {reason}");
            lifetime.Cancel();
            throw;
        }
    }

    /// <summary>The expiry of an accepted renewal, or null when the answer names none.</summary>
    private static async Task<DateTimeOffset?> ReadExpiryAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<PostMergeGrant>(await response.Content.ReadAsStringAsync(ct),
                System.Text.Json.JsonSerializerOptions.Web)?.ExpiresAtUtc;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Logs why a recovery waits, once per reason. A changed measurement is not a new reason.</summary>
    private void ReportRecoveryWait(string projectId, string runId, string condition)
    {
        var reason = System.Text.RegularExpressions.Regex.Replace(condition, "[0-9]+", "#");
        if (_recoveryWaits.TryGetValue(projectId, out var logged) && logged == reason) return;
        _recoveryWaits[projectId] = reason;
        log($"post-merge project={projectId}: recovery of run {runId} waits for a coding slot: {condition}");
    }

    private void ReportRefusal(string projectId, string? reason)
    {
        lock (_refusalGate)
        {
            if (reason is null)
            {
                if (!_refusals.Remove(projectId)) return;
            }
            else
            {
                if (_refusals.GetValueOrDefault(projectId) == reason) return;
                _refusals[projectId] = reason;
                log($"post-merge project={projectId}: {reason}");
            }
            AdmissionChanged?.Invoke(_refusals.Select(pair => $"{pair.Key} {pair.Value}").FirstOrDefault());
        }
    }

    private static string? Refusal(HttpResponseMessage response)
        => response.Headers.TryGetValues(PostMergeClaimProtocol.RefusalHeader, out var values)
            && values.FirstOrDefault() is { Length: > 0 and <= 200 } reason ? reason : null;

    internal static void EnsureAccepted(HttpResponseMessage response, string operation)
    {
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new HttpRequestException($"{operation} (409): {Refusal(response) ?? "Studio refused post-merge custody."}",
                null, response.StatusCode);
        response.EnsureSuccessStatusCode();
    }

    internal static async Task<PostMergeProjectState?> ReadStateAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        EnsureAccepted(response, "state read");
        return await response.Content.ReadFromJsonAsync<PostMergeProjectState>(ct);
    }

    private async Task<string?> ProbeRepositoryAsync(PostMergeProjectTarget project, CancellationToken ct)
    {
        var knownDenied = _deniedRepositories.TryGetValue(project, out var retryAt);
        if (knownDenied && clock.GetUtcNow() < retryAt) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var probe = await ProcessRunner.RunAsync("git",
                ["ls-remote", "--exit-code", "--refs", "--",
                    RepositoryCredentialRouting.RepositoryUrl(project.RepositoryUrl), "refs/heads/" + project.Branch],
                environment: GitEnvironment, isolateProcessGroup: OperatingSystem.IsLinux(), ct: timeout.Token);
            var tip = probe.StdOut.Split('\t', 2)[0];
            if (probe.Success && tip.Length == 40 && tip.All(Uri.IsHexDigit))
            {
                _deniedRepositories.Remove(project);
                return tip;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        _deniedRepositories[project] = clock.GetUtcNow().AddMinutes(5);
        if (!knownDenied) log($"post-merge project={project.ProjectId}: repository access unavailable for the integration branch");
        return null;
    }

    private sealed class HostLogWriter(Action<string> writeLine) : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void WriteLine(string? value) => writeLine(value ?? string.Empty);
    }
}
