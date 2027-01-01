using AgentStudio.Diagnostics;
using System.Threading.Channels;
using AgentStudio.Cli;
using AgentStudio.Clients;
using AgentStudio.Pipeline;
using AgentStudio.Secrets;
using AgentStudio.Security;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

/// <summary>Counts of one backfill pass.</summary>
public sealed record RunTimeBackfillResult(
    string Project,
    DateTime Since,
    DateTime Until,
    int TasksExamined,
    int CodingRecorded,
    int ReviewsRecorded,
    int IntegrationChecksRecorded,
    int AlreadyRecorded,
    int SkippedInFlight,
    double ElapsedSeconds,
    int ToolUseDigestsRecorded = 0);

/// <summary>
/// Computes run-time breakdowns once per attempt and appends them to the
/// <see cref="RunTimeStore"/>: a coding attempt when the runner completion is
/// accepted, a review when its settlement is stored, an integration check
/// when its <c>post-merge-into-develop</c> step is recorded. Live work goes
/// through a bounded channel to one background consumer, so a completion or
/// settlement request never waits for a log read. The backfill computes the
/// missing breakdowns of a window on demand. Failures are logged and never
/// reach the caller; a lost item is recovered by the backfill.
/// </summary>
public sealed class RunTimeRecorder : BackgroundService
{
    private static readonly TimeSpan SessionSlack = TimeSpan.FromSeconds(5);
    private readonly RunTimeStore _store;
    private readonly ToolUseDigestStore? _toolUseDigests;
    private readonly SecretValueScrubber? _secrets;
    private readonly TaskScannerService _scanner;
    private readonly HostTelemetryStore? _telemetry;
    private readonly ILogger<RunTimeRecorder> _logger;
    private readonly TimeProvider _time;
    private readonly AgentStudio.Runner.RemoteReviewChangeSizeMeter? _changeSizes;
    private readonly Channel<Func<RunTimeBreakdown?>> _work = Channel.CreateBounded<Func<RunTimeBreakdown?>>(
        new BoundedChannelOptions(2048) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public RunTimeRecorder(
        RunTimeStore store,
        TaskScannerService scanner,
        ILogger<RunTimeRecorder> logger,
        HostTelemetryStore? telemetry = null,
        PipelineStepRecordedRelay? pipelineSteps = null,
        TimeProvider? time = null,
        AgentStudio.Runner.RemoteReviewChangeSizeMeter? changeSizes = null,
        ToolUseDigestStore? toolUseDigests = null,
        SecretValueScrubber? secrets = null)
    {
        _store = store;
        _changeSizes = changeSizes;
        _scanner = scanner;
        _logger = logger;
        _telemetry = telemetry;
        _time = time ?? TimeProvider.System;
        _toolUseDigests = toolUseDigests;
        _secrets = secrets;
        pipelineSteps?.Subscribe(StepRecorded);
    }

    /// <summary>
    /// Masks a literal credential in an already-shaped fingerprint: a
    /// pattern <see cref="CredentialRedactor"/> recognises, or (once
    /// resolved) an exact secret value <see cref="SecretValueScrubber"/> was
    /// given. Local-run logs are written unredacted, so this runs on every
    /// fingerprint before it is stored.
    /// </summary>
    private string RedactFingerprint(string text) => _secrets is null ? CredentialRedactor.Redact(text) : _secrets.Scrub(CredentialRedactor.Redact(text));

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---- live hooks ----

    /// <summary>Queues the breakdown of a coding attempt whose runner completion was accepted.</summary>
    public void EnqueueCodingAttempt(TaskInfo task, string attemptId, string? runnerId)
    {
        if (string.IsNullOrWhiteSpace(task.FolderPath) || string.IsNullOrWhiteSpace(attemptId)) return;
        // The completion may move the card to another lane folder before this runs.
        Enqueue($"coding {attemptId}", () => BuildCoding(FindTask(TaskKeyOf(task)) ?? task, attemptId, runnerId));
    }

    /// <summary>Queues the breakdown of a review whose settlement was stored.</summary>
    public void EnqueueReview(string taskKey, string attemptId, Contract.ReviewReportRequest report)
    {
        Enqueue($"review {attemptId}", () =>
        {
            var task = FindTask(taskKey);
            return task is null ? null
                : WithDeliveryScope(task,
                    ReviewRunTimeBuilder.Build(attemptId, TaskKeyOf(task), task.WatchPath, report, LoadLookup().At, Now),
                    AgentStudio.Runner.RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Entry?.ChangeSize);
        });
    }

    /// <summary>Queues an integration check when a terminal <c>post-merge-into-develop</c> step is recorded.</summary>
    public void StepRecorded(string jobFolderPath, PipelineStepExecution step)
    {
        if (!string.Equals(step.StepId, PipelineCatalogue.MergeIntoDevelopStepId, StringComparison.OrdinalIgnoreCase)
            || step.Status is not (PipelineStepStatus.Passed or PipelineStepStatus.Failed)
            || step.StartedAt is null)
            return;
        Enqueue($"integration {jobFolderPath}", () =>
        {
            var task = _scanner.ScanAllJobsWithArchive().FirstOrDefault(t =>
                           WatchPathComparison.PathsEqual(t.FolderPath, jobFolderPath))
                       // A lane move renamed the folder meanwhile; its name is the card handle.
                       ?? FindTask(Path.GetFileName(Path.TrimEndingDirectorySeparator(jobFolderPath)));
            return task is null ? null
                : Integration(TaskKeyOf(task), task.WatchPath, step.StartedAt.Value, step.CompletedAt, step.DurationMs,
                    step.Status.ToString(), step.ExecutionHostId);
        });
    }

    private void Enqueue(string label, Func<RunTimeBreakdown?> work)
    {
        if (!_work.Writer.TryWrite(work))
            _logger.LogWarning("run-time-breakdown-dropped item={Item} reason=queue-full", label);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var work in _work.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    if (work() is { } breakdown) _store.Append(breakdown);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A report-only worker must never stop the host; the backfill recomputes the item.
                    _logger.LogWarning(ex, "run-time-breakdown-failed");
                }
            }
        }
        catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
        {
            SilentCatch.Note(ex, "RunTimeRecorder: graceful shutdown; queued items are recovered by the backfill.");
        }
    }

    /// <summary>Test seam: runs every queued item now, on the calling thread.</summary>
    internal int DrainForTests()
    {
        var count = 0;
        while (_work.Reader.TryRead(out var work))
        {
            if (work() is { } breakdown) _store.Append(breakdown);
            count++;
        }
        return count;
    }

    // ---- backfill ----

    /// <summary>
    /// Computes the breakdowns missing from the store for attempts of the
    /// project that started in <c>[since, until)</c>. With
    /// <paramref name="recompute"/> it also replaces breakdowns written by an
    /// older classifier version. Reads each task folder once.
    /// </summary>
    public RunTimeBackfillResult Backfill(WatchPathEntry project, DateTime since, DateTime until, bool recompute = false)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // A recompute also replaces review breakdowns without a delivery scope (written before AGT-4771).
        var existing = _store.Read(since.AddDays(-1), until.AddDays(1))
            .Where(b => !recompute || b.ClassifierVersion == RunTimeClassifier.Version
                && (b.Kind != RunTimeAttemptKinds.Review || b.DocsOnly is not null))
            .Select(b => RunTimeStore.Key(b.Kind, b.AttemptId))
            .ToHashSet(StringComparer.Ordinal);
        // A window can be rebuilt for the digest alone: an attempt whose breakdown already exists
        // from before this store was added still needs its digest filled in from the same card log.
        var existingDigests = _toolUseDigests?.ExistingAttemptIds(since.AddDays(-1), until.AddDays(1))
            ?? new HashSet<string>(StringComparer.Ordinal);
        var tasks = _scanner.ScanAllJobsWithArchive()
            .Where(t => WatchPathComparison.PathsEqual(t.WatchPath, project.Path) && !string.IsNullOrWhiteSpace(t.FolderPath))
            .ToList();
        var lookup = LoadLookup();
        int coding = 0, reviews = 0, integration = 0, already = 0, inFlight = 0, toolUseDigests = 0;
        foreach (var task in tasks)
        {
            var batch = new List<RunTimeBreakdown>();
            var taskKey = TaskKeyOf(task);

            var attempts = CodingAttempts(task);
            var due = attempts.Where(a => a.Start >= since && a.Start < until).ToList();
            var missing = due.Where(a => !existing.Contains(RunTimeStore.Key(RunTimeAttemptKinds.Coding, a.AttemptId))).ToList();
            var missingDigests = _toolUseDigests is null
                ? new List<CodingAttempt>()
                : due.Where(a => !existingDigests.Contains(a.AttemptId)).ToList();
            already += due.Count - missing.Count;
            var need = missing.UnionBy(missingDigests, a => a.AttemptId).ToList();
            if (need.Count > 0)
            {
                var lines = ReadCommandLines(task.FolderPath, need.Min(a => a.Start) - SessionSlack,
                    need.Max(a => a.Through) + SessionSlack);
                foreach (var attempt in need)
                {
                    var needsBreakdown = missing.Contains(attempt);
                    var needsDigest = missingDigests.Contains(attempt);
                    if (attempt.Open && attempt.IsLatest && !IsTerminal(task))
                    {
                        if (needsBreakdown) inFlight++;
                        continue;
                    }
                    var facts = attempt.Facts(taskKey, task.WatchPath);
                    var attemptLines = attempt.Lines(lines).ToList();
                    if (needsDigest && RecordToolUseDigest(facts, attemptLines)) toolUseDigests++;
                    if (!needsBreakdown) continue;
                    var row = CodingRunTimeBuilder.Build(facts, attemptLines, Load(lookup, attempt.TelemetryKey), Now);
                    batch.Add(row with { RunnerId = attempt.TelemetryKey });
                    coding++;
                }
            }

            foreach (var (attemptId, entry) in Settlements(task.FolderPath))
            {
                var started = entry.Report.Commands.Where(c => c.StartedAt != default).Select(c => c.StartedAt.ToUniversalTime())
                    .DefaultIfEmpty(entry.ReceivedAtUtc).Min();
                if (started < since || started >= until) continue;
                if (existing.Contains(RunTimeStore.Key(RunTimeAttemptKinds.Review, attemptId))) { already++; continue; }
                batch.Add(WithDeliveryScope(task,
                    ReviewRunTimeBuilder.Build(attemptId, taskKey, task.WatchPath, entry.Report, lookup.At, Now),
                    entry.ChangeSize));
                reviews++;
            }

            foreach (var check in IntegrationChecks(task, taskKey))
            {
                if (check.StartedAt < since || check.StartedAt >= until) continue;
                if (existing.Contains(RunTimeStore.Key(check.Kind, check.AttemptId))) { already++; continue; }
                batch.Add(check);
                integration++;
            }
            _store.AppendMany(batch);
        }
        _logger.LogInformation(
            "run-time-backfill project={Project} since={Since:o} until={Until:o} tasks={Tasks} coding={Coding} reviews={Reviews} integration={Integration} existing={Existing} inFlight={InFlight} toolUseDigests={ToolUseDigests} ms={Ms}",
            project.Name, since, until, tasks.Count, coding, reviews, integration, already, inFlight, toolUseDigests, watch.ElapsedMilliseconds);
        return new RunTimeBackfillResult(project.Name, since, until, tasks.Count, coding, reviews, integration, already,
            inFlight, Math.Round(watch.Elapsed.TotalSeconds, 1), toolUseDigests);
    }

    // ---- coding ----

    private sealed record CodingAttempt(
        string AttemptId, DateTime Start, DateTime Through, DateTime? NextStart, bool Open, bool IsLatest,
        string? Host, string? TelemetryKey, string? Cli, string? Model, string? ThinkingLevel)
    {
        /// <summary>An open attempt's window ends where its successor starts (or now).</summary>
        public CodingAttemptFacts Facts(string taskKey, string watchPath) =>
            new(AttemptId, taskKey, watchPath, Start, Through, Host, Cli, Model, ThinkingLevel, SessionClosed: !Open);

        /// <summary>The attempt's lines: its session window with slack, never a line of the next attempt.</summary>
        public IEnumerable<(DateTime Timestamp, string Stream, string Text)> Lines(
            IEnumerable<(DateTime Timestamp, string Stream, string Text)> lines)
        {
            var from = Start - SessionSlack;
            var through = Through + SessionSlack;
            return lines.Where(l => l.Timestamp >= from && l.Timestamp <= through
                                    && (NextStart is null || l.Timestamp < NextStart.Value));
        }
    }

    internal IReadOnlyList<ToolUseCallDetail> ToolUseSequence(ToolUseDigest digest, string fingerprint)
    {
        var task = _scanner.ScanAllJobsWithArchive().FirstOrDefault(candidate =>
            TaskKeyOf(candidate) == digest.TaskKey && WatchPathComparison.PathsEqual(candidate.WatchPath, digest.WatchPath));
        if (task is null || string.IsNullOrWhiteSpace(task.FolderPath)) return [];
        var attempt = CodingAttempts(task).FirstOrDefault(row => row.AttemptId == digest.AttemptId);
        if (attempt is null) return [];
        var lines = ReadCommandLines(task.FolderPath, attempt.Start - SessionSlack, attempt.Through + SessionSlack);
        return ToolUseDigestBuilder.Sequence(attempt.Facts(digest.TaskKey, task.WatchPath), attempt.Lines(lines),
            RedactFingerprint, fingerprint);
    }

    private RunTimeBreakdown? BuildCoding(TaskInfo task, string attemptId, string? runnerId)
    {
        var attempts = CodingAttempts(task);
        var attempt = attempts.LastOrDefault(a => string.Equals(a.AttemptId, attemptId, StringComparison.OrdinalIgnoreCase));
        if (attempt is null)
        {
            _logger.LogInformation("run-time-coding-session-missing task={TaskKey} attempt={AttemptId}", TaskKeyOf(task), attemptId);
            return null;
        }
        if (attempt.Host is null && !string.IsNullOrWhiteSpace(runnerId))
            attempt = attempt with { Host = runnerId, TelemetryKey = attempt.TelemetryKey ?? runnerId };
        var facts = attempt.Facts(TaskKeyOf(task), task.WatchPath);
        var lines = ReadCommandLines(task.FolderPath, attempt.Start - SessionSlack, attempt.Through + SessionSlack);
        var attemptLines = attempt.Lines(lines).ToList();
        RecordToolUseDigest(facts, attemptLines);
        var coding = CodingRunTimeBuilder.Build(facts, attemptLines, Load(LoadLookup(), attempt.TelemetryKey), Now);
        return coding with { RunnerId = attempt.TelemetryKey ?? runnerId };
    }

    /// <summary>
    /// Computes the tool-use digest of a coding attempt from the same lines
    /// the run-time breakdown reads and appends it to <see cref="ToolUseDigestStore"/>.
    /// A report-only pass: a failure is logged and never reaches the caller,
    /// like every other breakdown in this recorder; the backfill recovers a
    /// lost digest the same way it recovers a lost breakdown.
    /// </summary>
    private bool RecordToolUseDigest(CodingAttemptFacts facts, IReadOnlyList<(DateTime Timestamp, string Stream, string Text)> lines)
    {
        if (_toolUseDigests is null) return false;
        try
        {
            _toolUseDigests.Append(ToolUseDigestBuilder.Build(facts, lines, RedactFingerprint, Now));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "tool-use-digest-failed attempt={AttemptId}", facts.AttemptId);
            return false;
        }
    }

    /// <summary>
    /// The coding attempts of a task from its fenced session events. An attempt
    /// without a recorded finish ends where the next attempt starts; the
    /// latest open one is still running unless the task is terminal.
    /// </summary>
    private List<CodingAttempt> CodingAttempts(TaskInfo task)
    {
        var events = TaskSessionLog.ReadSessionEventsInFolder(task.FolderPath)
            .Where(e => !string.IsNullOrWhiteSpace(e.RunAttemptId))
            .GroupBy(e => e.RunAttemptId!, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var location = g.Select(e => e.ExecutionLocation).LastOrDefault(l => l is not null);
                var finished = g.Select(e => e.FinishedAt).Where(f => f is not null).Select(f => Utc(f!.Value))
                    .DefaultIfEmpty().Max();
                return (Id: g.Key, Start: g.Min(e => Utc(e.Ts)), Finished: finished == default ? (DateTime?)null : finished,
                    Host: Blank(location?.HostDisplayName) ?? Blank(location?.RunnerId),
                    TelemetryKey: Blank(location?.ClientId) ?? Blank(location?.RunnerId),
                    Cli: g.Select(e => Blank(e.Cli)).LastOrDefault(c => c is not null && c != "remote-runner"),
                    Model: g.Select(e => Blank(e.Model)).LastOrDefault(m => m is not null),
                    Thinking: g.Select(e => Blank(e.ThinkingLevel)).LastOrDefault(t => t is not null));
            })
            .OrderBy(a => a.Start)
            .ToList();
        var result = new List<CodingAttempt>();
        for (var i = 0; i < events.Count; i++)
        {
            var current = events[i];
            var next = i + 1 < events.Count ? events[i + 1].Start : (DateTime?)null;
            var through = current.Finished ?? next ?? Now;
            result.Add(new CodingAttempt(current.Id, current.Start, through, next, current.Finished is null,
                i == events.Count - 1, current.Host, current.TelemetryKey, current.Cli, current.Model, current.Thinking));
        }
        return result;
    }

    /// <summary>
    /// The runner lines and command frames of the task's CLI log (rotated part
    /// first) inside <c>[from, through]</c>; every other line is skipped before
    /// any JSON parse.
    /// </summary>
    private static List<(DateTime Timestamp, string Stream, string Text)> ReadCommandLines(
        string folder, DateTime from, DateTime through)
    {
        var path = TaskPaths.CliOutputLog(folder);
        var result = new List<(DateTime, string, string)>();
        foreach (var file in new[] { path + ".1", path })
        {
            if (!File.Exists(file)) continue;
            var fallback = File.GetLastWriteTimeUtc(file).Date;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? raw;
            while ((raw = reader.ReadLine()) is not null)
            {
                if (!IsRelevant(raw)) continue;
                var line = CliOutputLogParser.ParseLine(raw, fallback);
                if (line.Timestamp < from || line.Timestamp > through) continue;
                result.Add((line.Timestamp, line.Stream, line.Text));
            }
        }
        return result.OrderBy(l => l.Item1).ToList();
    }

    private static bool IsRelevant(string raw)
        => raw.Contains("[system]", StringComparison.Ordinal)
               && (raw.Contains("] Started ", StringComparison.Ordinal)
                   || raw.Contains("CLI exited", StringComparison.Ordinal)
                   || raw.Contains("project-prepare completed", StringComparison.Ordinal)
                   || raw.Contains("worker-envelope", StringComparison.Ordinal))
           || raw.Contains("[stdout]", StringComparison.Ordinal)
               && (raw.Contains("command_execution", StringComparison.Ordinal)
                   || raw.Contains("\"tool_use", StringComparison.Ordinal)
                   || raw.Contains("\"tool_result\"", StringComparison.Ordinal));

    // ---- review ----

    private static IEnumerable<(string AttemptId, AgentStudio.Runner.RemoteReviewSettlementEntry Entry)> Settlements(string folder)
    {
        var logs = TaskPaths.LogsDir(folder);
        if (!Directory.Exists(logs)) yield break;
        foreach (var path in Directory.EnumerateFiles(logs, "remote-review-settlement-*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(path)["remote-review-settlement-".Length..];
            var read = AgentStudio.Runner.RemoteReviewSettlementJournal.Read(folder, id);
            if (read.Entry is not null) yield return (id, read.Entry);
        }
    }

    /// <summary>
    /// The reviewed delivery's size and docs-only class from the settlement's
    /// change size. An entry measured before the class existed is classified
    /// from its stored merge base and result (one Git diff, off the request path).
    /// </summary>
    private RunTimeBreakdown WithDeliveryScope(TaskInfo task, RunTimeBreakdown review,
        AgentStudio.Runner.RemoteReviewChangeSize? size)
    {
        if (size is null) return review;
        return review with
        {
            DeliveryPathCount = size.ChangedPathCount,
            DocsOnly = size.DocsOnly ?? _changeSizes?.ClassifyDocsOnly(task, size),
        };
    }

    // ---- integration ----

    private IEnumerable<RunTimeBreakdown> IntegrationChecks(TaskInfo task, string taskKey)
    {
        PipelineExecutionRecord? record;
        try
        {
            record = ReadPipeline(task.FolderPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "run-time-pipeline-read-failed task={TaskKey}", taskKey);
            yield break;
        }
        if (record is null) yield break;
        foreach (var attempt in record.PreviousAttempts.Append(record))
        foreach (var step in attempt.Steps.Where(s =>
                     string.Equals(s.StepId, PipelineCatalogue.MergeIntoDevelopStepId, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var run in step.EarlierRuns ?? [])
            {
                if (run.StartedAt is { } runStart && run.Status is PipelineStepStatus.Passed or PipelineStepStatus.Failed)
                    yield return Integration(taskKey, task.WatchPath, runStart, run.CompletedAt, run.DurationMs,
                        run.Status.ToString(), null);
            }
            if (step.StartedAt is { } start && step.Status is PipelineStepStatus.Passed or PipelineStepStatus.Failed)
                yield return Integration(taskKey, task.WatchPath, start, step.CompletedAt, step.DurationMs,
                    step.Status.ToString(), step.ExecutionHostId);
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions PipelineJson = new() { PropertyNameCaseInsensitive = true };

    private static PipelineExecutionRecord? ReadPipeline(string folder)
    {
        var path = Path.Combine(folder, PipelineExecutionLog.FileName);
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return System.Text.Json.JsonSerializer.Deserialize<PipelineExecutionRecord>(stream, PipelineJson);
    }

    private RunTimeBreakdown Integration(string taskKey, string watchPath, DateTime startedAt, DateTime? completedAt,
        long durationMs, string status, string? host)
    {
        var start = Utc(startedAt);
        var seconds = durationMs > 0 ? durationMs / 1000.0
            : completedAt is { } done ? Math.Max(0, (Utc(done) - start).TotalSeconds) : 0;
        return new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Integration,
            AttemptId = $"{taskKey}:{start:yyyyMMddTHHmmss.fffZ}",
            TaskKey = taskKey,
            WatchPath = watchPath,
            StartedAt = start,
            FinishedAt = start.AddSeconds(seconds),
            Finished = true,
            Host = Blank(host),
            Outcome = status,
            WallSeconds = Math.Round(seconds, 1),
            ComputedAt = Now,
        };
    }

    // ---- host load ----

    private static Func<string?, DateTime, DateTime, (double? Load1, int? Cores)> Load(
        HostLoadLookup lookup, string? telemetryKey)
        => (host, from, to) => lookup.At(telemetryKey ?? host, from, to);

    private HostLoadLookup LoadLookup() => new(_telemetry, Now);

    /// <summary>
    /// Load average of a run host while a check ran, from the telemetry the
    /// Task Server already stores (48 h raw, 14 days at five minutes). The
    /// mean of the samples inside the check, else the sample nearest to its
    /// midpoint within ten minutes. One history read per host per lookup.
    /// </summary>
    internal sealed class HostLoadLookup(HostTelemetryStore? telemetry, DateTime now)
    {
        private readonly Dictionary<string, IReadOnlyList<HostTelemetrySample>> _byHost = new(StringComparer.Ordinal);

        public (double? Load1, int? Cores) At(string? host, DateTime from, DateTime to)
        {
            if (telemetry is null || string.IsNullOrWhiteSpace(host)) return (null, null);
            if (!_byHost.TryGetValue(host, out var samples))
            {
                samples = telemetry.History(host)
                    .Where(p => p.Load1 is not null && p.Timestamp >= now.AddDays(-14)).ToList();
                _byHost[host] = samples;
            }
            if (samples.Count == 0) return (null, null);
            var inside = samples.Where(p => p.Timestamp >= from && p.Timestamp <= to).ToList();
            if (inside.Count > 0)
                return (inside.Average(p => p.Load1!.Value), inside.Select(p => p.CpuCores).Where(c => c > 0).DefaultIfEmpty().Max() is var c && c > 0 ? c : null);
            var middle = from + TimeSpan.FromTicks((to - from).Ticks / 2);
            var nearest = samples.MinBy(p => Math.Abs((p.Timestamp - middle).Ticks))!;
            if (Math.Abs((nearest.Timestamp - middle).TotalMinutes) > 10) return (null, null);
            return (nearest.Load1, nearest.CpuCores > 0 ? nearest.CpuCores : null);
        }
    }

    // ---- helpers ----

    private TaskInfo? FindTask(string taskKey) => _scanner.ScanAllJobsWithArchive().FirstOrDefault(t =>
        string.Equals(t.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(t.Key, taskKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(t.Id, taskKey, StringComparison.OrdinalIgnoreCase));

    private static string TaskKeyOf(TaskInfo task) => !string.IsNullOrWhiteSpace(task.Key) ? task.Key! : task.TaskKey;

    private static bool IsTerminal(TaskInfo task)
        => task.State is TaskStates.Completed or TaskStates.Archive;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
