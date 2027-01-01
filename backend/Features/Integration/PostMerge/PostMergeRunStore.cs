using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Runner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>Project-scoped T3 authority. Writes are atomic and run IDs fence late completions.</summary>
public sealed class PostMergeRunStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root;
    private readonly object _gate = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _claims = new();

    // Serialize route writes with lease changes, including asynchronous gate placement.
    internal SemaphoreSlim ClaimLock(string projectId) => _claims.GetOrAdd(projectId, _ => new(1));

    private readonly Dictionary<string, (DateTime WriteTime, long Length, PostMergeAcceptanceEvidence Evidence)> _acceptance = [];

    public PostMergeRunStore(string? root = null)
    {
        _root = root ?? LocalStateRoot.Combine("agentstudio", "post-merge");
    }

    internal const string ExpiredCustodyReason = "runner claim expired before a terminal receipt";

    internal string Root => _root;

    internal event Action<string>? GreenRecorded;

    public PostMergeProjectState SetDevelopDisposition(string projectId, string developState, string? lineStop,
        string? inconclusiveRunId = null)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId) with { DevelopState = developState, LineStop = lineStop,
                InconclusiveRunId = inconclusiveRunId };
            WriteLocked(projectId, state);
            return state;
        }
    }

    internal void WithdrawEnvelopeLineStop(string projectId, PostMergeProjectState state,
        PostMergeRunRecord missingEnvelope, string? inconclusiveRunId, IReadOnlySet<PostMergeIncident> unsupported,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            WriteLocked(projectId, state with
            {
                DevelopState = inconclusiveRunId is null ? "green" : "inconclusive",
                LineStop = null,
                InconclusiveRunId = inconclusiveRunId,
                LastWindowTipSha = state.Runs.LastOrDefault(run =>
                    MonolithTransitionAdapter.PostMergeCustodyAdvancesWindow(run.Status, run.Kind)
                    && !run.HasMissingEnvelopeEvidence())?.TipSha ?? missingEnvelope.WindowFromSha ?? state.LastGreenSha,
                Incidents = (state.Incidents ?? []).Select(incident => unsupported.Contains(incident)
                    ? incident with { ResolvedAtUtc = now } : incident).ToArray(),
            });
        }
    }

    public PostMergeProjectState Read(string projectId)
    {
        var state = ReadReceiptEvidence(projectId);
        return state with
        {
            Runs = state.Runs.Select(run => run.Status is "red" or "green" && run.HasMissingEnvelopeEvidence()
                ? run with { Status = "inconclusive", Reason = PostMergeRunRecord.MissingEnvelopeReason }
                : run).ToArray(),
        };
    }

    // Recovery needs the originally reported disposition to identify historical
    // red evidence. Record also compares the original receipt on replay.
    internal PostMergeProjectState ReadReceiptEvidence(string projectId)
    {
        lock (_gate) return ReadLocked(projectId);
    }

    internal PostMergeAcceptanceEvidence? ReadAcceptanceEvidence(string projectId)
    {
        lock (_gate)
        {
            var file = new FileInfo(PathFor(projectId));
            if (!file.Exists) return null;
            if (_acceptance.TryGetValue(projectId, out var cached)
                && cached.WriteTime == file.LastWriteTimeUtc && cached.Length == file.Length)
                return cached.Evidence;
            var json = File.ReadAllText(file.FullName);
            var state = ParseState(json, projectId);
            var receipts = PostMergeGreenRunPolicy.GreenRuns(state.Runs).Select(run => new PostMergeLastReport(run.TipSha, run.FinishedAtUtc!.Value)).ToArray();
            var window = state.PendingWindow;
            var waitingSince = window?.AdmissionReason is { Length: > 0 }
                ? JsonSerializer.Deserialize<StoredMetadata>(json, Json)?.AdmissionWaitingSinceUtc ?? window.ObservedAtUtc
                : (DateTimeOffset?)null;
            var version = CanonicalFields.Sha256Hex([state.LastGreenSha, window?.TipSha,
                window?.OpenedAtUtc?.ToString("O"), window?.AdmissionReason, waitingSince?.ToString("O"),
                .. receipts.Select(receipt => receipt.TipSha)]);
            var active = state.ActiveRun is { Status: "running" } run
                ? new PostMergeRunSummary(run.Id, run.Kind, run.Status, run.TipSha, run.StartedAtUtc, run.ExecutionHost)
                : null;
            var evidence = new PostMergeAcceptanceEvidence(receipts, state.LastGreenSha, window, waitingSince, version, active)
                { FullChecks = PostMergeGreenRunPolicy.FullChecks(state.Runs), FaultRate = FaultRatePolicy.Facts(state) };
            _acceptance[projectId] = (file.LastWriteTimeUtc, file.Length, evidence);
            return evidence;
        }
    }

    public void ObserveWindow(string projectId, PostMergeWindowObservation observation)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            if (state.PendingWindow?.ObservedAtUtc > observation.ObservedAtUtc
                || observation.OwnerRunId is { } owner && state.Runs.Any(run => run.Id == owner)
                || state.ActiveRun is { } active && active.TipSha == observation.TipSha && active.Id != observation.OwnerRunId) return;
            var verification = new PostMergeVerification(observation.TipSha, "window")
                .IncludeNightly(state.NightlyRequiredTipSha);
            WriteLocked(projectId, state with { PendingWindow = observation,
                NightlyRequiredTipSha = verification.NightlyTipSha });
        }
    }

    internal PostMergeProjectState RequireVerification(string projectId, PostMergeVerification requested)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            return WriteNightlyRequirementLocked(projectId, state,
                requested.IncludeNightly(state.NightlyRequiredTipSha).NightlyTipSha);
        }
    }

    internal PostMergeProjectState PreserveGateVerification(string projectId, GateSubject? subject, string? requestedTip = null)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            // Recover the requirement for a gate queued before nightly debt was persisted.
            var missing = PostMergeVerification.MissingNightlyFromGate(state, subject, requestedTip);
            return missing is null ? state : WriteNightlyRequirementLocked(projectId, state, missing);
        }
    }

    private PostMergeProjectState WriteNightlyRequirementLocked(string projectId, PostMergeProjectState state, string? tip)
    {
        if (tip == state.NightlyRequiredTipSha) return state;
        state = state with { NightlyRequiredTipSha = tip };
        WriteLocked(projectId, state);
        return state;
    }

    public void EndGateRun(string projectId, string id, DateTimeOffset now, string reason)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            if (state.ActiveRun is not { } active || active.Id != id) return;
            WriteLocked(projectId, state with { ActiveRun = null,
                PendingWindow = state.PendingWindow ?? new(active.TipSha,
                    active.WindowOpenedAtUtc ?? active.StartedAtUtc, now, state.WindowMinutes ?? 30, reason),
                DevelopState = state.LineStop is null ? "inconclusive" : "red",
                Runs = [.. state.Runs.TakeLast(511), active with
                    { Status = "inconclusive", FinishedAtUtc = now, Reason = reason }] });
        }
    }

    /// <summary>
    /// AGT-4760: asks for one more measurement of the newest known develop tip, even when that tip
    /// already has a receipt. A pending window keeps its observation; otherwise one is opened so
    /// gate placement sees the request.
    /// </summary>
    public PostMergeProjectState RequestFreshRun(string projectId, string requestedBy, string reason,
        DateTimeOffset now, string? liftedRunId = null)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            state = WithFreshRun(state, requestedBy, reason, now, liftedRunId);
            WriteLocked(projectId, state);
            return state;
        }
    }

    /// <summary>
    /// AGT-5683: asks for a fresh run of the requested tip for held quarantines and counts the request
    /// in the same write, so no restart separates the two. Returns null when another request or a run came first.
    /// </summary>
    internal PostMergeProjectState? RequestQuarantineCheck(string projectId, string requestedBy,
        Func<PostMergeProjectState, PostMergeQuarantineCheckRequest?> decide)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            if (state.FreshRun is not null || state.ActiveRun is not null) return null;
            if (decide(state) is not { } request) return null;
            state = WithFreshRun(state, requestedBy, request.Reason, request.RequestedAtUtc, liftedRunId: null, request.TipSha) with
                { QuarantineCheckRequests = [.. state.QuarantineCheckRequests.TakeLast(15), request] };
            WriteLocked(projectId, state);
            return state;
        }
    }

    internal void SetQuarantineChecks(string projectId, IReadOnlyList<PostMergeQuarantineCheck> checks)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            if (JsonSerializer.Serialize(state.QuarantineChecks, Json) == JsonSerializer.Serialize(checks, Json)) return;
            WriteLocked(projectId, state with { QuarantineChecks = checks });
        }
    }

    /// <summary>
    /// AGT-4760: the owner's "Lift develop stop: environment fault". In one write it records the
    /// lift, marks the run as an environment fault, resolves the incidents that sustained the
    /// stop, clears the stop and requests a fresh measurement. The red receipt stays unchanged.
    /// Returns null with a refusal code when the lift does not apply to the current state.
    /// </summary>
    internal (PostMergeProjectState? State, string? Refusal) LiftEnvironmentStop(string projectId, string? runId,
        string actor, string reason, string? approvedBy, string? approvalId, DateTimeOffset now,
        Func<PostMergeProjectState, PostMergeRunRecord, PostMergeIncident, bool> sustainsStop)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            var latestRed = state.Runs.LastOrDefault(item => item.Status == "red");
            var run = runId is null ? latestRed : state.Runs.LastOrDefault(item => item.Id == runId);
            var refusal = MonolithTransitionAdapter.PostMergeStopLiftRefusal(
                state.LineStop is not null || state.DevelopState == "red", run?.Status,
                run is not null && latestRed is not null && latestRed.Id != run.Id);
            if (refusal is not null) return (null, refusal);
            var resolved = new List<string>();
            var incidents = (state.Incidents ?? []).Select(item =>
            {
                if (item.ResolvedAtUtc is not null || !sustainsStop(state, run!, item)) return item;
                resolved.Add(item.Fingerprint);
                return item with { ResolvedAtUtc = now };
            }).ToArray();
            var lift = new PostMergeStopLift(run!.Id, run.TipSha, state.LineStop, actor, reason, now)
                { ApprovedBy = approvedBy, ApprovalId = approvalId, ResolvedIncidents = resolved };
            state = WithFreshRun(state with
            {
                DevelopState = "inconclusive", LineStop = null, InconclusiveRunId = run.Id, Incidents = incidents,
                StopLifts = [.. state.StopLifts.TakeLast(63), lift],
            }, actor, reason, now, run.Id);
            WriteLocked(projectId, state);
            return (state, null);
        }
    }

    private static PostMergeProjectState WithFreshRun(PostMergeProjectState state, string requestedBy, string reason,
        DateTimeOffset now, string? liftedRunId, string? knownTip = null)
    {
        var tip = knownTip ?? state.PendingWindow?.TipSha ?? state.LastWindowTipSha ?? state.Runs.LastOrDefault()?.TipSha
            ?? throw new InvalidOperationException("No develop tip has been observed yet.");
        return state with
        {
            FreshRun = new(tip, now, requestedBy, reason) { LiftedRunId = liftedRunId },
            PendingWindow = state.PendingWindow ?? new(tip, now, now, state.WindowMinutes ?? 30, null),
        };
    }

    public void SetGateSubject(string projectId, string? subjectId)
    {
        lock (_gate) WriteLocked(projectId, ReadLocked(projectId) with { GateSubjectId = subjectId },
            replaceGateCreation: true);
    }

    internal CreateGateSubjectRequest? ReadGateCreation(string projectId)
    {
        lock (_gate) return ReadMetadata(PathFor(projectId))?.GateCreation;
    }

    internal void BeginGateCreation(string projectId, CreateGateSubjectRequest request)
    {
        lock (_gate) WriteLocked(projectId, ReadLocked(projectId), gateCreation: request, replaceGateCreation: true);
    }

    public void CloseWindow(string projectId, string reason, DateTimeOffset now, string? expectedTip = null)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            if (state.PendingWindow is not { } pending || expectedTip is not null && pending.TipSha != expectedTip) return;
            WriteLocked(projectId, state with { PendingWindow = null,
                ClosedWindow = new(pending.TipSha, now, reason), GateSubjectId = null });
        }
    }

    public PostMergeProjectState UpdateIncidents(string projectId,
        Func<IReadOnlyList<PostMergeIncident>, IReadOnlyList<PostMergeIncident>> update)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            state = state with { Incidents = update(state.Incidents ?? []) };
            WriteLocked(projectId, state);
            return state;
        }
    }

    public PostMergeProjectState? Record(string projectId, PostMergeRunRecord run,
        string? owner = null, long fence = 0, DateTimeOffset? observedAt = null, bool hostEnvelopeUnavailable = false)
    {
        PostMergeProjectState state;
        lock (_gate)
        {
            if (run.Commands is null || run.Verdicts is null)
                return null;
            state = ReadLocked(projectId);
            if (state.Runs.FirstOrDefault(item => item.Id == run.Id) is { } recorded)
                return JsonSerializer.Serialize(recorded with { HostEnvelopeUnavailable = null }, Json)
                    == JsonSerializer.Serialize(run, Json) ? state : null;
            // Historical receipts may predate command evidence validation.
            if (HasBlankCommandEvidence(run)
                || run.Commands.Distinct(StringComparer.Ordinal).Count() != run.Commands.Count)
                return null;
            var active = state.ActiveRun;
            var custody = ReadCustodyLocked(projectId);
            var now = observedAt ?? run.StartedAtUtc;
            if (active?.Id == run.Id && custody?.RunId == run.Id
                && !MonolithTransitionAdapter.PostMergeCustodyMayWrite(owner, fence, custody.Owner,
                    custody.Fence, custody.ExpiresAtUtc, now, run.Status == "running", run.Status != "running")) return null;
            if (active?.Id == run.Id && custody is null && owner is not null) return null;
            if (run.Status == "running")
            {
                if (active?.Id == run.Id)
                    return active.TipSha == run.TipSha && active.Kind == run.Kind
                        && active.Project == run.Project && active.StartedAtUtc == run.StartedAtUtc
                        && active.Commands.SequenceEqual(run.Commands, StringComparer.Ordinal) ? state : null;
                if (active is not null && !MonolithTransitionAdapter.PostMergeCustodyMayReplace(
                        active.StartedAtUtc, active.Kind, custody?.ExpiresAtUtc, now))
                    return null;
                if (active is not null)
                    state = state with { Runs = [.. state.Runs.TakeLast(510), active with
                    {
                        Status = "inconclusive", FinishedAtUtc = now,
                        Reason = ExpiredCustodyReason,
                    }] };
                custody = owner is null ? null : new(run.Id, owner, 1, now + PostMergeCustodyPolicy.LeaseDuration);
                state = state with { DevelopState = state.LineStop is null ? "running" : "red", ActiveRun = run, PendingWindow = state.PendingWindow?.TipSha == run.TipSha ? null : state.PendingWindow };
            }
            else if (run.Status == "skipped")
            {
                if (active is not null
                    || !string.Equals(run.TipSha, state.LastGreenSha, StringComparison.OrdinalIgnoreCase))
                    return null;
                state = state with { DevelopState = state.LineStop is null ? "green" : "red",
                    Runs = [.. state.Runs.TakeLast(511), run] };
            }
            else if (run.Status is "green" or "red" or "inconclusive")
            {
                if (active is null || active.Id != run.Id || active.TipSha != run.TipSha
                    || active.Kind != run.Kind || active.Project != run.Project || active.StartedAtUtc != run.StartedAtUtc
                    || !ValidCommandCoverage(active, run) || run.FinishedAtUtc is null
                    || run.FinishedAtUtc < run.StartedAtUtc
                    || run.Verdicts.Count == 0 && MonolithTransitionAdapter.PostMergeCustodyNeedsVerdict(run.Status)
                    || run.Status == "green" && (run.Verdicts.Any(verdict => verdict.TimedOut)
                        || run.Verdicts.Any(verdict => verdict.ExitCode != 0)
                        && run.Failure?.AllFailuresQuarantined != true))
                    return null;
                if (hostEnvelopeUnavailable) run = run with { HostEnvelopeUnavailable = true };
                var missingEnvelope = run.HasMissingEnvelopeEvidence();
                var status = missingEnvelope ? "inconclusive" : run.Status;
                state = state with
                {
                    DevelopState = state.LineStop is not null && missingEnvelope ? "red" : status,
                    InconclusiveRunId = missingEnvelope ? run.Id : state.InconclusiveRunId,
                    AttributionEscalatedTaskId = status == "green"
                        ? null : state.AttributionEscalatedTaskId,
                    LastGreenSha = status == "green" ? run.TipSha : state.LastGreenSha,
                    LastWindowTipSha = MonolithTransitionAdapter.PostMergeCustodyAdvancesWindow(status, run.Kind)
                        ? run.TipSha : state.LastWindowTipSha,
                    NightlyRequiredTipSha = state.NightlyRequiredTipSha is { } requiredTip
                        && new PostMergeVerification(requiredTip, "nightly").IsMeasuredBy(run)
                            ? null : state.NightlyRequiredTipSha,
                    ActiveRun = null,
                    PendingWindow = state.PendingWindow is { } pending && pending.OwnerRunId == run.Id
                        ? pending.TipSha == run.TipSha && status is "green" or "red" ? null
                            : pending with { AdmissionReason = run.Reason, OwnerRunId = null }
                        : state.PendingWindow,
                    // AGT-4760: the first measurement started after a fresh-run request answers it.
                    FreshRun = state.FreshRun is { } fresh && run.StartedAtUtc >= fresh.RequestedAtUtc
                        ? null : state.FreshRun,
                    FlakyHistory = [.. (state.FlakyHistory ?? [])
                        .Where(item => item.AtUtc >= run.FinishedAtUtc.Value.AddDays(-14)),
                        .. (missingEnvelope ? [] : run.FlakyTests).Select(test => new PostMergeFlakyOccurrence(test, run.Id,
                            run.FinishedAtUtc.Value))],
                    Runs = [.. state.Runs.TakeLast(511), run],
                };
            }
            else return null;
            WriteLocked(projectId, state, custody, replaceCustody: true);
        }
        if (run.Status == "green" && !run.HasMissingEnvelopeEvidence()) GreenRecorded?.Invoke(projectId);
        return state;
    }

    internal static bool HasBlankCommandEvidence(PostMergeRunRecord run) =>
        run.Commands.Any(string.IsNullOrWhiteSpace)
        || run.Verdicts.Any(verdict => verdict is null || string.IsNullOrWhiteSpace(verdict.Command));

    // Receipt integrity belongs at the persistence boundary. Custody and state
    // transitions remain decisions of the orchestration adapter above.
    private static bool ValidCommandCoverage(PostMergeRunRecord active, PostMergeRunRecord run)
    {
        if (!active.Commands.SequenceEqual(run.Commands, StringComparer.Ordinal)) return false;
        var coverage = active.Commands.ToDictionary(command => command,
            _ => new List<PostMergeCommandVerdict>(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var shardIds = new HashSet<(string Command, int Index)>();
        var shardDirectories = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var verdict in run.Verdicts)
        {
            if (verdict is null || string.IsNullOrWhiteSpace(verdict.Command) || !seen.Add(verdict.Command))
                return false;
            if (coverage.TryGetValue(verdict.Command, out var exact))
            {
                exact.Add(verdict);
                continue;
            }
            // The host represents shards with a suite ID, an explicit terminal
            // shard count, and generated settings commands. Only a suite that
            // opted into sharding at start may replace its original command.
            var suite = verdict.SuiteId;
            if (suite is null || !ShardCount(active.Envelope?.ShardPlan, suite, out var planned)
                || !ShardCount(run.Envelope?.ShardPlan, suite, out var completed)
                || planned != "auto" && planned != completed
                || !int.TryParse(completed, out var count) || count < 1 || count > ProjectTestSuite.MaxShards
                || run.SuiteSelection is not { } selection
                || !selection.SuiteCommands.TryGetValue(suite, out var original)
                || original is null || !coverage.ContainsKey(original)
                || active.SuiteSelection?.SuiteCommands is { Count: > 0 } frozen
                    && (!frozen.TryGetValue(suite, out var frozenCommand) || frozenCommand != original)
                || !original.Contains("dotnet test ", StringComparison.Ordinal)
                || !original.Contains("--no-build", StringComparison.Ordinal)) return false;
            var bare = System.Text.RegularExpressions.Regex.Replace(original,
                "\\s--filter(?:\\s+|=)(?:\"[^\"]*\"|'[^']*'|\\S+)", "").Trim();
            var prefix = bare + " --settings '";
            if (verdict.Command.Length <= prefix.Length
                || !verdict.Command.StartsWith(prefix, StringComparison.Ordinal)
                || !verdict.Command.EndsWith("'", StringComparison.Ordinal)) return false;
            var settingsArgument = verdict.Command[prefix.Length..^1];
            // The runner shell-quotes one path, escaping apostrophes as '\''.
            // An unescaped quote ends that argument and permits extra arguments.
            const string escapedQuote = "'\\''";
            if (settingsArgument.Replace(escapedQuote, "", StringComparison.Ordinal).Contains('\''))
                return false;
            var settings = settingsArgument.Replace(escapedQuote, "'", StringComparison.Ordinal);
            if (!TryShardPath(settings, active.Id, count, out var directory, out var index)
                || !shardIds.Add((original, index))) return false;
            if (!shardDirectories.TryAdd(original, directory) && shardDirectories[original] != directory)
                return false;
            coverage[original].Add(verdict);
        }
        foreach (var (command, verdicts) in coverage)
        {
            if (verdicts.Count == 0)
            {
                if (run.Status == "green") return false;
                continue; // Red and interrupted runs may stop before the next command.
            }
            if (verdicts.Any(verdict => verdict.Command == command))
            {
                if (verdicts.Count != 1) return false;
                continue;
            }
            var suite = verdicts[0].SuiteId!;
            if (verdicts.Any(verdict => verdict.SuiteId != suite)
                || !ShardCount(run.Envelope?.ShardPlan, suite, out var completed)
                || !int.TryParse(completed, out var count)
                || (run.Status == "green" ? verdicts.Count != count : verdicts.Count > count)) return false;
        }
        return run.Status != "green" || active.Commands.Count > 0;
    }

    private static bool TryShardPath(string path, string runId, int count, out string directory, out int index)
    {
        directory = "";
        index = -1;
        // Exactly two leading forward slashes denote UNC. Other absolute POSIX
        // prefixes keep backslashes literal, even in the first directory name.
        var forwardUnc = path.StartsWith("//", StringComparison.Ordinal)
            && !path.StartsWith("///", StringComparison.Ordinal);
        if (forwardUnc && path.Contains('\\'))
            return false;
        var unc = forwardUnc || path.StartsWith(@"\\", StringComparison.Ordinal);
        var drive = path is [var letter, ':', '/' or '\\', ..] && char.IsAsciiLetter(letter);
        if (unc || drive) path = path.Replace('\\', '/');
        else if (!path.StartsWith('/')) return false;

        var rootLength = unc ? 2 : drive ? 3 : 1;
        var parts = path[rootLength..].Split('/');
        if (parts.Length < (unc ? 4 : 2) || parts[^2] != "post-merge-" + runId
            || parts.Any(part => part is "." or ".." || part.Contains('\0'))
            || (unc || drive) && parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')
                || part.AsSpan().ContainsAny("<>:\"|?*")))
            return false;

        const string prefix = "shard-";
        const string extension = ".runsettings";
        var filename = parts[^1];
        if (filename.Length <= prefix.Length + extension.Length
            || !filename.StartsWith(prefix, StringComparison.Ordinal)
            || !filename.EndsWith(extension, StringComparison.Ordinal)
            || !int.TryParse(filename.AsSpan(prefix.Length, filename.Length - prefix.Length - extension.Length), out index)
            || index < 0 || index >= count
            || filename != FormattableString.Invariant($"{prefix}{index}{extension}"))
            return false;

        directory = path[..path.LastIndexOf('/')];
        return true;
    }

    private static bool ShardCount(string? plan, string suite, out string count)
    {
        var entries = (plan ?? "").Split(',').Where(entry => entry.StartsWith(suite + "=", StringComparison.Ordinal)).ToArray();
        count = entries.Length == 1 ? entries[0][(suite.Length + 1)..] : "";
        return entries.Length == 1;
    }

    public PostMergeCustody? RenewCustody(string projectId, string runId, string owner, long fence,
        DateTimeOffset now, bool recover, string? recoveryId = null)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            var current = ReadCustodyLocked(projectId);
            if (recover && recoveryId is not null && current?.RecoveryId == recoveryId
                && state.ActiveRun?.Id == runId && current.Owner == owner
                && (fence == current.Fence || fence == current.Fence - 1)) return current;
            if (state.ActiveRun?.Id != runId || current?.RunId != runId
                || !MonolithTransitionAdapter.PostMergeCustodyMayRecover(owner, fence, current.Owner, current.Fence)
                || !recover && !MonolithTransitionAdapter.PostMergeCustodyMayWrite(owner, fence, current.Owner,
                    current.Fence, current.ExpiresAtUtc, now, false)) return null;
            var renewed = current with { Fence = recover ? checked(current.Fence + 1) : current.Fence,
                ExpiresAtUtc = now + PostMergeCustodyPolicy.LeaseDuration,
                RecoveryId = recover ? recoveryId : current.RecoveryId };
            WriteLocked(projectId, state, renewed, replaceCustody: true);
            return renewed;
        }
    }

    public PostMergeCustody? ReadCustody(string projectId)
    {
        lock (_gate) return ReadCustodyLocked(projectId);
    }

    internal PostMergeWindowGrant? ReadGrant(string projectId)
    {
        lock (_gate) return ReadMetadata(PathFor(projectId))?.Grant;
    }

    internal void WriteGrant(string projectId, PostMergeWindowGrant? grant)
    {
        lock (_gate) WriteLocked(projectId, ReadLocked(projectId), grant: grant, replaceGrant: true);
    }

    /// <summary>AGT-5583: the last claim of a dedicated host, kept across restarts.</summary>
    internal PostMergeDedicatedRequest? ReadDedicatedRequest(string projectId)
    {
        lock (_gate) return ReadMetadata(PathFor(projectId))?.DedicatedRequest;
    }

    internal void WriteDedicatedRequest(string projectId, PostMergeDedicatedRequest? request)
    {
        lock (_gate) WriteLocked(projectId, ReadLocked(projectId), dedicated: request, replaceDedicated: true);
    }

    /// <summary>
    /// AGT-5583: names the dedicated host a pending window is left to. The dedicated host's own
    /// observation says more (its load, memory or slots) and stays, as does the progress of a live run.
    /// </summary>
    internal void ObserveDedicatedWait(string projectId, string hostId)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            var reason = PostMergeClaimProtocol.DedicatedHostWait(hostId);
            if (state.PendingWindow is not { OwnerRunId: null } pending
                || pending.HostId == hostId || pending.AdmissionReason == reason) return;
            WriteLocked(projectId, state with { PendingWindow = pending with { AdmissionReason = reason } });
        }
    }

    /// <summary>
    /// AGT-5701: a drained runner gives the window free. Its dedicated request ends, and a pending
    /// window no longer names its host. The progress of a live run stays.
    /// </summary>
    internal void LeaveWindow(string projectId, string runnerId, string hostId)
    {
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            var asked = ReadMetadata(PathFor(projectId))?.DedicatedRequest;
            var ends = asked?.RunnerId == runnerId;
            var wait = PostMergeClaimProtocol.DedicatedHostWait(hostId);
            var named = state.PendingWindow is { OwnerRunId: null } window && (window.HostId == hostId
                || window.AdmissionReason is { } reason
                    && (reason == wait || reason.StartsWith(wait + ":", StringComparison.Ordinal)));
            if (!ends && !named) return;
            if (named)
                state = state with { PendingWindow = state.PendingWindow! with { HostId = null,
                    AdmissionReason = state.PendingWindow.AdmissionReason is null ? null : PostMergeClaimProtocol.AvailableHostWait } };
            WriteLocked(projectId, state, dedicated: ends ? null : asked, replaceDedicated: true);
        }
    }

    private sealed record StoredMetadata(PostMergeCustody? Custody, PostMergeWindowObservation? PendingWindow,
        DateTimeOffset? AdmissionWaitingSinceUtc, PostMergeWindowGrant? Grant, CreateGateSubjectRequest? GateCreation,
        PostMergeDedicatedRequest? DedicatedRequest);

    private static StoredMetadata? ReadMetadata(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<StoredMetadata>(File.ReadAllText(path), Json) : null;

    private PostMergeCustody? ReadCustodyLocked(string projectId) => ReadMetadata(PathFor(projectId))?.Custody;

    /// <summary>Records the repair card after its own escalation move succeeds; evidence only, never a placement input.</summary>
    public void RecordAttributionEscalation(string projectId, string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new ArgumentException("An escalated repair card ID is required.", nameof(taskId));
        lock (_gate)
        {
            var state = ReadLocked(projectId);
            WriteLocked(projectId, state with { AttributionEscalatedTaskId = taskId });
        }
    }

    private PostMergeProjectState ReadLocked(string projectId)
    {
        var path = PathFor(projectId);
        if (!File.Exists(path)) return PostMergeProjectState.Empty(projectId);
        return ParseState(File.ReadAllText(path), projectId);
    }

    private static PostMergeProjectState ParseState(string json, string projectId)
        => JsonSerializer.Deserialize<PostMergeProjectState>(json, Json)
            ?? throw new IOException($"Post-merge state for {projectId} is empty.");

    private void WriteLocked(string projectId, PostMergeProjectState state,
        PostMergeCustody? custody = null, bool replaceCustody = false,
        PostMergeWindowGrant? grant = null, bool replaceGrant = false,
        CreateGateSubjectRequest? gateCreation = null, bool replaceGateCreation = false,
        PostMergeDedicatedRequest? dedicated = null, bool replaceDedicated = false)
    {
        var path = PathFor(projectId);
        Directory.CreateDirectory(_root);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var document = JsonSerializer.SerializeToNode(state, Json)!;
        var previous = ReadMetadata(path);
        document["grant"] = JsonSerializer.SerializeToNode(replaceGrant ? grant : previous?.Grant, Json);
        document["custody"] = JsonSerializer.SerializeToNode(replaceCustody ? custody : previous?.Custody, Json);
        if ((replaceGateCreation ? gateCreation : previous?.GateCreation) is { } creation)
            document["gateCreation"] = JsonSerializer.SerializeToNode(creation, Json);
        if ((replaceDedicated ? dedicated : previous?.DedicatedRequest) is { } asked)
            document["dedicatedRequest"] = JsonSerializer.SerializeToNode(asked, Json);
        if (state.PendingWindow is { AdmissionReason.Length: > 0 } pending)
        {
            var since = previous?.PendingWindow is { AdmissionReason.Length: > 0 } prior && prior.TipSha == pending.TipSha
                ? previous.AdmissionWaitingSinceUtc ?? prior.ObservedAtUtc : pending.ObservedAtUtc;
            document["admissionWaitingSinceUtc"] = since;
        }
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, document, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
        _acceptance.Remove(projectId);
    }

    private string PathFor(string projectId)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(projectId, "^PROJ-[0-9]{3,}$"))
            throw new ArgumentException("A stable project ID is required.", nameof(projectId));
        return Path.Combine(_root, projectId + ".json");
    }
}

internal sealed record PostMergeAcceptanceEvidence(IReadOnlyList<PostMergeLastReport> GreenReceipts,
    string? LastGreenSha, PostMergeWindowObservation? PendingWindow, DateTimeOffset? AdmissionWaitingSinceUtc, string Version, PostMergeRunSummary? ActiveRun)
{
    /// <summary>The green runs that left out no suite, newest first. Not part of <see cref="Version"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<TaskFullCheck> FullChecks { get; init; } = [];

    /// <summary>AGT-5585: what the fault rate is made of. Not part of <see cref="Version"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public FaultRateFacts FaultRate { get; init; } = FaultRateFacts.None;
}

public sealed record PostMergeCustody(string RunId, string Owner, long Fence, DateTimeOffset ExpiresAtUtc, string? RecoveryId = null);

internal sealed record PostMergeWindowGrant(string RunnerId, string InstanceId, string HostId, PostMergeGrant Lease);

/// <summary>AGT-5583: when a dedicated host last asked for a project's window.</summary>
internal sealed record PostMergeDedicatedRequest(string RunnerId, string HostId, DateTimeOffset AskedAtUtc);
