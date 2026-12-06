using System.Text;
using System.Text.Json;

namespace AgentStudio.Tasks;

/// <summary>
/// Terminal facts copied onto one session-event row. The owning execution
/// source remains authoritative: Attempt Authority for remote runs and the CLI
/// execution result for local runs.
/// </summary>
public sealed record RunSessionCloseout
{
    public string? RunAttemptId { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime FinishedAt { get; init; }
    public string? Result { get; init; }
    public string? Status { get; init; }
    public int? ExitCode { get; init; }
    public double? DurationSeconds { get; init; }
}

/// <summary>
/// Everything that records "what happened to this job's CLI session":
/// the persisted <c>sessionName</c> and full <c>sessionChain</c> in
/// <c>task.json</c>, the JSONL event log under <c>logs/session-events.jsonl</c>
/// that drives the run/session history and carries its terminal display
/// receipt, plus the related
/// usage snapshot writeback. Reads of the same data live in
/// <see cref="TaskScannerService"/> alongside the rest of the read
/// surface; this service owns the writes plus the JSONL append-line
/// reader that the protocol pane needs.
/// </summary>
public class TaskSessionLog
{
    private readonly TaskScannerService _scanner;
    private readonly ILogger<TaskSessionLog> _logger;

    private static readonly JsonSerializerOptions SessionEventJsonOpts = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    public TaskSessionLog(TaskScannerService scanner, ILogger<TaskSessionLog> logger)
    {
        _scanner = scanner;
        _logger = logger;
    }

    public bool SetJobSessionName(string jobId, string? sessionName, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        TaskJsonFile.UpdateField(info.FolderPath, "sessionName", sessionName ?? "", _logger);
        return true;
    }

    /// <summary>
    /// Appends <paramref name="sessionId"/> to the job's <c>sessionChain</c>
    /// (no-op if the id is already the chain's tail) and updates
    /// <c>sessionName</c> in lockstep so the existing single-id consumers keep
    /// working. Used after a CLI emits its session UUID so a later
    /// <c>--resume</c> can still see the latest fork as the tail.
    /// </summary>
    public bool AppendSessionToChain(string jobId, string sessionId, string? watchPath = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        var chain = new List<string>(info.SessionChain);
        if (chain.Count == 0 || !string.Equals(chain[^1], sessionId, StringComparison.Ordinal))
        {
            chain.Add(sessionId);
            TaskJsonFile.UpdateField(info.FolderPath, "sessionChain", chain, _logger);
        }
        TaskJsonFile.UpdateField(info.FolderPath, "sessionName", sessionId, _logger);
        return true;
    }

    /// <summary>
    /// Resets the chain when a recovery-continue is performed. The previous
    /// session ids are preserved as history, but a sentinel <c>"(recovery)"</c>
    /// marker is appended so consumers can spot chain breaks. The next captured
    /// session id will start the new chain segment.
    /// </summary>
    public bool MarkSessionChainRecovery(string jobId, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        var chain = new List<string>(info.SessionChain);
        if (chain.Count > 0 && chain[^1] != "(recovery)")
        {
            chain.Add("(recovery)");
            TaskJsonFile.UpdateField(info.FolderPath, "sessionChain", chain, _logger);
        }
        TaskJsonFile.UpdateField(info.FolderPath, "sessionName", "", _logger);
        return true;
    }

    /// <summary>
    /// Captures the exact context string handed to the CLI for one run into
    /// its own file under <c>logs/run-context/</c> and returns the relative,
    /// forward-slashed path to store on the run's <see cref="SessionEvent.ContextRef"/>.
    /// Kept out of <c>session-events.jsonl</c> (and therefore the polled runs
    /// list) on purpose: a rendered prompt is multi-KB, so inlining it would
    /// bloat every 5 s poll. The file is served on demand by the per-run
    /// context endpoint. Best-effort: a write failure returns null and the run
    /// is recorded with no context ref rather than failing the spawn.
    /// </summary>
    public string? PersistRunContext(string jobFolder, string context)
    {
        try
        {
            var dir = TaskPaths.RunContextDir(jobFolder);
            Directory.CreateDirectory(dir);
            var fileName = $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.md";
            File.WriteAllText(Path.Combine(dir, fileName), context ?? string.Empty, Encoding.UTF8);
            return $"{TaskPaths.LogsDirName}/{TaskPaths.RunContextDirName}/{fileName}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist run context under {JobFolder}", jobFolder);
            return null;
        }
    }

    /// <summary>
    /// Append-one-line writer for <c>logs/session-events.jsonl</c>. JSONL keeps
    /// the file cheap to tail and tolerant to interrupted writes — a torn line
    /// is one lost event, not a corrupted document.
    /// </summary>
    public bool AppendSessionEvent(string jobId, SessionEvent evt, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        return AppendSessionEventToFolder(info.FolderPath, evt, jobId);
    }

    /// <summary>
    /// Appends an event to an already resolved task folder. Remote claims use
    /// this after their lane transition because the scanner snapshot can still
    /// point at the source lane while the authoritative folder has moved.
    /// </summary>
    public bool AppendSessionEventToFolder(string jobFolder, SessionEvent evt, string? jobId = null)
    {
        try
        {
            Directory.CreateDirectory(TaskPaths.LogsDir(jobFolder));

            // A confirmed successor start is itself terminal evidence for an
            // older open row. Close it before appending so the durable log
            // never exposes two simultaneous open runs for one task.
            var path = TaskPaths.SessionEventsLog(jobFolder);
            if (File.Exists(path))
            {
                RewriteLatestSessionEvent(
                    path,
                    _ => true,
                    predecessor => predecessor.FinishedAt is not null ? null : predecessor with
                    {
                        FinishedAt = evt.Ts,
                        Result = "superseded",
                        Status = "superseded",
                        DurationSeconds = evt.Ts >= predecessor.Ts
                            ? (evt.Ts - predecessor.Ts).TotalSeconds
                            : 0,
                    });
            }

            var line = JsonSerializer.Serialize(evt, SessionEventJsonOpts) + Environment.NewLine;
            File.AppendAllText(path, line, Encoding.UTF8);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to append session event for job {JobId}", jobId ?? jobFolder);
            return false;
        }
    }

    /// <summary>
    /// The session events of a task folder, read from the file without a task
    /// lookup. The Git fact producer reads run SHA ranges through it.
    /// </summary>
    internal static List<SessionEvent> ReadSessionEventsInFolder(string folderPath, bool requireComplete = false)
        => ReadSessionEventsFromPath(TaskPaths.SessionEventsLog(folderPath), requireComplete);

    private static List<SessionEvent> ReadSessionEventsFromPath(string path, bool requireComplete = false)
    {
        if (!File.Exists(path)) return [];
        var lines = BoundedFileRead.ReadTailLines(path, BoundedFileRead.LedgerBytes, out var truncated);
        if (requireComplete && truncated) return [];
        var result = new List<SessionEvent>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var evt = JsonSerializer.Deserialize<SessionEvent>(line, TaskJsonFile.ReadOpts);
                if (evt is not null) result.Add(evt);
                else if (requireComplete) return [];
            }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "TaskSessionLog: Best-effort: skip torn / malformed lines.");
                if (requireComplete) return [];
                // Keep the append path tolerant of a torn trailing line.
            }
        }
        return result;
    }

    /// <summary>
    /// Rewrites the newest parseable row that satisfies
    /// <paramref name="matches"/> with the result of <paramref name="mutate"/>;
    /// a <c>null</c> result leaves the ledger unchanged. Only the newest
    /// <see cref="BoundedFileRead.LedgerBytes"/> window is read and rewritten:
    /// rows before it keep their bytes, so an oversized ledger still gets its
    /// latest run closed or backfilled without being loaded whole or losing
    /// its history (AGT-2991). Unparseable lines in the window are kept as-is.
    /// </summary>
    private static bool RewriteLatestSessionEvent(
        string path,
        Func<SessionEvent, bool> matches,
        Func<SessionEvent, SessionEvent?> mutate)
    {
        var window = BoundedFileRead.ReadTailLineWindow(path, BoundedFileRead.LedgerBytes);
        var lines = window.Lines;
        for (var idx = lines.Count - 1; idx >= 0; idx--)
        {
            if (string.IsNullOrWhiteSpace(lines[idx])) continue;
            SessionEvent? evt;
            try { evt = JsonSerializer.Deserialize<SessionEvent>(lines[idx], TaskJsonFile.ReadOpts); }
            catch { continue; }
            if (evt is null || !matches(evt)) continue;

            var updated = mutate(evt);
            if (updated is null) return false;
            lines[idx] = JsonSerializer.Serialize(updated, SessionEventJsonOpts);
            if (window.Offset == 0)
            {
                File.WriteAllLines(path, lines, Encoding.UTF8);
            }
            else
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                stream.Seek(window.Offset, SeekOrigin.Begin);
                var tail = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(
                    string.Concat(lines.Select(line => line + Environment.NewLine)));
                stream.Write(tail);
                stream.SetLength(stream.Position);
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Closes the matching durable run row. Remote runs match their fenced
    /// Attempt Authority id; local runs match their confirmed process start.
    /// Replaying the same close-out is idempotent.
    /// </summary>
    public bool CloseSessionEvent(string jobId, RunSessionCloseout closeout, string? watchPath = null)
    {
        return MutateSessionEvent(
            jobId,
            watchPath,
            evt => MatchesCloseout(evt, closeout),
            evt =>
            {
                var duration = closeout.DurationSeconds;
                if (duration is null && closeout.FinishedAt >= evt.Ts)
                    duration = (closeout.FinishedAt - evt.Ts).TotalSeconds;
                if (duration is < 0) duration = 0;

                return evt with
                {
                    RunAttemptId = closeout.RunAttemptId ?? evt.RunAttemptId,
                    FinishedAt = closeout.FinishedAt,
                    Result = closeout.Result ?? evt.Result,
                    Status = closeout.Status ?? evt.Status,
                    ExitCode = closeout.ExitCode ?? evt.ExitCode,
                    DurationSeconds = duration ?? evt.DurationSeconds
                };
            });
    }

    /// <summary>
    /// Rewrites the last row in <c>session-events.jsonl</c> with the
    /// <paramref name="capturedSessionId"/>. Called from <c>OnCliFinished</c>
    /// after a CLI emits its session UUID. Best-effort: a missing or
    /// unparseable last line is ignored. Used to fill in the
    /// <c>capturedSessionId</c> that the start-of-run event couldn't know yet.
    /// </summary>
    public bool BackfillLatestSessionEventCapturedId(string jobId, string capturedSessionId, string? watchPath = null)
    {
        if (string.IsNullOrWhiteSpace(capturedSessionId)) return false;
        return MutateLatestSessionEvent(jobId, watchPath, evt => evt with { CapturedSessionId = capturedSessionId });
    }

    /// <summary>Apply worker provenance to the exact fenced remote run, including delayed completion.</summary>
    public bool BackfillSessionContinuation(string jobId,
        AgentStudio.TaskServer.Contracts.SessionContinuationLedgerEntry entry, string? watchPath = null)
        => MutateSessionEvent(jobId, watchPath,
            evt => string.Equals(evt.RunAttemptId, entry.AttemptId, StringComparison.Ordinal),
            evt => evt with
            {
                InputSessionId = entry.InputSessionId,
                CapturedSessionId = entry.CapturedSessionId,
                Resumed = entry.InputSessionId is not null,
                Reason = entry.RejectionReason ?? evt.Reason,
            });

    /// <summary>
    /// Records the post-run HEAD SHA on the most recent session event so
    /// downstream readers (the run timeline, the per-run commits endpoint)
    /// can derive "commits made during this run" via the deterministic
    /// SHA range <c>HeadShaBefore..HeadShaAfter</c> instead of falling
    /// back to the wall-clock window.
    /// </summary>
    public bool BackfillLatestSessionEventHeadShaAfter(string jobId, string? sha, string? watchPath = null)
    {
        if (string.IsNullOrWhiteSpace(sha)) return false;
        return MutateLatestSessionEvent(jobId, watchPath, evt => evt with { HeadShaAfter = sha });
    }

    /// <summary>
    /// Rewrites the latest event's deterministic commit range. Worktree runs
    /// use this after integration to replace the spawn-time branch snapshot
    /// with the integration-branch range that actually landed for this task.
    /// </summary>
    public bool BackfillLatestSessionEventHeadShaRange(
        string jobId, string? beforeSha, string? afterSha, string? watchPath = null)
    {
        if (string.IsNullOrWhiteSpace(beforeSha) || string.IsNullOrWhiteSpace(afterSha)) return false;
        return MutateLatestSessionEvent(jobId, watchPath,
            evt => evt with { HeadShaBefore = beforeSha, HeadShaAfter = afterSha });
    }

    /// <summary>
    /// Records the read-only execution-context snapshot on the most recent
    /// session event (ASS-1739 / T1a). Called from <c>OnCliFinished</c> while
    /// the per-run process info is still alive, in lockstep with the
    /// captured-session-id backfill. Best-effort: a null context or a missing /
    /// unparseable last line is ignored.
    /// </summary>
    public bool BackfillLatestSessionEventExecutionContext(string jobId, CliExecutionContext? context, string? watchPath = null)
    {
        if (context == null) return false;
        return MutateLatestSessionEvent(jobId, watchPath, evt => evt with { ExecutionContext = context });
    }

    /// <summary>
    /// S2 (AGT-1784): correct the latest event's <see cref="SessionEvent.Resumed"/>
    /// to the EFFECTIVE resume decision. The start-of-run event is written from
    /// <c>plan.ResumeFlag</c> before the cwd-binding guard runs, so a run that the
    /// guard turned into a fresh start would otherwise lie as <c>Resumed:true</c>.
    /// Optionally records why it was downgraded.
    /// </summary>
    public bool BackfillLatestSessionEventResumed(string jobId, bool resumed, string? reason = null, string? watchPath = null)
    {
        return MutateLatestSessionEvent(jobId, watchPath,
            evt => evt with { Resumed = resumed, Reason = reason ?? evt.Reason });
    }

    private bool MutateLatestSessionEvent(string jobId, string? watchPath, Func<SessionEvent, SessionEvent> mutate)
        => MutateSessionEvent(jobId, watchPath, _ => true, mutate);

    private bool MutateSessionEvent(
        string jobId,
        string? watchPath,
        Func<SessionEvent, bool> matches,
        Func<SessionEvent, SessionEvent> mutate)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        var path = TaskPaths.SessionEventsLog(info.FolderPath);
        if (!File.Exists(path)) return false;
        try
        {
            return RewriteLatestSessionEvent(path, matches, mutate);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mutate latest session event for job {JobId}", jobId);
            return false;
        }
    }

    /// <summary>
    /// Adds positive worker-start proof to the fenced run row. An initial value
    /// is accepted only while the matching intent is still stashed; replayed
    /// heartbeats may repeat the same hash but can never replace it.
    /// </summary>
    public bool ConfirmRunStartedWithPrompt(
        string jobId,
        string runAttemptId,
        string promptSha256,
        bool allowInitialConfirmation,
        string? watchPath = null)
    {
        if (string.IsNullOrWhiteSpace(runAttemptId) || string.IsNullOrWhiteSpace(promptSha256))
            return false;
        return MutateSessionEvent(
            jobId,
            watchPath,
            evt => string.Equals(evt.RunAttemptId, runAttemptId, StringComparison.OrdinalIgnoreCase)
                   && (string.Equals(evt.StartedPromptSha256, promptSha256, StringComparison.OrdinalIgnoreCase)
                       || (allowInitialConfirmation && string.IsNullOrWhiteSpace(evt.StartedPromptSha256))),
            evt => evt with { StartedPromptSha256 = promptSha256.ToLowerInvariant() });
    }

    private static bool MatchesCloseout(SessionEvent evt, RunSessionCloseout closeout)
    {
        if (!string.IsNullOrWhiteSpace(closeout.RunAttemptId))
        {
            return string.Equals(
                evt.RunAttemptId,
                closeout.RunAttemptId,
                StringComparison.OrdinalIgnoreCase);
        }

        if (closeout.StartedAt is DateTime startedAt)
            return Math.Abs((evt.Ts - startedAt).TotalSeconds) <= 2;

        return evt.FinishedAt is null && evt.Ts <= closeout.FinishedAt;
    }

    /// <summary>
    /// Reads <c>logs/session-events.jsonl</c> into a list. Tolerant to torn
    /// trailing lines: a line that fails to parse is skipped. Lives next to
    /// the writers because the JSONL shape and parse rules need to evolve in
    /// lockstep.
    /// </summary>
    public List<SessionEvent> ReadSessionEvents(string jobId, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return [];
        var path = TaskPaths.SessionEventsLog(info.FolderPath);
        return ReadSessionEventsFromPath(path);
    }

    public bool UpdateLastUsage(string jobId, SessionUsage usage, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        TaskJsonFile.UpdateField(info.FolderPath, "lastUsage", usage, _logger);
        return true;
    }
}
