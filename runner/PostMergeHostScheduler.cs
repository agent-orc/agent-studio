using AgentStudio.CliHosting;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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

/// <summary>Pulls project-scoped custody before observing or running an after-merge window.</summary>
public sealed class PostMergeHostScheduler(Func<HttpClient> createClient, string stateDirectory,
    Func<int> maxSlots, IReadOnlyList<string> stateDirectories, TimeProvider clock,
    Func<CoverageHostLoad> probeHost, Action<string> log, RunnerOptions? hostOptions = null)
{
    internal Action<string?>? AdmissionChanged { get; init; }
    internal Action<bool>? CodingCapacityReserved { get; init; }
    internal Func<string?>? MemoryRefusal { get; init; }
    internal Func<string, CancellationToken, Task<(int ExitCode, bool TimedOut, string Output)>>? CommandExecutor { get; init; }
    private string? _waitingProject;
    private DateTimeOffset? _reservationConfirmedAt;
    private readonly object _capacityGate = new();
    private readonly Dictionary<string, string> _refusals = [];
    private readonly object _refusalGate = new();
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<PostMergeProjectTarget, DateTimeOffset> _deniedRepositories = [];
    internal static readonly IReadOnlyDictionary<string, string?> GitEnvironment = new Dictionary<string, string?>() { ["GIT_TERMINAL_PROMPT"] = "0" };

    /// <summary>
    /// AGT-5237: a coding reservation that no scheduler decision has confirmed for
    /// longer than the window run limit plus this margin is released.
    /// </summary>
    internal static readonly TimeSpan ReservationLimit = PostMergeDeadline.WindowRunLimit + TimeSpan.FromMinutes(30);

    public const int DefaultWindowMinutes = 30;
    public const int NightlyRunsPerDay = 1;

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
            () => client.HostMaxParallelism, StateDirectories(), TimeProvider.System, () =>
            {
                var load = CoverageRunCommand.ProbeHost(StateDirectories());
                return load with { ActiveSlots = Math.Max(occupiedSlots(), load.ActiveSlots) };
            }, log, options)
        {
            AdmissionChanged = reason => client.PostMergeAdmissionRefusal = reason,
            CodingCapacityReserved = reserved => client.PostMergeCapacityReserved = reserved,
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
            client.PostMergeCapacityReserved = false;
        }
    }

    /// <summary>
    /// AGT-5237: releases a stale reservation also while a tick does not return,
    /// so a hung step cannot keep coding capacity reserved.
    /// </summary>
    internal async Task WatchReservationAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, clock, ct);
                ReleaseStaleReservation();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>
    /// Releases the reservation when no scheduler decision has confirmed it within
    /// <see cref="ReservationLimit"/>. A waiting window confirms it on every poll.
    /// </summary>
    internal bool ReleaseStaleReservation()
    {
        lock (_capacityGate)
        {
            if (_waitingProject is not { } project || _reservationConfirmedAt is not { } confirmed) return false;
            var age = clock.GetUtcNow() - confirmed;
            if (age <= ReservationLimit) return false;
            ReleaseReservation(null);
            log($"post-merge project={project}: coding reservation released, unconfirmed for {age.TotalMinutes:0} minutes, "
                + $"longer than the run limit plus margin of {ReservationLimit.TotalMinutes:0} minutes");
            return true;
        }
    }

    private void Reserve(string projectId)
    {
        lock (_capacityGate)
        {
            _waitingProject ??= projectId;
            _reservationConfirmedAt = clock.GetUtcNow();
            CodingCapacityReserved?.Invoke(true);
        }
    }

    /// <summary>Releases the reservation now, of any project when <paramref name="projectId"/> is null.</summary>
    private void ReleaseReservation(string? projectId)
    {
        lock (_capacityGate)
        {
            if (_waitingProject is null || projectId is not null && _waitingProject != projectId) return;
            _waitingProject = null;
            _reservationConfirmedAt = null;
            CodingCapacityReserved?.Invoke(false);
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
        finally { CodingCapacityReserved?.Invoke(_waitingProject is not null && !ct.IsCancellationRequested); }
    }

    private Task<T> Request<T>(Func<CancellationToken, Task<T>> request, CancellationToken ct, TimeSpan? limit = null)
        => PostMergeDeadline.RequestAsync(request, clock, ct, limit);

    private async Task TickProjectsAsync(string? activeProjectId, CancellationToken ct, Action? requestWindowCapacity = null)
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
        await RunPassAsync(projects.OrderByDescending(project => project.ProjectId == _waitingProject), "window");
        if (!placementOnly && _waitingProject is null) await RunPassAsync(nightlyCandidates, "nightly");

        async Task RunPassAsync(IEnumerable<PostMergeProjectTarget> targets, string mode)
        {
            foreach (var project in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (hostOptions is { } host && IsDrained(host)) break;
                if (project.ProjectId == activeProjectId) continue;
                try
                {
                    var outcome = await TryRunAsync(project, mode, activeProjectId, requestWindowCapacity, ct);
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
        Action? requestWindowCapacity, CancellationToken ct)
    {
        var placementOnly = activeProjectId is not null;
        var activeRunRefusal = placementOnly ? $"run of {activeProjectId} active" : null;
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
                OnWindowNeedsCodingCapacity = () =>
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
                        Reserve(project.ProjectId);
                    }
                    // A due window can still preempt a nightly run.
                    requestWindowCapacity?.Invoke();
                },
                OnCodingCapacityAcquired = ReleaseCapacityReservation,
            };

        var worker = Command(mode, output);
        var journal = placementOnly ? null : worker.RecoveryJournal();
        var nightly = mode == "nightly";
        var recoveryOnly = nightly && !NightlyHours(clock.GetUtcNow());
        if (nightly && (journal is not null && journal.Started.Kind != mode || recoveryOnly && journal is null))
            return ProjectOutcome.None;

        var load = probeHost();
        var capacityUnavailable = load.ActiveSlots >= maxSlots() || PostMergeCodingShare.Refusal(load.ActiveSlots, maxSlots()) is not null
            || MemoryRefusal?.Invoke() is not null
            || load.LoadPerCore > CoverageRunOptions.DefaultMaxLoadPerCore;
        using var response = await Request(token => http.PostAsJsonAsync(StateUrl(project.ProjectId) + "/claim",
            new PostMergeClaimRequest(project.RepositoryUrl, project.Branch, tip, load.ActiveSlots,
                load.LoadPerCore, journal?.Owner) { PlacementOnly = placementOnly || capacityUnavailable }, token), ct);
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
        using var yieldToWindow = nightly && !grant.PlacementOnly ? new CancellationTokenSource() : null;
        var renew = RenewAsync(http, project.ProjectId, lifetime, progress);
        var executing = false;
        try
        {
            if (placementOnly && !grant.PlacementOnly || hostOptions is not null && IsDrained(hostOptions))
                return ProjectOutcome.None;
            if (nightly)
            {
                var now = clock.GetUtcNow();
                var state = await Request(token => ReadStateAsync(http, StateUrl(project.ProjectId), token), lifetime.Token);
                recoveryOnly = !NightlyHours(now) || !NeedsNightly(state, now);
                if (recoveryOnly && (journal is null || grant.PlacementOnly)) return ProjectOutcome.None;
            }
            executing = true;
            await ExecuteAsync(lifetime.Token);
            executing = false;
            // AGT-5237: the run's end releases its reservation unless the run is waiting for
            // coding capacity again. An interrupted or timed-out run never keeps it.
            if (!needsCapacity || progress.InterruptionReason is not null) ReleaseCapacityReservation();
            if (yieldToWindow?.IsCancellationRequested == true) return ProjectOutcome.YieldedToWindow;
            if (nightly || placementOnly) return ProjectOutcome.None;
            if (journal?.Started.Kind == "nightly") return ProjectOutcome.NightlyCandidate;
            var completedAt = clock.GetUtcNow();
            return NightlyHours(completedAt) && NeedsNightly(
                await Request(token => ReadStateAsync(http, StateUrl(project.ProjectId), token), lifetime.Token), completedAt)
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

        async Task ExecuteAsync(CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, yieldToWindow?.Token ?? default);
            // The command owns the execution deadline and settles its journal before releasing the checkout.
            var observation = ObserveActiveAsync(deadline.Token);
            Action? yieldNightly = yieldToWindow is null ? null : yieldToWindow.Cancel;
            var otherProjects = grant.PlacementOnly ? Task.CompletedTask
                : ObserveOtherProjectsAsync(project.ProjectId, deadline.Token, yieldNightly);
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

    private static bool NightlyHours(DateTimeOffset now)
        => now.TimeOfDay >= new TimeSpan(2, 15, 0) && now.TimeOfDay < new TimeSpan(6, 15, 0);

    private static bool NeedsNightly(PostMergeProjectState? state, DateTimeOffset now)
        => state is not null && state.Runs.Count(run => run.Kind == "nightly"
            && run.StartedAtUtc.UtcDateTime.Date == now.UtcDateTime.Date
            && run.Status is "green" or "red") < NightlyRunsPerDay;

    private static string StateUrl(string projectId) => $"api/runner/post-merge/projects/{Uri.EscapeDataString(projectId)}";

    private async Task ObserveOtherProjectsAsync(string activeProjectId, CancellationToken ct, Action? requestWindowCapacity)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, clock, ct);
                if (hostOptions is { } host && IsDrained(host)) return;
                try { await TickProjectsAsync(activeProjectId, ct, requestWindowCapacity); }
                catch (Exception exception) when (!ct.IsCancellationRequested
                    && exception is HttpRequestException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
                {
                    log($"post-merge discovery failed: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task RenewAsync(HttpClient http, string projectId, CancellationTokenSource lifetime, PostMergeRunProgress progress)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, clock, lifetime.Token);
                using var response = await Request(token => http.PostAsync(StateUrl(projectId) + "/grant", null, token), lifetime.Token, TimeSpan.FromSeconds(20));
                EnsureAccepted(response, "grant renewal");
            }
        }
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
