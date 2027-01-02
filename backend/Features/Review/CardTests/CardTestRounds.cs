using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestRuns;

namespace AgentStudio.Review;

/// <summary>Turns settled review reports and post-merge runs into the rows of the Tests tab (AGT-5863). Pure.</summary>
internal static class CardTestRounds
{
    /// <summary>A round from its full settled report.</summary>
    internal static CardTestRound FromReport(string attemptId, ReviewReportRequest report, DateTimeOffset receivedAt)
    {
        var checks = report.Commands.Where(IsCheck).ToList();
        var failed = checks.Where(command => !Succeeded(command)).ToList();
        var blocking = failed.Where(command => !ClearedByRepeat(command, report.Commands)).ToList();
        var timed = report.Commands.Where(command => command.StartedAt != default && command.FinishedAt >= command.StartedAt).ToList();
        return new CardTestRound(0, attemptId, Result(report, checks.Count, blocking),
            checks.Count - blocking.Count, blocking.Count,
            Text(report.Commands.Select(command => command.HostId).FirstOrDefault(host => Text(host) is not null))
                ?? Text(report.Environment.HostId),
            timed.Count == 0 ? null
                : Math.Round((timed.Max(command => command.FinishedAt) - timed.Min(command => command.StartedAt)).TotalSeconds, 1),
            receivedAt, failed.SelectMany(command => FailedChecks(command, report.Commands)).ToList());
    }

    /// <summary>A round whose full report is gone: only what its grade report states.</summary>
    internal static CardTestRound FromGrade(RemoteReviewAttemptFacts fact)
        => new(0, fact.AttemptId, fact.BuildResult switch
        {
            "passed" => CardCheckResults.Passed,
            "failed" => CardCheckResults.TestFailed,
            TaskScopedTestEvidenceReader.IntegrationRedResult => CardCheckResults.RedElsewhere,
            _ => fact.Outcome == ReviewOutcomeKinds.ReviewInfra ? CardCheckResults.CouldNotRun : null,
        }, null, null, null, null, new DateTimeOffset(DateTime.SpecifyKind(fact.ObservedAt, DateTimeKind.Utc)),
            (fact.IntegrationBranchRed ?? []).SelectMany(finding => finding.FailingTests
                .Select(test => new CardFailedCheck(test, finding.Command, CardRepeatResults.Unknown))).ToList());

    /// <summary>The check after the merge. <paramref name="isOwnCard"/> says whether a card key or id is the open card.</summary>
    internal static CardDevelopCheck FromPostMerge(PostMergeRunRecord run, string branch, string? repairCard,
        Func<string, bool> isOwnCard)
    {
        var failed = run.Verdicts.Where(verdict => verdict.ExitCode != 0 || verdict.TimedOut).ToList();
        var result = run.Status switch
        {
            "green" => CardCheckResults.Passed,
            "red" => run.Failure?.AttributedTaskId is { Length: > 0 } culprit && !isOwnCard(culprit)
                ? CardCheckResults.RedElsewhere : CardCheckResults.TestFailed,
            _ => CardCheckResults.CouldNotRun,
        };
        return new CardDevelopCheck(CardDevelopStates.Checked, branch, repairCard, result,
            run.Verdicts.Count - failed.Count, failed.Count, Text(run.ExecutionHost),
            run.FinishedAtUtc is { } finished && finished >= run.StartedAtUtc
                ? Math.Round((finished - run.StartedAtUtc).TotalSeconds, 1) : null,
            run.FinishedAtUtc, run.TipSha)
        {
            FailedChecks = run.Verdicts.SelectMany(verdict =>
            {
                var tests = (verdict.FailedTests ?? []).Concat(verdict.FlakyTests ?? []).Distinct(StringComparer.Ordinal)
                    .Select(test => new CardFailedCheck(test, verdict.Command, PostMergeRepeat(run, verdict, test))).ToList();
                return tests.Count > 0 || verdict is { ExitCode: 0, TimedOut: false } ? tests
                    : [new CardFailedCheck(verdict.Command, verdict.Command,
                        verdict.Retried ? CardRepeatResults.Failed : CardRepeatResults.NotRepeated)];
            }).ToList(),
        };
    }

    /// <summary>A command that checks the delivery itself: no reviewer agent, preparation, baseline or repeat.</summary>
    private static bool IsCheck(ReviewCommandEvidenceDto command)
        => !ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && command is { Phase: "verification", WorkspaceRole: "candidate" };

    private static bool Succeeded(ReviewCommandEvidenceDto command) => command.ExitCode == 0 && Text(command.Signal) is null;

    private static List<ReviewCommandEvidenceDto> Repeats(ReviewCommandEvidenceDto command,
        IEnumerable<ReviewCommandEvidenceDto> all)
        => all.Where(other => other.Phase == "clean-repeat" && other.StepId == command.StepId
            && !other.WorkspaceRole.StartsWith("baseline", StringComparison.Ordinal)).ToList();

    private static bool ClearedByRepeat(ReviewCommandEvidenceDto command, IReadOnlyList<ReviewCommandEvidenceDto> all)
        => Repeats(command, all) is { Count: > 0 } repeats && repeats.All(Succeeded);

    private static string? Result(ReviewReportRequest report, int checks, List<ReviewCommandEvidenceDto> blocking)
    {
        if (report.Outcome is ReviewOutcomeKinds.ReviewInfra or ReviewOutcomeKinds.DeliveryPredatesReviewPlan
            or ReviewOutcomeKinds.DeliveryMergeConflict) return CardCheckResults.CouldNotRun;
        if (checks == 0) return null;
        if (blocking.Count == 0) return CardCheckResults.Passed;
        return blocking.All(command => IntegrationBranchRedFinding.IsIntegrationBranchDefect(command.Diagnosis?.Classification)
                || command.Diagnosis is null && report.Outcome == ReviewOutcomeKinds.IntegrationBranchDefect)
            ? CardCheckResults.RedElsewhere : CardCheckResults.TestFailed;
    }

    private static IEnumerable<CardFailedCheck> FailedChecks(ReviewCommandEvidenceDto command,
        IReadOnlyList<ReviewCommandEvidenceDto> all)
    {
        var line = IntegrationBranchRedFinding.DisplayCommand(string.Join(' ', new[] { command.FileName }.Concat(command.Arguments)))
            ?? command.StepId;
        var repeats = Repeats(command, all);
        var tests = (command.InitialFailures ?? []).Concat(command.NewFailures ?? [])
            .Concat(command.PreExistingFailures ?? []).Concat(command.FlakyQuarantinedFailures ?? [])
            .Distinct(StringComparer.Ordinal).ToList();
        if (tests.Count == 0)
            return [new CardFailedCheck(line, line, repeats.Count == 0 ? CardRepeatResults.NotRepeated
                : repeats.All(Succeeded) ? CardRepeatResults.Passed : CardRepeatResults.Failed)];
        return tests.Select(test => new CardFailedCheck(test, line, Repeat(test, repeats)));
    }

    /// <summary>
    /// How one test did in the repeats. A repeat that stopped early and does not
    /// name the test says nothing about it.
    /// </summary>
    private static string Repeat(string test, List<ReviewCommandEvidenceDto> repeats)
    {
        if (repeats.Count == 0) return CardRepeatResults.NotRepeated;
        if (repeats.Any(repeat => repeat.InitialFailures?.Contains(test, StringComparer.Ordinal) == true))
            return CardRepeatResults.Failed;
        return repeats.All(repeat => Succeeded(repeat)
                || repeat.RepeatObservedTests?.Contains(test, StringComparer.Ordinal) == true
                || Text(repeat.Signal) is null && repeat.InitialFailures is { Count: > 0 })
            ? CardRepeatResults.Passed : CardRepeatResults.Unknown;
    }

    private static string PostMergeRepeat(PostMergeRunRecord run, PostMergeCommandVerdict verdict, string test)
    {
        var attempts = (run.TestVerdicts ?? []).Where(item => item.Test == test)
            .SelectMany(item => item.Attempts).Where(attempt => attempt.Phase == PostMergeRunPhases.Repeat).ToList();
        if (attempts.Any(attempt => attempt.Result == PostMergeTestResults.Fail)) return CardRepeatResults.Failed;
        if (attempts.Any(attempt => attempt.Result == PostMergeTestResults.Pass)
            || verdict.FlakyTests?.Contains(test, StringComparer.Ordinal) == true) return CardRepeatResults.Passed;
        return attempts.Count > 0 ? CardRepeatResults.Unknown
            : verdict.Retried ? CardRepeatResults.Failed : CardRepeatResults.NotRepeated;
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
