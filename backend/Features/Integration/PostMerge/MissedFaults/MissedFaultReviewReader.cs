using System.Globalization;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5584: finds the last settled review of a card before a red run, with its selection audit.
/// A local auto review stores the audit in <c>post-steps/build-test-gate-N.log</c>. A remote review
/// stores no audit, so its sealed plan supplies the selected commands and classes. A file that
/// cannot be read now throws <see cref="IOException"/>, so the caller can try again later.
/// </summary>
internal static class MissedFaultReviewReader
{
    internal static MissedFaultReview? LastBefore(TaskInfo card, AttemptAuthorityService? attempts, DateTimeOffset red)
    {
        var newest = Candidates(card, attempts).Where(review => review.At <= red)
            .OrderBy(review => review.At).LastOrDefault();
        return newest.Read?.Invoke();
    }

    /// <summary>
    /// AGT-5785: the card's most recent settled review, whenever it ran, with when it settled.
    /// Used by the Impacted tests read endpoints to list and audit cards without a reference time.
    /// </summary>
    internal static (string Id, DateTimeOffset At, TestSelectionAudit? Audit)? LastReviewed(
        TaskInfo card, AttemptAuthorityService? attempts)
    {
        var newest = Candidates(card, attempts).OrderBy(review => review.At).LastOrDefault();
        if (newest.Read is null) return null;
        var review = newest.Read();
        return (review.Id, newest.At, review.Audit);
    }

    internal static MissedFaultReview? Recorded(TaskInfo card, AttemptAuthorityService attempts, string reviewId)
        => Candidates(card, attempts).Select(candidate => candidate.Read())
            .FirstOrDefault(review => review.Id == reviewId);

    private static IEnumerable<(DateTimeOffset At, Func<MissedFaultReview> Read)> Candidates(
        TaskInfo card, AttemptAuthorityService? attempts)
    {
        var remote = attempts?.GetTaskProjection(TaskIdentity.AuthorityKey(card), includeArchived: true).ReviewAttempts
            .Where(attempt => attempt.TerminalAt is not null && attempt.Outcome is ReviewTerminalOutcome.Pass
                or ReviewTerminalOutcome.ProductFailure or ReviewTerminalOutcome.IntegrationBranchDefect)
            .Select(attempt => (At: Utc(attempt.TerminalAt!.Value), Read: (Func<MissedFaultReview>)(() => new(attempt.AttemptId,
                attempt.Outcome == ReviewTerminalOutcome.Pass, FromPlan(attempt.Subject.Plan)))));
        return (remote ?? []).Concat(LocalGates(card.FolderPath));
    }

    /// <summary>What the sealed plan of a remote review ran. Null when it ran no test command.</summary>
    internal static TestSelectionAudit? FromPlan(ReviewPlanDto? plan)
    {
        var tools = (plan?.Commands ?? []).Where(command => !ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && command.Aspect != "lint" && command.Arguments is ["-lc", _]).ToArray();
        if (plan is null || !tools.Any(command => command.BaselineMode == ReviewBaselineModes.TestFailures)) return null;
        return new TestSelectionAudit
        {
            Digest = plan.TestSelectionDigest,
            Level = plan.TestLevel ?? TestExecutionLevels.WorkPackage,
            SelectedCommands = tools.Select(command => TestSelectionPlanner.Describe(new(VerifyEcosystem.Custom,
                VerifyCommandKind.Test, command.WorkingSubdir, command.Arguments[1]))).ToArray(),
            SelectedTestClasses = tools.SelectMany(command => command.RequiredTests?.Classes ?? [])
                .Distinct(StringComparer.Ordinal).ToArray(),
            SelectedSuites = plan.SuiteSelection?.SelectedSuites ?? [],
            OmittedSuites = plan.SuiteSelection?.OmittedSuites ?? [],
            Reasons = plan.SuiteSelection?.Reasons ?? [],
            ImpactedTests = plan.SuiteSelection?.ImpactedTests,
        };
    }

    private static IEnumerable<(DateTimeOffset At, Func<MissedFaultReview> Read)> LocalGates(string folder)
    {
        var steps = Path.Combine(folder, "post-steps");
        if (!Directory.Exists(steps)) yield break;
        foreach (var path in Directory.EnumerateFiles(steps, "build-test-gate-*.log").OrderBy(IntegrationGateReceipts.EvidenceIndex))
        {
            var header = File.ReadLines(path).Take(3).ToArray();
            if (header.Length < 3 || !Enum.TryParse<BuildTestGateVerdict>(
                    IntegrationGateReceipts.HeaderValue(header[0], "verdict="), true, out var verdict)
                || verdict is BuildTestGateVerdict.Skipped or BuildTestGateVerdict.NotApplicable
                || IntegrationGateReceipts.HeaderValue(header[1], "failureKind=") == nameof(BuildTestGateFailureKind.Environment))
                continue;
            var at = DateTimeOffset.TryParse(IntegrationGateReceipts.HeaderValue(header[2], "completedAtUtc="),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var completed)
                ? completed : Utc(File.GetLastWriteTimeUtc(path));
            var id = IntegrationGateReceipts.HeaderValue(header[2], "gateRunId=") is { Length: > 0 } gate && gate != "n/a"
                ? gate : Path.GetFileNameWithoutExtension(path);
            yield return (at, () => new(id, verdict is BuildTestGateVerdict.Ok or BuildTestGateVerdict.Warn, ReadAudit(path)));
        }
    }

    private static TestSelectionAudit? ReadAudit(string path)
    {
        var body = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        try { return IntegrationGateReceipts.ReadBlock<TestSelectionAudit>(body, "test-selection.json"); }
        catch (System.Text.Json.JsonException exception)
        {
            SilentCatch.Note(exception, "MissedFaultReviewReader: a corrupt selection audit counts as no audit");
            return null;
        }
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
