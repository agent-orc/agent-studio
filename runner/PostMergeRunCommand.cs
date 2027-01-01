using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed record PostMergeRunOptions(string Project, string Checkout, string ServerUrl,
    string Branch, string Remote, string TokenFile, string Mode, int MaxMerges,
    TimeSpan Window, int MaxSlots, IReadOnlyList<string> StateDirectories, bool DryRun)
{
    public string? RepositoryUrl { get; init; }
    public string? StateProjectId { get; init; }
    public bool RecordSkips { get; init; } = true;
    public bool UseGateCapacity { get; init; }
    public bool GateExecution { get; init; }
    public string? PinnedTipSha { get; init; }
    public string? RunId { get; init; }

    public static PostMergeRunOptions Parse(IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?> environment)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var dryRun = false;
        for (var index = 0; index < args.Count; index++)
        {
            if (args[index] == "--dry-run") { dryRun = true; continue; }
            if (args[index] is not ("--project" or "--checkout" or "--server" or "--branch"
                or "--remote" or "--token-file" or "--mode" or "--max-merges"
                or "--window-minutes" or "--free-slots") || ++index >= args.Count)
                throw new ArgumentException($"Unknown or incomplete post-merge option '{args[index - (index == args.Count ? 1 : 0)]}'.");
            if (!values.TryAdd(args[index - 1], args[index]))
                throw new ArgumentException($"{args[index - 1]} is given more than once.");
        }
        string? Get(string flag, string key) => values.GetValueOrDefault(flag)
            ?? environment.GetValueOrDefault(key);
        var project = Get("--project", "POST_MERGE_PROJECT")
            ?? throw new ArgumentException("Set POST_MERGE_PROJECT.");
        var checkout = Get("--checkout", "POST_MERGE_CHECKOUT")
            ?? throw new ArgumentException("Set POST_MERGE_CHECKOUT.");
        var server = Get("--server", "POST_MERGE_SERVER_URL")
            ?? throw new ArgumentException("Set POST_MERGE_SERVER_URL.");
        var tokenFile = Get("--token-file", "POST_MERGE_TOKEN_FILE")
            ?? (dryRun ? string.Empty : throw new ArgumentException("Set POST_MERGE_TOKEN_FILE."));
        var mode = Get("--mode", "POST_MERGE_MODE") ?? "window";
        if (mode is not ("window" or "nightly")) throw new ArgumentException("Mode must be window or nightly.");
        static int Positive(string? value, int fallback, string name)
            => value is null ? fallback : int.TryParse(value, out var parsed) && parsed > 0
                ? parsed : throw new ArgumentException($"{name} must be a positive integer.");
        return new(project, Path.GetFullPath(checkout), server, Get("--branch", "POST_MERGE_BRANCH") ?? "develop",
            Get("--remote", "POST_MERGE_REMOTE") ?? "origin", tokenFile, mode,
            Positive(Get("--max-merges", "POST_MERGE_MAX_MERGES"), PostMergeRunPlan.DefaultMaxMerges, "max-merges"),
            TimeSpan.FromMinutes(Positive(Get("--window-minutes", "POST_MERGE_WINDOW_MINUTES"), 30, "window-minutes")),
            Positive(Get("--free-slots", "POST_MERGE_FREE_SLOTS"), 1, "free-slots"),
            (Get("--state-dirs", "POST_MERGE_STATE_DIRS")
                ?? environment.GetValueOrDefault("COVERAGE_RUN_STATE_DIRS") ?? "")
                .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), dryRun) { UseGateCapacity = true };
    }
}

/// <summary>Scheduled, project-scoped post-merge worker. The server fences the run ID;
/// a host file lock prevents concurrent use of its dedicated checkout.</summary>
public sealed class PostMergeRunCommand
{
    private readonly PostMergeRunOptions _options;
    private readonly TextWriter _output;
    private readonly TimeProvider _clock;
    private readonly HttpClient _http;
    private readonly Func<CoverageHostLoad> _probeHost;
    private readonly RunnerOptions? _hostOptions;
    internal WorkerCgroup? PhysicalCgroup { get; init; }
    internal PhysicalHostGrant? PhysicalGrant { get; init; }
    internal Func<CancellationToken, Task>? BeforeTests { get; init; }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string NoTestDefinition = "no valid test definition at the fetched tip";
    private const string ObservationRef = "refs/agent-studio/post-merge-observed";

    public PostMergeRunCommand(PostMergeRunOptions options, TextWriter output, TimeProvider clock,
        HttpClient http, Func<CoverageHostLoad>? probeHost = null, RunnerOptions? hostOptions = null)
    {
        _options = options;
        _output = output;
        _clock = clock;
        _http = http;
        _hostOptions = hostOptions;
        _probeHost = probeHost ?? (() => CoverageRunCommand.ProbeHost(options.StateDirectories));
    }

    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output,
        TextWriter error, CancellationToken ct)
    {
        PostMergeRunOptions options;
        try
        {
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value);
            options = PostMergeRunOptions.Parse(args, environment);
            if (!options.DryRun)
                RepositoryCredentialRouting.ConfigureScheduled(environment.GetValueOrDefault("RUNNER_STATE_DIR"),
                    environment.GetValueOrDefault("RUNNER_ROLE"));
        }
        catch (ArgumentException ex) { error.WriteLine(ex.Message); return 2; }
        using var http = new HttpClient { BaseAddress = new Uri(options.ServerUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(2) };
        if (!options.DryRun)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                (await File.ReadAllTextAsync(options.TokenFile, ct)).Trim());
        return await new PostMergeRunCommand(options, output, TimeProvider.System, http).ExecuteAsync(ct);
    }

    internal bool PriorityNightly { get; init; }
    /// <summary>A due run waits for coding capacity; the argument names the condition with value and limit.</summary>
    internal Action<PostMergeCapacityWait>? OnRunNeedsCodingCapacity { get; init; }
    internal Action? OnCodingCapacityAcquired { get; init; }
    internal string? PlacementOnlyReason { get; init; }
    internal PostMergeRunProgress? Progress { get; init; }
    internal Func<string?>? MemoryRefusal { get; init; }
    internal string? ObservedTip { get; init; }
    private PostMergeWindowObservation? _lastObservation;
    private bool _observing;
    private void Step(string step) { if (!_observing) Progress?.Step(step); }
    private Task<T> Request<T>(Func<CancellationToken, Task<T>> request, CancellationToken ct)
        => PostMergeDeadline.RequestAsync(request, _clock, ct);

    public async Task<int> ExecuteAsync(CancellationToken ct, bool observeOnly = false, bool placementOnly = false,
        bool deferNightlyRecovery = false, bool recoveryOnly = false)
    {
        _observing = observeOnly;
        if (_options.DryRun)
        {
            _output.WriteLine($"post-merge dry-run project={_options.Project} mode={_options.Mode} checkout={_options.Checkout}");
            _output.WriteLine($"Would fetch {_options.Remote}/{_options.Branch}, pin FETCH_HEAD, and read the project state.");
            _output.WriteLine(_options.Mode == "window"
                ? $"Would close after {_options.MaxMerges} merges or {_options.Window.TotalMinutes:0} minutes; run the base suite and the affected-test union."
                : "Would run the full routine suite on the fetched tip across free slots.");
            var read = ProjectDefinitionReader.ReadWorkspace(_options.Checkout);
            if (read.Definition is null) return 1;
            _output.WriteLine("Window test commands are resolved from each fetched merge; this is the widest plan.");
            foreach (var command in PostMergeRunPlan.Build(read.Definition, _options.Mode, [],
                         _options.Mode == "window" ? PostMergeWindowSuiteModes.Routine : null))
                _output.WriteLine($"Would run: {command}");
            return 0;
        }

        Directory.CreateDirectory(_options.Checkout);
        var claim = ClaimCheckout();
        Task<int>? execution = null;
        try
        {
            var readOnlyObservation = claim is null && observeOnly && _options.RepositoryUrl is not null;
            if (claim is null && !readOnlyObservation)
            { _output.WriteLine("post-merge checkout already claimed"); return 0; }
            var runLimit = PostMergeDeadline.RunLimit(_options.Mode);
            using var limit = new CancellationTokenSource(runLimit, _clock);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            // AGT-5237: the run limit is authoritative. A step that ignores cancellation gets a short
            // grace to stop, then the run ends without it and settles as interrupted.
            using var stopped = new CancellationTokenSource(runLimit + PostMergeDeadline.RunStopGrace, _clock);
            execution = Task.Run(() => ExecuteClaimedAsync(deadline.Token, observeOnly, placementOnly,
                deferNightlyRecovery, recoveryOnly, readOnlyObservation));
            try
            {
                return await execution.WaitAsync(stopped.Token);
            }
            catch (Exception exception) when (Progress?.InterruptionReason is not null || !ct.IsCancellationRequested &&
                (limit.IsCancellationRequested || exception is TimeoutException))
            {
                var failure = Progress?.InterruptionReason ?? (execution.IsCompleted
                    ? $"exceeded its time limit: {exception.Message}"
                    : $"exceeded its time limit of {runLimit.TotalHours:0} hours: a step did not stop after cancellation");
                if (!observeOnly) Progress?.Interrupt(failure);
                var reason = $"{Progress?.Describe() ?? "post-merge run"} {failure}";
                _output.WriteLine(reason);
                if (!observeOnly && claim is not null)
                {
                    using var settlement = new CancellationTokenSource(TimeSpan.FromMinutes(2), _clock);
                    try
                    {
                        if (_journal is not null)
                        {
                            if (_journal.Terminal is null) PrepareInterruption(reason);
                            if (OperatingSystem.IsLinux() && !await TryReapInterruptedAsync(settlement.Token)) return 1;
                            if (_journal.Fence == 0) { await Post(_journal.Started, settlement.Token); SaveJournal(); }
                            await DeliverTerminalAsync(settlement.Token);
                        }
                        else if ((_lastObservation?.TipSha ?? ObservedTip) is { } tip)
                        {
                            await ObserveWindow(tip, _lastObservation?.OpenedAtUtc ?? _clock.GetUtcNow(),
                                _clock.GetUtcNow(), _lastObservation?.WindowMinutes ?? (int)_options.Window.TotalMinutes, reason, settlement.Token);
                        }
                    }
                    catch (Exception deliveryError) when (deliveryError is IOException or HttpRequestException or OperationCanceledException or TimeoutException or WorktreeProcessException)
                    { _output.WriteLine($"post-merge interruption delivery failed: {deliveryError.Message}"); }
                }
                return 1;
            }
        }
        finally
        {
            if (execution is { IsCompleted: false } abandoned)
            {
                // The abandoned step may still use the checkout. The next run claims it once the step returns.
                _output.WriteLine("post-merge checkout stays claimed until the step that ignored cancellation returns");
                _ = abandoned.ContinueWith(task => { _ = task.Exception; claim?.Dispose(); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else claim?.Dispose();
        }
    }

    private PostMergeContainer? Container => _options.GateExecution ? null : _hostOptions?.CheckContainer;
    private string ProjectKey => _options.StateProjectId ?? _options.Project;
    private IDisposable? StartContainerCheck() => Container?.TryStartCheck(() => _probeHost().ReservableSlots);

    private double MaxLoadPerCore => _hostOptions?.PostMergeMaxLoadPerCore ?? PostMergeClaimProtocol.MaxLoadPerCore;

    private string? CodingRefusal(CoverageHostLoad host) => MemoryRefusal?.Invoke()
        ?? PostMergeCodingAdmission.Share(host, _options.MaxSlots, Container is not null)
        ?? (host.ReservableSlots >= _options.MaxSlots
            ? $"coding slots {host.ReservableSlots}/{_options.MaxSlots} in use, no free coding slot" : null);

    private string? StartRefusal(CoverageHostLoad host)
        => PriorityNightly ? AdmissionRefusal(host) : CodingRefusal(host);

    private string? AdmissionRefusal(CoverageHostLoad host) => MemoryRefusal?.Invoke()
        ?? PostMergeCodingAdmission.Share(host, _options.MaxSlots, Container is not null)
        ?? PostMergeCodingAdmission.SlotsOrLoad(host, _options.MaxSlots, MaxLoadPerCore);

    private async Task<int> ExecuteClaimedAsync(CancellationToken ct, bool observeOnly, bool placementOnly,
        bool deferNightlyRecovery, bool recoveryOnly, bool readOnlyObservation)
    {
        if (!readOnlyObservation && File.Exists(JournalPath))
        {
            // Observers must leave the interrupted workspace and its evidence untouched.
            if (observeOnly) return 0;
            _journal = ReadJournal();
            Progress?.SetRun(_journal.Started.Id, _journal.Started.StartedAtUtc);
            Step("journal recovery");
            if (_options.StateProjectId is not null && await WasSupersededAsync(placementOnly, ct))
            {
                if (_journal.ContainerCommandId is not null && !await TryReapInterruptedAsync(ct)) return 0;
                CleanupWorkspace(CommandWorkspace);
                ArchiveJournal();
                _journal = null;
            }
            else
            {
                // AGT-5652: a stored result needs no coding slot, so any grant and any pass delivers it.
                // Only a run whose start was never acknowledged must first post its start with an execution grant.
                if (_journal.Terminal is not null && (!placementOnly || _journal.Fence != 0))
                {
                    if (OperatingSystem.IsLinux() && !await TryReapInterruptedAsync(ct)) return 0;
                    if (_journal.Fence == 0) { await Post(_journal.Started, ct); SaveJournal(); }
                    await DeliverTerminalAsync(ct);
                    return 0;
                }
                if (placementOnly)
                {
                    if (Container is { } recovering && recovering.RefusedProject == ProjectKey)
                        recovering.CheckPlan(ProjectKey, _journal.Definition.Stages);
                    var load = _probeHost();
                    OnRunNeedsCodingCapacity?.Invoke(PostMergeCodingAdmission.Wait(
                        PlacementOnlyReason ?? AdmissionRefusal(load), load, _options.MaxSlots,
                        MemoryRefusal?.Invoke() is not null, MaxLoadPerCore, Container is not null) with { RecoveryRunId = _journal.Started.Id });
                    return 0;
                }
                using var recovery = StartContainerCheck();
                if (Container is not null && recovery is null) return 0;
                if (Container?.CheckPlan(ProjectKey, _journal.Definition.Stages) is { } unavailable)
                {
                    _output.WriteLine(unavailable);
                    return 0;
                }
                if (deferNightlyRecovery && _journal.Started.Kind == "nightly") return 0;
                await RecoverAsync(ct);
                if (!await TryReapInterruptedAsync(ct, recovery)) return 0;
                if (_journal.InFlight || _journal.WorkspaceDigest is null || _journal.WorkspaceDigest != CheckpointDigest(ct))
                {
                    await InterruptAsync("host interrupted with an incomplete command or changed workspace", ct);
                    return 1;
                }
                if (!_options.GateExecution && StartRefusal(_probeHost()) is { } recoveryRefusal)
                {
                    _output.WriteLine($"post-merge recovery waiting: {recoveryRefusal}");
                    if (_journal.Started.Kind == "window" || PriorityNightly)
                        OnRunNeedsCodingCapacity?.Invoke(new(recoveryRefusal, OtherRefuses: true, LoadRefuses: false));
                    return 0;
                }
                return await ExecuteOwnedAsync(ct);
            }
        }
        if (recoveryOnly) return 0;
        Step("escalation check");
        using (var escalation = await Request(token => _http.PostAsync(StateUrl() + "/escalation-check", null, token), ct))
            PostMergeHostScheduler.EnsureAccepted(escalation, "escalation check");
        var host = _probeHost();
        var admissionReason = PostMergeCodingAdmission.SlotsOrLoad(host, _options.MaxSlots, MaxLoadPerCore);
        // AGT-4234: a due window is promoted past the slot and load reason above,
        // but never past the coding share: a suite started beside a full coding
        // host is what pushed the host into swap on 27.11.2026.
        var codingShareReason = _options.GateExecution
            ? null : PostMergeCodingAdmission.Share(host, _options.MaxSlots, Container is not null);
        var memoryReason = _options.GateExecution ? null : MemoryRefusal?.Invoke();
        admissionReason = memoryReason ?? codingShareReason ?? admissionReason;
        if (placementOnly) admissionReason = PlacementOnlyReason ?? admissionReason ?? "coding host has no execution capacity";
        if (readOnlyObservation)
        {
            admissionReason = Progress?.Describe() ?? "post-merge checkout occupied";
            if (PriorityNightly) admissionReason = $"overdue nightly: {admissionReason}";
        }
        var freeSlots = Container is null ? Math.Max(0, _options.MaxSlots - host.ActiveSlots) : 1;
        if (!readOnlyObservation)
        {
            if (!Directory.Exists(Path.Combine(_options.Checkout, ".git"))
                && !File.Exists(Path.Combine(_options.Checkout, ".git")))
            {
                if (_options.RepositoryUrl is null)
                    throw new IOException("Post-merge checkout is not a git checkout.");
                // The checkout claim already occupies this directory. Initialize and fetch
                // in place so a failed first fetch is recoverable on the next poll.
                var initialized = await Git(ct, "init", "--quiet");
                if (!initialized.Success) throw new IOException(initialized.StdErr);
            }
            if (_options.RepositoryUrl is { } repository)
            {
                repository = RepositoryCredentialRouting.RepositoryUrl(repository);
                var remote = await Git(ct, "remote", "get-url", _options.Remote);
                var configured = remote.Success
                    ? await Git(ct, "remote", "set-url", _options.Remote, repository)
                    : await Git(ct, "remote", "add", _options.Remote, repository);
                if (!configured.Success) throw new IOException(configured.StdErr);
            }
            var dirty = await Git(ct, "status", "--porcelain", "--untracked-files=no");
            if (!dirty.Success) throw new IOException(dirty.StdErr);
            if (dirty.StdOut.Trim().Length > 0)
            {
                if (_options.RepositoryUrl is null)
                    throw new IOException("Post-merge checkout has tracked changes.");
                // The host owns this dedicated clone. Commands may have changed a
                // tracked generated file during the previous run; restore its base.
                var reset = await Git(ct, "reset", "--quiet", "--hard", "HEAD");
                if (!reset.Success) throw new IOException(reset.StdErr);
            }
        }
        Step("state read");
        var state = await Request(token => PostMergeHostScheduler.ReadStateAsync(_http, StateUrl(), token), ct)
            ?? throw new IOException("Post-merge state was unavailable.");
        // An active suite owns the checkout and FETCH_HEAD. Observers only
        // update this separate ref and Git's object database.
        Step("repository fetch");
        var fetchedRef = readOnlyObservation ? ObservationRef : "FETCH_HEAD";
        // The gate transport already authenticated and materialized the pinned commit.
        var fetch = readOnlyObservation
            ? await Git(ct, "fetch", "--quiet", "--no-write-fetch-head", "--no-tags",
                "--no-auto-maintenance", "--no-recurse-submodules", RepositoryCredentialRouting.RepositoryUrl(_options.RepositoryUrl!),
                $"+{_options.Branch}:{ObservationRef}")
            : _options.GateExecution && _options.PinnedTipSha is { } pinned
                ? await Git(ct, "update-ref", "FETCH_HEAD", pinned)
                : await FetchAsync(ct);
        if (!fetch.Success) throw new IOException(fetch.StdErr);
        var resolved = await Git(ct, "rev-parse", "--verify", fetchedRef + "^{commit}");
        if (!resolved.Success) throw new IOException(resolved.StdErr);
        var tip = resolved.StdOut.Trim();
        // A placement-only grant may be all Studio offers after a sizing refusal.
        // Re-evaluate the exact fetched plan so a new limit or a smaller plan can reopen execution.
        if (placementOnly && !observeOnly && Container is { } container && container.RefusedProject == ProjectKey)
        {
            var yaml = await Git(ct, "show", tip + ":" + ProjectPreparationPaths.Definition);
            if (yaml.Success && ProjectDefinitionReader.ParseForRuntime(yaml.StdOut, null).Definition is { } plan)
                container.CheckPlan(ProjectKey, plan.Stages);
        }
        if (state.ClosedWindow is { } closedWindow && closedWindow.TipSha == tip && closedWindow.Reason == NoTestDefinition)
        {
            _output.WriteLine($"post-merge closed tip={tip}: {closedWindow.Reason}");
            return 0;
        }
        var now = _clock.GetUtcNow();
        var id = _options.RunId ?? Progress?.RunId ?? Guid.NewGuid().ToString("N");
        if (!observeOnly) Progress?.SetRun(id);
        var nightlyChecked = _options.Mode == "nightly" && state.Runs.Any(run => run.Kind == "nightly"
            && run.Status == "green" && run.TipSha == tip
            && run.StartedAtUtc.UtcDateTime.Date == now.UtcDateTime.Date);
        // AGT-4760: an owner lift or a run-again request measures the current tip again, even when
        // it is the last green tip or already has a red receipt.
        var fresh = _options.Mode == "window" && state.FreshRun is not null;
        if ((!readOnlyObservation || Progress is null) && !fresh && string.Equals(tip, state.LastGreenSha, StringComparison.OrdinalIgnoreCase)
            && (_options.Mode == "window" || nightlyChecked))
        {
            await ObserveWindow(tip, null, now, state.WindowMinutes ?? (int)_options.Window.TotalMinutes, null, ct);
            if (observeOnly || placementOnly || admissionReason is not null || !_options.RecordSkips) return 0;
            var skipped = new PostMergeRunRecord(id, _options.Project, _options.Mode, tip,
                state.LastWindowTipSha, null, null, 0, [], [], "skipped", now, now,
                nightlyChecked ? "nightly routine suite already green on this tip today"
                    : "develop has not moved since the last green run")
            { ExecutionHost = _hostOptions?.Hostname ?? Environment.MachineName };
            await Post(skipped, ct);
            _output.WriteLine($"post-merge skipped tip={tip}");
            return 0;
        }

        DateTimeOffset? windowOpened = null;
        var windowMinutes = state.WindowMinutes ?? (int)_options.Window.TotalMinutes;
        // A fresh run selects from the last green tip, so it covers every merge the red window had.
        var from = observeOnly ? state.ActiveRun?.TipSha ?? state.LastWindowTipSha
            : fresh ? (string.Equals(tip, state.LastGreenSha, StringComparison.OrdinalIgnoreCase) ? null : state.LastGreenSha)
            : state.LastWindowTipSha;
        IReadOnlyList<(string Sha, DateTimeOffset At)> merges = [];
        if (_options.Mode == "window")
        {
            // First observation starts a window at the current first-parent commit.
            var range = from is null ? fetchedRef : $"{from}..{tip}";
            var history = from is null
                ? await Git(ct, "log", "-1", "--first-parent", "--format=%H%x09%cI", range)
                : await Git(ct, "log", "--first-parent", "--format=%H%x09%cI", range);
            if (!history.Success) throw new IOException(history.StdErr);
            merges = history.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('\t'))
                .Where(parts => parts.Length == 2 && DateTimeOffset.TryParse(parts[1], out _))
                .Select(parts => (parts[0], DateTimeOffset.Parse(parts[1])))
                .ToArray();
            windowOpened = merges.Count == 0 ? null : merges.Min(merge => merge.At);
            var close = PostMergeRunPlan.Window(merges.Count,
                merges.Count == 0 ? null : merges.Min(merge => merge.At), now,
                state.WindowMaxMerges ?? _options.MaxMerges,
                state.WindowMinutes is { } minutes
                    ? TimeSpan.FromMinutes(minutes) : _options.Window);
            if (readOnlyObservation && windowOpened is null && state.ActiveRun is { } active)
                windowOpened = active.WindowOpenedAtUtc ?? active.StartedAtUtc;
            await ObserveWindow(tip, windowOpened, now,
                state.WindowMinutes ?? (int)_options.Window.TotalMinutes, admissionReason, ct);
            if (!close.Close && !fresh) { _output.WriteLine($"post-merge pending tip={tip}: {close.Reason}"); return 0; }
        }

        if (!observeOnly && _options.UseGateCapacity)
        {
            Step("gate placement");
            using var placement = await Request(token => _http.PostAsJsonAsync(StateUrl() + "/placement?kind=" + _options.Mode,
                new PostMergeWindowObservation(tip, windowOpened, now, windowMinutes, admissionReason), Json, token), ct);
            PostMergeHostScheduler.EnsureAccepted(placement, "placement");
            var destination = await placement.Content.ReadFromJsonAsync<PostMergePlacement>(Json, ct);
            if (destination?.Executor == "gate")
            {
                if (_options.Mode == "window") await ObserveWindow(tip, windowOpened, now, windowMinutes,
                    destination.Reason ?? "waiting for gate capacity", ct);
                return 0;
            }
            if (destination?.Executor == "closed") return 0;
            var waitingForCapacity = _options.Mode == "window"
                ? placementOnly || codingShareReason is not null || memoryReason is not null
                : PriorityNightly && admissionReason is not null;
            if (waitingForCapacity && destination?.Executor == "run")
                OnRunNeedsCodingCapacity?.Invoke(PostMergeCodingAdmission.Wait(
                    admissionReason, host, _options.MaxSlots, memoryReason is not null, MaxLoadPerCore, Container is not null));
        }
        var promoted = _options.Mode == "window"
            && (fresh || PostMergeSchedulingPolicy.DeadlineReached(windowOpened, windowMinutes, now));
        if (observeOnly || placementOnly || memoryReason is not null || codingShareReason is not null
            || !_options.GateExecution && !promoted && admissionReason is not null)
        {
            // The scheduler reports placement blocked by another local run once per refusal.
            if (admissionReason is not null && PlacementOnlyReason is null) _output.WriteLine($"post-merge waiting: {admissionReason}");
            return 0;
        }
        var checkout = await Git(ct, "checkout", "--quiet", "--detach", "--force", tip);
        if (!checkout.Success) throw new IOException(checkout.StdErr);
        var definition = ProjectDefinitionReader.ReadWorkspace(_options.Checkout).Definition;
        if (definition is null || definition.TestSuites.Count == 0 && definition.Commands.Test.Count == 0)
        {
            using var closed = await Request(token => _http.PostAsJsonAsync(StateUrl() + "/close-window",
                new PostMergeWindowClosure(tip, now, NoTestDefinition), Json, token), ct);
            PostMergeHostScheduler.EnsureAccepted(closed, "window closure");
            return 0;
        }
        if (Container?.CheckPlan(ProjectKey, definition.Stages) is { } unavailableEnvelope)
        {
            _output.WriteLine(unavailableEnvelope);
            if (_options.Mode == "window") await ObserveWindow(tip, windowOpened, now, windowMinutes, unavailableEnvelope, ct);
            return 0;
        }
        var changed = new List<string>();
        if (_options.Mode == "window")
        {
            // Select from each first-parent integration change. A later merge
            // may revert a file, but its earlier affected tests still belong
            // to this window's union.
            foreach (var merge in merges)
                changed.AddRange(await IntegrationPaths(merge.Sha, ct));
            changed = changed.Distinct(StringComparer.Ordinal).ToList();
        }
        var checks = _options.Mode == "window" && state.WindowSuites != PostMergeWindowSuiteModes.Routine
            ? PostMergeRunPlan.ReadChecks(_options.Checkout, definition, changed) : [];
        var request = _options.Mode == "window" ? state.PendingQuarantineRequest() : null;
        var (commands, selection) = PostMergeRunPlan.Plan(definition, _options.Mode, changed, state.WindowSuites, checks, request);
        if (request?.NightlySuiteIds.Except(selection.SelectedSuites).FirstOrDefault() is { } missing)
        {
            var reason = $"the project does not declare nightly suite {missing} on this tip";
            await ObserveWindow(tip, windowOpened, now, windowMinutes, reason, ct);
            _output.WriteLine($"post-merge waiting: {reason}");
            return 0;
        }
        var opened = merges.Count == 0 ? (DateTimeOffset?)null : merges.Min(merge => merge.At);
        var planned = commands.Select(command => (Command: command,
                Suite: definition.TestSuites.FirstOrDefault(item => item.Command == command)))
            .Where(item => item.Suite is not null)
            .Select(item => (item.Suite!.Id, PostMergeRunPlan.MayShard(_options.Mode, item.Suite, item.Command, freeSlots) ? "auto" : "1")).ToArray();
        // Placement and planning can take time. Recheck the protected coding admission before starting.
        var admissionHost = _options.GateExecution ? host : _probeHost();
        if (!_options.GateExecution && StartRefusal(admissionHost) is { } refusal)
        {
            _output.WriteLine($"post-merge waiting: {refusal}");
            if (_options.Mode == "window")
                await ObserveWindow(tip, windowOpened, _clock.GetUtcNow(), windowMinutes, refusal, ct);
            if (_options.Mode == "window" || PriorityNightly)
                OnRunNeedsCodingCapacity?.Invoke(PostMergeCodingAdmission.Wait(refusal, admissionHost, _options.MaxSlots,
                    MemoryRefusal?.Invoke() is not null, MaxLoadPerCore, Container is not null));
            return 0;
        }
        using var check = StartContainerCheck();
        if (Container is not null && check is null)
        {
            _output.WriteLine("post-merge waiting for exclusive coding capacity");
            return 0;
        }
        var started = new PostMergeRunRecord(id, _options.Project, _options.Mode, tip,
            from, opened, now, merges.Count, commands, [], "running", now, null,
            StartLoadPerCore: host.LoadPerCore, StartOccupiedSlots: host.ActiveSlots)
        {
            ExecutionHost = _hostOptions?.Hostname ?? Environment.MachineName,
            ExecutionPlane = _options.GateExecution ? "gate" : "run",
            SuiteSelection = selection,
            Envelope = await EnvelopeAsync(definition, commands, PostMergeEnvelopeProbe.ShardPlan(planned),
                host.LoadPerCore, null, ct),
        };
        Step("workspace checkpoint");
        CleanupOrphanWorkspaces();
        _journal = new(started, state, definition, freeSlots, Guid.NewGuid().ToString("N"))
        { WorkspaceDigest = CheckpointDigest(ct) };
        SaveJournal();
        Step("start receipt");
        await Post(started, ct);
        SaveJournal();
        return await ExecuteOwnedAsync(ct);
    }

    internal async Task<int> ExecuteOwnedAsync(CancellationToken ct)
    {
        // The start receipt and the recovery both set the term they were answered with.
        if (_journal!.Fence != 0 && _custody is null)
            throw new InvalidOperationException("Post-merge run started without the term of its custody.");
        OnCodingCapacityAcquired?.Invoke();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewLoopAsync(lifetime);
        try { return await ExecutePlanAsync(lifetime.Token); }
        catch (PostMergeCheckpointException exception)
        {
            await InterruptAsync(exception.Message, lifetime.Token);
            return 1;
        }
        catch (PhysicalLaunchException exception)
        {
            try { await InterruptAsync(exception.Message, lifetime.Token); }
            catch (Exception deliveryError) when (deliveryError is IOException or UnauthorizedAccessException
                or HttpRequestException or OperationCanceledException)
            {
                _output.WriteLine($"post-merge interruption could not be settled: {deliveryError.Message}");
            }
            throw;
        }
        finally
        {
            lifetime.Cancel();
            try { await renewal; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private async Task<int> ExecutePlanAsync(CancellationToken ct)
    {
        Step("execution preparation");
        RequireUnlinkedWorkRoot();
        if (Directory.Exists(CommandWorkspace) && (File.GetAttributes(CommandWorkspace) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Post-merge workspace must not be a link.");
        var started = _journal!.Started;
        var state = _journal.State;
        var definition = _journal.Definition;
        var commands = started.Commands;
        var tip = started.TipSha;
        var id = started.Id;
        var freeSlots = Container is null ? _journal.FreeSlots : 1;
        var selection = started.SuiteSelection!;
        var host = new CoverageHostLoad(started.StartLoadPerCore, started.StartOccupiedSlots ?? 0);
        WorkspaceWritten();
        _testHome = Path.Combine(CommandWorkspace, "home");
        Directory.CreateDirectory(_testHome);
        // Completed commands in older journals can still reference the original temp path.
        _testTemp = Path.Combine(CommandWorkspace, "temp");
        if (Directory.Exists(ShortTempRoot) || !Directory.Exists(_testTemp))
        {
            ReviewAttemptTemp.Ensure(ShortTempRoot, CommandWorkspace, mustBeNew: false);
            _testTemp = Path.Combine(ShortTempRoot, "t");
        }
        Directory.CreateDirectory(_testTemp);

        await using var sampler = new PostMergeLoadSampler(host.LoadPerCore, () => _probeHost().LoadPerCore);
        var verdicts = new List<PostMergeCommandVerdict>();
        var ledger = new PostMergeTestLedger();
        var savedFocused = _journal.Checkpoint?.FocusedRuns ?? [];
        var focusedOrdinal = 0;
        var shardPlan = new List<(string Suite, string Shards)>();
        var quarantinedFailures = 0;
        // A TAP failure in lint uses the same coverage identity on later passing receipts.
        var lintChecks = definition.Commands.Lint.Except(definition.TestSuites.Select(item => item.Command))
            .Where(commands.Contains).ToDictionary(command => command, command =>
                new ProjectTestSuite("lint-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(command)))[..16],
                    ProjectTestSuiteCategories.Base, 0, command));
        // AGT-5677: an interrupted run delivers this checkpoint. Studio accepts shard verdicts only
        // with the shard count and the original command of their suite.
        PostMergeRunRecord Finished(string? pendingSuite = null) => started with { Verdicts = verdicts.ToArray(),
            TestVerdicts = ledger.HasTests ? ledger.Verdicts() : null, FocusedRuns = ledger.FocusedRuns(),
            SuiteSelection = Attempted(pendingSuite),
            Envelope = started.Envelope is { } planned
                ? planned with { ShardPlan = PostMergeEnvelopeProbe.ShardPlan(shardPlan) } : null };
        ReviewSuiteSelectionDto Attempted(string? pendingSuite = null) => new([.. selection.SelectedSuites, .. lintChecks.Values.Select(lint => lint.Id)],
            selection.OmittedSuites, selection.Reasons)
        {
            SuiteCommands = definition.TestSuites.Concat(lintChecks.Values).ToDictionary(suite => suite.Id, suite => suite.Command),
            AttemptedSuites = definition.TestSuites.Concat(lintChecks.Values)
                .Where(suite => suite.Id == pendingSuite || verdicts.Any(verdict => verdict.SuiteId == suite.Id))
                .Select(suite => suite.Id).ToArray(),
        };
        _recordRun = run =>
        {
            if (focusedOrdinal < savedFocused.Count)
            {
                var saved = savedFocused[focusedOrdinal];
                if (run.ToReceipt() with { DurationMs = saved.DurationMs } != saved)
                    throw new PostMergeCheckpointException("Post-merge focused checkpoint inputs changed.");
                run = run with { DurationMs = saved.DurationMs };
            }
            focusedOrdinal++;
            ledger.Record(run);
            _journal!.Checkpoint = Finished();
            SaveJournal();
        };
        var testsStarted = false;
        foreach (var command in commands)
        {
            if (!PostMergeRunPlan.RunsAfter(definition,
                verdicts.Where(verdict => verdict.ExitCode != 0).Select(verdict => verdict.Command).ToArray(), command)) continue;
            if (!testsStarted && (definition.TestSuites.Any(suite => suite.Command == command)
                || definition.Commands.Test.Contains(command)))
            {
                if (BeforeTests is not null) { Step("test admission"); await Request(async token => { await BeforeTests(token); return true; }, ct); }
                testsStarted = true;
            }
            var verdictStart = verdicts.Count;
            CommandResult[] results;
            var suite = definition.TestSuites.FirstOrDefault(item => item.Command == command);
            if (PostMergeRunPlan.MayShard(started.Kind, suite, command, freeSlots))
            {
                var listed = await RunCommand(command + " --list-tests", definition.Environment, ct);
                var classes = listed.ExitCode == 0 ? PostMergeShards.Classes(listed.Output) : [];
                // T3 opts into AGT-3232 auto sharding without changing T1's
                // per-suite opt-in or forcing shards onto a busy host.
                var count = PostMergeShards.Count(suite! with
                { Shards = suite.Shards ?? ProjectTestSuite.AutoShards }, freeSlots, classes.Count);
                var shardCommands = PostMergeShards.Commands(command, classes, count,
                    Path.Combine(Path.GetTempPath(), "post-merge-" + id));
                shardPlan.Add((suite.Id, shardCommands.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                // Save the command-to-suite mapping with the first launch. Each shard saves
                // its result before WhenAll can assemble the verdicts for the suite.
                _journal.Checkpoint = Finished(suite.Id);
                _journal.PendingShards = shardCommands.ToDictionary(shard => shard, _ => suite.Id);
                results = await Task.WhenAll(shardCommands.Select(shard =>
                    TimedRun(shard, definition.Environment, ct)));
                verdicts.AddRange(results.Select((result, index) => Verdict(shardCommands[index], result)));
            }
            else
            {
                if (suite is not null) shardPlan.Add((suite.Id, "1"));
                var result = await TimedRun(command, definition.Environment, ct);
                results = [result];
                var lint = lintChecks.GetValueOrDefault(command);
                var verdict = Verdict(command, result) with { SuiteId = lint?.Id };
                if (lint is not null && result.ExitCode != 0)
                {
                    var initial = new PostMergeTap(result.Output);
                    if (initial.HasFailures)
                    {
                        var repeat = await TimedRun(command, definition.Environment, ct);
                        verdict = LintRetryVerdict(verdict, lint, initial.Compare(new(repeat.Output), _options.Checkout), repeat, tip, ledger, _recordRun);
                    }
                }
                verdicts.Add(verdict);
            }
            if (suite is not null)
            {
                for (var index = verdictStart; index < verdicts.Count; index++)
                    verdicts[index] = verdicts[index] with { SuiteId = suite.Id };
                // Retry only this suite's new verdicts, including shards. Build and prepare failures
                // are not test failures and must remain blocking.
                for (var index = verdictStart; index < verdicts.Count; index++)
                {
                    if (verdicts[index].ExitCode == 0) continue;
                    var initial = verdicts[index];
                    var reported = results[index - verdictStart].Failures!;
                    var blocking = TestQuarantinePolicy.Partition(reported.All,
                        TestQuarantinePolicy.ReadUnion(_options.Checkout, state.Quarantines, _clock.GetUtcNow()).Entries,
                        DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime)).Blocking;
                    ledger.Initial(suite, initial.Command, reported.Recorded, blocking, tip);
                    _journal!.Checkpoint = Finished();
                    SaveJournal();
                    verdicts[index] = await PostMergeTestRetry.RepeatAsync(initial,
                        _ => blocking.Take(PostMergeFailedTests.MaximumTests).ToArray(),
                        retry => RunCommand(retry, definition.Environment, ct), _recordRun, tip,
                        referenceRun: retry => RunReferenceCommand(retry, definition.Environment, ct),
                        wholeRepeatReason: reported.WholeRepeatReason, log: _output.WriteLine);
                    if (verdicts[index].ExitCode == 0) quarantinedFailures++;
                }
            }
            _journal!.Checkpoint = Finished();
            _journal.PendingShards = null;
            Step("workspace checkpoint");
            _journal.WorkspaceDigest = _tempCleanupFailed ? null : KeptCheckpointDigest() ?? CheckpointDigest(ct);
            SaveJournal();
            if (AfterCheckpoint is not null) await AfterCheckpoint(ct).WaitAsync(ct);
        }
        var status = verdicts.All(v => v.ExitCode == 0) && verdicts.Count >= commands.Count
            ? "green" : "red";
        // AGT-4760: a canary failure parsed only into a verdict's failed tests counts as well.
        _canaryFailed |= verdicts.Any(verdict => verdict.ExitCode != 0 && TestEnvelope.CanaryFailed(verdict.FailedTests ?? []));
        if (_canaryFailed && RedTestTriagePolicy.ClassificationHint(new(TestEnvelope.CanaryName, "backend-base", RedTestCategory.Base)
            { EnvelopeCanary = RedTestResult.Fail }) == RedTestClassification.Environment) status = "inconclusive";
        var failures = new List<PostMergeFailureEvidence>();
        if (status == "red" && !verdicts.Any(verdict => TestEnvelope.CanaryFailed(verdict.FailedTests ?? [])))
        {
            // Each red suite has its own tests and last green tip, so each gets its own attribution.
            foreach (var failed in verdicts.Where(verdict => verdict.ExitCode != 0).DistinctBy(verdict => verdict.SuiteId))
            {
                PostMergeFailureEvidence failure;
                try { failure = await AttributeFailureAsync(state, definition, tip, failed, ledger, ct); }
                catch (Exception exception) when (exception is not (OperationCanceledException
                    or PostMergeCheckpointException or PhysicalLaunchException or TimeoutException))
                {
                    _output.WriteLine($"post-merge attribution unavailable: {exception.GetType().Name}: {exception.Message}");
                    var excerpt = PostMergeAttributor.Excerpt(failed.OutputTail ?? "");
                    var tests = failed.FailedTests ?? PostMergeAttributor.FailedTests(excerpt);
                    failure = new(PostMergeAttributor.Fingerprint(tests, failed.Command, excerpt), tests,
                        excerpt, [], [], null, false, false);
                }
                failures.Add(failure with { SuiteId = failed.SuiteId });
            }
        }
        if (ledger.HasTests)
        {
            try { await ledger.AddCoveringFoldersAsync(_options.Checkout, ListTrackedFiles, ct); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _output.WriteLine($"post-merge covering folders unavailable: {exception.Message}");
            }
        }
        var envelope = await EnvelopeAsync(definition, commands, PostMergeEnvelopeProbe.ShardPlan(shardPlan),
            host.LoadPerCore, sampler.Peak, ct);
        _journal!.Terminal = started with { Status = status, Verdicts = verdicts, Failure = failures.FirstOrDefault(),
            FurtherFailures = failures.Count > 1 ? failures.Skip(1).ToArray() : null,
            SuiteSelection = Attempted(),
            Reason = quarantinedFailures > 0
                ? $"{quarantinedFailures} failing command(s) passed a same-SHA rerun or had only quarantined tests."
                : null,
            FinishedAtUtc = _clock.GetUtcNow(),
            TestVerdicts = ledger.HasTests ? ledger.Verdicts() : null,
            FocusedRuns = ledger.FocusedRuns(),
            Envelope = envelope,
            CommandMemory = CommandMeasurements(),
            ReferenceEnvelope = _referenceEnvelope,
            FingerprintMatchesReference = _referenceEnvelope is null ? null : _lastEnvelope is { } actual
                && TestEnvelope.MatchesReference(actual, _referenceEnvelope),
            EnvelopeCanaryPassed = _canaryFailed ? false : _canaryObserved ? true : null };
        SaveJournal();
        if (AfterTerminalPrepared is not null) await AfterTerminalPrepared(ct).WaitAsync(ct);
        Step("terminal receipt");
        await DeliverTerminalAsync(ct);
        _output.WriteLine($"post-merge {status} tip={tip} commands={verdicts.Count}");
        return status == "green" ? 0 : 1;
    }

    internal Func<CancellationToken, Task>? AfterCheckpoint { get; init; }
    internal Func<CancellationToken, Task>? AfterTerminalPrepared { get; init; }
    internal Func<string, TestMemoryEvidence?>? CommandMemoryProbe { get; init; }
    internal Func<string, FullCheckReport?>? CommandReportProbe { get; init; }
    internal Func<string, CancellationToken, Task<(int ExitCode, bool TimedOut, string Output)>>? CommandExecutor { get; init; }
    internal TimeSpan OutputDrainLimit { get; init; } = PostMergeDeadline.OutputDrainAfterExit;
    private readonly object _journalGate = new();
    private PostMergeHostJournal? _journal;
    private int _commandOrdinal;
    private int _runningCommands;
    private bool _terminalDelivered;
    private string JournalPath => Path.Combine(_options.Checkout, ".post-merge-journal.json");

    private string WorkRoot => Path.Combine(_options.Checkout, ".post-merge-work");
    private string CommandWorkspace => WorkspaceFor(_journal!.Owner);
    private string WorkspaceFor(string owner)
    {
        if (!Guid.TryParseExact(owner, "N", out _)) throw new IOException("Invalid post-merge workspace owner.");
        return Path.Combine(WorkRoot, owner);
    }
    private string ShortTempRoot => ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), CommandWorkspace, "pm-");

    internal PostMergeHostJournal? RecoveryJournal() => File.Exists(JournalPath) ? ReadJournal() : null;

    internal PostMergeHostJournal ReadJournal()
        => JsonSerializer.Deserialize<PostMergeHostJournal>(File.ReadAllText(JournalPath), Json)
            ?? throw new IOException("Post-merge journal is empty.");

    private void SaveJournal()
    {
        lock (_journalGate)
        {
            if (_terminalDelivered) return;
            var temporary = JournalPath + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _journal, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, JournalPath, overwrite: true);
        }
    }

    // Include ignored build outputs: a clean Git status cannot validate a completed build.
    // Record symlinks without traversing outside the checkpointed roots.
    internal string WorkspaceDigest(CancellationToken ct = default) => WorkspaceDigest(_journal, new(), ct);

    private string WorkspaceDigest(PostMergeHostJournal? journal, DigestProgress progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var buffer = new byte[64 * 1024];
        using var fileDigest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => digest.AppendData(Encoding.UTF8.GetBytes(value + "\0"));
        var workspace = journal is null ? null : WorkspaceFor(journal.Owner);
        var tempRoot = workspace is null ? null : ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
        var shortTemp = Directory.Exists(tempRoot) ? tempRoot : null;
        if (shortTemp is not null) progress.Entry = Path.Combine(shortTemp, ReviewAttemptTemp.OwnerFileName);
        if (shortTemp is not null && !OwnsShortTemp(shortTemp, workspace!))
            throw new IOException("The post-merge temp directory has a different owner.");
        var checkout = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.Checkout));
        var checkoutPrefix = checkout + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var checkoutGit = Path.Combine(checkout, ".git");
        var observationRef = Path.Combine(checkoutGit, ObservationRef.Replace('/', Path.DirectorySeparatorChar));
        var observationLock = observationRef + ".lock";
        var observationDirectory = Path.GetDirectoryName(observationRef);
        var linkedWorktrees = new List<string>();
        var pinnedGitDirectory = false;

        bool IsCheckoutBookkeeping(string name) => name.StartsWith(".post-merge-", pathComparison)
            && !name.Equals(".post-merge-work", pathComparison);

        string CoveredPath(string parent, string pointer)
        {
            if (pointer.Length == 0 || pointer != pointer.Trim() || pointer.IndexOfAny(['\0', '\r', '\n']) >= 0
                || Path.IsPathRooted(pointer) && !Path.IsPathFullyQualified(pointer))
                throw new IOException("Invalid target path prevents post-merge checkpoint reuse.");

            // Leading parent segments are relative to a walked directory. A later
            // parent segment could hide an intermediate symlink during normalization.
            var segments = pointer.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
            if (segments.SkipWhile(segment => segment is "" or "." or "..").Contains(".."))
                throw new IOException("Ambiguous target path prevents post-merge checkpoint reuse.");

            string target;
            try { target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pointer, parent)); }
            catch (ArgumentException exception)
            {
                throw new IOException("Invalid target path prevents post-merge checkpoint reuse.", exception);
            }
            var root = target.StartsWith(checkoutPrefix, pathComparison) ? checkout
                : shortTemp is not null && target.StartsWith(shortTemp + Path.DirectorySeparatorChar, pathComparison) ? shortTemp
                : throw new IOException("An external target prevents post-merge checkpoint reuse.");
            for (var path = target; !path.Equals(root, pathComparison); path = Path.GetDirectoryName(path)!)
            {
                var containingDirectory = Path.GetDirectoryName(path)!;
                // The pinned Git directory has exclusions and cannot serve as a link target.
                if (path.Equals(checkoutGit, pathComparison)
                    || containingDirectory.Equals(checkout, pathComparison) && IsCheckoutBookkeeping(Path.GetFileName(path)))
                    throw new IOException("A target in checkout bookkeeping prevents post-merge checkpoint reuse.");
                if (!path.Equals(target, pathComparison))
                    RequireRealDirectory(path);
            }
            return target;
        }

        void ValidateCommonDirectory(string gitDir, bool checkoutGitDir = false)
        {
            var common = Path.Combine(gitDir, "commondir");
            FileAttributes attributes;
            try { attributes = File.GetAttributes(common); }
            catch (FileNotFoundException) { return; }
            if (checkoutGitDir || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Git common directory cannot be validated for post-merge checkpoint reuse.");
            RequireRealDirectory(CoveredPath(gitDir, PostMergeCheckpointFile.ReadText(common).TrimEnd('\r', '\n')));
        }

        void Walk(string root, string directory)
        {
            ct.ThrowIfCancellationRequested();
            progress.Entry = directory;
            foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                progress.Entry = path;
                Interlocked.Increment(ref progress.Count);
                BeforeDigestEntry?.Invoke(path, ct);
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                var isGitEntry = name.Equals(".git", pathComparison);
                if (directory == checkout && IsCheckoutBookkeeping(name)) continue;
                // An observer can fetch without taking the checkout claim. Skip its
                // object and reflog writes while hashing the rest of the Git metadata.
                if (directory.Equals(checkoutGit, pathComparison)
                    && (name.Equals("objects", pathComparison) || name.Equals("logs", pathComparison))) continue;
                // Git can rename the observer's lock to the ref before we stat it.
                if (path.Equals(observationLock, pathComparison)) continue;
                var attributes = File.GetAttributes(path);
                var isLink = (attributes & FileAttributes.ReparsePoint) != 0;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (!isLink && !isDirectory && path.Equals(observationRef, pathComparison)) continue;
                if (!isLink && isDirectory && path.Equals(observationDirectory, pathComparison))
                {
                    // The observer can create this directory on its first fetch.
                    Walk(root, path);
                    continue;
                }
                if (isGitEntry)
                {
                    if (isLink)
                        throw new IOException("A linked .git entry prevents post-merge checkpoint reuse.");
                    if (isDirectory)
                    {
                        ValidateCommonDirectory(path, checkoutGitDir: directory == checkout);
                        if (directory == checkout) pinnedGitDirectory = true;
                    }
                    else
                    {
                        const string prefix = "gitdir: ";
                        var gitFile = PostMergeCheckpointFile.ReadText(path).TrimEnd('\r', '\n');
                        if (!gitFile.StartsWith(prefix, StringComparison.Ordinal))
                            throw new IOException("Invalid .git file prevents post-merge checkpoint reuse.");
                        var gitDir = CoveredPath(directory, gitFile[prefix.Length..]);
                        RequireRealDirectory(gitDir);
                        ValidateCommonDirectory(gitDir);
                        linkedWorktrees.Add(directory);
                    }
                }
                Add(Path.GetRelativePath(root, path));
                if (isLink)
                {
                    var link = new FileInfo(path);
                    var pointer = link.LinkTarget ?? "";
                    // Check every link's immediate target. A final target alone can
                    // hide an intermediate link in a directory the walk skips.
                    CoveredPath(directory, pointer);
                    if (link.ResolveLinkTarget(returnFinalTarget: true) is null)
                        throw new IOException("An unresolved symlink prevents post-merge checkpoint reuse.");
                    Add(pointer);
                    continue;
                }
                if (!OperatingSystem.IsWindows()) Add(File.GetUnixFileMode(path).ToString());
                if (isDirectory) { Walk(root, path); continue; }
                var kind = PostMergeCheckpointFile.Kind(path);
                if (kind != PostMergeCheckpointFile.Regular)
                {
                    Add($"special:{kind:x4}");
                    continue;
                }
                using var file = PostMergeCheckpointFile.OpenRead(path);
                ct.ThrowIfCancellationRequested();
                int read;
                while ((read = file.Read(buffer)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    fileDigest.AppendData(buffer.AsSpan(0, read));
                }
                digest.AppendData(fileDigest.GetHashAndReset());
            }
        }
        Walk(checkout, checkout);
        if (shortTemp is not null)
        {
            Add(shortTemp);
            Walk(shortTemp, shortTemp);
        }
        var home = workspace is null ? checkout : Path.Combine(workspace, "home");
        var temp = shortTemp is not null ? Path.Combine(shortTemp, "t")
            : workspace is null ? checkout : Path.Combine(workspace, "temp");
        var environment = TestEnvelope.BuildEnvironment(journal?.Definition.Environment ?? TestEnvelope.EmptyEnvironment,
            home, temp);

        ProcessResult ReadGit(string directory, string[] arguments, Action<string>? onLine = null, Stream? stdout = null)
        {
            progress.Entry = Path.Combine(directory, ".git") + " (" + string.Join(" ", arguments) + ")";
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                // The command-completion checkpoint also runs under the journal lock.
                return Task.Run(() => ProcessRunner.RunAsync("git", arguments, directory, onStdOut: onLine,
                    environment: environment, clearEnvironment: true, ct: timeout.Token,
                    stdoutDestination: stdout)).GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                || exception is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new IOException("Git metadata could not be read for post-merge checkpoint reuse.", exception);
            }
        }

        if (pinnedGitDirectory)
        {
            // A covered symbolic ref can resolve through the excluded observation ref.
            Add("resolved refs");
            var refs = ReadGit(checkout, ["for-each-ref", "--sort=refname", "--format=%(refname)%09%(objectname)"],
                line =>
                {
                    if (!line.StartsWith(ObservationRef + "\t", StringComparison.Ordinal)) Add(line);
                });
            if (!refs.Success)
                throw new IOException("Git refs could not be resolved for post-merge checkpoint reuse.");

            var head = ReadGit(checkout, ["rev-parse", "--verify", "--quiet", "HEAD"]);
            if (!head.Success && (head.ExitCode != 1 || head.StdErr.Length != 0))
                throw new IOException("Git HEAD could not be resolved for post-merge checkpoint reuse.");
            Add(head.StdOut);
        }
        foreach (var worktree in linkedWorktrees)
        {
            // Git applies include and includeIf in the context of this worktree.
            // Hash its exact output without retaining configuration values in the journal.
            using var configHash = SHA256.Create();
            using var config = new CryptoStream(Stream.Null, configHash, CryptoStreamMode.Write);
            var result = ReadGit(worktree, ["config", "--includes", "--null", "--list"], stdout: config);
            if (!result.Success)
                throw new IOException("Linked worktree configuration could not be read for post-merge checkpoint reuse.");
            config.FlushFinalBlock();
            Add("linked worktree config");
            Add(worktree);
            digest.AppendData(configHash.Hash!);
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    private sealed class DigestProgress
    {
        public volatile string Entry = "workspace root";
        public int Count;
    }

    internal Action<string, CancellationToken>? BeforeDigestEntry { get; init; }

    // AGT-5523: only this process keeps a checksum. Journal writes do not count, because the
    // checksum leaves the journal and its temporary copy out.
    private long _workspaceWrites;
    private (string? Digest, long Writes) _keptDigest;
    private bool _tempCleanupFailed;
    private readonly HashSet<string> _checkpointWarnings = new(StringComparer.Ordinal);

    private void WarnCheckpointOnce(string message)
    {
        if (_checkpointWarnings.Add(message)) _output.WriteLine(message);
    }

    private static void RequireRealDirectory(string directory)
    {
        var attributes = File.GetAttributes(directory);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Checkpoint targets must have real directories as ancestors.");
    }

    private string? CommandTemp(int ordinal)
    {
        // Completed steps in legacy journals can depend on checkout-local temp.
        if (_testTemp is null || _testTemp != Path.Combine(ShortTempRoot, "t")) return _testTemp;

        var root = ShortTempRoot;
        if (!OwnsShortTemp(root, CommandWorkspace))
            throw new IOException($"The post-merge temp directory has a different owner: {root}");
        var path = Path.Combine(root, FormattableString.Invariant($"t{ordinal}"));
        Directory.CreateDirectory(path);
        RequireRealDirectory(path);
        return path;
    }

    private bool EmptyCommandTemp(string directory, bool sweepShared, CancellationToken ct)
    {
        var root = ShortTempRoot;
        var temp = Path.Combine(root, "t");
        if (_testTemp != temp) return true;

        try
        {
            if (!OwnsShortTemp(root, CommandWorkspace))
                throw new IOException($"The post-merge temp directory has a different owner: {root}");
            ct.ThrowIfCancellationRequested();
            ResilientDirectory.Delete(directory, ct);
            if (File.Exists(directory)) throw new IOException($"Command temp path replaced: {directory}");
            if (!sweepShared) return true;

            // Check for residue from a previous command too. Purge is best-effort,
            // so a checkpoint still needs proof that the folder is empty.
            RequireRealDirectory(temp);
            ReviewTempResidue.Purge(temp, root);
            var remaining = Directory.EnumerateFileSystemEntries(temp).FirstOrDefault();
            if (remaining is not null)
                throw new IOException($"Command temp entry could not be removed: {remaining}");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WarnCheckpointOnce($"post-merge checkpoint cannot be reused: cleanup failed at {temp}: {exception.Message}");
            return false;
        }
    }

    private void WorkspaceWritten() => Interlocked.Increment(ref _workspaceWrites);

    /// <summary>The checksum taken after the last command, or null when it was given up or the runner wrote since.</summary>
    private string? KeptCheckpointDigest()
    {
        if (_keptDigest.Digest is not { } digest || _keptDigest.Writes != Interlocked.Read(ref _workspaceWrites)) return null;
        _output.WriteLine("post-merge checkpoint entries=0 durationMs=0 kept");
        return digest;
    }

    private string? CheckpointDigest(CancellationToken ct)
    {
        var progress = new DigestProgress();
        var started = _clock.GetTimestamp();
        var journal = _journal;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2), _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var token = stop.Token;
        var pending = Task.Run(() => WorkspaceDigest(journal, progress, token));
        try { return pending.WaitAsync(token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A late filesystem read owns only local hash state and cannot publish a checkpoint.
            _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
            WarnCheckpointOnce($"post-merge checkpoint timed out at {progress.Entry}");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WarnCheckpointOnce($"post-merge checkpoint cannot be reused: {exception.Message}");
            return null;
        }
        finally
        {
            _output.WriteLine($"post-merge checkpoint entries={Volatile.Read(ref progress.Count)} durationMs={_clock.GetElapsedTime(started).TotalMilliseconds:0} calculated");
        }
    }

    private async Task<bool> TryReapInterruptedAsync(CancellationToken ct, IDisposable? activeCheck = null)
    {
        if (!_journal!.InFlight || CommandExecutor is not null) return true;
        // A terminal or superseded journal can be processed on a placement-only grant.
        // Its process snapshot is only safe to sweep while coding claims are closed.
        var needsSlot = _journal.ContainerProcesses is not null && activeCheck is null;
        using var cleanup = needsSlot ? StartContainerCheck() : null;
        if (needsSlot && Container is not null && cleanup is null) return false;
        if (!OperatingSystem.IsLinux())
            throw new IOException("Interrupted post-merge command requires confirmed process cleanup before recovery on this host.");
        // A session number can be recycled across restarts. Only use the saved command identity.
        if (_journal.ContainerCommandId is { } commandId)
        {
            if (Container is not { } container)
                throw new IOException("Container process cleanup is unavailable. Restore the dedicated role before recovery.");
            container.Reap(commandId, session: 0, _journal.ContainerProcesses, line => _output.WriteLine(line));
        }
        await WorktreeProcessReaper.ReapAsync(_options.Checkout, line => _output.WriteLine(line), ct);
        if (ReviewAttemptTemp.OwnedBy(ShortTempRoot, CommandWorkspace))
            await WorktreeProcessReaper.ReapAsync(ShortTempRoot, line => _output.WriteLine(line), ct);
        return true;
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        if (_journal!.Fence == 0)
        {
            await Post(_journal.Started, ct);
            SaveJournal();
        }
        _journal.RecoveryId ??= Guid.NewGuid().ToString("N");
        SaveJournal();
        var expiry = await RenewAsync(recover: true, ct);
        if (expiry <= _clock.GetUtcNow())
        {
            // A lost acknowledgement may be replayed after that generation's lease expired.
            _journal.RecoveryId = Guid.NewGuid().ToString("N");
            SaveJournal();
            await RenewAsync(recover: true, ct);
        }
        _journal.RecoveryId = null;
        SaveJournal();
    }

    private async Task<DateTimeOffset> RenewAsync(bool recover, CancellationToken ct, TimeSpan? limit = null)
    {
        var journal = _journal!;
        var sent = PostMergeLeaseTerm.Send(_clock, PostMergeCustodyPolicy.LeaseDuration);
        using var request = new HttpRequestMessage(HttpMethod.Post, StateUrl() + "/runs")
        { Content = JsonContent.Create(journal.Started, options: Json) };
        request.Headers.Add("X-Post-Merge-Owner", journal.Owner);
        request.Headers.Add("X-Post-Merge-Fence", journal.Fence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("X-Post-Merge-Operation", recover ? "recover" : "renew");
        if (journal.RecoveryId is not null) request.Headers.Add("X-Post-Merge-Recovery-Id", journal.RecoveryId);
        using var response = await PostMergeDeadline.RequestAsync(token => _http.SendAsync(request, token), _clock, ct,
            limit ?? PostMergeRenewalPolicy.RequestLimit);
        PostMergeHostScheduler.EnsureAccepted(response, recover ? "run custody recovery" : "run custody renewal");
        var custody = await response.Content.ReadFromJsonAsync<HostCustody>(Json, ct)
            ?? throw new IOException("Post-merge custody response was empty.");
        journal.Fence = custody.Fence;
        _custody = sent.Until(custody.ExpiresAtUtc);
        SaveJournal();
        return custody.ExpiresAtUtc;
    }

    private async Task RenewLoopAsync(CancellationTokenSource lifetime)
    {
        if (_journal!.Fence == 0) return;
        var renewal = new PostMergeRenewal("run custody renewal", TimeSpan.FromSeconds(30), _clock,
            line => _output.WriteLine("post-merge " + line), async (limit, token) =>
            {
                await RenewAsync(recover: false, token, limit);
                return _custody!;
            });
        try
        {
            await renewal.RunAsync(_custody!, lifetime.Token);
        }
        catch (TimeoutException exception) when (!lifetime.IsCancellationRequested)
        {
            // Custody is still valid for the safety margin, so the run settles its receipt now.
            var reason = $"run custody renewal failed: {exception.Message}";
            Progress?.Interrupt(reason);
            lifetime.Cancel();
            throw new TimeoutException(reason, exception);
        }
        catch (Exception) when (!lifetime.IsCancellationRequested)
        {
            lifetime.Cancel();
            throw;
        }
    }

    private async Task<bool> WasSupersededAsync(bool placementOnly, CancellationToken ct)
    {
        var state = await Request(token => PostMergeHostScheduler.ReadStateAsync(_http, StateUrl(), token), ct)
            ?? throw new IOException("Post-merge state was unavailable during recovery.");
        var journal = _journal!;
        if (state.ActiveRun?.Id == journal.Started.Id) return false;
        var recorded = state.Runs.FirstOrDefault(run => run.Id == journal.Started.Id);
        // AGT-5652: a recorded run was accepted although its acknowledgement was lost. A placement-only
        // grant cannot replay it, and nothing is left to deliver.
        return recorded is not null
            ? placementOnly || journal.Terminal is null || recorded.Status != journal.Terminal.Status || recorded.Reason != journal.Terminal.Reason
            : journal.Fence != 0;
    }

    private static bool OwnsShortTemp(string root, string workspace)
    {
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
        try
        {
            return PostMergeCheckpointFile.ReadText(Path.Combine(root, ReviewAttemptTemp.OwnerFileName)).Trim()
                == Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private void CleanupOrphanWorkspaces()
    {
        if (!Directory.Exists(WorkRoot)) return;
        RequireUnlinkedWorkRoot();
        foreach (var workspace in Directory.EnumerateDirectories(WorkRoot))
            CleanupWorkspace(workspace);
    }

    private void RequireUnlinkedWorkRoot()
    {
        if (Directory.Exists(WorkRoot) && (File.GetAttributes(WorkRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Post-merge work root must not be a link.");
    }

    private void CleanupWorkspace(string workspace)
    {
        WorkspaceWritten();
        try
        {
            RequireUnlinkedWorkRoot();
            var shortTemp = ReviewAttemptTemp.Root(ReviewAttemptTemp.DefaultBase(), workspace, "pm-");
            if (OwnsShortTemp(shortTemp, workspace) && !ReviewAttemptTemp.Remove(shortTemp))
            {
                _output.WriteLine($"post-merge envelope cleanup unavailable: {shortTemp}");
                return; // Keep the work folder so a later orphan sweep can retry.
            }
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { _output.WriteLine($"post-merge envelope cleanup unavailable: {exception.Message}"); }
    }

    private void ArchiveJournal()
    {
        var directory = Path.Combine(_options.Checkout, ".post-merge-evidence");
        Directory.CreateDirectory(directory);
        lock (_journalGate)
        {
            for (var index = 0; index < _journal!.Commands.Count; index++)
                if (_journal.Commands[index] is { Report: not null } command)
                    _journal.Commands[index] = command with { Report = null };
            SaveJournal();
            File.Move(JournalPath, Path.Combine(directory, _journal.Owner + ".json"), overwrite: true);
        }
    }

    private async Task DeliverTerminalAsync(CancellationToken ct)
    {
        var terminal = _journal!.Terminal!;
        var reports = _journal.Commands.OfType<PostMergeHostCommand>()
            .Where(item => item.Report is not null && terminal.Verdicts.Any(v => v.Command == item.Command))
            .GroupBy(item => item.Command).ToDictionary(group => group.Key, group => group.First().Report!);
        // Evidence can be larger than the normal receipt. A host enforcing a smaller
        // request limit must still receive the original verdict.
        try
        {
            await Post(reports.Count == 0 ? terminal : terminal with { Reports = reports }, ct);
        }
        catch (HttpRequestException ex) when (reports.Count > 0 && ex.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            _output.WriteLine("post-merge: receiving host declined the test reports");
            await Post(terminal, ct);
        }
        await TryMeasureCodeQualityAsync(terminal, ct);
        CleanupWorkspace(CommandWorkspace);
        lock (_journalGate)
        {
            if (_journal.Terminal!.Status == "inconclusive")
                ArchiveJournal();
            else File.Delete(JournalPath);
            _terminalDelivered = true;
        }
    }

    private async Task InterruptAsync(string reason, CancellationToken ct)
    {
        PrepareInterruption(reason);
        await DeliverTerminalAsync(ct);
    }

    private static string CommandDigest(string command)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(command)));

    private PostMergeCommandMemory[] CommandMeasurements()
        => _journal!.Commands.OfType<PostMergeHostCommand>().Where(command => command.Memory is not null)
            .Select(command => new PostMergeCommandMemory(CommandDigest(command.Command), command.ExitCode, command.TimedOut, command.Memory!))
            .ToArray();

    private void PrepareInterruption(string reason)
    {
        var checkpoint = _journal!.Checkpoint ?? _journal.Started;
        var retained = checkpoint.Verdicts.ToList();
        foreach (var command in _journal.Commands.OfType<PostMergeHostCommand>())
        {
            var suite = _journal.PendingShards?.GetValueOrDefault(command.Command);
            if (suite is null && !checkpoint.Commands.Contains(command.Command)) continue;
            if (retained.Any(verdict => verdict.Command == command.Command)) continue;
            retained.Add(Verdict(command.Command, CommandResult.Of(command.Command,
                (command.ExitCode, command.TimedOut, command.Output), command.DurationMs, command.Report)) with { SuiteId = suite });
        }
        var measurements = CommandMeasurements();
        var fault = PostMergeEnvironmentFaultPolicy.FirstMemoryFailure(measurements);
        var fingerprint = _lastEnvelope ?? checkpoint.Envelope;
        _journal.Terminal = checkpoint with
        { Status = "inconclusive", FinishedAtUtc = _clock.GetUtcNow(),
            Reason = fault?.Reason ?? reason,
            CommandMemory = measurements,
            // The envelope of a single command does not know the shards of the run.
            Envelope = fingerprint is null ? null : fingerprint with { Memory = fault?.Memory ?? fingerprint.Memory,
                ShardPlan = checkpoint.Envelope?.ShardPlan ?? fingerprint.ShardPlan },
            Verdicts = retained.Take(64).ToArray() };
        SaveJournal();
    }

    // Reconstructed-service tests enter at the durable execution boundary.
    internal async Task<int> ExecuteJournalAsync(PostMergeHostJournal? journal, CancellationToken ct)
    {
        Directory.CreateDirectory(_options.Checkout);
        using var claim = ClaimCheckout() ?? throw new IOException("Post-merge checkout already claimed.");
        _journal = journal ?? ReadJournal();
        if (journal is not null)
        {
            SaveJournal();
            // The custody of a supplied journal began with its recorded start, not now.
            _custody = PostMergeLeaseTerm.Send(_clock,
                journal.Started.StartedAtUtc + PostMergeCustodyPolicy.LeaseDuration - _clock.GetUtcNow());
        }
        if (_journal.Terminal is not null)
        {
            if (journal is null && !await TryReapInterruptedAsync(ct)) return 0;
            await DeliverTerminalAsync(ct);
            return 0;
        }
        if (journal is null)
        {
            await RecoverAsync(ct);
            if (!await TryReapInterruptedAsync(ct)) return 0;
        }
        if (journal is null && (_journal.InFlight || _journal.WorkspaceDigest is null || _journal.WorkspaceDigest != CheckpointDigest(ct)))
        { await InterruptAsync("host interrupted with an incomplete command or changed workspace", ct); return 1; }
        return await ExecuteOwnedAsync(ct);
    }

    /// <summary>The run custody as last acquired or renewed by this process.</summary>
    private PostMergeLeaseTerm? _custody;
    private sealed record HostCustody(long Fence, DateTimeOffset ExpiresAtUtc);
    private sealed class PostMergeCheckpointException(string message) : IOException(message);

    /// <summary>One finished command. A checkpoint gives the same failures as the run that wrote it.</summary>
    private sealed record CommandResult(int ExitCode, bool TimedOut, string Output, long DurationMs, PostMergeFailedTests? Failures)
    {
        public static CommandResult Of(string command, (int ExitCode, bool TimedOut, string Output) result, long durationMs,
            FullCheckReport? report) => new(result.ExitCode, result.TimedOut, result.Output, durationMs,
                result.ExitCode == 0 ? null : PostMergeFailedTests.Read(command, result.Output, report));
    }

    private static PostMergeCommandVerdict Verdict(string command, CommandResult result)
        => new(command, result.ExitCode, result.TimedOut,
            result.ExitCode == 0 ? null : PostMergeAttributor.Excerpt(result.Output),
            result.Failures?.Recorded)
        { DurationMs = result.DurationMs, FailureMessages = result.Failures?.Messages };

    private static PostMergeCommandVerdict LintRetryVerdict(PostMergeCommandVerdict initialVerdict,
        ProjectTestSuite lint, IReadOnlyList<PostMergeTap.Test> observations,
        CommandResult repeat, string tip,
        PostMergeTestLedger ledger, Action<PostMergeTestRun> record)
    {
        // Give retry failures priority within the receipt's 64-test limit.
        var evidence = observations.OrderBy(test => test.Repeat switch
            {
                PostMergeTestResults.Fail => 0,
                PostMergeTestResults.Unknown => 1,
                _ => 2,
            }).Take(64).ToDictionary(test => test.Name);
        var tests = evidence.Keys.ToArray();
        var failed = tests.Where(test => evidence[test].Repeat != PostMergeTestResults.Pass).ToArray();
        ledger.Initial(lint, lint.Command, tests, tests, tip, test => evidence[test].Initial);
        record(new(PostMergeRunPhases.Repeat, tip, tests, repeat.ExitCode, repeat.TimedOut, repeat.Output, repeat.DurationMs)
            { ReportedResults = tests.ToDictionary(test => test, test => evidence[test].Repeat) });

        return initialVerdict with
        {
            ExitCode = repeat.ExitCode == 0 && failed.Length > 0 ? initialVerdict.ExitCode : repeat.ExitCode,
            TimedOut = repeat.TimedOut,
            Retried = true,
            OutputTail = repeat.ExitCode != 0 ? PostMergeAttributor.Excerpt(repeat.Output) : initialVerdict.OutputTail,
            FailedTests = failed,
            FlakyTests = tests.Where(test => evidence[test].Repeat == PostMergeTestResults.Pass).ToArray(),
            FailureMessages = tests.ToDictionary(test => test,
                test => evidence[test].Error ?? "Not recorded in receipt."),
        };
    }

    private async Task<CommandResult> TimedRun(string command,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        var duration = 0L;
        FullCheckReport? report = null;
        var result = await RunCommand(command, environment, ct, duration: value => duration = value,
            report: value => report = value);
        return CommandResult.Of(command, result, duration, report);
    }

    private async Task<IReadOnlyList<string>> ListTrackedFiles(CancellationToken ct)
    {
        var listed = await Git(ct, "ls-files");
        if (!listed.Success) throw new IOException(listed.StdErr);
        return listed.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task<string[]> IntegrationPaths(string sha, CancellationToken ct)
    {
        var diff = await Git(ct, "diff-tree", "--root", "--first-parent", "-m", "-r",
            "--no-commit-id", "--name-only", "--no-renames", "-z", sha);
        if (!diff.Success) throw new IOException(diff.StdErr);
        // The capture adds a newline after Git's final NUL separator.
        return diff.StdOut.Split('\0').SkipLast(1).ToArray();
    }

    private async Task<PostMergeFailureEvidence> AttributeFailureAsync(PostMergeProjectState state,
        ProjectExecutionDefinition definition, string tip,
        PostMergeCommandVerdict failed, PostMergeTestLedger ledger, CancellationToken ct)
    {
        var lastGreen = PostMergeRunPlan.LastGreen(state, definition, failed.SuiteId);
        var excerpt = PostMergeAttributor.Excerpt(failed.OutputTail ?? "");
        var observed = failed.FailedTests ?? PostMergeAttributor.FailedTests(excerpt);
        var blocking = TestQuarantinePolicy.Partition(observed,
                        TestQuarantinePolicy.ReadUnion(_options.Checkout, state.Quarantines, _clock.GetUtcNow()).Entries,
                        DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime)).Blocking;
        var focused = PostMergeAttributor.FocusedCommand(failed.Command, blocking)
            ?? PostMergeAttributor.FocusedVitestCommand(failed.Command, blocking);
        var build = PostMergeAttributor.PartialBuildCommand(definition, failed.Command, blocking);
        var fingerprint = PostMergeAttributor.Fingerprint(blocking, failed.Command, excerpt);

        var range = lastGreen is null ? "FETCH_HEAD^..FETCH_HEAD" : lastGreen + ".." + tip;
        var history = await Git(ct, "log", "--first-parent", "--reverse", "--format=%H", range);
        if (!history.Success) throw new IOException(history.StdErr);
        var commits = history.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var listedProjects = await Git(ct, "ls-files", "*.csproj");
        if (!listedProjects.Success) throw new IOException(listedProjects.StdErr);
        var projectMap = new PostMergeProjectMap(_options.Checkout,
            listedProjects.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var reach = new PostMergeCoveringFolders.Index(await ListTrackedFiles(ct), path =>
        {
            try { return File.ReadAllText(Path.Combine(_options.Checkout, path)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _output.WriteLine($"post-merge test reach unavailable for {path}: {exception.Message}");
                return null;
            }
        });
        var testProject = PostMergeAttributor.TestProject(failed.Command);
        var testDirectory = testProject is null ? null : Path.GetDirectoryName(testProject.Replace('\\', '/'));
        var scopes = blocking.Select(test => reach.For(test, testDirectory)).ToArray();
        var pathsByCommit = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var candidates = new List<(string Sha, IReadOnlyList<string> Paths)>();
        foreach (var commit in commits)
        {
            var paths = await IntegrationPaths(commit, ct);
            pathsByCommit[commit] = paths;
            if (projectMap.CouldAffect(definition, paths, failed.Command))
                candidates.Add((commit, paths));
        }

        // RT-3 (RT-D9 B): two focused runs at the last green SHA, then two at every
        // bisect point, each after a build of the failing test project only.
        PostMergeAttributionEvidence? attribution = null;
        string? attributed = null;
        if (focused is not null && build is not null && blocking.Count > 0)
        {
            ledger.BeginAttribution(failed.Command);
            var protocol = await AttributionProtocolAsync(lastGreen, candidates.Select(c => c.Sha).ToArray(),
                tip, build, focused, blocking, definition.Environment, ct);
            attribution = protocol.Evidence;
            attributed = protocol.AttributedMerge;
            ledger.Attribution(blocking, protocol.Controls, protocol.Points);
        }

        var affected = attributed is null ? candidates.SelectMany(candidate => candidate.Paths)
            : candidates.First(candidate => candidate.Sha == attributed).Paths;
        var failingPaths = affected.Distinct(StringComparer.Ordinal).Take(128).ToArray();
        // RT-3: a later first-parent merge is coupled to the suspect only when it
        // changes a file the suspect changed (RT-2 file overlap).
        var laterDepends = attributed is not null && commits.SkipWhile(commit => commit != attributed)
            .Skip(1).Any(commit => HoldScopePolicy.LaterMergeIsCoupled(pathsByCommit[attributed], pathsByCommit[commit]));
        var clean = false;
        string? attributedTaskId = null;
        if (attributed is not null && !laterDepends)
        {
            var parents = await Git(ct, "rev-list", "--parents", "-n", "1", attributed);
            if (!parents.Success) throw new IOException(parents.StdErr);
            var merge = parents.StdOut.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 2;
            var args = merge ? new[] { "revert", "--no-commit", "-m", "1", attributed }
                : ["revert", "--no-commit", attributed];
            try { clean = (await Git(ct, args)).Success; }
            finally
            {
                using var restoreDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var stopRestore = ct.Register(() => restoreDeadline.CancelAfter(TimeSpan.FromSeconds(10)));
                if (!clean)
                {
                    var abort = await Git(restoreDeadline.Token, "revert", "--abort");
                    if (!abort.Success)
                        _output.WriteLine("post-merge revert probe had no active sequence to abort");
                }
                var reset = await Git(restoreDeadline.Token, "reset", "--hard", tip);
                if (!reset.Success) throw new IOException(reset.StdErr);
            }
        }
        if (attributed is not null)
        {
            var message = await Git(ct, "show", "-s", "--format=%B", attributed);
            if (!message.Success) throw new IOException(message.StdErr);
            attributedTaskId = PostMergeAttributor.TaskIdFromMergeMessage(message.StdOut);
        }
        // Keep the measured RT control/bisect protocol independent of the static reach heuristic.
        // A proven attribution wins even when source-name matching misses its dependency.
        var suspects = candidates.Where(candidate => candidate.Sha == attributed
            || PostMergeAttributor.TouchesFailure(candidate.Paths, scopes)).Select(candidate => candidate.Sha).ToArray();
        return new(fingerprint, blocking, excerpt, failingPaths,
            suspects.TakeLast(512).ToArray(),
            attributed, clean, laterDepends,
            AttributedTaskId: attributedTaskId, NoRelevantMerges: candidates.Count == 0)
        { Attribution = attribution };
    }

    private sealed record ProtocolResult(PostMergeAttributionEvidence Evidence, string? AttributedMerge,
        IReadOnlyList<RedTestResult> Controls, IReadOnlyList<RedTestBisectPoint> Points);

    /// <summary>
    /// The control at the last green SHA and the binary search over the
    /// candidates, two focused runs per point. The verdicts come from
    /// <see cref="BisectVerdictPolicy"/>: a failing control attributes no merge,
    /// mixed results stop the search, and a regression needs a failing point whose
    /// tested parent (or the control) passed twice. A build failure stops the
    /// search without attribution.
    /// </summary>
    private async Task<ProtocolResult> AttributionProtocolAsync(string? lastGreen, IReadOnlyList<string> candidates,
        string tip, string build, string focused, IReadOnlyList<string> tests,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        static string Name(RedTestResult result) => result == RedTestResult.Pass ? PostMergeTestResults.Pass
            : result == RedTestResult.Fail ? PostMergeTestResults.Fail : PostMergeTestResults.Unknown;
        static string Hint(RedTestClassification classification) => PostMergeTestLedger.HintName(classification);
        if (lastGreen is null)
            return new(new(null, [], [], Hint(RedTestClassification.Inconclusive),
                "no last green SHA to run the control at") { BuildCommand = build }, null, [], []);
        var tested = new SortedDictionary<int, RedTestRunPair>();
        IReadOnlyList<RedTestResult> controls = [];
        string? stop = null;
        var buildFailed = false;
        try
        {
            var control = await PointRunsAsync(lastGreen, PostMergeRunPhases.ControlBuild, PostMergeRunPhases.Control,
                build, focused, tests, environment, ct);
            if (control is null)
            {
                stop = "the test project build failed at the last green SHA";
                buildFailed = true;
            }
            else
            {
                controls = [control.First, control.Second];
                if (controls.Contains(RedTestResult.Fail))
                    stop = "the failing tests also fail at the last green SHA";
                else
                {
                    var left = 0;
                    var right = candidates.Count - 1;
                    while (left <= right)
                    {
                        var middle = left + (right - left) / 2;
                        var runs = await PointRunsAsync(candidates[middle], PostMergeRunPhases.BisectBuild,
                            PostMergeRunPhases.Bisect, build, focused, tests, environment, ct);
                        if (runs is null)
                        {
                            stop = $"the test project build failed at {candidates[middle]}";
                            buildFailed = true;
                            break;
                        }
                        tested[middle] = runs;
                        var verdict = BisectVerdictPolicy.Verdict(runs);
                        if (verdict == RedTestPointVerdict.Mixed)
                        {
                            stop = $"mixed results at {candidates[middle]}";
                            break;
                        }
                        if (verdict == RedTestPointVerdict.Fail) right = middle - 1;
                        else left = middle + 1;
                    }
                }
            }
        }
        finally
        {
            using var restoreDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var stopRestore = ct.Register(() => restoreDeadline.CancelAfter(TimeSpan.FromSeconds(10)));
            var restored = await Git(restoreDeadline.Token, "checkout", "--quiet", "--detach", "--force", tip);
            if (!restored.Success) throw new IOException(restored.StdErr);
        }
        var controlPair = controls.Count == 2 ? new RedTestRunPair(controls[0], controls[1]) : null;
        var points = new List<RedTestBisectPoint>();
        foreach (var (index, runs) in tested)
        {
            // The parent is the nearest earlier tested candidate; binary search
            // tests the candidate before every boundary, or the control proves it.
            var parent = tested.Where(item => item.Key < index).Select(item => item.Value).LastOrDefault() ?? controlPair;
            if (parent is not null) points.Add(new(candidates[index], runs, parent));
        }
        var decision = buildFailed
            ? new RedTestBisectDecision(RedTestClassification.Inconclusive)
            : BisectVerdictPolicy.Decide(controls, points);
        if (stop is null && decision.AttributedMerge is null)
            stop = candidates.Count == 0 ? "no candidate merge can affect the failing test project"
                : "no tested point fails twice after a point that passes twice";
        var evidence = new PostMergeAttributionEvidence(lastGreen, controls.Select(Name).ToArray(),
            points.Select(point => new PostMergeBisectPointEvidence(point.Sha,
                [Name(point.Runs.First), Name(point.Runs.Second)],
                BisectVerdictPolicy.Verdict(point.Runs).ToString().ToLowerInvariant())
                { ParentResults = [Name(point.ParentRuns.First), Name(point.ParentRuns.Second)] }).ToArray(),
            Hint(decision.Classification), stop) { BuildCommand = build };
        return new(evidence, decision.AttributedMerge, controls, points);
    }

    /// <summary>Checks out one point, runs the partial build and the focused tests twice. Null when the build fails.</summary>
    private async Task<RedTestRunPair?> PointRunsAsync(string sha, string buildPhase, string runPhase, string build,
        string focused, IReadOnlyList<string> tests, IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        var switched = await Git(ct, "checkout", "--quiet", "--detach", "--force", sha);
        if (!switched.Success) throw new IOException(switched.StdErr);
        var built = await TimedRun(build, environment, ct);
        _recordRun?.Invoke(new(buildPhase, sha, [], built.ExitCode, built.TimedOut, "", built.DurationMs));
        if (built.ExitCode != 0 || built.TimedOut) return null;
        var results = new RedTestResult[2];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var run = await TimedRun(focused, environment, ct);
            var record = new PostMergeTestRun(runPhase, sha, tests, run.ExitCode, run.TimedOut, run.Output, run.DurationMs);
            _recordRun?.Invoke(record);
            results[attempt] = record.Passed ? RedTestResult.Pass : RedTestResult.Fail;
        }
        return new(results[0], results[1]);
    }

    private Action<PostMergeTestRun>? _recordRun;

    private Task<PostMergeEnvelopeFingerprint> EnvelopeAsync(ProjectExecutionDefinition definition,
        IReadOnlyList<string> commands, string shardPlan, double? startLoad, double? peakLoad, CancellationToken ct)
    {
        using var fallback = new TestCommandEnvelope(definition.Environment, containerCgroup: Container?.DirectoryPath);
        return Task.FromResult((_lastEnvelope ?? fallback.Fingerprint(definition.Environment, shardPlan))
            with { ShardPlan = shardPlan, SdkVersion = string.IsNullOrEmpty(_sdkVersion) ? null : _sdkVersion,
                StartLoadPerCore = startLoad, PeakLoadPerCore = peakLoad });
    }

    private long _sampledRunPeak;
    private string? _sdkVersion;
    private PostMergeEnvelopeFingerprint? _lastEnvelope;
    internal PostMergeEnvelopeFingerprint? LastCommandEnvelope => _lastEnvelope;
    private bool _canaryFailed;
    private bool _canaryObserved;
    private string? _testHome;
    private string? _testTemp;
    private PostMergeEnvelopeFingerprint? _referenceEnvelope;
    private static readonly SemaphoreSlim ReferenceToken = new(1, 1);

    private async Task<(int ExitCode, bool TimedOut, string Output)> RunReferenceCommand(string command,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        Step("reference capacity");
        if (!await ReferenceToken.WaitAsync(TimeSpan.FromMinutes(5), ct))
            throw new TimeoutException("Post-merge reference capacity unavailable.");
        try
        {
            var result = await RunCommand(command, environment, ct, TestEnvelope.Reference);
            _referenceEnvelope = _lastEnvelope! with { ShardPlan = TestEnvelope.ReferenceShardPlan };
            return result;
        }
        finally { ReferenceToken.Release(); }
    }

    private FileStream? ClaimCheckout()
    {
        try { return new FileStream(Path.Combine(_options.Checkout, ".post-merge-claim"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    private TestCommandMemoryLimit? CommandLimit(string command)
    {
        // Physical gate grants and detached worker envelopes have their own owners.
        if (_options.GateExecution || PhysicalCgroup is not null || _hostOptions is { WorkerEnvelopeEnabled: false }
            || !OperatingSystem.IsLinux()) return null;

        var definition = _journal?.Definition;
        var fullSuite = definition?.Commands.Test.Contains(command) == true
            || definition?.TestSuites.Any(test => test.Category is ProjectTestSuiteCategories.Routine or ProjectTestSuiteCategories.Nightly
                && test.Command == command) == true
            || command.Contains("dotnet test ", StringComparison.Ordinal)
                && !command.Contains("--filter", StringComparison.Ordinal)
                && !command.Contains("--list-tests", StringComparison.Ordinal)
                && !command.Contains("--settings", StringComparison.Ordinal);
        if (!fullSuite)
        {
            if (_hostOptions is null) return null;
            var worker = WorkerResourceEnvelope.FromOptions(_hostOptions);
            return worker.MemoryMaxBytes is { } max
                ? WorkerCgroup.CommandMemoryLimit(max) : null;
        }

        var host = WorkContainers.HostMemory.Read();
        if (host.TotalBytes <= 0) return null;
        var digest = CommandDigest(command);
        var peak = _journal?.State.Runs.Reverse()
            .Where(run => run.ExecutionHost == _journal.Started.ExecutionHost)
            .SelectMany(run => run.CommandMemory ?? [])
            .FirstOrDefault(item => item.CommandDigest == digest && item.Memory.PeakBytes > 0)?.Memory.PeakBytes;
        var limit = WorkerCgroup.TestCommandMemory(host, peak);
        if (limit.HighBytes == 0)
            throw new PostMergeCheckpointException("No available memory above the host reserve for a full test command.");
        return limit;
    }

    internal async Task<(int ExitCode, bool TimedOut, string Output)> RunCommand(string command,
        IReadOnlyDictionary<string, string> environment, CancellationToken ct, TestEnvelopeDefinition? shape = null, Action<long>? duration = null,
        Action<FullCheckReport?>? report = null)
    {
        ct.ThrowIfCancellationRequested();
        var begun = System.Diagnostics.Stopwatch.GetTimestamp();
        var ordinal = Interlocked.Increment(ref _commandOrdinal) - 1;
        Step("test command " + (ordinal + 1) + " setup");
        _output.WriteLine($"post-merge {command}");
        using var limit = new CancellationTokenSource(PostMergeDeadline.CommandLimit, _clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        if (_journal is not null && Container?.CheckPlan(ProjectKey, _journal.Definition.Stages) is { } sizeError)
            throw new PostMergeCheckpointException(sizeError);
        var temp = CommandTemp(ordinal);
        using var envelope = WorkerCgroup.PrepareTestCommand(environment, line => _output.WriteLine(line),
            _testHome, temp, shape, PhysicalCgroup?.CgroupDirectory, memory: Container is null ? CommandLimit(command) : null,
            containerCgroup: Container?.DirectoryPath);
        var directory = temp ?? envelope.Environment["TEST_ENVELOPE_TEMP"]!;
        var reported = 0;
        void Observe(TestMemoryEvidence memory)
        {
            if (PostMergeEnvironmentFaultPolicy.Throttled(memory) && Interlocked.Exchange(ref reported, 1) == 0)
            {
                try
                {
                    _output.WriteLine($"post-merge command {ordinal + 1} memory throttled: high={memory.HighBytes} "
                        + $"peak={memory.PeakBytes} highEvents={memory.HighEvents} fullStallUs={memory.FullStallMicroseconds}");
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
            }
        }
        envelope.MemorySampled = Observe;
        if (CommandExecutor is null)
        {
            try { await envelope.ProbeSdkAsync(_options.Checkout, timeout.Token); }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            { throw new TimeoutException("Post-merge SDK probe exceeded its time limit."); }
        }
        var configuration = envelope.Fingerprint(environment, "command=1") with { Memory = null };
        _lastEnvelope = configuration;
        _sdkVersion ??= configuration.SdkVersion;
        var sourceSha = _journal?.Started.TipSha;
        if (_journal is not null && CommandExecutor is null)
        {
            var source = await Git(ct, "rev-parse", "--verify", "HEAD^{commit}");
            if (!source.Success) throw new IOException(source.StdErr);
            sourceSha = source.StdOut.Trim();
        }
        Step("test command " + (ordinal + 1));
        string CommandInput(PostMergeEnvelopeFingerprint fingerprint)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { command, sourceSha, environment, shape, Envelope = fingerprint }, Json);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        var input = CommandInput(configuration with { StartLoadPerCore = null, PeakLoadPerCore = null });
        Guid? containerCommandId = Container is null ? null
            : Guid.ParseExact(envelope.Environment[TestEnvelope.CompilationId]!, "N");
        Dictionary<int, long>? before = null;
        if (_journal is not null)
        {
            lock (_journalGate)
            {
                // The setup above already used the command home, also when the result is a saved one.
                WorkspaceWritten();
                if (ordinal < _journal.Commands.Count && _journal.Commands[ordinal] is { } cached)
                {
                    // Older journals included the observed host load in the hash.
                    if (cached.Input != input && cached.Input != CommandInput(configuration))
                        throw new PostMergeCheckpointException("Post-merge checkpoint inputs changed.");
                    _canaryObserved |= cached.CanaryObserved;
                    _canaryFailed |= cached.CanaryFailed;
                    _lastEnvelope = configuration with { Memory = cached.Memory };
                    _sampledRunPeak = Math.Max(_sampledRunPeak, cached.Memory?.SampledRunPeakBytes ?? 0);
                    CheckPressure(cached);
                    duration?.Invoke(cached.DurationMs);
                    report?.Invoke(cached.Report);
                    envelope.Dispose();
                    _tempCleanupFailed |= !EmptyCommandTemp(directory, false, ct);
                    return (cached.ExitCode, cached.TimedOut, cached.Output);
                }
                if (CommandExecutor is null) before = Container?.Snapshot();
                _runningCommands++;
                _journal.InFlight = true;
                _journal.ContainerCommandId = containerCommandId;
                _journal.ContainerProcesses = before;
                SaveJournal();
            }
        }
        static void CheckPressure(PostMergeHostCommand result)
        {
            if (PostMergeEnvironmentFaultPolicy.MemoryFailure(result.ExitCode, result.TimedOut, result.Memory) is { } reason)
                throw new PostMergeCheckpointException(reason);
        }

        var prefix = "studio-full-" + Guid.NewGuid().ToString("N");
        var suiteName = FullCheckReport.SuiteFor(command);

        var session = 0;
        void CleanupChildren(Exception? primary = null)
        {
            if (containerCommandId is not { } commandId || session == 0) return;
            var started = session;
            session = 0;
            try { Container!.Reap(commandId, started, before, line => _output.WriteLine(line)); }
            catch (Exception failure) when (primary is not null)
            {
                primary.Data["ContainerCleanup"] = failure;
                // Keep the journal in flight for recovery and preserve the original stack.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(primary);
            }
        }

        void Checkpoint(int exit, bool timedOut, string text, bool stopped = true)
        {
            CleanupChildren();
            var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(begun).TotalMilliseconds;
            duration?.Invoke(elapsed);
            var fingerprint = envelope.Fingerprint(environment, "command=1");
            if (fingerprint.Memory is { SampledRunPeakBytes: { } samplePeak } memory)
            {
                _sampledRunPeak = Math.Max(_sampledRunPeak, samplePeak);
                fingerprint = fingerprint with { Memory = memory with { SampledRunPeakBytes = _sampledRunPeak } };
            }
            if (CommandMemoryProbe is not null)
                fingerprint = fingerprint with { Memory = CommandMemoryProbe(command) };
            _lastEnvelope = fingerprint;
            if (fingerprint.Memory is { } sample) Observe(sample);
            var completed = new PostMergeHostCommand(command, input, sourceSha, exit, timedOut, text, elapsed,
                _canaryObserved, _canaryFailed)
            {
                Memory = fingerprint.Memory,
                Report = CommandReportProbe is not null ? CommandReportProbe(command)
                    : suiteName is null ? null : FullCheckReport.Collect(suiteName, directory, prefix,
                        FullCheckReport.IsFrontend(command)),
            };
            report?.Invoke(completed.Report);
            if (_journal is null)
            {
                CheckPressure(completed);
                return;
            }
            lock (_journalGate)
            {
                while (_journal.Commands.Count <= ordinal) _journal.Commands.Add(null);
                _journal.Commands[ordinal] = completed;
                _runningCommands--;
                // Flush the result before hashing potentially large generated outputs.
                SaveJournal();
                // Stop this command's leftover processes first, so that nothing it started
                // can change the folder after the checksum.
                envelope.Dispose();
                // Reports are durable. Remove only this shard's folder while peers
                // run. The last finisher can also clear the old shared folder.
                var sweepShared = !_tempCleanupFailed && _runningCommands == 0;
                _tempCleanupFailed |= !stopped || !EmptyCommandTemp(directory, sweepShared, ct);
                if (_runningCommands == 0)
                {
                    var writes = Interlocked.Read(ref _workspaceWrites);
                    _journal.WorkspaceDigest = _tempCleanupFailed ? null : CheckpointDigest(ct);
                    _keptDigest = (_journal.WorkspaceDigest, writes);
                    _journal.InFlight = false;
                    _journal.ContainerCommandId = null;
                    _journal.ContainerProcesses = null;
                    SaveJournal();
                }
            }
            CheckPressure(completed);
        }
        if (CommandExecutor is not null)
        {
            (int ExitCode, bool TimedOut, string Output) simulated;
            Task<(int ExitCode, bool TimedOut, string Output)>? execution = null;
            try
            {
                execution = CommandExecutor(command, timeout.Token);
                simulated = await execution.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Checkpoint(124, true, "Post-merge test command exceeded its time limit.", execution?.IsCompleted ?? true);
                throw new TimeoutException("Post-merge test command exceeded its time limit.");
            }
            Checkpoint(simulated.ExitCode, simulated.TimedOut, simulated.Output);
            return simulated;
        }
        var childEnvironment = envelope.Environment;
        var executable = FullCheckInstrumentation.Instrument(command, directory, prefix, childEnvironment);
        var launch = envelope.Launch("sh", ["-c", executable]);
        if (_journal is null) before = Container?.Snapshot();
        Task? pendingStop = null;
        void ObserveStop(Task stop) => pendingStop = stop;
        Task<ProcessResult>? run = null;
        try
        {
            run = PhysicalCgroup is not null && PhysicalGrant is { } grant
                ? PhysicalCgroup.RunPhysicalAsync(grant, "sh", ["-c", executable], _options.Checkout,
                    childEnvironment, timeout.Token, line => _output.WriteLine(line), OutputDrainLimit, ObserveStop)
                : ProcessRunner.RunAsync(launch.FileName, launch.Arguments, _options.Checkout,
                    environment: childEnvironment, clearEnvironment: true,
                    onStdOut: line => _output.WriteLine(line),
                    onStdErr: line => _output.WriteLine(line),
                    isolateProcessGroup: OperatingSystem.IsLinux(), ct: timeout.Token,
                    onStarted: pid => session = pid, outputDrainAfterExit: OutputDrainLimit,
                    onTerminationPending: ObserveStop);
            // AGT-5237: the command limit ends the step even when the wait for the process ignores
            // cancellation. Reap only this command's descendants in a shared container.
            _ = run.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var result = await run.WaitAsync(timeout.Token);
            if (result.OutputDrainExpired)
                _output.WriteLine($"post-merge test command {ordinal + 1}: main process exited with {result.ExitCode}, "
                    + $"a descendant held its output open for {OutputDrainLimit.TotalSeconds:0} s; output collection ended");
            var output = result.StdOut + "\n" + result.StdErr;
            var canaryFailure = TestEnvelope.CanaryFailed(PostMergeAttributor.FailedTests(output));
            if (result.ExitCode == 0 && command.Contains(TestEnvelope.CanaryName, StringComparison.Ordinal) || canaryFailure)
                _canaryObserved = true;
            if (result.ExitCode != 0 && (canaryFailure || (PhysicalCgroup is null
                && output.Contains("test envelope attach failed", StringComparison.Ordinal))))
                _canaryFailed = true;
            Checkpoint(result.ExitCode, false, output);
            return (result.ExitCode, false, output);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            var timeoutError = new TimeoutException("Post-merge test command exceeded its time limit.", error);
            // Cancellation can win WaitAsync while ProcessRunner is still killing the
            // group. Allow its three-second cleanup budget and a bounded exit check.
            var grace = Task.Delay(TimeSpan.FromSeconds(5), ct);
            if (run is not null) await Task.WhenAny(run, grace);
            CleanupChildren(timeoutError);
            if (pendingStop is not null) await Task.WhenAny(pendingStop, grace);
            var stopped = (run is null || run.IsCanceled || run.IsCompletedSuccessfully)
                && (pendingStop is null || pendingStop.IsCompletedSuccessfully);
            Checkpoint(124, true, timeoutError.Message, stopped);
            throw timeoutError;
        }
        catch (Exception error)
        {
            CleanupChildren(error);
            throw;
        }
    }

    private async Task ObserveWindow(string tip, DateTimeOffset? opened, DateTimeOffset now,
        int minutes, string? admissionReason, CancellationToken ct)
    {
        if (_observing && Progress?.InterruptionReason is not null) return;
        if (opened is { } at && admissionReason is not null && now - at >= TimeSpan.FromHours(6))
            admissionReason = $"Waiting {now - at:dd\\.hh\\:mm\\:ss}: {admissionReason}";
        _lastObservation = new(tip, opened, now, minutes, admissionReason is { Length: > 256 } ? admissionReason[..256] : admissionReason)
        { OwnerRunId = _observing ? Progress?.RunId : null };
        using var response = await Request(token => _http.PostAsJsonAsync(StateUrl() + "/window", _lastObservation, Json, token), ct);
        PostMergeHostScheduler.EnsureAccepted(response, "window observation");
    }

    internal Func<TimeSpan, CancellationToken, Task> ReceiptDelay { get; init; } = Task.Delay;

    private string StateUrl() => $"api/runner/post-merge/projects/{Uri.EscapeDataString(_options.StateProjectId ?? _options.Project)}";
    private string CodeQualityUrl() =>
        $"api/runner/code-quality/projects/{Uri.EscapeDataString(_options.StateProjectId ?? _options.Project)}";

    /// <summary>
    /// AGT-5781 item 2: best-effort, additive to the check itself. Asks Studio whether a new
    /// commit of develop is due for a measurement (rate limiting lives server-side), and if so
    /// spawns this runner's own binary under <c>nice</c> as a <c>code-quality-measure</c> child
    /// process - never inside the Studio server - and posts the result. Runs after the terminal
    /// receipt is delivered, so a failure here never changes the check's own outcome.
    /// </summary>
    private async Task TryMeasureCodeQualityAsync(PostMergeRunRecord terminal, CancellationToken ct)
    {
        if (terminal.Status == "running") return;
        string? outPath = null, previousTrendPath = null;
        try
        {
            var due = await Request(token => _http.GetFromJsonAsync<CodeQualityDueResponse>(
                CodeQualityUrl() + "/next?tipCommit=" + Uri.EscapeDataString(terminal.TipSha), Json, token), ct);
            if (due is not { Due: true }) return;

            outPath = Path.Combine(Path.GetTempPath(), $"code-quality-{terminal.TipSha}.json");
            if (due.PreviousTrend is { Count: > 0 })
            {
                previousTrendPath = Path.Combine(Path.GetTempPath(), $"code-quality-trend-{terminal.TipSha}.json");
                await File.WriteAllTextAsync(previousTrendPath, JsonSerializer.Serialize(due.PreviousTrend, Json), ct);
            }

            var exitCode = await RunMeasurementProcessAsync(terminal.TipSha, due.BaseCommit, due.BaseLabel,
                previousTrendPath, outPath, ct);
            if (exitCode != 0 || !File.Exists(outPath)) return;

            using var content = new StringContent(await File.ReadAllTextAsync(outPath, ct),
                Encoding.UTF8, "application/json");
            using var response = await Request(token => _http.PostAsync(CodeQualityUrl() + "/measurements", content, token), ct);
            if (!response.IsSuccessStatusCode)
                _output.WriteLine($"post-merge: code quality measurement declined ({(int)response.StatusCode})");
        }
        catch (Exception exception)
        {
            _output.WriteLine($"post-merge: code quality measurement unavailable: {exception.Message}");
        }
        finally
        {
            TryDelete(outPath);
            TryDelete(previousTrendPath);
        }
    }

    private static void TryDelete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private async Task<int> RunMeasurementProcessAsync(string commit, string? baseCommit, string? baseLabel,
        string? previousTrendPath, string outPath, CancellationToken ct)
    {
        var arguments = new List<string> { "code-quality-measure", "--repo", _options.Checkout, "--commit", commit, "--out", outPath };
        if (baseCommit is not null) { arguments.Add("--base"); arguments.Add(baseCommit); }
        if (baseLabel is not null) { arguments.Add("--base-label"); arguments.Add(baseLabel); }
        if (previousTrendPath is not null) { arguments.Add("--previous-trend"); arguments.Add(previousTrendPath); }

        var binary = RunnerReleaseIdentity.CurrentBinaryPath;
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? binary : "nice")
        { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (!OperatingSystem.IsWindows())
        {
            // Never inside the Studio server, and never competing with it for CPU either.
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add("19");
            start.ArgumentList.Add(binary);
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        process.Start();
        await process.WaitForExitAsync(ct);
        return process.ExitCode;
    }
    private async Task Post(PostMergeRunRecord run, CancellationToken ct)
    {
        // The server starts the custody at the first receipt it records, also when its answer was lost.
        var sent = PostMergeLeaseTerm.Send(_clock, PostMergeCustodyPolicy.LeaseDuration);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, StateUrl() + "/runs")
                { Content = JsonContent.Create(run, options: Json) };
                if (_journal is not null)
                {
                    request.Headers.Add("X-Post-Merge-Owner", _journal.Owner);
                    request.Headers.Add("X-Post-Merge-Fence", _journal.Fence.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                using var response = await Request(token => _http.SendAsync(request, token), ct);
                if (response.IsSuccessStatusCode)
                {
                    if (_journal is not null && response.Headers.TryGetValues("X-Post-Merge-Fence", out var values)
                        && long.TryParse(values.Single(), out var fence)) _journal.Fence = fence;
                    if (run.Status == "running") _custody = sent;
                    return;
                }
                if ((int)response.StatusCode < 500 || attempt == 2)
                    PostMergeHostScheduler.EnsureAccepted(response, "run receipt");
            }
            catch (HttpRequestException exception) when (attempt < 2 && !ct.IsCancellationRequested
                && (exception.StatusCode is null || (int)exception.StatusCode >= 500))
            {
                _output.WriteLine($"post-merge receipt retry {attempt + 1}/3");
            }
            await ReceiptDelay(TimeSpan.FromSeconds(attempt + 1), ct).WaitAsync(ct);
        }
        throw new HttpRequestException("Post-merge receipt was not accepted after three attempts.");
    }

    private Task<ProcessResult> Git(CancellationToken ct, params string[] arguments)
    {
        Step("git " + arguments[0]);
        WorkspaceWritten(); // Even a reading Git command can refresh the index.
        return RunGitBoundedAsync(token => ProcessRunner.RunAsync("git", ["-C", _options.Checkout, .. arguments],
            environment: _options.StateProjectId is null ? null : PostMergeHostScheduler.GitEnvironment,
            isolateProcessGroup: OperatingSystem.IsLinux(), ct: token), ct);
    }

    private Task<ProcessResult> FetchAsync(CancellationToken ct)
    {
        WorkspaceWritten();
        return RunGitBoundedAsync(token => RepositoryCredentialRouting.FetchScheduledAsync(_options.Checkout, _options.Remote,
            _options.PinnedTipSha ?? _options.Branch, token, isolateProcessGroup: true), ct);
    }

    private async Task<ProcessResult> RunGitBoundedAsync(Func<CancellationToken, Task<ProcessResult>> run, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(PostMergeDeadline.GitLimit, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try { return await run(stop.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new TimeoutException("Post-merge Git operation exceeded its time limit."); }
    }
}

internal sealed record PostMergeHostJournal(PostMergeRunRecord Started, PostMergeProjectState State,
    ProjectExecutionDefinition Definition, int FreeSlots, string Owner)
{
    public long Fence { get; set; }
    public string? RecoveryId { get; set; }
    public bool InFlight { get; set; }
    public Guid? ContainerCommandId { get; set; }
    public Dictionary<int, long>? ContainerProcesses { get; set; }
    public string? WorkspaceDigest { get; set; }
    public List<PostMergeHostCommand?> Commands { get; init; } = [];
    public Dictionary<string, string>? PendingShards { get; set; }
    public PostMergeRunRecord? Checkpoint { get; set; }
    public PostMergeRunRecord? Terminal { get; set; }
}

internal sealed record PostMergeHostCommand(string Command, string Input, string? SourceSha, int ExitCode, bool TimedOut,
    string Output, long DurationMs, bool CanaryObserved, bool CanaryFailed)
{
    public TestMemoryEvidence? Memory { get; init; }
    public FullCheckReport? Report { get; init; }
}
