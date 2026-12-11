using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record TipEvidence(string Id, string Sha, DateTime AtUtc, string State);
public sealed record IntegrationTip(string Project, string Branch, string? Sha, DateTime SinceUtc,
    string Status, DateTime? RedSinceUtc, TipEvidence? Verification, decimal? UnverifiedMinutes)
{
    public IReadOnlyList<IntegrationRedEpisode> ClosedRedEpisodes { get; init; } = [];
}
public sealed record IntegrationRedEpisode(DateTime StartedAtUtc, DateTime EndedAtUtc, string ClosedBy);
public sealed record QualityFailure(string Id, string Project, string Signature, string Sha, string? Host,
    string LoadLink, int HighLoadFailures, int OrdinaryLoadPasses, IReadOnlyList<string> Evidence);
public sealed record QualityGuard(string Id, string Project, string Sha, IReadOnlyList<string> AffectedChanges,
    IReadOnlyList<string> Evidence);
public sealed record IntegrationPeriod(IReadOnlyList<IntegrationTip> Tips, IReadOnlyList<QualityFailure> Failures,
    IReadOnlyList<QualityGuard> Guards);

internal sealed record IntegrationRefFacts(string Project, string Branch, string? Sha, IReadOnlyList<TipEvidence> Evidence);
internal sealed record QualityFacts(IReadOnlyList<IntegrationRefFacts> Refs, IReadOnlyList<QualityFailure> Failures,
    IReadOnlyList<QualityGuard> Guards, IReadOnlyList<string> Gaps);

internal static class InstallationQuality
{
    internal static IntegrationTip Observe(IntegrationRefFacts facts, IntegrationTip? previous, DateTime at)
    {
        var unchanged = facts.Sha == previous?.Sha;
        var since = unchanged && previous is not null ? previous.SinceUtc : at;
        var evidence = facts.Evidence.Where(row => row.AtUtc < at && SameSha(row.Sha, facts.Sha)).ToArray();
        if (unchanged && previous?.Verification is { } saved) evidence = [.. evidence, saved];
        var ordered = evidence.OrderBy(row => row.AtUtc).ThenBy(row => row.State == "red" ? 1 : 0)
            .ThenBy(row => row.Id, StringComparer.Ordinal).DistinctBy(row => row.Id).ToArray();
        var latest = ordered.LastOrDefault();
        var red = previous?.RedSinceUtc;
        var closed = new List<IntegrationRedEpisode>();
        // An old verdict for a newly observed SHA can establish its current
        // state. Only a covering green at or after the red can end that episode.
        foreach (var row in ordered)
        {
            if (previous?.Verification is { } last && row.AtUtc < last.AtUtc) continue;
            if (row.State == "green" && red is { } started && started < row.AtUtc)
            {
                closed.Add(new(started, row.AtUtc, row.Id));
                red = null;
            }
            if (row.State == "red") red ??= row.AtUtc;
        }
        var status = facts.Sha is null ? "unknown" : latest?.State ?? "unverified";
        return new(facts.Project, facts.Branch, facts.Sha, since, status, red, latest,
            status == "unverified" ? Minutes(since, at) : null) { ClosedRedEpisodes = closed };
    }

    internal static MeasurementInput Red(MeasurementPeriod period, IntegrationPeriod current,
        IEnumerable<(DateTime At, IntegrationPeriod Snapshot)> earlier, DateTime trackingSince)
    {
        var history = earlier.Where(row => row.At < period.CutoffUtc).OrderBy(row => row.At).ToArray();
        decimal? maximum = null;
        var evidence = new HashSet<string>(StringComparer.Ordinal);
        var tipKeys = current.Tips.Select(tip => (tip.Project, tip.Branch))
            .Concat(history.Where(row => row.At >= period.StartUtc)
                .SelectMany(row => row.Snapshot.Tips.Select(tip => (tip.Project, tip.Branch))))
            .Distinct().ToArray();
        int covered = 0;
        foreach (var (project, branch) in tipKeys)
        {
            var present = current.Tips.SingleOrDefault(tip => tip.Project == project && tip.Branch == branch);
            var checkpoints = history.Where(row => row.At >= period.StartUtc)
                .Select(row => (row.At, Tip: row.Snapshot.Tips.SingleOrDefault(tip => tip.Project == project && tip.Branch == branch)))
                .Append((period.CutoffUtc, present)).ToArray();
            var start = history.LastOrDefault(row => row.At <= period.StartUtc).Snapshot?.Tips
                .FirstOrDefault(tip => tip.Project == project && tip.Branch == branch);
            var complete = start?.Status is "green" or "red";
            var prior = start;
            foreach (var checkpoint in checkpoints)
            {
                var tip = checkpoint.Item2;
                complete &= tip?.Status is "green" or "red";
                if (prior?.RedSinceUtc is { } open)
                {
                    var close = tip?.Verification is { State: "green" } green && green.AtUtc >= open
                        ? green.AtUtc : checkpoint.Item1;
                    ObserveAge(open, close, prior.Verification?.Id);
                }
                if (tip?.RedSinceUtc is { } red) ObserveAge(red, checkpoint.Item1, tip.Verification?.Id);
                foreach (var episode in tip?.ClosedRedEpisodes ?? [])
                    ObserveAge(episode.StartedAtUtc, episode.EndedAtUtc, episode.ClosedBy);
                prior = tip;
            }
            if (complete) covered++;
        }
        return new(maximum ?? (covered > 0 ? 0 : null), maximum, tipKeys.Length, covered,
            trackingSince <= period.StartUtc, maximum, evidence.Order(StringComparer.Ordinal).Take(50).ToArray());

        void ObserveAge(DateTime start, DateTime end, string? source)
        {
            if (end <= period.StartUtc || start >= period.CutoffUtc) return;
            var minutes = Minutes(start, end);
            if (maximum is null || minutes > maximum) maximum = minutes;
            if (source is not null) evidence.Add(source);
        }
    }

    internal static QualityFailure[] Diagnose(string project, IReadOnlyList<PostMergeRunRecord> runs,
        MeasurementPeriod period)
    {
        var eligible = runs.Where(run => run.FinishedAtUtc is { } finished && finished.UtcDateTime < period.CutoffUtc)
            .DistinctBy(run => run.Id).ToArray();
        return eligible.Where(run => period.Contains(run.FinishedAtUtc!.Value.UtcDateTime))
            .SelectMany(run => (run.TestVerdicts ?? []).Where(test => test.Attempts.Any(attempt =>
                    attempt.Phase == PostMergeRunPhases.Initial && attempt.Result == PostMergeTestResults.Fail
                    && SameSha(attempt.Sha, run.TipSha)))
                .Select(test => (Run: run, Test: test)))
            .GroupBy(row => (row.Test.SuiteId, row.Test.Test, Context: Context(row.Run)))
            .Select(group =>
            {
                var high = group.Where(row => Load(row.Run) == true).ToArray();
                var ordinary = eligible.Where(candidate => Load(candidate) == false && high.Any(row =>
                    Match(row.Run, candidate) && Passed(row.Run, row.Test, candidate))).ToArray();
                var ordinaryFailure = high.Any(row => eligible.Any(candidate => Load(candidate) == false
                    && Match(row.Run, candidate) && candidate.TestVerdicts?.Any(test =>
                        test.Test == row.Test.Test && test.SuiteId == row.Test.SuiteId
                         && test.Attempts.Any(attempt => attempt.Result == PostMergeTestResults.Fail
                             && SameSha(attempt.Sha, candidate.TipSha))) == true));
                var signature = $"{group.Key.SuiteId}/{group.Key.Test}";
                var context = group.Key.Context;
                var id = InstallationResearchCards.Hash(JsonSerializer.Serialize(new { signature, context }));
                return new QualityFailure($"test/{project}/{id}", project, signature, context.Sha,
                    context.Host, high.Length > 0 && ordinary.Length > 0 && !ordinaryFailure
                        ? "matched-load-contrast" : "unconfirmed",
                    high.Length, ordinary.Length, group.Select(row => row.Run.Id).Concat(ordinary.Select(run => run.Id))
                        .Distinct().Order(StringComparer.Ordinal).ToArray());
            }).ToArray();
    }

    private static bool Passed(PostMergeRunRecord failed, PostMergeTestVerdict test, PostMergeRunRecord candidate)
    {
        var original = failed.Verdicts.Where(row => row.SuiteId == test.SuiteId &&
            row.FailedTests?.Contains(test.Test, StringComparer.Ordinal) == true).Select(row => row.Command)
            .Distinct().Take(2).ToArray();
        return candidate.TestVerdicts?.Any(row => row.Test == test.Test && row.SuiteId == test.SuiteId
                   && row.Attempts.Any(attempt => attempt.Result == PostMergeTestResults.Pass
                       && SameSha(attempt.Sha, candidate.TipSha))) == true
            || original.Length == 1 && candidate.Verdicts.Any(row => row.SuiteId == test.SuiteId
                && row.Command == original[0] && row.ExitCode == 0 && !row.TimedOut);
    }

    private sealed record FailureContext(string Sha, string? Host, string? Plane, PostMergeEnvelopeFingerprint? Envelope);

    private static FailureContext Context(PostMergeRunRecord run) => new(run.TipSha.ToLowerInvariant(), run.ExecutionHost,
        run.ExecutionPlane, run.Envelope is { } envelope
            ? envelope with { StartLoadPerCore = null, PeakLoadPerCore = null } : null);

    private static bool Match(PostMergeRunRecord a, PostMergeRunRecord b) =>
        !string.IsNullOrWhiteSpace(a.ExecutionHost) && a.Envelope is not null && Context(a) == Context(b);

    private static bool? Load(PostMergeRunRecord run)
    {
        var limit = PostMergeClaimProtocol.MaxLoadPerCore;
        if (run.Envelope?.PeakLoadPerCore > limit || run.StartLoadPerCore > limit) return true;
        return run.Envelope?.PeakLoadPerCore is { } peak ? peak > limit : null;
    }

    internal static bool SameSha(string? a, string? b) => a is not null
        && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static decimal Minutes(DateTime from, DateTime to) =>
        Math.Max(0, (decimal)(to - from).Ticks / TimeSpan.TicksPerMinute);
}
