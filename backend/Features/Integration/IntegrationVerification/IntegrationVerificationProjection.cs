namespace AgentStudio.Integration;

/// <summary>
/// Projects verification evidence onto the current integration branch tip.
/// Historical records and pipeline outcomes cannot verify a different tree.
/// A verified record stays the card's evidence after the tip advances only
/// while the branch still carries the exact tree it names and that tree
/// contained the card's current delivery; a rewritten branch or a newer
/// delivery makes it stale.
/// </summary>
public static class IntegrationVerificationProjection
{
    /// <param name="currentDeliverySha">
    /// The card's current delivery identity (full or abbreviated SHA), used to
    /// keep a verified record on an ancestor tree. Null disables that carry.
    /// </param>
    /// <param name="branchCarries">
    /// Whether the current integration branch history contains a SHA. Null
    /// disables the carry, so only the exact tip can match.
    /// </param>
    public static TaskIntegrationVerification Resolve(
        IntegrationVerificationRecord? record,
        PipelineStepExecution? lastMerge,
        IReadOnlyCollection<TaskIntegrationRecord> integrationRecords,
        string? currentIntegrationSha,
        string currentIntegrationBranch,
        string? currentDeliverySha = null,
        Func<string, bool>? branchCarries = null,
        Func<string, string?>? netChangeSource = null)
    {
        if (string.IsNullOrWhiteSpace(currentIntegrationSha))
            return Unverified(null, "The current integration tree SHA is unavailable; gate evidence cannot be matched.");

        // A later verified integration record can settle a tree previously
        // recorded as unverified. Check it before the task-folder snapshot.
        var exactRecord = integrationRecords.FirstOrDefault(item =>
                string.Equals(item.Classification, IntegrationRecordClasses.IntegratedVerified, StringComparison.Ordinal)
                && string.Equals(item.IntegrationSha, currentIntegrationSha, StringComparison.OrdinalIgnoreCase)
                && SameBranch(item.IntegrationBranch, currentIntegrationBranch)
                && (item.SourceSha is null || !string.IsNullOrWhiteSpace(currentDeliverySha)
                    && item.SourceSha.StartsWith(currentDeliverySha.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (exactRecord is not null)
            return new TaskIntegrationVerification
            {
                State = IntegrationVerificationStates.Verified,
                Sha = currentIntegrationSha,
                Evidence = IntegrationVerificationEvidence.IntegrationRecord,
                Reason = RecordReason(exactRecord),
            };

        var carriedRecord = integrationRecords.FirstOrDefault(item =>
            string.Equals(item.Classification, IntegrationRecordClasses.IntegratedVerified, StringComparison.Ordinal)
            && SameBranch(item.IntegrationBranch, currentIntegrationBranch)
            && ReviewSubjectStore.IsValidResultSha(item.IntegrationSha)
            && branchCarries?.Invoke(item.IntegrationSha!) == true
            && !string.IsNullOrWhiteSpace(currentDeliverySha)
            && ReviewSubjectStore.IsValidResultSha(item.SourceSha)
            && item.SourceSha!.StartsWith(currentDeliverySha!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (carriedRecord is not null)
            return new TaskIntegrationVerification
            {
                State = IntegrationVerificationStates.Verified,
                Sha = carriedRecord.IntegrationSha,
                Evidence = IntegrationVerificationEvidence.IntegrationRecord,
                Reason = RecordReason(carriedRecord)
                    + $" The published branch still carries that tree at {currentIntegrationSha}.",
            };

        // A batch gate names the commits it replayed instead of one tree. The
        // mapping record ties this delivery to one of them, so the verdict holds
        // while the branch carries that commit.
        var batchMapping = integrationRecords.FirstOrDefault(item =>
            string.Equals(item.Classification, IntegrationRecordClasses.CuratedMapping, StringComparison.Ordinal)
            && SameBranch(item.IntegrationBranch, currentIntegrationBranch)
            && ReviewSubjectStore.IsValidResultSha(item.IntegrationSha)
            && branchCarries?.Invoke(item.IntegrationSha!) == true
            && !string.IsNullOrWhiteSpace(currentDeliverySha)
            && ReviewSubjectStore.IsValidResultSha(item.SourceSha)
            && item.SourceSha!.StartsWith(currentDeliverySha!.Trim(), StringComparison.OrdinalIgnoreCase));
        var batchRecord = batchMapping is null
            ? null
            : integrationRecords.FirstOrDefault(item =>
                string.Equals(item.Classification, IntegrationRecordClasses.IntegratedVerified, StringComparison.Ordinal)
                && SameBranch(item.IntegrationBranch, currentIntegrationBranch)
                && string.IsNullOrWhiteSpace(item.IntegrationSha)
                && item.CommitShas.Contains(batchMapping.IntegrationSha!, StringComparer.OrdinalIgnoreCase));
        if (batchRecord is not null)
            return new TaskIntegrationVerification
            {
                State = IntegrationVerificationStates.Verified,
                Sha = batchMapping!.IntegrationSha,
                Evidence = IntegrationVerificationEvidence.IntegrationRecord,
                Reason = $"{batchRecord.Evidence} The published branch carries that commit at {currentIntegrationSha}.",
            };

        if (record is not null
            && string.Equals(record.Sha, currentIntegrationSha, StringComparison.OrdinalIgnoreCase)
            && SameBranch(record.IntegrationBranch, currentIntegrationBranch)
            && (record.State != IntegrationVerificationStates.Verified || HasPassingGate(record)))
        {
            return record.ToProjection();
        }

        // The tip advanced past a verified tree. That tree's verdict is still
        // exact for it, and later commits belong to other cards; re-gating
        // here would run a gate per completed card on every tip change and
        // let an unrelated red tip reopen them.
        if (record is not null
            && CarriesVerifiedDelivery(record, currentIntegrationBranch, currentDeliverySha, branchCarries, netChangeSource))
        {
            return record.ToProjection() with
            {
                Reason = $"{record.Reason} {currentIntegrationBranch} still carries that tree at "
                         + $"{currentIntegrationSha}, and the verdict covers the current delivery {currentDeliverySha!.Trim()}.",
            };
        }

        if (record is not null)
            return Unverified(currentIntegrationSha,
                $"The current integration tree {currentIntegrationSha} on {currentIntegrationBranch} differs from "
                + $"the recorded verification tree {record.Sha ?? "unknown"} on "
                + $"{record.IntegrationBranch}; the current branch has no matching gate evidence.");

        var outcome = lastMerge?.Verdict;
        return Unverified(currentIntegrationSha,
            string.IsNullOrWhiteSpace(outcome)
                ? $"The delivery is contained in {currentIntegrationSha}, but no gate evidence names that tree."
                : $"The delivery is contained in {currentIntegrationSha}, but the last merge outcome "
                  + $"'{outcome}' has no gate evidence for that exact tree.");
    }

    /// <summary>
    /// AGT-3436: the newest passed gate another card recorded on a published
    /// tree that the branch still carries and that contains this card's
    /// delivery. Containment alone never verifies (AGT-3002): a red gate, a
    /// tree the branch no longer carries, or a tree without the delivery is no
    /// evidence. Null when nothing qualifies.
    /// </summary>
    /// <param name="branchCarries">Whether the current branch history contains a SHA.</param>
    /// <param name="treeContainsDelivery">Whether a tree contains every commit of the card's delivery.</param>
    public static PublishedGateEvidence? FindPublishedGate(
        IEnumerable<PublishedGateEvidence> records,
        string currentIntegrationBranch,
        Func<string, bool> branchCarries,
        Func<string, bool> treeContainsDelivery)
        => records
            .Where(record => record.Passed
                             && SameBranch(record.IntegrationBranch, currentIntegrationBranch)
                             && string.Equals(record.TreeSha, record.PublishedSha, StringComparison.OrdinalIgnoreCase)
                             && ReviewSubjectStore.IsValidResultSha(record.TreeSha))
            .OrderByDescending(record => record.RecordedAtUtc)
            .FirstOrDefault(record => branchCarries(record.TreeSha) && treeContainsDelivery(record.TreeSha));

    /// <summary>A published batch base verdict proves a contained delivery on its exact tree.</summary>
    public static BatchGateBaseVerdict? FindPublishedBatchBaseVerdict(
        IEnumerable<BatchGateBaseVerdict> verdicts,
        Func<string, bool> branchCarries,
        Func<string, bool> treeContainsDelivery)
        => verdicts
            .Where(verdict => verdict.Source == BatchGateBaseCheckSources.PublishedBatch
                && verdict.Outcome == "pass" && !verdict.Provisional
                && ReviewSubjectStore.IsValidResultSha(verdict.VerifiedSha)
                && string.Equals(verdict.BaseSha, verdict.VerifiedSha, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(verdict => verdict.RecordedAtUtc)
            .FirstOrDefault(verdict => branchCarries(verdict.VerifiedSha!)
                && treeContainsDelivery(verdict.VerifiedSha!));

    public static TaskIntegrationVerification FromPublishedBatchBaseVerdict(
        BatchGateBaseVerdict verdict, string branch, string? tip) => new()
    {
        State = IntegrationVerificationStates.Verified,
        Sha = verdict.VerifiedSha,
        Evidence = IntegrationVerificationEvidence.PublishedGate,
        GateVerdict = nameof(BuildTestGateVerdict.Ok),
        Reason = $"{verdict.Reason}; published batch gate passed on {branch} tree {verdict.VerifiedSha}. "
            + $"The published branch still carries that tree at {tip}.",
    };

    /// <summary>The card's verdict when it relies on <paramref name="gate"/>.</summary>
    public static TaskIntegrationVerification FromPublishedGate(
        PublishedGateEvidence gate, string currentIntegrationBranch, string? currentIntegrationSha) => new()
    {
        State = IntegrationVerificationStates.Verified,
        Sha = gate.TreeSha,
        Evidence = IntegrationVerificationEvidence.PublishedGate,
        GateVerdict = gate.GateVerdict,
        Reason = $"{gate.Describe()} The published branch {currentIntegrationBranch} still carries that tree"
                 + (string.IsNullOrWhiteSpace(currentIntegrationSha) ? "." : $" at {currentIntegrationSha}."),
    };

    /// <summary>Only a verified record naming the exact integration SHA and branch proves this tree.</summary>
    public static bool NamesVerifiedTree(IEnumerable<TaskIntegrationRecord> records, string sha, string branch)
        => records.Any(record => string.Equals(
                                    record.Classification,
                                    IntegrationRecordClasses.IntegratedVerified,
                                    StringComparison.Ordinal)
                                 && string.Equals(record.IntegrationSha, sha, StringComparison.OrdinalIgnoreCase)
                                 && SameBranch(record.IntegrationBranch, branch));

    private static string RecordReason(TaskIntegrationRecord record)
        => record.Id.StartsWith("operator-candidate-", StringComparison.Ordinal)
            ? $"Verified by operator candidate {record.IntegrationSha}: {record.SuiteSummary} "
              + $"on {record.VerificationHost} from {record.VerificationStartedAtUtc:O} "
              + $"to {record.VerificationEndedAtUtc:O}. Log SHA-256 {record.LogHash}."
            : "An integrated-verified integration record names this exact tree.";

    /// <summary>
    /// A verified record on a tree the branch still carries, written while
    /// that tree contained the card's current delivery.
    /// </summary>
    public static bool CarriesVerifiedDelivery(
        IntegrationVerificationRecord record,
        string currentIntegrationBranch,
        string? currentDeliverySha,
        Func<string, bool>? branchCarries,
        Func<string, string?>? netChangeSource = null)
    {
        if (branchCarries is null
            || !string.Equals(record.State, IntegrationVerificationStates.Verified, StringComparison.Ordinal)
            || !HasPassingGate(record)
            || !SameBranch(record.IntegrationBranch, currentIntegrationBranch)
            || !ReviewSubjectStore.IsValidResultSha(record.Sha))
        {
            return false;
        }

        var delivery = currentDeliverySha?.Trim();
        if (string.IsNullOrEmpty(delivery) || delivery.Length < 7 || !delivery.All(Uri.IsHexDigit)) return false;
        if (!branchCarries(record.Sha!)) return false;
        return record.DeliveryShas.Any(sha => ReviewSubjectStore.IsValidResultSha(sha)
                                              && sha.StartsWith(delivery, StringComparison.OrdinalIgnoreCase))
               || netChangeSource is not null
                  && netChangeSource(record.Sha!) is { } source
                  && ReviewSubjectStore.IsValidResultSha(source)
                  && source.StartsWith(delivery, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasPassingGate(IntegrationVerificationRecord record)
    {
        if (record.GateFailed) return false;
        if (record.Evidence is not (IntegrationVerificationEvidence.MergeGate
            or IntegrationVerificationEvidence.GateRun
            or IntegrationVerificationEvidence.GateReceipt)) return true;
        return string.Equals(record.GateVerdict, nameof(BuildTestGateVerdict.Ok), StringComparison.Ordinal)
            || record.Evidence == IntegrationVerificationEvidence.GateRun
                && string.Equals(record.GateVerdict, nameof(BuildTestGateVerdict.NotApplicable), StringComparison.Ordinal);
    }

    /// <summary>Local and remote ref spellings of one branch carry the same gate scope.</summary>
    public static bool SameBranch(string? recordedBranch, string? currentBranch)
        => !string.IsNullOrWhiteSpace(recordedBranch)
           && !string.IsNullOrWhiteSpace(currentBranch)
           && string.Equals(
               AgentStudio.Tasks.TaskIntegrationBranch.Name(recordedBranch, fallback: string.Empty),
               AgentStudio.Tasks.TaskIntegrationBranch.Name(currentBranch, fallback: string.Empty),
               StringComparison.OrdinalIgnoreCase);

    private static TaskIntegrationVerification Unverified(string? sha, string reason) => new()
    {
        State = IntegrationVerificationStates.Unverified,
        Sha = sha,
        Evidence = IntegrationVerificationEvidence.None,
        Reason = reason,
    };
}
