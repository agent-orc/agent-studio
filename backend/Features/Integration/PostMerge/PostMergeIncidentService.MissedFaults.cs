using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5584: stores with each regression incident why the tests of the causing card did not find
/// the fault. The gate maintenance calls it as well, which gives stored incidents their reason
/// after the first start.
/// </summary>
public sealed partial class PostMergeIncidentService
{
    /// <summary>Stored incidents older than this get no reason.</summary>
    internal static readonly TimeSpan MissedFaultLookback = TimeSpan.FromDays(60);

    /// <summary>
    /// Computes the reason of every regression incident that has none, or whose attribution changed.
    /// Any other incident stays untouched, so a repeated call writes nothing. A failed read is
    /// logged and tried again by the next call; it never fails the receipt or the gate maintenance.
    /// </summary>
    internal void RecordMissedFaults(ProjectRecord project)
    {
        lock (_gate)
        {
            StoreOrRetry(project, () =>
            {
                var state = _store.Read(project.Id);
                var since = _clock.GetUtcNow() - MissedFaultLookback;
                var open = (state.Incidents ?? []).Where(incident => incident.TestId is not null
                    && incident.FirstRedAtUtc >= since && !MissedFaultIsCurrent(incident)
                    && !IsEnvironmentFault(state, incident)).ToArray();
                if (open.Length == 0) return;
                var journal = _quarantines.Read(project.Id).IncidentLog;
                // One card whose files cannot be read keeps no other incident from its reason.
                foreach (var incident in open)
                    if (Regression(state, journal, incident) is { } regression)
                        StoreOrRetry(project, () => RecordMissedFault(project, state, incident, regression));
            });
        }
    }

    private void StoreOrRetry(ProjectRecord project, Action store, string what = "A missed-fault reason")
    {
        try { store(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(exception, "{What} of {Project} could not be stored; the next call tries again",
                what, project.Id);
        }
    }

    /// <summary>An environment fault has no reason: an owner lifted it, or its first run had no test envelope.</summary>
    internal static bool IsEnvironmentFault(PostMergeProjectState state, PostMergeIncident incident)
        => state.StopLifts.Any(lift => lift.LiftedAtUtc == incident.ResolvedAtUtc
                && lift.ResolvedIncidents.Contains(incident.Fingerprint))
            || FirstRun(state, incident)?.HasMissingEnvelopeEvidence() == true;

    private static bool MissedFaultIsCurrent(PostMergeIncident incident)
        => incident.MissedFault is { } stored && stored.AttributedMerge == incident.AttributedMerge
            && stored.CardKey == incident.OriginalTaskId;

    private static PostMergeRunRecord? FirstRun(PostMergeProjectState state, PostMergeIncident incident)
        => state.Runs.FirstOrDefault(run => run.FinishedAtUtc == incident.FirstRedAtUtc
            && run.TestVerdicts?.Any(test => test.Test == incident.TestId) == true);

    /// <summary>
    /// The first journal row that classified this incident as a regression. A later incident of the
    /// same test can have the same fingerprint, so its rows are not evidence for this one.
    /// </summary>
    private static PostMergeIncidentLogEntry? Regression(PostMergeProjectState state,
        IReadOnlyList<PostMergeIncidentLogEntry> journal, PostMergeIncident incident)
    {
        var same = (state.Incidents ?? []).Where(item => item.TestId == incident.TestId
            && item.Fingerprint == incident.Fingerprint).ToArray();
        var from = same.Where(item => item.FirstRedAtUtc < incident.FirstRedAtUtc).Max(item => item.ResolvedAtUtc);
        var until = same.Where(item => item.FirstRedAtUtc > incident.FirstRedAtUtc)
            .Min(item => (DateTimeOffset?)item.FirstRedAtUtc);
        return journal.FirstOrDefault(log => log.Class == nameof(RedTestClassification.Regression)
            && log.Test == incident.TestId && log.IncidentFingerprint == incident.Fingerprint
            && (from is null || log.AtUtc > from) && (until is null || log.AtUtc < until));
    }

    private void RecordMissedFault(ProjectRecord project, PostMergeProjectState state, PostMergeIncident incident,
        PostMergeIncidentLogEntry regression)
    {
        var first = FirstRun(state, incident);
        var evidence = first ?? state.Runs.FirstOrDefault(run => run.Id == regression.RunId);
        var verdict = evidence?.TestVerdicts?.FirstOrDefault(test => test.Test == incident.TestId);
        var repository = Repository(project);
        MissedFaultReview? review = null;
        if (incident.AttributedMerge is not null && incident.OriginalTaskId is { } key
            && _scanner.FindJob(key, project.StorageLocation) is { } card)
            review = MissedFaultReviewReader.LastBefore(card, _attempts, incident.FirstRedAtUtc);
        var command = SuiteCommand(evidence, incident.SuiteId);
        var tip = evidence?.TipSha ?? regression.Sha;
        var (file, categories) = review?.Audit is null ? (verdict?.TestFile, null)
            : MissedFaultSource.Find(_git, repository, tip, incident.TestId!, command, verdict?.TestFile);
        var test = new MissedFaultTest(incident.TestId!, incident.SuiteId, command, file, categories);
        var integratedAt = incident.AttributedMerge is { } merge && repository is not null
            ? _git?.GetTipCommitDateUtc(repository, merge) : null;
        var now = _clock.GetUtcNow();
        var fault = new PostMergeMissedFault(MissedFaultPolicy.Decide(test, review), incident.TestId!, incident.OriginalTaskId,
            review?.Id, integratedAt is { } at
                ? Math.Round(Math.Max(0, (incident.FirstRedAtUtc.UtcDateTime - at).TotalHours), 1) : null,
            first?.Id ?? regression.RunId, incident.AttributedMerge, now);
        // The old value reaches the audit log before it is replaced. The row's ID makes a repeat harmless.
        if (incident.MissedFault is { } old) LogReplacedMissedFault(project, incident, old, fault, tip);
        _store.UpdateIncidents(project.Id, items => items.Select(item => item.TestId == incident.TestId
            && item.Fingerprint == incident.Fingerprint && item.FirstRedAtUtc == incident.FirstRedAtUtc
            && item.AttributedMerge == incident.AttributedMerge && item.OriginalTaskId == incident.OriginalTaskId
                ? item with { MissedFault = fault } : item).ToArray());
        _logger.LogInformation("Missed-fault reason of {Test} in {Project} is {Reason} (card {Card}, review {Review})",
            fault.Test, project.Id, fault.Reason, fault.CardKey, fault.ReviewId);
    }

    private void LogReplacedMissedFault(ProjectRecord project, PostMergeIncident incident, PostMergeMissedFault old,
        PostMergeMissedFault current, string tip)
    {
        var reason = $"The attribution changed. Old reason: {old.Reason} (card {old.CardKey ?? "none"}, "
            + $"merge {old.AttributedMerge ?? "none"}, review {old.ReviewId ?? "none"}). New reason: {current.Reason}.";
        _quarantines.Log(project.Id, new(
            $"{old.RunId}:missed-fault:{old.Test}:{incident.Fingerprint}:{old.ComputedAtUtc.ToUnixTimeMilliseconds()}",
            nameof(MissedFaultPolicy), "agt-5584.v1", Digest(JsonSerializer.Serialize(old)), "MissedFault", null,
            ["ReplaceMissedFault"], [], LiftCondition, reason.Length <= 280 ? reason : reason[..280], old.RunId, tip,
            old.Test, incident.Fingerprint, SystemPrincipal, current.ComputedAtUtc));
    }

    private static string? SuiteCommand(PostMergeRunRecord? run, string? suite)
        => suite is null ? null : run?.SuiteSelection?.SuiteCommands.GetValueOrDefault(suite)
            ?? run?.Verdicts.FirstOrDefault(verdict => verdict.SuiteId == suite)?.Command;
}
