namespace AgentStudio.Watcher;

/// <summary>Result of folding one sweep's observations into the durable case store.</summary>
public sealed record WatcherIngestResult(
    IReadOnlyList<WatcherCase> UpdatedCases,
    IReadOnlyList<WatcherCase> ReadyForProposal,
    IReadOnlyList<WatcherCase> Reopened);

/// <summary>
/// Pure, restart-safe correlation engine: folds normalized signal
/// observations into durable <see cref="WatcherCase"/> records, deduplicated
/// by fingerprint (§2 case contract). Deterministic and model-free - no
/// detector, no analysis, no proposal drafting happens here. Testable the
/// same way as <c>AcceptanceRailHostedService.RunOnceAsync</c>.
/// </summary>
public sealed class WatcherCaseEngine
{
    private readonly WatcherCaseStore _store;
    private readonly WatcherSuppressionStore _suppressions;

    public WatcherCaseEngine(WatcherCaseStore store, WatcherSuppressionStore suppressions)
    {
        _store = store;
        _suppressions = suppressions;
    }

    public WatcherIngestResult Ingest(
        string workspaceRoot,
        IReadOnlyList<WatcherSignalObservation> observations,
        string sweepId,
        WatcherOptions options,
        DateTime nowUtc)
    {
        var updated = new List<WatcherCase>();
        var readyForProposal = new Dictionary<string, WatcherCase>(StringComparer.Ordinal);
        var reopened = new List<WatcherCase>();

        foreach (var obs in observations)
        {
            var fingerprint = WatcherFingerprint.Compute(obs);
            var existing = _store.Find(workspaceRoot, fingerprint);
            var isNewSweep = existing == null || !string.Equals(existing.LastSweepId, sweepId, StringComparison.Ordinal);

            var suppressed = _suppressions.IsSuppressed(workspaceRoot, fingerprint, nowUtc);
            // A closed case comes back as a new episode: an operational case
            // whenever its stall returns, any other case once the Watcher saw
            // its fingerprint go quiet (ClearedReason). A case an operator
            // resolved while the signal still shows stays resolved until then.
            // A case an operator rejected (Suppressed) reopens as soon as the
            // suppression window has lapsed and the fingerprint is still being
            // observed here, with no further precondition: the rejection itself
            // was the clearing event, and a fresh observation after expiry is
            // by definition a recurrence.
            var reopens = !suppressed && existing is not null
                && (existing.State == WatcherCaseStates.Suppressed
                    || (existing.State == WatcherCaseStates.Resolved
                        && (obs.Subject is not null || existing.ClearedReason is not null)));
            var sweepCount = existing == null || reopens ? 1 : (isNewSweep ? existing.SweepCount + 1 : existing.SweepCount);
            var state = existing?.State ?? WatcherCaseStates.Open;
            if (suppressed) state = WatcherCaseStates.Suppressed;
            else if (state == WatcherCaseStates.Suppressed || reopens)
                state = WatcherCaseStates.Open;
            // The episode start holds for the life of the case: probes report
            // a moving value (last heartbeat, oldest point of a capped
            // telemetry window), and the intervention guards key on it.
            var continuesEpisode = existing is { State: WatcherCaseStates.Open or WatcherCaseStates.DecisionRequired };
            var sinceUtc = continuesEpisode && existing!.SinceUtc is { } episodeStart
                && (obs.SinceUtc is not { } reported || episodeStart < reported)
                    ? episodeStart : obs.SinceUtc;

            // Merge observations within this sweep only. Earlier sweeps can name
            // cards that have since left the affected group.
            var mergedCards = existing is not null && !isNewSweep && obs.Subject is null
                ? existing.AffectedCards.Union(obs.AffectedCards, StringComparer.OrdinalIgnoreCase).ToList()
                : obs.AffectedCards.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var updatedCase = new WatcherCase
            {
                Id = existing?.Id ?? _store.AllocateCaseId(workspaceRoot),
                Fingerprint = fingerprint,
                DetectorClass = obs.DetectorClass,
                Project = obs.Project,
                AffectedCards = mergedCards,
                FirstSeenUtc = existing?.FirstSeenUtc ?? obs.ObservedAtUtc,
                LastSeenUtc = obs.ObservedAtUtc,
                OccurrenceCount = (existing?.OccurrenceCount ?? 0) + 1,
                SweepCount = sweepCount,
                LastSweepId = sweepId,
                State = state,
                LastSummary = obs.Summary,
                LastDetails = obs.Details,
                SourcePaths = obs.SourcePaths,
                EvidenceDigest = existing?.EvidenceDigest,
                // A reopened case may be proposed again; ProposalJobId keeps
                // the earlier card so the draft comments on it while it is open.
                ProposalId = reopens ? null : existing?.ProposalId,
                ProposalJobId = existing?.ProposalJobId,
                IsCommentOnly = existing?.IsCommentOnly ?? false,
                GaveUpReason = existing?.GaveUpReason,
                ClearedReason = state == WatcherCaseStates.Resolved ? existing?.ClearedReason : null,
                Subject = obs.Subject,
                Severity = obs.Severity,
                SinceUtc = sinceUtc,
                BlockedCount = obs.BlockedCount,
                SuggestedAction = obs.SuggestedAction,
            };
            _store.Save(workspaceRoot, updatedCase);
            updated.Add(updatedCase);
            if (reopens) reopened.Add(updatedCase);

            var alreadyHasProposal = updatedCase.ProposalId != null;
            if (!obs.RepairOwned && !obs.WaitingForHumanDecision && !suppressed && !alreadyHasProposal
                && updatedCase.SweepCount >= options.PersistenceSweepsBeforeProposal)
                readyForProposal[fingerprint] = updatedCase;
            else
                readyForProposal.Remove(fingerprint);
        }

        return new WatcherIngestResult(updated, readyForProposal.Values.ToList(), reopened);
    }

    public IReadOnlyList<WatcherCase> ResolveClearedOperationalCases(
        string workspaceRoot, IReadOnlyList<WatcherSignalObservation> current, DateTime nowUtc)
    {
        var active = current.Where(x => x.FingerprintKey.StartsWith("operational:", StringComparison.Ordinal))
            .Select(WatcherFingerprint.Compute).ToHashSet(StringComparer.Ordinal);
        var cleared = _store.All(workspaceRoot)
            .Where(x => x.Subject is not null
                && x.State is WatcherCaseStates.Open or WatcherCaseStates.DecisionRequired
                && !active.Contains(x.Fingerprint))
            .Select(x => x with { State = WatcherCaseStates.Resolved, LastSeenUtc = nowUtc })
            .ToList();
        foreach (var item in cleared) _store.Save(workspaceRoot, item);
        return cleared;
    }

    /// <summary>
    /// Closes the non-operational cases (no <see cref="WatcherCase.Subject"/>)
    /// that the sweep no longer reports. An open or decision-required case
    /// becomes resolved; a case an operator resolved while its signal still
    /// showed is marked quiet. Both carry <see cref="WatcherCase.ClearedReason"/>,
    /// so a recurrence reopens them. Call only after every detector probe ran
    /// successfully in this sweep; a failed probe proves nothing about its cases.
    /// Returns the cases this call moved to resolved.
    /// </summary>
    public IReadOnlyList<WatcherCase> ResolveClearedCases(
        string workspaceRoot, IReadOnlyList<WatcherSignalObservation> current, DateTime nowUtc)
    {
        var active = current.Select(WatcherFingerprint.Compute).ToHashSet(StringComparer.Ordinal);
        var resolved = new List<WatcherCase>();
        foreach (var item in _store.All(workspaceRoot).Where(x => x.Subject is null && !active.Contains(x.Fingerprint)))
        {
            if (item.State is WatcherCaseStates.Open or WatcherCaseStates.DecisionRequired)
            {
                var closed = item with { State = WatcherCaseStates.Resolved, LastSeenUtc = nowUtc, ClearedReason = NoLongerReported };
                _store.Save(workspaceRoot, closed);
                resolved.Add(closed);
            }
            else if (item.State == WatcherCaseStates.Resolved && item.ClearedReason is null)
                _store.Save(workspaceRoot, item with { ClearedReason = NoLongerReported });
        }
        return resolved;
    }

    public const string NoLongerReported = "The detector no longer reports this finding.";

    /// <summary>
    /// Closes open lane-vs-integration contradiction cases the detector no
    /// longer reports. Call only after that detector ran successfully.
    /// </summary>
    public IReadOnlyList<WatcherCase> ResolveClearedContradictionCases(
        string workspaceRoot, IReadOnlyList<WatcherSignalObservation> current, DateTime nowUtc)
    {
        var active = current.Where(x => x.DetectorClass == WatcherDetectorClasses.Contradiction)
            .Select(WatcherFingerprint.Compute).ToHashSet(StringComparer.Ordinal);
        var cleared = _store.All(workspaceRoot)
            .Where(x => x.DetectorClass == WatcherDetectorClasses.Contradiction
                && x.Subject is null
                && x.State is WatcherCaseStates.Open or WatcherCaseStates.DecisionRequired
                && !active.Contains(x.Fingerprint))
            .Select(x => x with
            {
                State = WatcherCaseStates.Resolved,
                LastSeenUtc = nowUtc,
                ClearedReason = "The contradiction detector no longer reports this finding.",
            })
            .ToList();
        foreach (var item in cleared) _store.Save(workspaceRoot, item);
        return cleared;
    }
}
