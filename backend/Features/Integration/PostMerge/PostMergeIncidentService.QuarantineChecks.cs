using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5683: asks for the develop checks that held quarantines still need after their repair was merged.
/// Without it the second check starts only when another card is merged. The gate maintenance calls both
/// steps with the project's claim lock held.
/// </summary>
public sealed partial class PostMergeIncidentService
{
    /// <summary>The active held quarantines of a project against its newest known develop tip.</summary>
    internal sealed record HeldQuarantineChecks(string Tip, string? LastRunId, IReadOnlyList<HeldQuarantineCheckFacts> Facts);

    private static string? NewestTip(PostMergeProjectState state)
        => state.PendingWindow?.TipSha ?? state.ActiveRun?.TipSha
            ?? state.Runs.LastOrDefault()?.TipSha ?? state.LastWindowTipSha;

    /// <summary>
    /// Reads what each held quarantine waits for and stores it, because the waiting text of a card is
    /// read without Git. Also writes the incident log rows that an interrupted request left out.
    /// A failed read is logged and tried again by the next pass; it never fails the gate maintenance.
    /// </summary>
    internal HeldQuarantineChecks? RecordQuarantineChecks(ProjectRecord project)
    {
        HeldQuarantineChecks? held = null;
        StoreOrRetry(project, () => held = ReadQuarantineChecks(project), "The awaited quarantine checks");
        return held;
    }

    private HeldQuarantineChecks? ReadQuarantineChecks(ProjectRecord project)
    {
        lock (_gate)
        {
            var state = _store.Read(project.Id);
            LogQuarantineCheckRequests(project, state);
            var held = _quarantines.Active(project.Id, repositoryPath: null, _clock.GetUtcNow())
                .Where(entry => entry.Kind == "held").ToArray();
            var newest = NewestTip(state);
            if (held.Length == 0 || newest is null)
            {
                _store.SetQuarantineChecks(project.Id, []);
                return null;
            }
            string[] tips = state.ActiveRun?.TipSha is { } running && running != newest ? [newest, running] : [newest];
            var facts = new List<HeldQuarantineCheckFacts>();
            var checks = new List<PostMergeQuarantineCheck>();
            foreach (var entry in held)
            {
                var runs = CoveringRuns(project, entry).Select(item => item.Fact).ToArray();
                var repaired = tips.Where(tip => ContainsRepair(project, entry.Card, tip)).ToArray();
                var nightly = MonolithTransitionAdapter.QuarantineNightlySuite(state, entry);
                facts.Add(new(entry.Id, entry.Test, runs, repaired.Contains(newest), nightly));
                checks.Add(new(entry.Id, MonolithTransitionAdapter.QuarantineAwaitedCheck(runs), repaired)
                    { NightlySuiteId = nightly });
            }
            _store.SetQuarantineChecks(project.Id, checks);
            return new(newest, state.Runs.LastOrDefault()?.Id, facts);
        }
    }

    /// <summary>Requests one fresh run for every held quarantine that needs it; null when none is due.</summary>
    internal PostMergeProjectState? RequestQuarantineCheck(ProjectRecord project, HeldQuarantineChecks held,
        bool usesPostMergeRuns)
    {
        lock (_gate)
        {
            var requested = _store.RequestQuarantineCheck(project.Id, "Studio",
                state => CreateQuarantineCheckRequest(state, held, usesPostMergeRuns));
            if (requested is null) return null;
            // The request stands and is placed now; the next pass writes a row that fails here.
            StoreOrRetry(project, () => LogQuarantineCheckRequests(project, requested), "The log row of a quarantine check");
            _logger.LogInformation("Fresh develop check of {Tip} requested for {Project}: {Reason}", held.Tip, project.Id,
                requested.FreshRun!.Reason);
            return requested;
        }
    }

    private PostMergeQuarantineCheckRequest? CreateQuarantineCheckRequest(PostMergeProjectState state,
        HeldQuarantineChecks held, bool usesPostMergeRuns)
    {
        var served = MonolithTransitionAdapter.QuarantineCheckRequest(new(
            RunActive: state.ActiveRun is not null,
            WindowPending: MonolithTransitionAdapter.PostMergeWindowPending(state.PendingWindow),
            CheckQueued: CheckQueued(state),
            DevelopStopped: state.LineStop is not null || state.DevelopState == "red",
            usesPostMergeRuns,
            RequestsForTip: state.QuarantineCheckRequests.Count(request => request.TipSha == held.Tip),
            EvidenceCurrent: NewestTip(state) == held.Tip && state.Runs.LastOrDefault()?.Id == held.LastRunId), held.Facts);
        if (served.Count == 0) return null;
        var reason = "Held quarantines await a green check of a develop tip with the repair: "
            + string.Join(", ", served.Select(item => $"{item.Test} (check "
                + $"{MonolithTransitionAdapter.QuarantineAwaitedCheck(item.CoveringRuns)} of 2)")) + ".";
        return new(held.Tip, _clock.GetUtcNow(), reason, served.Select(item => item.QuarantineId).ToArray())
        {
            NightlySuiteIds = served.Select(item => item.NightlySuiteId).OfType<string>().Distinct().ToArray(),
        };
    }

    /// <summary>The request is stored first, with its count. Each row's ID makes a repeat harmless.</summary>
    private void LogQuarantineCheckRequests(ProjectRecord project, PostMergeProjectState state)
    {
        if (state.QuarantineCheckRequests.Count == 0) return;
        var quarantine = _quarantines.Read(project.Id);
        var logged = quarantine.IncidentLog.Select(log => log.DecisionId).ToHashSet(StringComparer.Ordinal);
        foreach (var request in state.QuarantineCheckRequests)
        foreach (var entry in quarantine.Entries.Where(entry => request.QuarantineIds.Contains(entry.Id, StringComparer.Ordinal)))
        {
            var id = $"quarantine-check:{entry.Id}:{request.TipSha}:{request.RequestedAtUtc.ToUnixTimeMilliseconds()}";
            if (logged.Contains(id)) continue;
            _quarantines.Log(project.Id, new(id, nameof(TestQuarantineCheckPolicy), "agt-5683.v1",
                Digest(JsonSerializer.Serialize(request)), "Held", null, ["RequestFreshRun"], [], LiftCondition,
                request.Reason.Length <= 280 ? request.Reason : request.Reason[..280], "fresh-run", request.TipSha,
                entry.Test, entry.IncidentFingerprint, SystemPrincipal, request.RequestedAtUtc));
        }
    }

    private static bool CheckQueued(PostMergeProjectState state)
        => state.FreshRun is not null || state.GateSubjectId is not null || state.NightlyRequiredTipSha is not null;

    /// <summary>A quarantine without a stored check just started, so it waits for the repair and the first check.</summary>
    private static string DescribeAwaitedCheck(PostMergeProjectState state, string quarantineId)
    {
        var check = state.QuarantineChecks.FirstOrDefault(item => item.QuarantineId == quarantineId);
        var refusal = state.PendingWindow?.AdmissionReason;
        if (state.PendingWindow is null && state.FreshRun is { } fresh && state.ClosedWindow is { } closed
            && closed.TipSha == fresh.TipSha && closed.ClosedAtUtc >= fresh.RequestedAtUtc)
            refusal = closed.Reason;
        return MonolithTransitionAdapter.DescribeQuarantineCheck(check is null ? 1 : check.AwaitedCheck,
            repairInTip: check?.RepairTips.Count > 0,
            running: state.ActiveRun is { } active && check?.RepairTips.Contains(active.TipSha) == true
                && (check.NightlySuiteId is null || active.SuiteSelection?.SelectedSuites.Contains(check.NightlySuiteId) == true),
            requested: check is not null && MonolithTransitionAdapter.QuarantineCheckRequested(state, check),
            nightlySuiteId: check?.NightlySuiteId,
            admissionReason: refusal);
    }
}
