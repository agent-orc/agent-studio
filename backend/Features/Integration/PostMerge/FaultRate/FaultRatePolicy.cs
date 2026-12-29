using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>How often a change of a project had a fault that only the full check found.</summary>
/// <param name="Changes">Changes whose full check gave a result; a change is one first-parent commit on the integration branch.</param>
/// <param name="Faults">Those with a confirmed regression.</param>
/// <param name="Share">The rate, from 0 to 1.</param>
/// <param name="Estimate">True while there are too few changes and a fixed rate is used.</param>
public sealed record FaultRate(int Changes, int Faults, decimal Share, bool Estimate);

/// <summary>A run that left out no suite and gave a result, green or red.</summary>
internal sealed record FullCheckResult(string TipSha, DateTimeOffset AtUtc, string? WindowFromSha);

/// <summary>What the recorded runs of a project say about its fault rate, before the changes are counted in Git.</summary>
/// <param name="Results">Oldest first.</param>
/// <param name="FaultMerges">The causing merge of each confirmed regression. Faults of the environment and flaky tests are left out.</param>
/// <param name="KeptSince">When the oldest run started that Studio still keeps; null without a run.</param>
internal sealed record FaultRateFacts(IReadOnlyList<FullCheckResult> Results, IReadOnlyList<string> FaultMerges,
    DateTimeOffset? KeptSince = null)
{
    public static readonly FaultRateFacts None = new([], []);
}

/// <summary>First-parent commits of the integration branch up to <paramref name="Tip"/>.</summary>
/// <param name="IncludesFrom">True when <paramref name="From"/> itself was checked in the window; otherwise the commits begin after it.</param>
internal readonly record struct CheckedCommits(string From, bool IncludesFrom, string Tip);

/// <summary>AGT-5585: the fault rate of a project over the last 60 days. Pure.</summary>
internal static class FaultRatePolicy
{
    internal static readonly TimeSpan Window = TimeSpan.FromDays(60);

    /// <summary>With fewer changes the measured rate says too little.</summary>
    internal const int MinimumChanges = 200;

    internal const decimal EstimatedShare = 0.02m;

    internal static FaultRate Decide(int changes, int faults)
        => changes < MinimumChanges ? new(changes, faults, EstimatedShare, true)
            : new(changes, faults, (decimal)faults / changes, false);

    /// <summary>
    /// Whether a run is a full check that gave a result. A red run that names no
    /// test result measured nothing.
    /// </summary>
    private static bool GaveResult(PostMergeRunRecord run)
        => run.FinishedAtUtc is not null && !run.HasMissingEnvelopeEvidence() && IsFull(run)
            && (run.Status == "green" || run.Status == "red" && !run.Verdicts.Any(verdict => verdict.TimedOut)
                && PostMergeCoveragePolicy.NamesATestResult(run));

    /// <summary>A run without a selection is older than suite selection and ran every suite.</summary>
    internal static bool IsFull(PostMergeRunRecord run) => run.SuiteSelection is not { OmittedSuites.Count: > 0 };

    internal static FaultRateFacts Facts(PostMergeProjectState state)
        => new(state.Runs.Where(GaveResult).OrderBy(run => run.FinishedAtUtc)
                .Select(run => new FullCheckResult(run.TipSha, run.FinishedAtUtc!.Value, run.WindowFromSha)).ToArray(),
            // A reason of a missed fault exists only for a confirmed regression (AGT-5584).
            (state.Incidents ?? []).Where(incident => incident is { MissedFault: not null, AttributedMerge: not null }
                    && !PostMergeIncidentService.IsEnvironmentFault(state, incident))
                .Select(incident => incident.AttributedMerge!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            state.Runs.Count == 0 ? null : state.Runs.Min(run => run.StartedAtUtc));

    /// <summary>
    /// The whole days the kept runs cover, at least one, when that is less than
    /// the window; null when they cover all of it or when there is no run.
    /// </summary>
    internal static int? CoveredDays(FaultRateFacts facts, DateTimeOffset now)
        => facts.KeptSince is { } since && since > now - Window ? Math.Max(1, (int)(now - since).TotalDays) : null;

    /// <summary>
    /// The commits whose full check gave a result in the window: after the last
    /// result before it, up to the newest one. Without a result before the window
    /// they begin where the first check in it began, or with the commit it checked
    /// when the run does not say that. Null when there is no result.
    /// </summary>
    internal static CheckedCommits? Range(FaultRateFacts facts, DateTimeOffset now)
    {
        var first = facts.Results.FirstOrDefault(result => result.AtUtc >= now - Window);
        if (first is null) return null;
        var before = facts.Results.LastOrDefault(result => result.AtUtc < now - Window);
        var from = before?.TipSha ?? first.WindowFromSha;
        return new(from ?? first.TipSha, from is null, facts.Results[^1].TipSha);
    }

    /// <summary>A change with several faults counts once.</summary>
    internal static FaultRate Count(IReadOnlyCollection<string> changes, FaultRateFacts facts)
        => Decide(changes.Count, facts.FaultMerges.Intersect(changes, StringComparer.OrdinalIgnoreCase).Count());
}
