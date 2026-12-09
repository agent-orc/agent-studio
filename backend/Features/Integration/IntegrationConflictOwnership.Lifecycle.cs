using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentStudio.Integration;

public sealed partial class IntegrationConflictOwnership
{
    private static readonly TimelineLog ConflictTimeline = new(NullLogger<TimelineLog>.Instance);

    private TaskInfo? ActiveSourceRecovery(TaskInfo card, LinkedIntegrationConflict conflict)
    {
        if (conflict.RepairCardId is null) return null;
        var source = _scanner.FindJobInPublication(conflict.OriginalCardId, card.WatchPath);
        return source is not null && IntegrationConflictRecovery.HasActiveConflictRound(source, ConflictTimeline)
            ? source : null;
    }

    internal static string ActiveSourceRecoveryReason(TaskInfo source)
        => $"Source card {source.Key ?? source.Id} has its own integration recovery round queued or running.";

    private LinkedIntegrationConflict ReconcileOwner(TaskInfo card,
        (string Path, LinkedIntegrationConflict Conflict) entry, Func<ConflictOwner, bool>? previousRetired)
    {
        var conflict = entry.Conflict;
        if (conflict.Owner is not { } owner)
            return conflict.LastRelease is { Audited: false } ? Update(entry.Path, conflict, current => current) : conflict;

        var ownerCard = _scanner.FindJobInPublication(owner.CardId, card.WatchPath)
            ?? _scanner.ScanArchivedJobs().FirstOrDefault(candidate => candidate.Id == owner.CardId
                && WatchPathComparison.PathsEqual(candidate.WatchPath, card.WatchPath));
        var reason = OwnerDisposition(conflict, owner, ownerCard,
            retiredAttempt: previousRetired?.Invoke(owner) == true,
            sourceRecovery: () => ActiveSourceRecovery(card, conflict) is not null);
        return reason is { } release
            ? Update(entry.Path, conflict, current => current.SupersededBy is null && current.Owner == owner
                ? ReleaseOwner(current, release) : current)
            : conflict;
    }

    private static ConflictOwnerReleaseReason? OwnerDisposition(LinkedIntegrationConflict conflict,
        ConflictOwner owner, TaskInfo? card, bool retiredAttempt = false, Func<bool>? sourceRecovery = null)
    {
        if (MonolithTransitionAdapter.ReleaseIntegrationConflictOwner(card?.State, integrated: conflict.Publication is not null,
                retiredAttempt: retiredAttempt) is { } terminal)
            return terminal;

        var subject = card is null ? null : ReviewSubjectStore.Read(card.FolderPath);
        var deliverySuperseded = subject is not null && subject.RunAttemptId != owner.AttemptId
            && !Matches(subject, conflict.Delivery) && !MatchesResolutionSubject(conflict.Resolution, subject)
            || card?.Commits.Any(commit => TaskCommitSupersession.IsReplaced(commit)
                && commit.RunAttemptId == owner.AttemptId) == true;
        var sha = subject is not null && !deliverySuperseded ? subject.ResultSha : conflict.Resolution?.CommitSha;
        var hasDeliverySha = ReviewSubjectStore.IsValidResultSha(sha);
        var verification = card is null || !hasDeliverySha ? null : IntegrationVerificationStore.Read(card.FolderPath);
        var verified = verification is { State: IntegrationVerificationStates.Verified }
            && IntegrationVerificationProjection.HasPassingGate(verification)
            && IntegrationVerificationProjection.SameBranch(verification.IntegrationBranch, conflict.Target)
            && (SameSha(verification.Sha, sha) || verification.DeliveryShas.Contains(sha!, StringComparer.OrdinalIgnoreCase));
        var records = hasDeliverySha ? card?.IntegrationRecords.Where(record =>
            ReviewSubjectStore.IsValidResultSha(record.IntegrationSha)
            && SameSha(record.SourceSha, sha)
            && IntegrationVerificationProjection.SameBranch(record.IntegrationBranch, conflict.Target)).ToArray() : null;
        var accepted = records?.Any(record => record.Classification == IntegrationRecordClasses.IntegratedVerified
            && record.AcceptedAtUtc is not null) == true;
        var integrated = verified || records?.Any(record => record.Classification == IntegrationRecordClasses.IntegratedVerified
            || record.Classification == IntegrationRecordClasses.CuratedMapping
                && record.Id.StartsWith("batch-map:", StringComparison.Ordinal)) == true;
        var repairOwner = owner.CardId == conflict.RepairCardId;
        return MonolithTransitionAdapter.ReleaseIntegrationConflictOwner(card?.State, integrated, accepted, deliverySuperseded,
            retiredAttempt && repairOwner && sourceRecovery?.Invoke() == true, retiredAttempt, repairOwner);
    }

    private static bool MatchesResolutionSubject(ContinuationBaseRecord? resolution, ReviewSubjectRecord subject)
        => resolution is not null && subject.RunAttemptId == resolution.AttemptId
            && SameSha(subject.ResultSha, resolution.CommitSha) && SubjectRef(subject) == resolution.Ref;

    private static LinkedIntegrationConflict ReleaseOwner(LinkedIntegrationConflict conflict, ConflictOwnerReleaseReason reason)
        => conflict.Owner is not { } owner ? conflict : conflict with
        {
            Owner = null,
            Resolution = conflict.Publication is null ? null : conflict.Resolution,
            Candidate = conflict.Publication is null ? null : conflict.Candidate,
            LastRelease = new(owner, ReleaseCode(reason), DateTime.UtcNow, conflict.Resolution),
        };

    private static string ReleaseCode(ConflictOwnerReleaseReason reason) => reason switch
    {
        ConflictOwnerReleaseReason.Completed => "completed",
        ConflictOwnerReleaseReason.Archived => "archived",
        ConflictOwnerReleaseReason.Integrated => "integrated",
        ConflictOwnerReleaseReason.Accepted => "accepted",
        ConflictOwnerReleaseReason.DeliverySuperseded => "delivery-superseded",
        ConflictOwnerReleaseReason.SourceRecoveryActive => "source-recovery-active",
        ConflictOwnerReleaseReason.OwnerMissing => "owner-missing",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    // The conflict file commits the release first. Its pending receipt survives an
    // interrupted append, and the same conflict lock serializes replay and claims.
    private static LinkedIntegrationConflict AuditRelease(string path, LinkedIntegrationConflict conflict)
    {
        if (conflict.LastRelease is not { Audited: false } release) return conflict;
        var owner = release.Owner;
        var receiptId = $"{conflict.Id}:{owner.AttemptId}:{owner.Fence}:{owner.AuthorityEpoch}";
        var folder = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(folder) || !ConflictTimeline.Append(folder, new TimelineEvent
            {
                Ts = release.AtUtc,
                Kind = TimelineEventKinds.IntegrationConflictOwnerReleased,
                Actor = TimelineActors.System,
                Summary = $"Released linked integration conflict ownership held by card {owner.CardId}.",
                RunId = owner.AttemptId,
                Details = new()
                {
                    ["releaseId"] = receiptId,
                    ["conflictId"] = conflict.Id,
                    ["ownerCardId"] = owner.CardId,
                    ["reason"] = release.Reason,
                },
            }, row => row.Kind == TimelineEventKinds.IntegrationConflictOwnerReleased
                && row.Details?.GetValueOrDefault("releaseId") == receiptId))
            throw new IOException("The integration conflict ownership release could not be audited.");
        var audited = conflict with { LastRelease = release with { Audited = true } };
        Write(path, audited);
        return audited;
    }

    internal void ReleaseSettledOwner(TaskInfo card)
    {
        if (!IsRepair(card) && !File.Exists(SelectedPath(card))
            && !File.Exists(Path.Combine(card.FolderPath, QuarantineFile))) return;
        try
        {
            foreach (var entry in CurrentConflicts(card).DistinctBy(entry => entry.Path))
            {
                if (entry.Conflict.Owner is { } owner && owner.CardId == card.Id
                    && OwnerDisposition(entry.Conflict, owner, card) is { } release)
                    Update(entry.Path, entry.Conflict, current => current.SupersededBy is null && current.Owner == owner
                        ? ReleaseOwner(current, release) : current);
                else if (entry.Conflict.LastRelease is { Audited: false })
                    Update(entry.Path, entry.Conflict, current => current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "Integration conflict owner settlement");
        }
    }
}
