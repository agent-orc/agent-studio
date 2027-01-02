using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;

namespace AgentStudio.Integration;

/// <summary>Durable collision receipt, retained when the card moves or the coordinator restarts.</summary>
internal sealed record IntegrationConflictReceipt(
    string DeliverySha, string Target, DateTimeOffset OriginalDeliveredAtUtc,
    MergeIntoIntegrationResult Result, bool RecoveryQueued = false, IReadOnlyList<string>? ReservedPaths = null,
    DateTimeOffset? ReservedAtUtc = null);

internal sealed record ObservedConflictHold(string Holder, string Target, DateTimeOffset SinceUtc,
    string? ReceiptDeliverySha, IReadOnlyList<string> OverlappingPaths)
{
    internal DateTimeOffset HeldSinceUtc { get; init; }
    internal string CardKey { get; init; } = Holder;
    internal IReadOnlyList<string> ConflictPaths { get; init; } = OverlappingPaths;

    internal const int ReservationLimit = 8;
    internal const int FileLimit = 20;
}

/// <summary>
/// Collects Git and task facts for the conflict policy. The collision receipt
/// survives the reservation deadline and still governs retries of the delivery.
/// </summary>
public sealed class IntegrationConflictRecovery
{
    private const string FileName = "integration-conflict-recovery.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Func<RemoteDeliveryIntegrationRequest, string?> _tip;
    private readonly Func<RemoteDeliveryIntegrationRequest, string, IReadOnlyList<string>, bool> _touches;
    private readonly Func<RemoteDeliveryIntegrationRequest, IReadOnlyList<string>?> _paths;
    private readonly Func<RemoteDeliveryIntegrationRequest, IReadOnlyList<TaskInfo>> _cards;
    private readonly IntegrationConflictOwnership? _ownership;
    private readonly TaskScannerService? _scanner;

    private readonly TimelineLog? _timeline;
    private readonly TimeProvider _time;
    private readonly Func<RemoteDeliveryIntegrationRequest, string, bool> _isRegistered;
    private readonly Serilog.ILogger? _logger;
    private readonly ConcurrentDictionary<string, ProjectObservations> _observations = new(StringComparer.OrdinalIgnoreCase);

    public IntegrationConflictRecovery(GitService git, TaskScannerService scanner, TimelineLog timeline)
        : this(request => git.GetBranchTip(Repository(git, request), git.IntegrationBaseRef(Repository(git, request), request.IntegrationBranch)),
            (request, oldTip, paths) => git.TargetTouchedPaths(Repository(git, request), oldTip,
                git.GetBranchTip(Repository(git, request), git.IntegrationBaseRef(Repository(git, request), request.IntegrationBranch)), paths),
            request => git.DeliveryChangedPaths(Repository(git, request), Sha(request), request.IntegrationBranch),
            request => string.IsNullOrWhiteSpace(request.WatchPath) ? []
                : scanner.ScanAutomationJobsWithArchive(request.WatchPath), timeline,
            isRegistered: (request, path) => AppendOnlyRegistry.Find(Repository(git, request), path) is not null)
    {
        _ownership = new IntegrationConflictOwnership(scanner);
        _scanner = scanner;
    }

    private static string Repository(GitService git, RemoteDeliveryIntegrationRequest request)
        => git.ResolveRepoRootForWatchPath(request.WatchPath) ?? request.WatchPath ?? string.Empty;

    internal IntegrationConflictRecovery(
        Func<RemoteDeliveryIntegrationRequest, string?> tip,
        Func<RemoteDeliveryIntegrationRequest, string, IReadOnlyList<string>, bool> touches,
        Func<RemoteDeliveryIntegrationRequest, IReadOnlyList<string>?> paths,
        Func<RemoteDeliveryIntegrationRequest, IReadOnlyList<TaskInfo>> cards, TimelineLog? timeline = null,
        TimeProvider? time = null, Func<RemoteDeliveryIntegrationRequest, string, bool>? isRegistered = null,
        Serilog.ILogger? logger = null)
    {
        (_tip, _touches, _paths, _cards, _timeline) = (tip, touches, paths, cards, timeline);
        _time = time ?? TimeProvider.System;
        _isRegistered = isRegistered ?? ((_, _) => false);
        _logger = logger;
    }

    private static string Sha(RemoteDeliveryIntegrationRequest request)
        => request.ReviewedResultSha ?? ReviewSubjectStore.Read(request.JobFolderPath)?.ResultSha ?? string.Empty;

    /// <summary>The delivery SHA the lane merges and the conflict receipt names.</summary>
    internal static string DeliverySha(RemoteDeliveryIntegrationRequest request) => Sha(request);

    /// <summary>
    /// AGT-4657: true when this exact delivery already holds a conflict receipt
    /// for its target, or the receipt cannot be read. Its round was started or
    /// refused once; the lane head replays or retries it as before.
    /// </summary>
    internal static bool HoldsConflict(RemoteDeliveryIntegrationRequest request, string deliverySha)
    {
        var receipt = Read(request.JobFolderPath, out var unreadable);
        return unreadable || receipt is not null && receipt.Target == request.IntegrationBranch
            && string.Equals(receipt.DeliverySha, deliverySha, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SaveMechanicalFallbackBase(GitService git, string? repoRoot, string folder,
        ContinuationBaseRecord result, bool resolutionReported = false)
    {
        var current = ContinuationBaseStore.Read(folder);
        var pin = current is { RetainUntilIntegrated: true } ? current : null;
        if (pin is not null && string.Equals(result.CommitSha, pin.CommitSha, StringComparison.OrdinalIgnoreCase))
            return true;
        if (pin is null && !resolutionReported)
            return ContinuationBaseStore.SaveAttemptResult(folder, result);

        // A reattached runner may publish the merge without its preparation
        // evidence. An unavailable ref or ancestry check cannot rule out a resolution.
        if (repoRoot is null
            || git.VerifyDeliveredCommit(repoRoot, result.Ref, result.CommitSha).Status != DeliveryVerificationStatus.Verified)
            return false;
        if (pin is not null)
        {
            var descendsFromPin = git.TryIsAncestor(repoRoot, pin.CommitSha, result.CommitSha);
            if (descendsFromPin != true)
                return descendsFromPin == false && !resolutionReported
                    && ContinuationBaseStore.Read(folder) == pin;
            result = result with { Reason = pin.Reason };
        }
        return ContinuationBaseStore.TrySaveWhen(folder, current,
            result with { RetainUntilIntegrated = true }, () => Directory.Exists(folder));
    }

    internal MergeIntoIntegrationResult? Replay(RemoteDeliveryIntegrationRequest request)
    {
        if (_scanner?.FindJob(request.JobId, request.WatchPath) is { } card
            && _ownership?.ForDelivery(card, request.IntegrationBranch) is { } conflict
            && (conflict.Publication is not null || conflict.Candidate is not null))
            return null;
        var receipt = Read(request.JobFolderPath, out var unreadable);
        if (unreadable)
            return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.IntegrationError,
                $"integration-conflict-receipt-unreadable: {FileName} could not be read; repair the receipt before retrying integration.");
        if (receipt is null || receipt.Target != request.IntegrationBranch)
            return null;
        var oldTip = receipt.Result.ConflictReport?.IntegrationTipSha ?? receipt.Result.PreviousIntegrationSha;
        var tip = _tip(request);
        var deliverySha = Sha(request);
        var changed = !string.IsNullOrWhiteSpace(deliverySha)
            && !string.Equals(receipt.DeliverySha, deliverySha, StringComparison.OrdinalIgnoreCase);
        var targetChanged = !string.IsNullOrWhiteSpace(tip) && !string.Equals(oldTip, tip, StringComparison.OrdinalIgnoreCase);
        var files = receipt.Result.ConflictedFiles;
        var mayRetry = MonolithTransitionAdapter.IntegrationConflictRetry(changed, targetChanged,
            !changed && targetChanged && oldTip is not null && files.Count > 0 && _touches(request, oldTip, files));
        return mayRetry ? null : receipt.Result;
    }

    internal string? Record(RemoteDeliveryIntegrationRequest request, MergeIntoIntegrationResult result)
    {
        if (result.Outcome is not (MergeIntoIntegrationOutcome.AgentRoundRequired or MergeIntoIntegrationOutcome.Conflict))
        {
            // A hold or infrastructure error retains priority. A landed result releases it.
            if (result.Outcome.IsSuccessfulIntegration())
            {
                CloseObservedReservations(request, _time.GetUtcNow());
                try
                {
                    File.Delete(Path.Combine(request.JobFolderPath, FileName));
                    if (ContinuationBaseStore.Read(request.JobFolderPath) is { RetainUntilIntegrated: true } pin)
                        ContinuationBaseStore.TryClearWhen(request.JobFolderPath, pin);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Publication already happened. Receipt cleanup cannot reverse it.
                    SilentCatch.Note(ex, "IntegrationConflictRecovery: receipt cleanup");
                }
            }
            return null;
        }
        var error = Write(request.JobFolderPath,
            ConflictReceipt(request, Sha(request), result, Read(request.JobFolderPath)));
        return error is null ? null
            : $"{error} Conflict files: {string.Join(", ", result.ConflictedFiles)}. {result.Error}";
    }

    private static IntegrationConflictReceipt ConflictReceipt(RemoteDeliveryIntegrationRequest request,
        string sha, MergeIntoIntegrationResult result, IntegrationConflictReceipt? previous)
    {
        var at = previous is { RecoveryQueued: true } && previous.Target == request.IntegrationBranch
            ? previous.OriginalDeliveredAtUtc : request.DeliveredAtUtc;
        var paths = previous is { RecoveryQueued: true } && previous.Target == request.IntegrationBranch
            ? (previous.ReservedPaths ?? previous.Result.ConflictedFiles).Concat(result.ConflictedFiles)
                .Distinct(StringComparer.Ordinal).ToArray() : result.ConflictedFiles;
        return new(sha, request.IntegrationBranch, at, result, ReservedPaths: paths,
            ReservedAtUtc: previous?.Target == request.IntegrationBranch ? previous.ReservedAtUtc : null);
    }

    internal static string? PrepareQueued(RemoteDeliveryIntegrationRequest request, string sha,
        MergeIntoIntegrationResult result, DateTimeOffset? now = null)
    {
        var previous = Read(request.JobFolderPath);
        var receipt = previous is not null && previous.DeliverySha == sha && previous.Target == request.IntegrationBranch
            ? previous : ConflictReceipt(request, sha, result, previous);
        return Write(request.JobFolderPath, QueueReceipt(receipt, now ?? DateTimeOffset.UtcNow));
    }

    internal static void MarkQueued(string folder)
    {
        if (Read(folder) is { } receipt) Write(folder, QueueReceipt(receipt, DateTimeOffset.UtcNow));
    }

    private static IntegrationConflictReceipt QueueReceipt(IntegrationConflictReceipt receipt, DateTimeOffset now)
        => receipt with
        {
            RecoveryQueued = true,
            ReservedAtUtc = receipt.ReservedAtUtc ?? (receipt.RecoveryQueued ? receipt.OriginalDeliveredAtUtc : now),
        };

    /// <param name="tier">
    /// AGT-4656: the queue tier of a request, given whether it holds a conflict-recovery reservation on
    /// its target. The result is ordered by tier first, then by recovery order; null keeps one tier.
    /// </param>
    internal IReadOnlyList<RemoteDeliveryIntegrationRequest> Eligible(IReadOnlyList<RemoteDeliveryIntegrationRequest> queue,
        Action<RemoteDeliveryIntegrationRequest, IReadOnlyList<ObservedConflictHold>>? observe = null,
        Func<RemoteDeliveryIntegrationRequest, bool, IntegrationQueuePlacement>? tier = null,
        IReadOnlyList<RemoteDeliveryIntegrationRequest>? active = null,
        Func<TaskInfo, string, bool>? recover = null,
        Action<IReadOnlyList<IntegrationConflictReservationStatus>>? observeReservations = null)
    {
        var sample = queue.FirstOrDefault() ?? (observeReservations is null ? null : active?.FirstOrDefault());
        if (sample is null) return [];
        var now = _time.GetUtcNow();
        var cards = _cards(sample);
        var known = Reservations(sample, cards, active ?? queue, queue.Count == 0 ? null : recover, out var recovered);
        // Re-select from a fresh queue snapshot after admitting missing owners.
        if (recovered) return [];
        var reservations = known.Where(reservation => reservation.IsActive(now)).ToArray();
        observeReservations?.Invoke(reservations.Select(reservation => new IntegrationConflictReservationStatus(
            reservation.Card, CardKey(cards, reservation.Card), reservation.Target, reservation.DeliveredAtUtc,
            reservation.Paths, [])).ToArray());
        var trackHolds = observeReservations is not null;
        var holds = new List<(RemoteDeliveryIntegrationRequest Request, IntegrationRecoveryReservation Reservation)>();
        var eligible = ByTier(queue.Where(request =>
            {
                var order = MonolithTransitionAdapter.IntegrationConflictOrder(request.JobId,
                    request.IntegrationBranch, request.DeliveredAtUtc, reservations);
                var possible = MonolithTransitionAdapter.IntegrationConflictBlockers(request.JobId,
                    request.IntegrationBranch, order, now, null, reservations).ToArray();
                if (possible.Length == 0) return true;
                var paths = _paths(request);
                var blockers = MonolithTransitionAdapter.IntegrationConflictBlockers(request.JobId,
                    request.IntegrationBranch, order, now, paths, possible).ToArray();
                if (observe is not null && blockers.Length > 0)
                    observe(request, blockers.Select(reservation => ObserveHold(reservation, cards, paths)).ToArray());
                if (trackHolds)
                    holds.AddRange(blockers.Select(reservation => (request, reservation)));
                return blockers.Length == 0;
            }), reservations, tier);
        if (trackHolds) ObserveReservations(sample.Project, cards, reservations, holds, now);
        return eligible;
    }

    internal IReadOnlyList<RemoteDeliveryIntegrationRequest> Order(IReadOnlyList<RemoteDeliveryIntegrationRequest> queue,
        Func<RemoteDeliveryIntegrationRequest, bool, IntegrationQueuePlacement>? tier = null)
    {
        if (queue.Count == 0) return [];
        var now = _time.GetUtcNow();
        return ByTier(queue, Reservations(queue[0], _cards(queue[0]), queue, null, out _)
            .Where(reservation => reservation.IsActive(now)).ToArray(), tier);
    }

    private static ObservedConflictHold ObserveHold(IntegrationRecoveryReservation reservation,
        IReadOnlyList<TaskInfo> cards, IReadOnlyList<string>? changedPaths)
    {
        var files = (changedPaths is null ? reservation.Paths.Distinct(StringComparer.Ordinal)
            : reservation.Paths.Intersect(changedPaths, StringComparer.Ordinal)).ToArray();
        return new(reservation.Card, reservation.Target, reservation.DeliveredAtUtc, reservation.ReceiptDeliverySha,
            changedPaths is null ? [] : files.Take(ObservedConflictHold.FileLimit + 1).ToArray())
        {
            CardKey = CardKey(cards, reservation.Card),
            ConflictPaths = files,
        };
    }

    private static string CardKey(IReadOnlyList<TaskInfo> cards, string id)
    {
        var card = cards.First(item => item.Id == id);
        return !string.IsNullOrWhiteSpace(card.Key) ? card.Key
            : !string.IsNullOrWhiteSpace(card.TaskKey) ? card.TaskKey : id;
    }

    private readonly record struct ReservationKey(string Card, string Target, DateTimeOffset StartedAtUtc)
    {
        internal static ReservationKey From(IntegrationRecoveryReservation reservation)
            => new(reservation.Card, reservation.Target, reservation.StartedAtUtc);
    }

    private sealed class ReservationObservation(string cardKey)
    {
        internal string CardKey { get; } = cardKey;
        internal IReadOnlyList<string> Paths { get; set; } = [];
        internal HashSet<(string Card, string? Sha)> Deliveries { get; } = [];
        internal Dictionary<(string Card, string? Sha), DateTimeOffset> HeldSince { get; set; } = new();
        internal TimeSpan LongestHold { get; private set; }

        internal void MeasureThrough(DateTimeOffset now)
        {
            foreach (var since in HeldSince.Values)
                if (now - since > LongestHold) LongestHold = now - since;
        }
    }

    private sealed class ProjectObservations
    {
        internal DateTimeOffset ObservedAtUtc { get; set; }
        internal Dictionary<ReservationKey, ReservationObservation> Reservations { get; } = new();
    }

    private void ObserveReservations(string project, IReadOnlyList<TaskInfo> cards,
        IReadOnlyList<IntegrationRecoveryReservation> reservations,
        List<(RemoteDeliveryIntegrationRequest Request, IntegrationRecoveryReservation Reservation)> holds,
        DateTimeOffset now)
    {
        var observations = _observations.GetOrAdd(project, _ => new());
        var current = reservations.ToDictionary(ReservationKey.From);
        var byReservation = holds.ToLookup(item => ReservationKey.From(item.Reservation), item => item.Request);
        lock (observations)
        {
            if (now < observations.ObservedAtUtc) return;
            observations.ObservedAtUtc = now;
            var observed = observations.Reservations;
            foreach (var (key, snapshot) in observed)
                snapshot.MeasureThrough(ObservationEnd(key, now));
            foreach (var key in observed.Keys.Where(key => !current.ContainsKey(key)).ToArray())
                CloseObservation(project, observed, key, now, "inactive");
            foreach (var (key, reservation) in current)
            {
                if (!observed.TryGetValue(key, out var snapshot))
                    observed.Add(key, snapshot = new(CardKey(cards, reservation.Card)));
                snapshot.Paths = reservation.Paths;
                var previous = snapshot.HeldSince;
                snapshot.HeldSince = new();
                foreach (var request in byReservation[key])
                {
                    var delivery = (request.JobId, request.ReviewedResultSha);
                    snapshot.Deliveries.Add(delivery);
                    snapshot.HeldSince[delivery] = previous.GetValueOrDefault(delivery, now);
                }
            }
        }
    }

    private void CloseObservedReservations(RemoteDeliveryIntegrationRequest request, DateTimeOffset now)
    {
        if (!_observations.TryGetValue(request.Project, out var observations)) return;
        lock (observations)
        {
            if (now > observations.ObservedAtUtc) observations.ObservedAtUtc = now;
            var observed = observations.Reservations;
            foreach (var key in observed.Keys.Where(key => key.Card == request.JobId
                         && key.Target == request.IntegrationBranch).ToArray())
                CloseObservation(request.Project, observed, key, now, "integrated");
        }
    }

    private static DateTimeOffset ObservationEnd(ReservationKey key, DateTimeOffset now)
        => now - key.StartedAtUtc >= IntegrationConflictPolicy.ReservationLimit
            ? key.StartedAtUtc + IntegrationConflictPolicy.ReservationLimit : now;

    private void CloseObservation(string project, Dictionary<ReservationKey, ReservationObservation> observed,
        ReservationKey key, DateTimeOffset now, string reason)
    {
        var snapshot = observed[key];
        var end = ObservationEnd(key, now);
        snapshot.MeasureThrough(end);
        if (end - key.StartedAtUtc == IntegrationConflictPolicy.ReservationLimit) reason = "reservation-limit";
        (_logger ?? Serilog.Log.Logger).Information(
            "Integration conflict reservation released project={Project} card={Card} target={Target} reservedAtUtc={ReservedAtUtc} reason={Reason} files={Files} heldDeliveries={HeldDeliveries} longestHoldMs={LongestHoldMs}",
            project, snapshot.CardKey, key.Target, key.StartedAtUtc, reason, snapshot.Paths,
            snapshot.Deliveries.Count, (long)snapshot.LongestHold.TotalMilliseconds);
        observed.Remove(key);
    }

    // Stable: equal keys keep the caller's delivery order. Tiers apply only while a red repair waits;
    // otherwise the reservation-time and delivery-time order holds unchanged.
    private static RemoteDeliveryIntegrationRequest[] ByTier(IEnumerable<RemoteDeliveryIntegrationRequest> queue,
        IReadOnlyList<IntegrationRecoveryReservation> reservations,
        Func<RemoteDeliveryIntegrationRequest, bool, IntegrationQueuePlacement>? tier)
    {
        var items = queue.Select(request => (Request: request,
                Placement: tier?.Invoke(request, reservations.Any(reservation => reservation.Card == request.JobId
                    && reservation.Target == request.IntegrationBranch))))
            .ToArray();
        var repairWaiting = items.Any(item => item.Placement?.IsRedDevelopRepair == true);
        return items
            .OrderBy(item => MonolithTransitionAdapter.IntegrationQueueRank(
                item.Placement?.Class ?? IntegrationQueueClass.Ordinary, repairWaiting))
            .ThenBy(item => MonolithTransitionAdapter.IntegrationConflictOrder(item.Request.JobId,
                item.Request.IntegrationBranch, item.Request.DeliveredAtUtc, reservations))
            .Select(item => item.Request).ToArray();
    }

    /// <summary>A file probe for a reader that visits many cards, most of them without a receipt.</summary>
    internal static bool HasReceipt(string folder) => TaskIndexWork.Exists(Path.Combine(folder, FileName));

    internal static IntegrationConflictReceipt? ReadReservation(TaskInfo card)
        => card.State is TaskStates.Ready or TaskStates.Progress or TaskStates.AutoReview
            && Read(card.FolderPath) is { RecoveryQueued: true } receipt ? receipt : null;

    private IReadOnlyList<IntegrationRecoveryReservation> Reservations(RemoteDeliveryIntegrationRequest sample,
        IReadOnlyList<TaskInfo> cards,
        IReadOnlyList<RemoteDeliveryIntegrationRequest> active, Func<TaskInfo, string, bool>? recover, out bool recovered)
    {
        recovered = false;
        var owners = active.Select(item => (item.JobId, item.IntegrationBranch)).ToHashSet();
        var targets = active.Select(item => item.IntegrationBranch).ToHashSet(StringComparer.Ordinal);
        var reservations = new List<IntegrationRecoveryReservation>();
        var registered = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var card in cards)
        {
            if (ReadReservation(card) is not { } receipt || !targets.Contains(receipt.Target)
                || _ownership?.ClaimHold(card, receipt.Target) is not null) continue;
            if (owners.Contains((card.Id, receipt.Target)) || HasActiveConflictRound(card, _timeline))
            {
                var gitPaths = MonolithTransitionAdapter.IntegrationConflictReservationPaths(
                    receipt.ReservedPaths ?? receipt.Result.ConflictedFiles);
                foreach (var path in gitPaths)
                    if (!registered.ContainsKey(path)) registered[path] = _isRegistered(sample, path);
                var registeredPaths = gitPaths.Where(path => registered[path]).ToHashSet(StringComparer.Ordinal);
                reservations.Add(new(card.Id, receipt.Target, receipt.OriginalDeliveredAtUtc,
                    MonolithTransitionAdapter.IntegrationConflictReservationPaths(gitPaths, registeredPaths),
                    receipt.DeliverySha, receipt.ReservedAtUtc));
            }
            else if (card.State == TaskStates.AutoReview && recover is not null)
            {
                recovered |= recover(card, receipt.Target);
            }
        }
        return reservations;
    }

    internal static bool HasActiveConflictRound(TaskInfo card, TimelineLog? timeline)
    {
        if (card.State is not (TaskStates.Ready or TaskStates.Progress)) return false;
        // A conflict round may be claimed and retried within Ready/Progress.
        // Its entry into that pair of lanes identifies the round.
        var entry = timeline?.ReadAll(card.FolderPath).LastOrDefault(row =>
            row.Kind == TimelineEventKinds.LaneChanged
            && row.Details?.GetValueOrDefault("from") is not (TaskStates.Ready or TaskStates.Progress));
        return entry?.Details?.GetValueOrDefault("to") is TaskStates.Ready or TaskStates.Progress
            && entry.Details.GetValueOrDefault(LaneChangeCauses.DetailKey) == LaneChangeCauses.IntegrationRecovery;
    }

    /// <summary>
    /// Deletes the receipt of <paramref name="deliverySha"/> once Git proves the
    /// delivery integrated. Another delivery's receipt stays. False when the
    /// receipt cannot be read.
    /// </summary>
    internal static bool Forget(string folder, string deliverySha)
    {
        var receipt = Read(folder, out var unreadable);
        if (unreadable) return false;
        if (string.Equals(receipt?.DeliverySha, deliverySha, StringComparison.OrdinalIgnoreCase))
            File.Delete(Path.Combine(folder, FileName));
        return true;
    }

    private static IntegrationConflictReceipt? Read(string folder)
        => Read(folder, out _);

    private static IntegrationConflictReceipt? Read(string folder, out bool unreadable)
    {
        unreadable = false;
        var path = Path.Combine(folder, FileName);
        try
        {
            var receipt = JsonSerializer.Deserialize<IntegrationConflictReceipt>(File.ReadAllText(path), Json);
            if (receipt is null || string.IsNullOrWhiteSpace(receipt.DeliverySha)
                || string.IsNullOrWhiteSpace(receipt.Target) || receipt.Result?.ConflictedFiles is null)
                throw new JsonException("The integration conflict receipt is missing required fields.");
            return receipt;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "IntegrationConflictRecovery: read");
            unreadable = true;
            return null;
        }
    }

    private static string? Write(string folder, IntegrationConflictReceipt receipt)
    {
        var path = Path.Combine(folder, FileName);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(receipt, Json));
            File.Move(temporary, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "IntegrationConflictRecovery: receipt write");
            return $"integration-conflict-receipt-write-failed: {FileName} could not be saved; repair filesystem access before retrying integration. {ex.Message}";
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Note(ex, "IntegrationConflictRecovery: temporary receipt cleanup");
            }
        }
    }
}
