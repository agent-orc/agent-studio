using System.Globalization;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.RunnerProtocol;
using AgentStudio.Security;

namespace AgentStudio.Runner;

/// <summary>The answer for one coding claim of a host.</summary>
/// <param name="FailedCards">The cards of the pause; a host that may take one card tries another one first.</param>
internal sealed record HostPauseVerdict(
    HostPreparationAdmission Admission, string? Detail, IReadOnlySet<string> FailedCards)
{
    public bool Admitted => Admission is HostPreparationAdmission.Open or HostPreparationAdmission.OneCard;
}

/// <summary>
/// AGT-5478: pauses a host for new coding claims while the environment
/// preparation of several different cards fails there. The state is one JSON
/// file, so a restart keeps a pause. Every change is saved before it counts;
/// the activity entries and the returned cards it causes are saved with it and
/// carried out afterwards, again if the first try fails. Callers hold
/// <see cref="LeaseEndpoints.ClaimGate"/> where a claim could race the change.
/// </summary>
public sealed class HostPreparationPauses(
    IConfiguration configuration,
    IAtomicJsonFileWriter writer,
    OrchestratorLog activity,
    TimelineLog timeline,
    TaskScannerService scanner,
    TimeProvider clock,
    ILogger<HostPreparationPauses> logger)
{
    public const string RelativePath = ".metadata/host-preparation-pauses.json";
    public const string AdmissionReason = "host-preparation-pause";
    private const int MaxEvents = 200;
    private const int MaxErrorLength = 200;
    private static readonly TimeSpan EventRetention = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string? _path = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, RelativePath) : null;
    private Dictionary<string, HostPauseRecord>? _records;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private HostPreparationPauseSettings Settings()
    {
        static TimeSpan Time(double minutes) => TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 24 * 60));
        var first = Time(configuration.GetValue("Runner:HostPreparationPause:PauseMinutes", 10d));
        var longest = Time(configuration.GetValue("Runner:HostPreparationPause:MaxPauseMinutes", 60d));
        return new(
            Time(configuration.GetValue("Runner:HostPreparationPause:WindowMinutes", 30d)),
            Math.Clamp(configuration.GetValue("Runner:HostPreparationPause:FailedCards", 3), 1, 50),
            first,
            longest > first ? longest : first);
    }

    /// <summary>
    /// Counts one failed preparation. True when the failure belongs to a pause:
    /// the caller then returns the card to Ready and leaves its budget alone.
    /// A repeated delivery of the same attempt gets the first answer again.
    /// </summary>
    internal bool RecordFailure(TaskInfo task, string host, string runnerId, string? clientId,
        string attemptId, string cause, string? reason)
    {
        lock (_gate)
        {
            var record = Find(host) ?? new HostPauseRecord(host);
            if (record.Events.FirstOrDefault(item => item.Failed && item.AttemptId == attemptId) is { } known)
                return known.Excused;

            var now = Now;
            var settings = Settings();
            var error = RemoteClaimFailureBudget.NormalizeReason(CredentialRedactor.Redact(reason));
            var failure = new HostPreparationEvent(attemptId, task.Id, task.WatchPath, task.Key ?? task.Id,
                Failed: true, now, RemoteClaimFailureBudget.Fingerprint(cause, reason), error);
            // A process that does not start takes back the preparation it reported before.
            var events = record.Events.Where(item => item.AttemptId != attemptId).Append(failure).ToList();
            record = WithRunner(record, runnerId, clientId) with { Events = events };

            var testFailed = record.Pause is { } running && running.TestAttemptId == attemptId ? running
                : record.Ended is { } ended && ended.Pause.TestAttemptId == attemptId
                    && now - ended.EndedAt <= settings.FirstPause ? ended.Pause : null;
            if (testFailed is not null)
            {
                var duration = MonolithTransitionAdapter.NextHostPause(testFailed.Duration, settings);
                record = Begin(record, now, duration, WithCard(testFailed.Cards, failure), failure,
                    $"{failure.TaskKey} failed in the environment preparation on {host} after a pause of "
                    + $"{Minutes(testFailed.Duration)}; last error: {Shorten(error)}");
            }
            else if (record.Pause is { } pause)
            {
                // Claimed before the pause began: it joins the pause and does not lengthen it.
                record = Excuse(record with { Pause = pause with { Cards = WithCard(pause.Cards, failure) } });
            }
            else
            {
                var streak = MonolithTransitionAdapter.FailuresThatPauseHost(
                    events.Select(item => item.ToResult()).ToList(), settings, now);
                if (streak.Count > 0)
                {
                    var failures = streak.Select(index => events[index]).ToList();
                    var cards = failures.Aggregate<HostPreparationEvent, IReadOnlyList<HostPauseFailedCard>>([], WithCard);
                    var charged = failures.Where(item => item.AttemptId != attemptId)
                        .GroupBy(item => (item.CardId, item.Fingerprint))
                        .Select(group => new HostPauseReturn(group.First().TaskId, group.First().WatchPath,
                            group.First().TaskKey, group.Key.Fingerprint!, group.Count()));
                    record = Begin(record with { Returns = [.. record.Returns, .. charged] },
                        now, settings.FirstPause, cards, failure,
                        $"{cards.Count} different cards failed in the environment preparation on {host} within "
                        + $"{Minutes(settings.Window)}; last error: {Shorten(error)}");
                }
            }
            Save(record);
            return record.Events.First(item => item.AttemptId == attemptId).Excused;
        }
    }

    /// <summary>True when this attempt's failure is already recorded as part of a pause.</summary>
    internal bool Excuses(string host, string attemptId)
    {
        lock (_gate)
            return Find(host)?.Events.Any(item => item.AttemptId == attemptId && item.Excused) == true;
    }

    /// <summary>
    /// Notes that an attempt got through its preparation. <paramref name="at"/>
    /// orders it between the failures; a report that arrives late, after the
    /// whole run, must not end a streak that began in the meantime.
    /// </summary>
    internal void RecordPrepared(string host, string attemptId, DateTime? at = null)
    {
        Record();
        WriteActivity();

        void Record()
        {
            lock (_gate)
            {
                if (Find(host) is not { } record || record.Events.Any(item => item.AttemptId == attemptId)) return;
                var now = Now;
                if (record.Pause is { } pause)
                {
                    if (pause.TestAttemptId == attemptId)
                        Save(End(record, now, $"{pause.TestCard} got through its environment preparation.")
                            with { Ended = new(pause, now) });
                    return;
                }
                // A healthy host has nothing to reset, so it causes no write.
                if (!record.Events.Any(item => item is { Failed: true, Settled: false })) return;
                var when = at is { } reported && reported < now ? reported : now;
                var events = record.Events.ToList();
                var next = events.FindIndex(item => item.At > when);
                events.Insert(next < 0 ? events.Count : next,
                    new HostPreparationEvent(attemptId, "", "", "", Failed: false, when));
                Save(record with { Events = events });
            }
        }
    }

    /// <summary>
    /// Whether this host may get a coding card now. <paramref name="isPreparing"/>
    /// answers, for the lease key and attempt of the test card, whether that run
    /// still holds its lease; a test card that was stopped or lost gives the
    /// host another one.
    /// </summary>
    internal HostPauseVerdict Admit(string host, string runnerId, string? clientId, Func<string, string, bool> isPreparing)
    {
        HostPauseRecord? record;
        lock (_gate) record = Find(host);
        // The lease authority takes its own lock and can call back into this service.
        var preparing = record?.Pause is { TestAttemptId: { } attempt, TestLeaseKey: { } key } && isPreparing(key, attempt);
        lock (_gate)
        {
            record = Find(host);
            if (record?.Pause is not { } pause)
                return new(HostPreparationAdmission.Open, null, new HashSet<string>());
            var known = WithRunner(record, runnerId, clientId);
            if (!ReferenceEquals(known, record)) Save(known);
            var admission = MonolithTransitionAdapter.AdmitPausedHost(pause.EndsAt, preparing, Now);
            var detail = admission == HostPreparationAdmission.WaitsForCard
                ? $"{host} waits for the environment preparation of {pause.TestCard} before it takes more coding work."
                : $"{host} takes no new coding work until {Utc(pause.EndsAt)}. {pause.Reason}";
            return new(admission, detail, pause.Cards.Select(card => card.CardId).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>Remembers the one card a host got after its pause.</summary>
    internal void RecordTestCard(string host, TaskInfo task, string leaseKey, string attemptId)
    {
        lock (_gate)
            if (Find(host) is { Pause: { } pause } record)
                Save(record with { Pause = pause with
                {
                    TestAttemptId = attemptId, TestLeaseKey = leaseKey, TestCard = task.Key ?? task.Id,
                } });
    }

    /// <summary>Ends the pause of the host this runner works on. False when there is none.</summary>
    public bool EndEarly(string runnerId, string actor)
    {
        lock (_gate)
        {
            var paused = Records().Values.Where(item => item.Pause is not null && HasRunner(item, runnerId)).ToList();
            foreach (var record in paused) Save(End(record, Now, $"{actor} resumed the host."));
            if (paused.Count == 0) return false;
        }
        WriteActivity();
        return true;
    }

    /// <summary>The pause of the host this runner claims coding work for, or null.</summary>
    public HostCodingPause? Of(string runnerId)
    {
        lock (_gate)
        {
            if (Records().Values.FirstOrDefault(item => item.Pause is not null && HasRunner(item, runnerId))
                is not { Pause: { } pause } record) return null;
            var state = MonolithTransitionAdapter.AdmitPausedHost(pause.EndsAt, pause.TestAttemptId is not null, Now) switch
            {
                HostPreparationAdmission.WaitsForCard => HostCodingPauseStates.TestsCard,
                HostPreparationAdmission.OneCard => HostCodingPauseStates.AwaitsCard,
                _ => HostCodingPauseStates.Paused,
            };
            return new(record.Host, state, pause.Reason, pause.StartedAt, pause.EndsAt,
                (int)Math.Round(pause.Duration.TotalMinutes),
                pause.Cards.Select(card => new HostCodingPauseCard(card.TaskKey, card.FailedAt, card.Reason)).ToList(),
                state == HostCodingPauseStates.TestsCard ? pause.TestCard : null);
        }
    }

    /// <summary>
    /// Writes the outstanding activity entries and gives the cards of a new
    /// pause their attempts back; a card that was escalated only because of the
    /// host returns to Ready. The caller holds the claim gate. An error leaves
    /// the rest for the next claim of any host.
    /// </summary>
    internal async Task CarryOutAsync(TaskTransitionService transitions, RemoteClaimFailureBudget budget, CancellationToken ct)
    {
        WriteActivity();
        List<(string Host, HostPauseReturn Card)> open;
        lock (_gate) open = Records().Values.SelectMany(item => item.Returns.Select(card => (item.Host, card))).ToList();
        foreach (var (host, card) in open)
        {
            try
            {
                await ReturnAsync(host, card, transitions, budget, ct);
                lock (_gate)
                    if (Find(host) is { } record)
                        Save(record with { Returns = record.Returns.Where(item => item != card).ToList() });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "host-preparation-pause-return-deferred host={Host} task={TaskKey}", host, card.TaskKey);
            }
        }
    }

    private async Task ReturnAsync(string host, HostPauseReturn card, TaskTransitionService transitions,
        RemoteClaimFailureBudget budget, CancellationToken ct)
    {
        if (scanner.FindJob(card.TaskId, card.WatchPath) is not { } task) return;
        new CodingPreparationHolds(timeline, clock).Forgive(task, host);
        // The move comes first: a repeat after a crash still finds the spent budget that proves the reason.
        if (task is { State: TaskStates.Escalated, PendingIntent: null, PickupHold: null }
            && budget.EscalatedOnlyBecauseOf(task, card.Fingerprint, card.Failures))
        {
            var moved = await transitions.MoveAsync(task.Id, TaskStates.Ready, task.WatchPath, ct,
                cause: AdmissionReason,
                reason: $"The environment preparation failed because of the host {host}, which is paused now.",
                expectedSourceState: TaskStates.Escalated,
                expectedSourceEnteredLaneAt: task.EnteredLaneAt,
                suppressProductExecution: true,
                transitionCause: LaneChangeCauses.EscalationRequeue,
                transitionDetail: AdmissionReason);
            if (moved.Status != MoveJobStatus.Success)
            {
                logger.LogWarning("host-preparation-pause-return-refused host={Host} task={TaskKey} status={Status} message={Message}",
                    host, card.TaskKey, moved.Status, moved.Message);
                return;
            }
            task = task with { FolderPath = moved.NewFolderPath ?? scanner.FindJob(task.Id, task.WatchPath)?.FolderPath ?? task.FolderPath };
        }
        budget.Refund(task, card.Fingerprint, card.Failures);
    }

    private void WriteActivity()
    {
        lock (_gate)
            foreach (var record in Records().Values.Where(item => item.Activity.Count > 0).ToList())
            {
                var left = record.Activity.SkipWhile(entry => activity.Append(entry.WatchPath, new OrchestratorLogEntry
                {
                    Ts = entry.At,
                    Kind = entry.Begins ? OrchestratorLogKinds.Alert : OrchestratorLogKinds.Observation,
                    Topic = entry.Begins ? OrchestratorLogTopics.HostPauseBegan : OrchestratorLogTopics.HostPauseEnded,
                    Summary = entry.Summary,
                    Reasoning = entry.Reasoning,
                })).ToList();
                if (left.Count < record.Activity.Count) Save(record with { Activity = left });
            }
    }

    private HostPauseRecord Begin(HostPauseRecord record, DateTime now, TimeSpan duration,
        IReadOnlyList<HostPauseFailedCard> cards, HostPreparationEvent trigger, string reason)
    {
        var pause = new ActiveHostPause(now, duration, reason, cards, trigger.WatchPath);
        logger.LogWarning("host-preparation-pause-began host={Host} minutes={Minutes} cards={Cards} reason={Reason}",
            record.Host, duration.TotalMinutes, string.Join(",", cards.Select(card => card.TaskKey)), reason);
        return Excuse(record with
        {
            Pause = pause,
            Ended = null,
            Activity = [.. record.Activity, new HostPauseActivity(trigger.WatchPath, now, Begins: true,
                $"Host {record.Host} gets no new coding work until {Utc(pause.EndsAt)}.",
                $"{reason} Failed cards: {string.Join(", ", cards.Select(card => card.TaskKey))}.")],
        });
    }

    private HostPauseRecord End(HostPauseRecord record, DateTime now, string why)
    {
        logger.LogInformation("host-preparation-pause-ended host={Host} reason={Reason}", record.Host, why);
        return record with
        {
            Pause = null,
            Ended = null,
            Activity = [.. record.Activity, new HostPauseActivity(record.Pause!.WatchPath, now, Begins: false,
                $"Host {record.Host} gets new coding work again.", why)],
        };
    }

    /// <summary>A pause uses up every result before it, so the next streak starts from zero.</summary>
    private static HostPauseRecord Excuse(HostPauseRecord record) => record with
    {
        Events = record.Events.Select(item => item.Settled ? item
            : item with { Settled = true, Excused = item.Failed && record.Pause!.Cards.Any(card => card.CardId == item.CardId) }).ToList(),
    };

    private static IReadOnlyList<HostPauseFailedCard> WithCard(IReadOnlyList<HostPauseFailedCard> cards, HostPreparationEvent failure)
        => [.. cards.Where(card => card.CardId != failure.CardId),
            new HostPauseFailedCard(failure.CardId, failure.TaskKey, failure.At, failure.Reason ?? "")];

    private static HostPauseRecord WithRunner(HostPauseRecord record, string runnerId, string? clientId)
    {
        var missing = new[] { runnerId, clientId }.OfType<string>().Select(id => id.Trim())
            .Where(id => id.Length > 0 && !HasRunner(record, id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return missing.Length == 0 ? record : record with { RunnerIds = [.. record.RunnerIds, .. missing] };
    }

    private static bool HasRunner(HostPauseRecord record, string id)
        => record.RunnerIds.Contains(id, StringComparer.OrdinalIgnoreCase);

    private HostPauseRecord? Find(string host) => Records().GetValueOrDefault(host);

    private Dictionary<string, HostPauseRecord> Records()
    {
        if (_records is not null) return _records;
        var records = new Dictionary<string, HostPauseRecord>(StringComparer.OrdinalIgnoreCase);
        if (_path is not null && File.Exists(_path))
        {
            try
            {
                foreach (var record in JsonSerializer.Deserialize<HostPauseRecord[]>(File.ReadAllText(_path), Json) ?? [])
                    records[record.Host] = record;
            }
            catch (JsonException ex)
            {
                // Without its history a host is only offered work again and pauses after the next failures.
                logger.LogError(ex, "host-preparation-pause-state-unreadable path={Path}", _path);
            }
        }
        return _records = records;
    }

    private void Save(HostPauseRecord record)
    {
        var oldest = Now - EventRetention;
        record = record with { Events = record.Events.Where(item => item.At >= oldest).TakeLast(MaxEvents).ToList() };
        var next = new Dictionary<string, HostPauseRecord>(Records(), StringComparer.OrdinalIgnoreCase) { [record.Host] = record };
        if (_path is not null) writer.WriteJson(_path, next.Values.ToArray(), Json);
        _records = next;
    }

    // The error becomes the end of a sentence, so its own full stop is dropped.
    private static string Shorten(string error)
        => (error.Length <= MaxErrorLength ? error : error[..MaxErrorLength].TrimEnd() + "…").TrimEnd('.') + ".";

    private static string Minutes(TimeSpan time)
        => $"{Math.Round(time.TotalMinutes).ToString(CultureInfo.InvariantCulture)} minutes";

    private static string Utc(DateTime time) => time.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
