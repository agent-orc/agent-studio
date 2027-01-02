using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Runner;

namespace AgentStudio.Integration;

internal sealed record QuarantinedIntegrationDelivery(
    int Version, string State, ReviewSubjectRecord Subject, MergeIntoIntegrationResult Result,
    string IntegrationBranch, IReadOnlyList<string> ConflictedFiles, string? RepairCardId,
    string RepairSource, AgentStudio.Shared.CreateTaskRequest? RepairRequest);

internal sealed record ConflictPublication(string Sha, string GateId, string Reason);

internal sealed record ConflictOwnerRelease(ConflictOwner Owner, string Reason, DateTime AtUtc,
    ContinuationBaseRecord? Resolution, bool Audited = false);

internal sealed record LinkedIntegrationConflict(
    string Id, string OriginalCardId, string? RepairCardId, ReviewSubjectRecord Delivery,
    string Target, string TargetTip, IReadOnlyList<string> Paths,
    ConflictOwner? Owner = null, ContinuationBaseRecord? Resolution = null,
    ConflictPublication? Candidate = null, ConflictPublication? Publication = null,
    string? SupersededBy = null, string? Supersedes = null, ConflictOwnerRelease? LastRelease = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal ConflictOwner? EvidenceOwner => Owner ?? (Publication is null ? null : LastRelease?.Owner);
}

/// <summary>Shares the original card's quarantine across its explicit repair link.</summary>
public sealed partial class IntegrationConflictOwnership(TaskScannerService scanner)
{
    private readonly TaskScannerService _scanner = scanner;
    internal const string QuarantineFile = "integration-delivery-quarantine.json";
    internal const string RepairSourcePrefix = "integration-conflict-repair:";
    private const string OwnershipPrefix = "integration-conflict-ownership";
    private static string ConflictPath(string folder, string id) => Path.Combine(folder, $"{OwnershipPrefix}-{id}.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // The host scanner is shared by the singleton and by short-lived ownership readers.
    private static readonly ConditionalWeakTable<TaskScannerService,
        ConcurrentDictionary<(string WatchPath, string CardId, string CreationSource), LegacyOriginalLookup>> LegacyOriginals = new();

    private static QuarantinedIntegrationDelivery? ReadQuarantine(string folder)
        => Read<QuarantinedIntegrationDelivery>(Path.Combine(folder, QuarantineFile));

    internal static void WriteQuarantine(TaskInfo original, QuarantinedIntegrationDelivery quarantine)
    {
        // Preserve the older identity when the per-card quarantine advances.
        if (ReadQuarantine(original.FolderPath) is { } previous && Seed(original, previous) is { } seed)
            Update(ConflictPath(original.FolderPath, seed.Id), seed, current => current);
        // Attach the repair to the existing record, including any owner
        // admitted while only the original card was claimable.
        if (Seed(original, quarantine) is { RepairCardId: { } repairId } linked)
        {
            // Follow the supersession chain so a newer conflict for the same
            // delivery is shared with the repair as well.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var next = linked;
            while (next is not null && seen.Add(next.Id))
            {
                var updated = Update(ConflictPath(original.FolderPath, next.Id), next,
                    current => current.RepairCardId == repairId ? current : current with
                    {
                        RepairCardId = repairId,
                        Paths = current.Id == linked.Id
                            ? current.Paths.Union(linked.Paths, StringComparer.Ordinal).ToArray() : current.Paths,
                    });
                next = updated.SupersededBy is { } successor
                    ? Read<LinkedIntegrationConflict>(ConflictPath(original.FolderPath, successor)) : null;
            }
        }
        Write(Path.Combine(original.FolderPath, QuarantineFile), quarantine);
    }

    private static string RepairSource(TaskInfo original, string branch)
        => RepairSourcePrefix + IntegrationConflictLedger.Hash($"{original.TaskKey}\n{TaskIntegrationBranch.Name(branch)}");

    internal static string SourceFor(TaskInfo card, string branch)
        => IsRepair(card) ? card.CreationSource! : RepairSource(card, branch);

    private static bool IsRepair(TaskInfo card)
        => card.CreationSource?.StartsWith(RepairSourcePrefix, StringComparison.Ordinal) == true;

    private TaskInfo? Original(TaskInfo card)
    {
        if (!IsRepair(card)) return card;
        if (Read<string>(Path.Combine(card.FolderPath, OwnershipPrefix + ".original.json")) is { } originalId)
            return _scanner.FindJobInPublication(originalId, card.WatchPath);

        var originals = LegacyOriginals.GetValue(_scanner, static _ => new());
        var lookup = originals.GetOrAdd((card.WatchPath, card.Id, card.CreationSource!), static _ => new());
        return lookup.Resolve(_scanner, card);
    }

    private sealed class LegacyOriginalLookup
    {
        private readonly object _gate = new();
        private List<TaskInfo>? _candidates;
        private TaskInfo? _original;
        private bool _resolved;

        public TaskInfo? Resolve(TaskScannerService scanner, TaskInfo card)
        {
            lock (_gate)
            {
                if (_resolved)
                    return _original is { } original && !Directory.Exists(original.FolderPath)
                        ? scanner.FindJobInPublication(original.Id, card.WatchPath) : _original;

                // Retain the scan if a record read fails so the next call can retry the read.
                _candidates ??= scanner.ScanAutomationJobsWithArchive(card.WatchPath);
                _original = _candidates.FirstOrDefault(original =>
                    !IsRepair(original) && ReadQuarantine(original.FolderPath) is { } link
                    && link.RepairCardId == card.Id && link.RepairSource == card.CreationSource
                    && link.RepairSource == RepairSource(original, link.IntegrationBranch));
                _resolved = true;
                _candidates = null;
                return _original;
            }
        }
    }

    /// <summary>
    /// AGT-4812: the card an integration repair card repairs, or null for
    /// any other card. An unreadable link answers null, so attribution keeps
    /// requiring the repair's own key.
    /// </summary>
    internal TaskInfo? RepairedSource(TaskInfo card)
    {
        if (!IsRepair(card)) return null;
        try { return Original(card) is { } original && original.Id != card.Id ? original : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Integration repair source read");
            return null;
        }
    }

    /// <summary>
    /// AGT-5864: the cards that repair a stopped delivery of this card, oldest link first, and
    /// whether the repair card published the delivery. Empty when a link cannot be read.
    /// </summary>
    internal IReadOnlyList<(TaskInfo Card, bool Published)> RepairsOf(TaskInfo original)
    {
        if (IsRepair(original)) return [];
        try
        {
            return ReadConflicts(original).Select(entry => entry.Conflict)
                .Where(conflict => conflict.RepairCardId is { } id && id != original.Id)
                .GroupBy(conflict => conflict.RepairCardId!, StringComparer.Ordinal)
                .Select(links => (Card: _scanner.FindJobInPublication(links.Key, original.WatchPath),
                    Published: links.Any(link => link.Publication is not null && link.EvidenceOwner?.CardId == links.Key)))
                .Where(link => link.Card is not null)
                .Select(link => (link.Card!, link.Published))
                .OrderBy(link => link.Item1.CreatedAt).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Integration repair link read");
            return [];
        }
    }

    internal static void LinkRepair(TaskInfo repair, TaskInfo original)
        => Write(Path.Combine(repair.FolderPath, OwnershipPrefix + ".original.json"), original.Id);

    private static string SubjectRef(ReviewSubjectRecord subject)
        => subject.ImmutableResultRef ?? subject.ResultRef ?? "";

    private static string SelectedPath(TaskInfo card)
        => Path.Combine(card.FolderPath, OwnershipPrefix + ".selected.json");

    private static bool SameSha(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool Matches(ContinuationBaseRecord? pin, ReviewSubjectRecord subject)
        => pin is { RetainUntilIntegrated: true } && SameSha(pin.CommitSha, subject.ResultSha)
           && pin.Ref == SubjectRef(subject) && pin.AttemptId == subject.RunAttemptId;

    private static bool Matches(ReviewSubjectRecord? current, ReviewSubjectRecord delivery)
        => current is not null && current.RunAttemptId == delivery.RunAttemptId
           && SameSha(current.ResultSha, delivery.ResultSha) && SubjectRef(current) == SubjectRef(delivery);

    private static bool MatchesResolution(ContinuationBaseRecord? pin, ContinuationBaseRecord? resolution)
        => pin is not null && resolution is not null && SameSha(pin.CommitSha, resolution.CommitSha)
           && pin.Ref == resolution.Ref && pin.AttemptId == resolution.AttemptId;

    internal static string TargetOf(string branch) => TaskIntegrationBranch.Name(branch);

    private static LinkedIntegrationConflict? Seed(TaskInfo original, QuarantinedIntegrationDelivery link)
    {
        return link.RepairSource == RepairSource(original, link.IntegrationBranch)
            ? Seed(original, link.Subject, link.IntegrationBranch, link.RepairCardId,
                link.Result.ConflictReport?.IntegrationTipSha ?? link.Result.PreviousIntegrationSha, link.ConflictedFiles)
            : null;
    }

    private static LinkedIntegrationConflict? Seed(TaskInfo original, ReviewSubjectRecord delivery,
        string branch, string? repairId, string? tip, IReadOnlyList<string> paths)
    {
        if (!ReviewSubjectStore.IsValidResultSha(tip) || !ReviewSubjectStore.IsValidResultSha(delivery.ResultSha)
            || string.IsNullOrWhiteSpace(SubjectRef(delivery)))
            return null;
        var target = TargetOf(branch);
        var id = IntegrationConflictLedger.Hash(JsonSerializer.Serialize(new[]
        {
            original.TaskKey, delivery.Repository, target, delivery.RunAttemptId,
            SubjectRef(delivery), delivery.ResultSha.ToLowerInvariant(), tip!.ToLowerInvariant(),
        }));
        return new(id, original.Id, repairId, delivery, target, tip!, paths);
    }

    private IEnumerable<(string Path, LinkedIntegrationConflict Conflict)> ReadConflicts(TaskInfo card)
    {
        var original = Original(card);
        if (original is null) yield break;
        var seed = ReadQuarantine(original.FolderPath) is { } link ? Seed(original, link) : null;
        if (seed is not null)
        {
            var path = ConflictPath(original.FolderPath, seed.Id);
            yield return (path, Read<LinkedIntegrationConflict>(path) ?? seed);
        }
        foreach (var path in Directory.EnumerateFiles(original.FolderPath, OwnershipPrefix + "-*.json"))
        {
            if (Read<LinkedIntegrationConflict>(path) is { } prior && prior.Id != seed?.Id
                && (card.Id == prior.OriginalCardId || card.Id == prior.RepairCardId))
                yield return (path, prior);
        }
    }

    private (string Path, LinkedIntegrationConflict Conflict)? Find(
        TaskInfo card, Func<LinkedIntegrationConflict, bool> matches)
    {
        foreach (var entry in CurrentConflicts(card))
            if (matches(entry.Conflict))
                return entry;
        return null;
    }

    private IEnumerable<(string Path, LinkedIntegrationConflict Conflict)> CurrentConflicts(TaskInfo card)
    {
        foreach (var entry in ReadConflicts(card))
        {
            var (path, conflict) = entry;
            var folder = Path.GetDirectoryName(path)!;
            // A successor becomes visible only after its predecessor commits the link.
            if (!IsCommitted(folder, conflict)) continue;
            HashSet<string>? seen = null;
            while (conflict.SupersededBy is { } successor)
            {
                seen ??= new(StringComparer.Ordinal);
                if (!seen.Add(conflict.Id)) throw new IOException("Cyclic integration conflict supersession.");
                path = ConflictPath(folder, successor);
                conflict = Read<LinkedIntegrationConflict>(path)
                    ?? throw new IOException("Missing integration conflict successor.");
            }
            if (conflict.OriginalCardId == card.Id || conflict.RepairCardId == card.Id)
                yield return (path, conflict);
        }
    }

    private static bool IsCommitted(string folder, LinkedIntegrationConflict conflict)
        => conflict.Supersedes is not { } predecessor
           || Read<LinkedIntegrationConflict>(ConflictPath(folder, predecessor))?.SupersededBy == conflict.Id;

    internal string? QueueHold(TaskInfo card, ReviewSubjectRecord subject, string branch,
        IntegrationConflictReport? report, GitService? git)
    {
        try { return PrepareConflict(card, subject, branch, report, git); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Integration conflict admission preparation");
            return "The integration conflict could not be prepared. Retry the continuation.";
        }
    }

    private string? PrepareConflict(TaskInfo card, ReviewSubjectRecord subject, string branch,
        IntegrationConflictReport? report, GitService? git)
    {
        var found = Find(card, conflict => conflict.Target == TargetOf(branch)
            && Matches(subject, conflict.Delivery));
        if (found is { } existing)
            found = (existing.Path, ReconcileOwner(card, existing, previousRetired: null));
        var conflict = found?.Conflict;
        if (report is not null && ReviewSubjectStore.IsValidResultSha(report.IntegrationTipSha)
            && (string.IsNullOrEmpty(report.DeliverySha) || SameSha(report.DeliverySha, subject.ResultSha))
            && (conflict is null ? !IsRepair(card)
                : !SameSha(report.IntegrationTipSha, conflict.TargetTip)
                    && git?.ResolveRepoRootForWatchPath(card.WatchPath) is { } repo
                    && git.TargetTouchedPaths(repo, conflict.Publication?.Sha ?? conflict.TargetTip,
                        report.IntegrationTipSha,
                        conflict.Paths.Union(report.ConflictedFiles, StringComparer.Ordinal).ToArray())))
        {
            var original = Original(card)!;
            var seed = Seed(original, subject, branch, conflict?.RepairCardId,
                report.IntegrationTipSha, report.ConflictedFiles);
            if (seed is not null && seed.Id != conflict?.Id)
            {
                if (found is { } previous)
                {
                    conflict = AdvanceConflict(original.FolderPath, previous, seed);
                    if (conflict is null) return "The integration conflict changed. Retry the continuation.";
                }
                else
                {
                    conflict = Update(ConflictPath(original.FolderPath, seed.Id), seed, current => current);
                    if (conflict.SupersededBy is not null || !IsCommitted(original.FolderPath, conflict))
                        return "The integration conflict changed. Retry the continuation.";
                }
            }
        }
        if (conflict is null) return null;
        if (HoldReason(conflict, card) is { } hold) return hold;
        // Remember the exact conflict selected by this queue operation before Ready.
        Write(SelectedPath(card), conflict.Id);
        return null;
    }

    private static LinkedIntegrationConflict? AdvanceConflict(string folder,
        (string Path, LinkedIntegrationConflict Conflict) previous, LinkedIntegrationConflict seed)
    {
        LinkedIntegrationConflict? successor = null;
        Update(previous.Path, previous.Conflict, current =>
        {
            if (current.SupersededBy is not null || current.Publication != previous.Conflict.Publication)
                return current;

            var path = ConflictPath(folder, seed.Id);
            var staged = seed with
            {
                Owner = current.Publication is null ? current.Owner : null,
                RepairCardId = current.RepairCardId,
                Supersedes = current.Id,
            };
            // A retry can refresh a staged successor from the latest owner.
            // An earlier committed identity must never be reused.
            var updated = Update(path, staged, existing =>
                existing.Supersedes == current.Id && existing.SupersededBy is null ? staged : existing);
            if (updated != staged) return current;
            successor = updated;
            return current with { SupersededBy = updated.Id };
        });
        return successor;
    }

    private string? HoldReason(LinkedIntegrationConflict conflict, TaskInfo card)
        => conflict.SupersededBy is not null
            ? "The linked integration conflict changed. Retry the claim."
            : conflict.Publication is { } published
            ? conflict.OriginalCardId == card.Id
                ? $"The linked integration conflict was published at {published.Sha} by gate {published.GateId}. "
                    + "Review this card in Human Review. Move it there if it is still queued."
                : $"The linked conflict was published at {published.Sha}."
            : conflict.RepairCardId == card.Id && conflict.Owner?.CardId != card.Id
                && ActiveSourceRecovery(card, conflict) is { } sourceRecovery
                ? ActiveSourceRecoveryReason(sourceRecovery)
                : conflict.Owner is { } owner && owner.CardId != card.Id
                    ? $"The linked integration conflict is owned by card {owner.CardId}."
                    : null;

    internal string? ClaimHold(TaskInfo card, string branch, Func<ConflictOwner, bool>? previousRetired = null)
    {
        try
        {
            var pin = ContinuationBaseStore.Read(card.FolderPath);
            if (ForClaim(card, branch, pin) is not { } entry) return null;
            var conflict = ReconcileOwner(card, entry, previousRetired);
            if (HoldReason(conflict, card) is { } hold) return hold;
            // AGT-4815: ask the same claim decision Acquire applies after its
            // lease, before any lease is taken. A Wait here would otherwise
            // spend the claim's delivery key on an attempt that is released at
            // once, and the claim would end empty instead of offering the next card.
            if (previousRetired is null || !WaitsForResolution(card, conflict, pin, previousRetired))
                return null;
            return pin is not null && conflict.Resolution is { CommitSha.Length: > 0, Ref.Length: > 0 } resolution
                && !MatchesResolution(pin, resolution)
                ? $"The linked integration conflict is waiting for its fenced resolution: "
                    + $"the saved base {ShortSha(pin.CommitSha)} does not match the recorded resolution "
                    + $"{ShortSha(resolution.CommitSha)} ({resolution.Ref})."
                : FencedResolutionHold;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Linked integration conflict admission read");
            return "The linked integration conflict record could not be read. Retry the claim.";
        }
    }

    private (string Path, LinkedIntegrationConflict Conflict)? ForClaim(TaskInfo card, string branch)
        => ForClaim(card, branch, ContinuationBaseStore.Read(card.FolderPath));

    private (string Path, LinkedIntegrationConflict Conflict)? ForClaim(
        TaskInfo card, string branch, ContinuationBaseRecord? pin)
    {
        if (pin is not { RetainUntilIntegrated: true }) return null;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var target = TargetOf(branch);

        bool MatchesClaim(LinkedIntegrationConflict conflict)
        {
            var releasedResolution = conflict.RepairCardId == card.Id && conflict.LastRelease is { } release
                && release.Owner.CardId == card.Id && release.Reason == "source-recovery-active" ? release.Resolution : null;
            var usesReleasedResolution = MatchesResolution(pin, releasedResolution);
            return conflict.Target == target
                && (subject is null || Matches(subject, conflict.Delivery) || IsResolution(card, conflict, subject)
                    || usesReleasedResolution && MatchesResolutionSubject(releasedResolution, subject))
                && (Matches(pin, conflict.Delivery) || conflict.EvidenceOwner?.CardId == card.Id
                    && MatchesResolution(pin, conflict.Resolution) || usesReleasedResolution);
        }

        var selected = Read<string>(SelectedPath(card));
        (string Path, LinkedIntegrationConflict Conflict)? fallback = null;
        foreach (var entry in CurrentConflicts(card))
        {
            if (!MatchesClaim(entry.Conflict)) continue;
            if (selected is null || entry.Conflict.Id == selected) return entry;
            fallback ??= entry;
        }
        return fallback;
    }

    /// <summary>The resolution of the same conflict that holds the card's saved delivery.</summary>
    internal ContinuationBaseRecord? ResolutionForContinue(TaskInfo card, string branch, ContinuationBaseRecord pin)
    {
        try
        {
            var conflict = ForClaim(card, branch, pin)?.Conflict;
            return conflict is { Publication: null, Candidate: null, SupersededBy: null,
                    Resolution: { CommitSha.Length: > 0, Ref.Length: > 0, AttemptId.Length: > 0 } resolution }
                && (conflict.OriginalCardId == card.Id || conflict.RepairCardId == card.Id)
                && conflict.Owner?.CardId == card.Id
                && !MatchesResolution(pin, resolution) ? resolution : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Linked integration resolution read for continue");
            return null;
        }
    }

    internal RunLeaseResponse Acquire(TaskInfo card, string branch, Func<RunLeaseResponse> acquire,
        Func<ConflictOwner, bool> previousRetired, Action<RunLeaseInfoDto> release)
    {
        (string Path, LinkedIntegrationConflict Conflict)? entry;
        string? hold = null;
        try
        {
            entry = ForClaim(card, branch);
            if (entry is { } found)
            {
                var conflict = ReconcileOwner(card, found, previousRetired);
                entry = (found.Path, conflict);
                hold = HoldReason(conflict, card);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Linked integration conflict claim read");
            return Refused("The linked integration conflict record could not be read. Retry the claim.");
        }
        if (entry is not { } linked) return acquire();
        if (hold is not null) return Refused(hold);
        var retired = linked.Conflict.Owner is null || previousRetired(linked.Conflict.Owner);
        var acquired = acquire();
        if (!acquired.Granted || acquired.Lease is not { AttemptId: { } attempt } lease)
            return acquired;
        var claimant = new ConflictOwner(card.Id, attempt, lease.FencingToken, lease.AuthorityEpoch);
        try
        {
            string? changedHold = null;
            var updated = Update(linked.Path, linked.Conflict, current =>
            {
                if (current.SupersededBy is not null) return current;
                if (current.Publication is not null)
                {
                    changedHold = HoldReason(current, card);
                    return current;
                }
                if (card.Id == current.RepairCardId && current.Owner != claimant
                    && (current.Owner is null || current.Owner == linked.Conflict.Owner && retired)
                    && ActiveSourceRecovery(card, current) is { } sourceRecovery)
                {
                    changedHold = ActiveSourceRecoveryReason(sourceRecovery);
                    return current;
                }
                var pin = ContinuationBaseStore.Read(card.FolderPath);
                var action = MonolithTransitionAdapter.ClaimIntegrationConflict(current.Owner, claimant,
                    previousAttemptRetired: current.Owner == linked.Conflict.Owner && retired,
                    hasPublication: current.Candidate is not null,
                    usesRecordedResolution: current.Resolution is null || MatchesResolution(pin, current.Resolution));
                return action == ConflictClaimAction.Acquire ? current with { Owner = claimant } : current;
            });
            if (updated.SupersededBy is null && updated.Owner == claimant) return acquired;
            hold = changedHold;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            release(lease);
            return Refused("The linked integration conflict ownership could not be persisted. Retry the claim.");
        }
        release(lease);
        return Refused(hold ?? FencedResolutionHold);
    }

    internal const string FencedResolutionHold = "The linked integration conflict is waiting for its fenced resolution.";

    private static string ShortSha(string sha) => sha[..Math.Min(9, sha.Length)];

    /// <summary>
    /// The decision <see cref="Acquire"/> takes for a new attempt of this card,
    /// read from the stored record. A new attempt never equals the recorded
    /// owner, so only <c>Acquire</c> admits it.
    /// </summary>
    private static bool WaitsForResolution(TaskInfo card, LinkedIntegrationConflict conflict, ContinuationBaseRecord? pin,
        Func<ConflictOwner, bool> previousRetired)
    {
        if (conflict.Owner is not { } owner) return false;
        var action = MonolithTransitionAdapter.ClaimIntegrationConflict(owner,
            new ConflictOwner(card.Id, AttemptId: "", Fence: 0, AuthorityEpoch: 0),
            previousAttemptRetired: previousRetired(owner),
            hasPublication: conflict.Publication is not null || conflict.Candidate is not null,
            usesRecordedResolution: conflict.Resolution is null || MatchesResolution(pin, conflict.Resolution));
        return action != ConflictClaimAction.Acquire;
    }

    private static RunLeaseResponse Refused(string reason) => new("Held", false, null, reason);

    internal (string Path, LinkedIntegrationConflict Conflict)? Owned(
        TaskInfo card, string attemptId, long fence, string branch)
        => Find(card, conflict => conflict.Target == TargetOf(branch)
            && MonolithTransitionAdapter.OwnsIntegrationConflict(conflict.Owner, card.Id, attemptId, fence));

    internal bool RecordVerifiedResolution(TaskInfo card, long fence, string branch,
        ContinuationBaseRecord result, GitService git, string? repo)
    {
        if (Owned(card, result.AttemptId, fence, branch) is not { } linked) return true;
        var conflict = linked.Conflict;
        if (conflict.Resolution is { } previous && !SameSha(previous.CommitSha, result.CommitSha))
            return true; // A later delivery keeps its own review and integration.
        if (repo is null || git.TryIsAncestor(repo, conflict.Delivery.ResultSha, result.CommitSha) != true
            || git.TryIsAncestor(repo, conflict.TargetTip, result.CommitSha) != true)
            return true; // This result cannot stand in for the pinned conflict.
        try
        {
            var updated = Update(linked.Path, conflict, current =>
                current.SupersededBy is null
                && MonolithTransitionAdapter.OwnsIntegrationConflict(current.Owner, card.Id, result.AttemptId, fence)
                && current.Publication is null && current.Candidate is null
                && (current.Resolution is null || SameSha(current.Resolution.CommitSha, result.CommitSha))
                    ? current with { Resolution = result } : current);
            return updated.SupersededBy is null && MatchesResolution(result, updated.Resolution)
                && MonolithTransitionAdapter.OwnsIntegrationConflict(updated.Owner, card.Id, result.AttemptId, fence);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Linked integration resolution persistence");
            return false;
        }
    }

    internal bool HasPublicationLink(TaskInfo card)
        => IsRepair(card) || File.Exists(Path.Combine(card.FolderPath, QuarantineFile))
            || File.Exists(SelectedPath(card));

    internal LinkedIntegrationConflict? ForDelivery(TaskInfo card, string branch)
    {
        if (!HasPublicationLink(card)) return null;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var selected = ForClaim(card, branch)?.Conflict;
        if (subject is null)
        {
            if (selected is not null) return selected;
            return !IsRepair(card) && ContinuationBaseStore.Read(card.FolderPath) is null
                && ReadQuarantine(card.FolderPath) is { } quarantine
                ? Find(card, conflict => conflict.Target == TargetOf(branch) && conflict.Publication is not null
                    && Matches(quarantine.Subject, conflict.Delivery))?.Conflict
                : null;
        }
        if (selected is not null && Matches(subject, selected.Delivery)) return selected;
        return Find(card, conflict => conflict.Target == TargetOf(branch)
            && (Matches(subject, conflict.Delivery) || IsResolution(card, conflict, subject)))?.Conflict;
    }

    internal ConflictPublication? ReadPublication(TaskInfo card, string branch)
    {
        try { return ForDelivery(card, branch)?.Publication; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Linked integration publication projection");
            return null;
        }
    }

    internal LinkedIntegrationConflict? ForRepairResult(TaskInfo card, string branch,
        GitService git, string repo, string? resultSha)
        => IsRepair(card) && ReviewSubjectStore.IsValidResultSha(resultSha)
            ? Find(card, conflict => IsRepairOwner(card, conflict) && conflict.Target == TargetOf(branch)
                && git.TryIsAncestor(repo, conflict.Resolution!.CommitSha, resultSha!) == true)?.Conflict
            : null;

    internal LinkedIntegrationConflict? ForRepairApproval(TaskInfo card, string branch, string approvedSha)
        => IsRepair(card)
            ? Find(card, conflict => IsRepairOwner(card, conflict) && conflict.Target == TargetOf(branch)
                && SameSha((conflict.Publication ?? conflict.Candidate)?.Sha, approvedSha))?.Conflict
            : null;

    private static bool IsRepairOwner(TaskInfo card, LinkedIntegrationConflict conflict)
        => conflict.RepairCardId == card.Id && conflict.EvidenceOwner?.CardId == card.Id
            && conflict.Resolution is not null;

    internal bool IsCurrentOriginalDelivery(TaskInfo original, LinkedIntegrationConflict conflict,
        ConflictPublication publication)
        => original.Id == conflict.OriginalCardId
            && ReadQuarantine(original.FolderPath) is { } quarantine
            && Matches(quarantine.Subject, conflict.Delivery)
            && (ReviewSubjectStore.Read(original.FolderPath) is not { } subject || Matches(subject, conflict.Delivery))
            && (ContinuationBaseStore.Read(original.FolderPath) is not { } pin || Matches(pin, conflict.Delivery))
            && Find(original, current => current.Id == conflict.Id)?.Conflict.Publication == publication;

    internal bool IsResolution(TaskInfo card, LinkedIntegrationConflict conflict)
        => ReviewSubjectStore.Read(card.FolderPath) is { } subject && IsResolution(card, conflict, subject);

    private static bool IsResolution(TaskInfo card, LinkedIntegrationConflict conflict, ReviewSubjectRecord subject)
        => MatchesResolutionSubject(conflict.Resolution, subject)
           && MonolithTransitionAdapter.OwnsIntegrationConflict(conflict.EvidenceOwner, card.Id, subject.RunAttemptId, subject.FencingToken);

    internal bool Approve(TaskInfo card, LinkedIntegrationConflict conflict, ConflictPublication candidate)
        => SavePublication(card, conflict, candidate, confirmed: false);

    internal bool Confirm(TaskInfo card, LinkedIntegrationConflict conflict, ConflictPublication candidate)
        => SavePublication(card, conflict, candidate, confirmed: true);

    private bool SavePublication(TaskInfo card, LinkedIntegrationConflict conflict, ConflictPublication candidate,
        bool confirmed)
    {
        if (Original(card) is not { } original) return false;
        var path = ConflictPath(original.FolderPath, conflict.Id);
        if (Read<LinkedIntegrationConflict>(path) is not { } stored
            || !IsCommitted(original.FolderPath, stored)) return false;
        bool CanSave(LinkedIntegrationConflict current) => current.SupersededBy is null
            && (current.OriginalCardId == card.Id || current.RepairCardId == card.Id)
            && current.EvidenceOwner is not null && current.EvidenceOwner == conflict.EvidenceOwner
            && MatchesResolution(current.Resolution, conflict.Resolution);

        var updated = Update(path, stored, current =>
        {
            if (!CanSave(current) || current.Publication is not null) return current;
            return confirmed
                ? ReleaseOwner(current with { Candidate = candidate, Publication = candidate }, ConflictOwnerReleaseReason.Integrated)
                : current with { Candidate = candidate };
        }, auditRelease: !confirmed);
        var saved = CanSave(updated) && (confirmed ? updated.Publication : updated.Candidate) == candidate;
        if (saved && confirmed && updated.LastRelease is { Audited: false })
        {
            try { Update(path, updated, current => current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                AgentStudio.Shared.SilentCatch.Note(ex, "Published conflict release audit will retry on admission");
            }
        }
        return saved;
    }

    private static LinkedIntegrationConflict Update(string path, LinkedIntegrationConflict seed,
        Func<LinkedIntegrationConflict, LinkedIntegrationConflict> edit, bool auditRelease = true)
    {
        using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var previous = Read<LinkedIntegrationConflict>(path);
        if (auditRelease && previous is not null) previous = AuditRelease(path, previous);
        var current = previous ?? seed;
        var updated = edit(current);
        if (previous != updated) Write(path, updated);
        return auditRelease ? AuditRelease(path, updated) : updated;
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            // Attributes reports absence without hiding access errors or treating a directory as missing.
            if (new FileInfo(path).Attributes == (FileAttributes)(-1)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json)
                ?? throw new JsonException($"Missing conflict ownership record at {path}.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void Write<T>(string path, T value)
    {
        new AtomicJsonFileWriter().ReplaceExisting(path, JsonSerializer.Serialize(value, Json));
        SidecarFileGeneration.MarkFolderChanged(path);
    }
}
