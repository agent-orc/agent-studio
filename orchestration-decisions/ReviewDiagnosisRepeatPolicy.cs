using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public sealed record ReviewDiagnosisFailure(string Command, IReadOnlyList<string> Tests);

public sealed record ReviewDiagnosisGrade(
    string AttemptId, IReadOnlyList<ReviewDiagnosisFailure> Failures, string Reason);

public sealed record ReviewDiagnosisRepeatDecision(string TaskState, string Summary);

/// <summary>Stops review admission when an unchanged result repeats the same incomplete diagnosis.</summary>
public static class ReviewDiagnosisRepeatPolicy
{
    public const string Classification = "DiagnosisEvidenceInvalid";

    public static ReviewDiagnosisGrade Capture(string attemptId, ReviewReportRequest report, ReviewPlanDto? plan)
    {
        var candidates = report.Commands.Where(command =>
            command is { Phase: "verification", WorkspaceRole: "candidate", ExitCode: > 0 and < 124, Signal: null }
            && !ReviewCommandKinds.IsAgent(command.ExecutionKind)).ToArray();
        var failures = candidates.Select(command => new ReviewDiagnosisFailure(
                $"{command.StepId} ({string.Join(' ', command.Arguments.Prepend(command.FileName))})",
                ReproducedTests(command, report, plan)))
            .Where(failure => failure.Tests.Count > 0).ToArray();
        var reasons = candidates.SelectMany(command => command.Diagnosis?.Evidence ?? [])
            .Prepend(report.Summary).Where(reason => !string.IsNullOrWhiteSpace(reason))
            .Distinct(StringComparer.Ordinal);
        return new(attemptId, failures, string.Join("\n", reasons));
    }

    private static string[] ReproducedTests(ReviewCommandEvidenceDto candidate,
        ReviewReportRequest report, ReviewPlanDto? plan)
    {
        if (report.Workspace.DirtyBefore || report.Workspace.DirtyAfter
            || candidate.TreeBefore != report.Workspace.TreeHash
            || candidate.HeadBefore != report.Workspace.ActualHead
            || ReviewBaselineModes.IsExitStatus(plan?.Commands
                .FirstOrDefault(command => command.StepId == candidate.StepId)?.BaselineMode))
            return [];

        var commands = report.Commands;
        var measured = candidate;
        var repeat = ReviewRepeatFilterPolicy.DecidingRepeat(candidate, commands);
        // On a repaired target the candidate's failure partition describes its
        // merged tree. Measure recurrence with the controls on that tree.
        if (commands.Any(command => command.StepId == candidate.StepId
                && command is { Phase: ReviewCachedBaselinePolicy.Phase, WorkspaceRole: "baseline-target", ExitCode: 0, Signal: null }
                && command.BaselineSha == candidate.BaselineSha))
        {
            var merged = commands.FirstOrDefault(command => command.StepId == candidate.StepId
                && command is { Phase: "target-merge", WorkspaceRole: "target-merge", ExitCode: > 0 and < 124, Signal: null }
                && command.BaselineSha == candidate.BaselineSha);
            if (merged is null) return [];
            measured = merged;
            repeat = commands.FirstOrDefault(command => command.StepId == candidate.StepId
                && command is { Phase: "target-merge", WorkspaceRole: "target-merge-repeat" }
                && command.BaselineSha == merged.BaselineSha);
        }

        if (candidate.BaselineExitCode is null || repeat is not { ExitCode: > 0 and < 124, Signal: null }
            || repeat.HeadBefore != candidate.HeadBefore || measured.HeadBefore != candidate.HeadBefore
            || repeat.TreeBefore != measured.TreeBefore || repeat.FileName != candidate.FileName
            || !repeat.Arguments.SequenceEqual(candidate.Arguments))
            return [];

        return (measured.InitialFailures ?? measured.NewFailures ?? [])
            .Intersect(repeat.InitialFailures ?? [], StringComparer.Ordinal)
            .Intersect(candidate.NewFailures ?? [], StringComparer.Ordinal)
            .Except(candidate.PreExistingFailures ?? [], StringComparer.Ordinal)
            .Except(candidate.FlakyQuarantinedFailures ?? [], StringComparer.Ordinal)
            .Except(measured.QuarantinedFailures.Concat(repeat.QuarantinedFailures).Select(hit => hit.Test),
                StringComparer.Ordinal)
            .Where(test => !string.IsNullOrWhiteSpace(test)).Order(StringComparer.Ordinal).ToArray();
    }

    public static ReviewDiagnosisRepeatDecision? Decide(ReviewDiagnosisGrade current,
        IEnumerable<ReviewDiagnosisGrade> previous)
    {
        var tests = TestNames(current);
        var match = previous.FirstOrDefault(grade => tests.SetEquals(TestNames(grade)));
        if (match is null) return null;
        var attempts = $"Review attempts {match.AttemptId} and {current.AttemptId}";
        if (tests.Count == 0)
            return new(TaskStates.Escalated, $"{attempts} ended with {Classification} without a named candidate-only test.\n"
                + $"{match.AttemptId} reported: {match.Reason}\n{current.AttemptId} reported: {current.Reason}");

        var details = match.Failures.Concat(current.Failures)
            .Select(failure => $"- {failure.Command}: {string.Join(", ", failure.Tests)}")
            .Distinct(StringComparer.Ordinal);
        return new(TaskStates.Ready, $"{attempts} reproduced the same candidate-only test failures. "
            + "Fix the failing tests and rerun their verification commands.\n" + string.Join('\n', details));
    }

    private static HashSet<string> TestNames(ReviewDiagnosisGrade grade)
        => grade.Failures.SelectMany(failure => failure.Tests).ToHashSet(StringComparer.Ordinal);
}
