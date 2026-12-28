using System.Collections.Concurrent;

namespace AgentStudio.MorningRound;

/// <summary>Reads the bugs, the full test runs and the test counts of a project.</summary>
internal sealed class RoundQualitySource(ProjectBugsService bugs, PostMergeRunStore postMerge, TaskScannerService scanner)
{
    private static readonly TimeSpan History = TimeSpan.FromDays(14);
    private static readonly string[] Gates = ["pre-develop-build-gate", "pre-main-test-gate"];
    /// <summary>A gate log never changes, so each is read once. The entries of a project are those of its last read.</summary>
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, (long Length, DateTime At, GateTestCountReceipt? Counts)>> _logs = new();

    internal BugFacts Bugs(ProjectRecord project, RoundClock clock)
    {
        // The bugs of a day are counted per UTC day, on the round page too.
        var today = DateOnly.FromDateTime(clock.NowUtc);
        var answer = bugs.Read(project.Id, today.AddDays(-7), today) ?? throw new RoundNotMeasuredException("The project has no board.");
        return new([.. answer.Days.Select(day => new BugDay(day.Date, day.OpenBugCards.Count, day.BugCardsOpened.Count))]);
    }

    internal TestRunFacts TestRuns(ProjectRecord project, RoundClock clock)
    {
        var state = postMerge.Read(project.Id);
        var runs = state.Runs.Where(run => run.Status is "green" or "red"
                && (run.Kind == "nightly" || run.SuiteSelection is { OmittedSuites.Count: 0 }))
            .Select(run => new FullTestRun((run.FinishedAtUtc ?? run.StartedAtUtc).UtcDateTime, run.Status == "green", run.FlakyTests,
                [.. run.Verdicts.SelectMany(verdict => verdict.FailedTests ?? []).Concat((run.TestVerdicts ?? []).Select(verdict => verdict.Test))
                    .Distinct(StringComparer.Ordinal)]))
            .OrderBy(run => run.AtUtc).ToArray();
        var unstable = (state.FlakyHistory ?? []).Where(row => row.AtUtc.UtcDateTime >= clock.NowUtc - History)
            .Select(row => new UnstableTest(row.Test, row.AtUtc.UtcDateTime)).ToArray();
        return runs.Length == 0 && unstable.Length == 0 ? throw new RoundNotMeasuredException("No full test run is stored.") : new(runs, unstable);
    }

    /// <summary>The counts stand in the gate logs of the cards; a run after a merge stores no number of tests.</summary>
    internal TestCountFacts TestCounts(ProjectRecord project, RoundClock clock)
    {
        var since = clock.NowUtc - History;
        var known = _logs.GetValueOrDefault(project.Id);
        var read = new Dictionary<string, (long Length, DateTime At, GateTestCountReceipt? Counts)>(StringComparer.Ordinal);
        foreach (var card in scanner.ScanAutomationJobsWithArchive(project.StorageLocation).Where(card => RoundTeamSource.Utc(card.LastActivity) >= since))
        {
            var folder = new DirectoryInfo(Path.Combine(card.FolderPath, "post-steps"));
            if (!folder.Exists) continue;
            foreach (var log in Gates.SelectMany(gate => folder.EnumerateFiles(gate + "-*.log")).Where(log => log.LastWriteTimeUtc >= since))
                read[log.FullName] = known is not null && known.TryGetValue(log.FullName, out var old)
                    && old.Length == log.Length && old.At == log.LastWriteTimeUtc
                    ? old : (log.Length, log.LastWriteTimeUtc, IntegrationGateReceipts.ReadFullRunTestCounts(log.FullName));
        }
        _logs[project.Id] = read;
        var runs = read.Values.Select(log => log.Counts).OfType<GateTestCountReceipt>().Where(run => run.AtUtc >= since && run.AtUtc <= clock.NowUtc)
            .OrderBy(run => run.AtUtc).ToArray();
        return runs.Length == 0 ? throw new RoundNotMeasuredException("No full test run with its number of tests is stored.") : new(runs);
    }
}
