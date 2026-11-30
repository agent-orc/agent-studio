using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Persistence;
using AgentStudio.Runner;

namespace AgentStudio.Pipeline;

internal sealed record QuarantinedIntegrationDelivery(
    int Version, string State, ReviewSubjectRecord Subject, MergeIntoIntegrationResult Result,
    string IntegrationBranch, IReadOnlyList<string> ConflictedFiles, string? RepairCardId,
    string RepairSource, AgentStudio.Shared.CreateTaskRequest? RepairRequest);

internal sealed record ConflictPublication(string Sha, string GateId, string Reason);

internal sealed record LinkedIntegrationConflict(
    string Id, string OriginalCardId, string? RepairCardId, ReviewSubjectRecord Delivery,
    string Target, string TargetTip, IReadOnlyList<string> Paths,
    ConflictOwner? Owner = null, ContinuationBaseRecord? Resolution = null,
    ConflictPublication? Candidate = null, ConflictPublication? Publication = null,
    string? SupersededBy = null);

/// <summary>Shares the original card's quarantine across its explicit repair link.</summary>
public sealed class IntegrationConflictOwnership(TaskScannerService scanner)
{
    internal const string QuarantineFile = "integration-delivery-quarantine.json";
    internal const string RepairSourcePrefix = "integration-conflict-repair:";
    private const string OwnershipPrefix = "integration-conflict-ownership";
    private static string ConflictPath(string folder, string id) => Path.Combine(folder, $"{OwnershipPrefix}-{id}.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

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
            return scanner.FindJob(originalId, card.WatchPath);
        return scanner.ScanAutomationJobsWithArchive(card.WatchPath).FirstOrDefault(original =>
            !IsRepair(original) && ReadQuarantine(original.FolderPath) is { } link
            && link.RepairCardId == card.Id && link.RepairSource == card.CreationSource
            && link.RepairSource == RepairSource(original, link.IntegrationBranch));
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
        foreach (var entry in ReadConflicts(card))
        {
            if (entry.Conflict.SupersededBy is null
                && (entry.Conflict.OriginalCardId == card.Id || entry.Conflict.RepairCardId == card.Id)
                && matches(entry.Conflict))
                return entry;
        }
        return null;
    }

    internal string? QueueHold(TaskInfo card, ReviewSubjectRecord subject, string branch,
        IntegrationConflictReport? report, GitService? git)
    {
        try { return PrepareConflict(card, subject, branch, report, git); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "Integration conflict admission preparation");
            return "The integration conflict could not be prepared. Retry the continuation.";
        }
    }

    private string? PrepareConflict(TaskInfo card, ReviewSubjectRecord subject, string branch,
        IntegrationConflictReport? report, GitService? git)
    {
        var found = Find(card, conflict => conflict.Target == TargetOf(branch)
            && Matches(subject, conflict.Delivery));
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
            if (seed is not null && seed.Id == conflict?.Id)
                conflict = Update(ConflictPath(original.FolderPath, seed.Id), seed, current => current);
            else if (seed is not null)
            {
                // The newer conflict replaces the older one for both linked
                // cards. An unpublished owner keeps ownership so only one
                // resolver runs; its stale resolution cannot publish.
                if (conflict is { Publication: null, Owner: { } owner }) seed = seed with { Owner = owner };
                conflict = Update(ConflictPath(original.FolderPath, seed.Id), seed, current => current);
                if (found is { } previous)
                    Update(previous.Path, previous.Conflict, current => current with { SupersededBy = seed.Id });
            }
        }
        if (conflict is null) return null;
        if (HoldReason(conflict, card) is { } hold) return hold;
        // Remember the exact conflict selected by this queue operation before Ready.
        Write(SelectedPath(card), conflict.Id);
        return null;
    }

    private static string? HoldReason(LinkedIntegrationConflict conflict, TaskInfo card)
        => conflict.Publication is { } published
            ? $"The linked conflict was published at {published.Sha}."
            : conflict.Owner is { } owner && owner.CardId != card.Id
                ? $"The linked integration conflict is owned by card {owner.CardId}."
                : null;

    internal string? ClaimHold(TaskInfo card, string branch)
    {
        try { return ForClaim(card, branch) is { } entry ? HoldReason(entry.Conflict, card) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "Linked integration conflict admission read");
            return "The linked integration conflict record could not be read. Retry the claim.";
        }
    }

    private (string Path, LinkedIntegrationConflict Conflict)? ForClaim(TaskInfo card, string branch)
    {
        var pin = ContinuationBaseStore.Read(card.FolderPath);
        if (pin is not { RetainUntilIntegrated: true }) return null;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        var target = TargetOf(branch);

        bool MatchesClaim(LinkedIntegrationConflict conflict)
            => conflict.Target == target
               && (subject is null || Matches(subject, conflict.Delivery) || IsResolution(card, conflict, subject))
               && (Matches(pin, conflict.Delivery) || conflict.Owner?.CardId == card.Id
                   && MatchesResolution(pin, conflict.Resolution));

        if (Read<string>(SelectedPath(card)) is { } selected
            && Find(card, conflict => conflict.Id == selected && MatchesClaim(conflict)) is { } entry)
            return entry;
        return Find(card, MatchesClaim);
    }

    internal RunLeaseResponse Acquire(TaskInfo card, string branch, Func<RunLeaseResponse> acquire,
        Func<ConflictOwner, bool> previousRetired, Action<RunLeaseInfoDto> release)
    {
        (string Path, LinkedIntegrationConflict Conflict)? entry;
        try { entry = ForClaim(card, branch); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "Linked integration conflict claim read");
            return Refused("The linked integration conflict record could not be read. Retry the claim.");
        }
        if (entry is not { } linked) return acquire();
        if (HoldReason(linked.Conflict, card) is { } hold) return Refused(hold);
        var retired = linked.Conflict.Owner is null || previousRetired(linked.Conflict.Owner);
        var acquired = acquire();
        if (!acquired.Granted || acquired.Lease is not { AttemptId: { } attempt } lease)
            return acquired;
        var claimant = new ConflictOwner(card.Id, attempt, lease.FencingToken, lease.AuthorityEpoch);
        try
        {
            var updated = Update(linked.Path, linked.Conflict, current =>
            {
                var pin = ContinuationBaseStore.Read(card.FolderPath);
                var action = MonolithTransitionAdapter.ClaimIntegrationConflict(current.Owner, claimant,
                    previousAttemptRetired: current.Owner == linked.Conflict.Owner && retired,
                    hasPublication: current.Publication is not null || current.Candidate is not null,
                    usesRecordedResolution: current.Resolution is null || MatchesResolution(pin, current.Resolution));
                return action == ConflictClaimAction.Acquire ? current with { Owner = claimant } : current;
            });
            if (updated.Owner == claimant) return acquired;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            release(lease);
            return Refused("The linked integration conflict ownership could not be persisted. Retry the claim.");
        }
        release(lease);
        return Refused("The linked integration conflict is waiting for its fenced resolution.");
    }

    private static RunLeaseResponse Refused(string reason) => new("Held", false, null, reason);

    internal LinkedIntegrationConflict? Owned(TaskInfo card, string attemptId, long fence, string branch)
        => Find(card, conflict => conflict.Target == TargetOf(branch)
            && MonolithTransitionAdapter.OwnsIntegrationConflict(conflict.Owner, card.Id, attemptId, fence))?.Conflict;

    internal bool RecordVerifiedResolution(TaskInfo card, long fence, string branch,
        ContinuationBaseRecord result, GitService git, string? repo)
    {
        var conflict = Owned(card, result.AttemptId, fence, branch);
        if (conflict is null) return true;
        if (conflict.Resolution is { } previous && !SameSha(previous.CommitSha, result.CommitSha))
            return true; // A later delivery keeps its own review and integration.
        if (repo is null || git.TryIsAncestor(repo, conflict.Delivery.ResultSha, result.CommitSha) != true
            || git.TryIsAncestor(repo, conflict.TargetTip, result.CommitSha) != true)
            return true; // This result cannot stand in for the pinned conflict.
        try
        {
            return RecordResolution(card, fence, branch, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "Linked integration resolution persistence");
            return false;
        }
    }

    internal bool RecordResolution(TaskInfo card, long fence, string branch, ContinuationBaseRecord result)
    {
        var entry = Find(card, conflict => conflict.Target == TargetOf(branch)
            && MonolithTransitionAdapter.OwnsIntegrationConflict(conflict.Owner, card.Id, result.AttemptId, fence));
        if (entry is not { } linked) return false;
        var updated = Update(linked.Path, linked.Conflict, current =>
            MonolithTransitionAdapter.OwnsIntegrationConflict(current.Owner, card.Id, result.AttemptId, fence)
            && current.Publication is null && current.Candidate is null
            && (current.Resolution is null || SameSha(current.Resolution.CommitSha, result.CommitSha))
                ? current with { Resolution = result } : current);
        return MatchesResolution(result, updated.Resolution)
            && MonolithTransitionAdapter.OwnsIntegrationConflict(updated.Owner, card.Id, result.AttemptId, fence);
    }

    internal LinkedIntegrationConflict? ForDelivery(TaskInfo card, string branch)
    {
        if (!IsRepair(card) && !File.Exists(Path.Combine(card.FolderPath, QuarantineFile))
            && !File.Exists(SelectedPath(card))) return null;
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        if (subject is null) return ForClaim(card, branch)?.Conflict;
        var selected = ForClaim(card, branch)?.Conflict;
        if (selected is not null && Matches(subject, selected.Delivery)) return selected;
        return Find(card, conflict => conflict.Target == TargetOf(branch)
            && (Matches(subject, conflict.Delivery) || IsResolution(card, conflict, subject)))?.Conflict;
    }

    internal ConflictPublication? ReadPublication(TaskInfo card, string branch)
    {
        try { return ForDelivery(card, branch)?.Publication; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "Linked integration publication projection");
            return null;
        }
    }

    internal bool IsResolution(TaskInfo card, LinkedIntegrationConflict conflict)
        => ReviewSubjectStore.Read(card.FolderPath) is { } subject && IsResolution(card, conflict, subject);

    private static bool IsResolution(TaskInfo card, LinkedIntegrationConflict conflict, ReviewSubjectRecord subject)
        => conflict.Resolution is { } result && result.AttemptId == subject.RunAttemptId
           && result.Ref == SubjectRef(subject) && SameSha(result.CommitSha, subject.ResultSha)
           && MonolithTransitionAdapter.OwnsIntegrationConflict(conflict.Owner, card.Id, subject.RunAttemptId, subject.FencingToken);

    internal bool Approve(TaskInfo card, LinkedIntegrationConflict conflict, ConflictPublication candidate)
        => SavePublication(card, conflict, candidate, confirmed: false);

    internal bool Confirm(TaskInfo card, LinkedIntegrationConflict conflict, ConflictPublication candidate)
        => SavePublication(card, conflict, candidate, confirmed: true);

    private bool SavePublication(TaskInfo card, LinkedIntegrationConflict conflict, ConflictPublication candidate,
        bool confirmed)
    {
        var entry = Find(card, item => item.Id == conflict.Id);
        if (entry is not { } linked) return false;
        var updated = Update(linked.Path, linked.Conflict, current =>
        {
            if (current.Owner is null || current.Owner != conflict.Owner || !MatchesResolution(current.Resolution, conflict.Resolution)
                || current.Publication is not null) return current;
            return confirmed
                ? current with { Candidate = candidate, Publication = candidate }
                : current with { Candidate = candidate };
        });
        return updated.Owner == conflict.Owner && (confirmed ? updated.Publication : updated.Candidate) == candidate;
    }

    private static LinkedIntegrationConflict Update(string path, LinkedIntegrationConflict seed,
        Func<LinkedIntegrationConflict, LinkedIntegrationConflict> edit)
    {
        using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var previous = Read<LinkedIntegrationConflict>(path);
        var current = previous ?? seed;
        var updated = edit(current);
        if (previous != updated) Write(path, updated);
        return updated;
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json)
                ?? throw new JsonException($"Missing conflict ownership record at {path}.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void Write<T>(string path, T value)
        => new AtomicJsonFileWriter().ReplaceExisting(path, JsonSerializer.Serialize(value, Json));
}
