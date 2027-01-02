using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.Cli;
using AgentStudio.Runner;
using StatusCommandRunSummary = AgentStudio.TaskServer.Contracts.StatusCommandRunSummary;
using StatusCommandSummary = AgentStudio.TaskServer.Contracts.StatusCommandSummary;

namespace AgentStudio.Tasks;

/// <summary>
/// Materializes remote CLI usage as the same durable per-task receipt consumed
/// by the board and project token rollups. Remote executions stream provider
/// JSON into <c>cli-output.log</c>, but they do not pass through the in-process
/// message bus that normally creates token events.
/// </summary>
public sealed class RemoteTokenReceiptService
{
    private readonly ITokenPricing _pricing;
    private readonly CliUsageParserRegistry _parsers;
    private readonly ICliModelRegistry _models;
    private readonly TaskMutationService _mutations;
    private readonly TaskSessionLog _sessions;
    private readonly ILogger<RemoteTokenReceiptService> _logger;

    public RemoteTokenReceiptService(ITokenPricing pricing,
        CliUsageParserRegistry parsers,
        ICliModelRegistry models,
        TaskMutationService mutations,
        TaskSessionLog sessions,
        ILogger<RemoteTokenReceiptService> logger)
    {
        _pricing = pricing;
        _parsers = parsers;
        _models = models;
        _mutations = mutations;
        _sessions = sessions;
        _logger = logger;
    }

    public RemoteTokenReceiptResult PersistFromLog(
        TaskInfo task,
        string runAttemptId,
        string runnerId,
        string? effectiveModel = null,
        AgentStudio.TaskServer.Contracts.SessionContinuationLedgerEntry? sessionContinuation = null)
        => PersistFromLog(task, runAttemptId, runnerId, effectiveModel, sessionContinuation, requireSession: false);

    private RemoteTokenReceiptResult PersistFromLog(
        TaskInfo task,
        string runAttemptId,
        string runnerId,
        string? effectiveModel,
        AgentStudio.TaskServer.Contracts.SessionContinuationLedgerEntry? sessionContinuation,
        bool requireSession)
    {
        var continuation = sessionContinuation ?? SessionContinuationLedgerStore.Latest(task.FolderPath);
        if (!string.Equals(continuation?.AttemptId, runAttemptId, StringComparison.Ordinal))
            continuation = null;
        if (continuation is not null)
            _sessions.BackfillSessionContinuation(task.Id, continuation, task.WatchPath);
        var path = TaskPaths.CliOutputLog(task.FolderPath);
        // Keep each frame's original log position through attempt filtering;
        // a re-attach can select a wider window without renumbering a turn.
        var lines = CliOutputLogParser.ParseFile(path)
            .Select((line, index) => (Line: line, Index: index))
            .ToList();
        var statusCommands = lines
            .Where(item => item.Line.Stream == "system")
            .Select(item => StatusCommandRunSummary.FromLogLine(item.Line.Text))
            .LastOrDefault(item => item?.AttemptId == runAttemptId)?.Commands;

        var run = _sessions.ReadSessionEvents(task.Id, task.WatchPath)
            .LastOrDefault(entry => string.Equals(
                entry.RunAttemptId,
                runAttemptId,
                StringComparison.OrdinalIgnoreCase));
        var runModel = FirstNonBlank(run?.Model, effectiveModel, task.Model);
        var runCli = FirstNonBlank(run?.Cli, ModelIdentity.Resolve(runModel)?.Cli, task.CliType, task.Agent);
        if (!CliTypes.IsValid(runCli)) runCli = ModelIdentity.Resolve(runModel)?.Cli;
        // The fenced session is the durable source of execution dimensions.
        var cliType = NormalizeCli(runCli);
        var thinkingLevel = FirstNonBlank(run?.ThinkingLevel, task.ThinkingLevel);
        var host = FirstNonBlank(runnerId, run?.ExecutionLocation?.RunnerId) ?? TokenUsageHost.UnrecordedRemote;

        // AGT-4660: a run without priceable usage still leaves one explicit,
        // zero-token unpriced row for its attempt, so a missing receipt is
        // visible instead of silently absent. A later replay that finds usage
        // replaces the marker, because both share the attempt participant.
        RemoteTokenReceiptResult PersistWithoutUsage(string reason, string warning)
        {
            var marker = new TaskTokenCall
            {
                Ts = run?.FinishedAt ?? DateTime.UtcNow,
                Model = runModel,
                DisplayModel = runModel is null ? null : ModelIdentity.Label(runModel) ?? runModel,
                ThinkingLevel = thinkingLevel,
                SessionMode = continuation?.SessionMode,
                ParticipantId = $"{TokenUsageHost.RemoteRunnerParticipantPrefix}{runAttemptId}",
                CliType = cliType,
                Host = host,
                ModelPriced = false,
                EstimatedApiCostUsd = 0m,
                UnpricedReason = reason,
            };
            var written = _mutations.SetRemoteUnpricedMarkerOnFolder(
                task.FolderPath, runAttemptId, marker, statusCommands);
            if (!written)
            {
                _logger.LogWarning(
                    "remote-token-receipt-marker-write-failed task={TaskKey} attempt={Attempt} reason={Reason}",
                    task.Key ?? task.Id, runAttemptId, reason);
                return new RemoteTokenReceiptResult(false, 0,
                    statusCommands is null ? warning : "The status command receipt could not be persisted.",
                    StatusCommands: statusCommands);
            }
            return new RemoteTokenReceiptResult(true, 0, warning, StatusCommands: statusCommands,
                UnpricedReason: reason);
        }

        // A recovered attempt without a session has no safe window in the shared card log.
        if (requireSession && run is null)
            return PersistWithoutUsage(TokenUsageUnpricedReasons.SessionEvidenceMissing,
                "The ended remote attempt has no session record to identify its usage.");

        var parser = _parsers.Get(runCli);
        if (parser is null)
            return PersistWithoutUsage(TokenUsageUnpricedReasons.NoUsageParser,
                "No usage parser is registered for the run CLI.");
        var earlierLines = new List<(CliOutputLine Line, int Index)>();
        if (run is not null)
        {
            // One task log can contain several continuation attempts. Restrict
            // the receipt to the fenced session being completed so a later
            // completion cannot count an earlier turn twice.
            var from = run.Ts.AddSeconds(-5);
            var through = (run.FinishedAt ?? DateTime.UtcNow).AddSeconds(5);
            earlierLines = lines.Where(item => item.Line.Timestamp < from).ToList();
            lines = lines
                .Where(item => item.Line.Timestamp >= from && item.Line.Timestamp <= through)
                .ToList();
        }
        List<ObservedUsage> Observe(IEnumerable<(CliOutputLine Line, int Index)> source)
        {
            var observed = new List<ObservedUsage>();
            foreach (var (line, lineIndex) in source)
            {
                if (!string.Equals(line.Stream, "stdout", StringComparison.OrdinalIgnoreCase)) continue;
                if (!line.Text.AsSpan().TrimStart().StartsWith("{")) continue;
                try
                {
                    using var document = JsonDocument.Parse(line.Text);
                    // Claude's legacy fallback accepts any top-level usage object,
                    // including Codex turn.completed frames. Never parse another
                    // provider's turn with the current card's parser.
                    if (parser.CliType == "claude"
                        && document.RootElement.TryGetProperty("type", out var frameType)
                        && frameType.GetString() == "turn.completed") continue;
                    var modelIndex = 0;
                    foreach (var usage in parser.ParseAll(
                                 document.RootElement,
                                 runModel,
                                 _models))
                    {
                        if (usage.Input + usage.Output + usage.CacheRead + usage.CacheWrite <= 0) continue;
                        var identity = usage.CumulativeScope is { } scope
                            ? "scope:" + Convert.ToHexString(SHA256.HashData(
                                Encoding.UTF8.GetBytes(scope + "\n" + usage.Model?.Trim().ToLowerInvariant())))[..24]
                            : $"turn:{lineIndex:D8}:{modelIndex:D2}";
                        observed.Add(new ObservedUsage(
                            line.Timestamp == default ? DateTime.UtcNow : line.Timestamp,
                            usage,
                            identity,
                            parser.CliType != "codex" || (document.RootElement.TryGetProperty("usage", out var counters)
                                && counters.TryGetProperty("cached_input_tokens", out var cached)
                                && cached.ValueKind == JsonValueKind.Number)));
                        modelIndex++;
                    }
                }
                catch (JsonException ex)
                {
                    // Most CLI output is prose or tool traffic. Only provider usage
                    // frames are JSON, so a parse miss is expected and silent.
                    SilentCatch.Note(ex, "RemoteTokenReceiptService: non-JSON CLI output is not a usage frame.");
                }
            }
            return observed;
        }

        var attemptUsage = Observe(lines);
        // Only a running session total needs the part before this attempt.
        var earlierUsage = attemptUsage.Any(item => item.Usage.CumulativeScope is not null)
            ? Observe(earlierLines)
            : [];

        var entries = LatestCumulativeSnapshots(attemptUsage, earlierUsage)
            .Select(item => new OrchestratorLogEntry
            {
                Ts = item.Ts,
                Kind = OrchestratorLogKinds.Observation,
                Topic = "remote-task-token-receipt",
                Summary = item.Usage.ModelMismatch
                    ? "Remote coding-agent token usage (model mismatch)."
                    : "Remote coding-agent token usage.",
                JobId = task.Id,
                ParticipantId = $"agent:remote-runner:{runAttemptId}:usage:{item.Identity}",
                TokenUsage = new OrchestratorTokenUsage
                {
                    // Observed usage is authoritative. Never replace it
                    // with the card pin, because pricing follows this id.
                    Model = item.Usage.Model,
                    PinnedModel = item.Usage.PinnedModel,
                    ModelMismatch = item.Usage.ModelMismatch,
                    InputTokens = SafeInt(item.Usage.Input),
                    OutputTokens = SafeInt(item.Usage.Output),
                    CacheReadTokens = SafeInt(item.Usage.CacheRead),
                    CacheCreationTokens = SafeInt(item.Usage.CacheWrite),
                    InputIncludesCached = item.CacheSplitKnown ? item.Usage.InputIncludesCached : null,
                    UsageNormalization = parser.CliType == "codex" && item.CacheSplitKnown
                        ? AgentStudio.TaskServer.Contracts.ProviderUsageNormalization.OpenAiInputIncludesCachedV1 : null,
                    ReasoningTokens = item.Usage.ReasoningOutput is { } reasoning ? SafeInt(reasoning) : null,
                    ThinkingLevel = thinkingLevel,
                    SessionMode = continuation?.SessionMode,
                    CliType = cliType,
                    Host = host,
                    CountsOnlyAdded = item.CountsOnlyAdded ? true : null,
                },
            })
            .ToList();

        if (entries.Count == 0)
            return PersistWithoutUsage(TokenUsageUnpricedReasons.NoUsageReported,
                "The remote CLI log reports no token usage added by this attempt.");

        var summary = TaskTokenSummaryFold.PerJob(_pricing.Price(entries)).GetValueOrDefault(task.Id);
        if (summary is null)
            return PersistWithoutUsage(TokenUsageUnpricedReasons.UsageNotSummarized,
                "Token usage frames could not be summarized.");

        var written = _mutations.SetRemoteTokenSummaryOnFolder(
            task.FolderPath,
            runAttemptId,
            summary,
            statusCommands);
        if (!written)
        {
            _logger.LogWarning(
                "remote-token-receipt-write-failed task={TaskKey} runner={Runner} attempt={Attempt}",
                task.Key ?? task.Id,
                runnerId,
                runAttemptId);
            return new RemoteTokenReceiptResult(false, entries.Count, "The token receipt could not be persisted.", StatusCommands: statusCommands);
        }

        return new RemoteTokenReceiptResult(true, entries.Count, null, summary.TotalTokens, statusCommands);
    }

    /// <summary>
    /// AGT-4660: writes the receipt of every finished remote attempt of the
    /// card that has no receipt row yet. A run closed as superseded by its
    /// successor's start, or lost before its completion arrived, never passed
    /// through <see cref="PersistFromLog"/>; 46 coding runs of cards finished
    /// 27-30 November 2026 had no row at all. Each such attempt gets its logged
    /// usage, or the explicit unpriced marker. Attempts with any row are left
    /// alone, so the pass is idempotent and costs one task.json read when
    /// nothing is missing. A completion calls it for the earlier attempts of
    /// its card; <see cref="RemoteAttemptReceiptSweep"/> calls it for attempts
    /// that ended with no later completion.
    /// </summary>
    public int PersistMissingAttemptReceipts(TaskInfo task, string? exceptAttemptId = null)
        => PersistMissing(task, exceptAttemptId, endedAttempts: null).Written;

    /// <summary>
    /// Sweep entry: like <see cref="PersistMissingAttemptReceipts"/>, limited
    /// to the attempts the authority reports as ended; such an attempt counts
    /// as finished even when its session row is still open (a lost attempt
    /// nothing superseded).
    /// An ended attempt without a session gets an unpriced marker.
    /// <c>Complete</c> is true when every ended attempt owns a receipt row.
    /// </summary>
    public (int Written, bool Complete) PersistEndedAttemptReceipts(TaskInfo task, IReadOnlySet<string> endedAttempts)
        => PersistMissing(task, exceptAttemptId: null, endedAttempts);

    private (int Written, bool Complete) PersistMissing(TaskInfo task, string? exceptAttemptId,
        IReadOnlySet<string>? endedAttempts)
    {
        var recorded = RecordedAttempts(task.FolderPath);
        if (recorded is null) return (0, false);
        if (endedAttempts is not null && endedAttempts.All(recorded.Contains)) return (0, true);
        var written = 0;
        var complete = true;
        var finished = _sessions.ReadSessionEvents(task.Id, task.WatchPath)
            .Where(entry => !string.IsNullOrWhiteSpace(entry.RunAttemptId)
                            && (endedAttempts is null || endedAttempts.Contains(entry.RunAttemptId!)))
            .GroupBy(entry => entry.RunAttemptId!, StringComparer.Ordinal)
            .Select(group => group.LastOrDefault(entry => entry.FinishedAt is not null)
                             ?? (endedAttempts is not null ? group.Last() : null))
            .OfType<SessionEvent>()
            .ToDictionary(run => run.RunAttemptId!, StringComparer.Ordinal);
        foreach (var attemptId in (IEnumerable<string>?)endedAttempts ?? finished.Keys)
        {
            if (string.Equals(attemptId, exceptAttemptId, StringComparison.Ordinal)
                || recorded.Contains(attemptId)) continue;
            try
            {
                var run = finished.GetValueOrDefault(attemptId);
                var receipt = PersistFromLog(task, attemptId,
                    FirstNonBlank(run?.ExecutionLocation?.RunnerId) ?? TokenUsageHost.UnrecordedRemote,
                    run?.Model, sessionContinuation: null, requireSession: true);
                if (receipt.Persisted) written++;
                else complete = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort beside a settled completion: the next completion or sweep retries.
                complete = false;
                _logger.LogWarning(ex, "remote-token-receipt-predecessor-failed task={TaskKey} attempt={Attempt}",
                    task.Key ?? task.Id, attemptId);
            }
        }
        return (written, complete);
    }

    /// <summary>Attempt ids that already own a receipt row, or null when task.json cannot be read.</summary>
    private HashSet<string>? RecordedAttempts(string folderPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folderPath, "task.json")));
            var summary = document.RootElement.TryGetProperty("tokenSummary", out var tokenSummary)
                          && tokenSummary.ValueKind == JsonValueKind.Object
                ? tokenSummary.Deserialize<TaskTokenSummary>(TaskJsonFile.ReadOpts)
                : null;
            var attempts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var participant in (summary?.Entries ?? []).Select(entry => entry.ParticipantId))
            {
                if (participant is null
                    || !participant.StartsWith(TokenUsageHost.RemoteRunnerParticipantPrefix, StringComparison.Ordinal))
                    continue;
                var rest = participant[TokenUsageHost.RemoteRunnerParticipantPrefix.Length..];
                var end = rest.IndexOf(':');
                attempts.Add(end < 0 ? rest : rest[..end]);
            }
            return attempts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "remote-token-receipt-scan-failed folder={Folder}", folderPath);
            return null;
        }
    }

    /// <summary>
    /// Per-turn usages pass through in log order. Session-cumulative usages
    /// (<see cref="ParsedTurnUsage.CumulativeScope"/>) restate the running
    /// total on every frame, so only the last snapshot per scope and model is
    /// a call; summing them counted one Claude session 22 times (AGT-3004).
    /// </summary>
    /// <remarks>
    /// A continued attempt resumes the same session, so its total still holds
    /// the earlier attempts (AGT-5646). The last snapshot in
    /// <paramref name="earlier"/> with the same scope and model is subtracted
    /// from input, output, cache read and cache write, and from reasoning when
    /// both snapshots report it. If any of these counters was higher before,
    /// the CLI started a new count and the snapshot is kept whole. If none of
    /// the four counters grew, the attempt added nothing for that model and
    /// the snapshot is dropped.
    /// </remarks>
    /// <param name="observed">Usages inside the window of the attempt, in log order.</param>
    /// <param name="earlier">Usages logged before that window, in log order.</param>
    internal static IReadOnlyList<ObservedUsage> LatestCumulativeSnapshots(
        IReadOnlyList<ObservedUsage> observed,
        IReadOnlyList<ObservedUsage> earlier)
    {
        var latest = LastIndexPerScopeAndModel(observed);
        if (latest.Count == 0) return observed;

        var baselines = LastIndexPerScopeAndModel(earlier);
        var kept = new List<ObservedUsage>();
        for (var index = 0; index < observed.Count; index++)
        {
            var item = observed[index];
            if (SnapshotKey(item.Usage) is not { } key)
            {
                kept.Add(item);
                continue;
            }
            if (latest[key] != index) continue;
            if (!baselines.TryGetValue(key, out var baseline))
                kept.Add(item);
            else if (AddedSince(earlier[baseline].Usage, item.Usage) is { } added)
                kept.Add(item with { Usage = added, CountsOnlyAdded = !ReferenceEquals(added, item.Usage) });
        }
        return kept;
    }

    private static Dictionary<(string Scope, string Model), int> LastIndexPerScopeAndModel(
        IReadOnlyList<ObservedUsage> usages)
    {
        var last = new Dictionary<(string Scope, string Model), int>();
        for (var index = 0; index < usages.Count; index++)
        {
            if (SnapshotKey(usages[index].Usage) is { } key) last[key] = index;
        }
        return last;
    }

    private static (string Scope, string Model)? SnapshotKey(ParsedTurnUsage usage)
        => usage.CumulativeScope is { } scope
            ? (scope, (usage.Model ?? string.Empty).ToLowerInvariant())
            : null;

    /// <summary>The part of <paramref name="current"/> added after <paramref name="before"/>, or null when nothing was.</summary>
    private static ParsedTurnUsage? AddedSince(ParsedTurnUsage before, ParsedTurnUsage current)
    {
        // A lifted comparison is false when either side lacks reasoning tokens.
        var restarted = before.Input > current.Input
            || before.Output > current.Output
            || before.CacheRead > current.CacheRead
            || before.CacheWrite > current.CacheWrite
            || before.ReasoningOutput > current.ReasoningOutput;
        if (restarted) return current;

        var added = current with
        {
            Input = current.Input - before.Input,
            Output = current.Output - before.Output,
            CacheRead = current.CacheRead - before.CacheRead,
            CacheWrite = current.CacheWrite - before.CacheWrite,
            ReasoningOutput = (current.ReasoningOutput - before.ReasoningOutput) ?? current.ReasoningOutput,
        };
        return added.Input + added.Output + added.CacheRead + added.CacheWrite == 0 ? null : added;
    }

    internal sealed record ObservedUsage(DateTime Ts, ParsedTurnUsage Usage, string Identity, bool CacheSplitKnown = true,
        bool CountsOnlyAdded = false);

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? NormalizeCli(string? cli)
        => string.IsNullOrWhiteSpace(cli) ? null : cli.Trim().ToLowerInvariant();

    private static int SafeInt(long value)
    {
        if (value <= 0) return 0;
        return value > int.MaxValue ? int.MaxValue : (int)value;
    }
}

public sealed record RemoteTokenReceiptResult(bool Persisted, int Calls, string? Warning,
    long? TotalTokens = null, StatusCommandSummary? StatusCommands = null, string? UnpricedReason = null);
