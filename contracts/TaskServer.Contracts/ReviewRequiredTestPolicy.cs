using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Evidence for the required test selection of a frozen review command.</summary>
public static partial class ReviewRequiredTestPolicy
{
    public const string Incomplete = "RequiredTestEvidenceIncomplete";

    public static string? Filter(IReadOnlyList<string> arguments)
        => arguments is ["-lc", var shell] && TestFilter().Match(shell) is { Success: true } match
            ? match.Groups[1].Value : null;

    /// <summary>Every <c>--filter "..."</c> in a shell command; group 1 is the filter text.</summary>
    public static MatchCollection FilterMatches(string shell) => TestFilter().Matches(shell);

    public static string? Missing(ReviewTestSelectionDto selection, ReviewTestRunEvidenceDto? run,
        int? exitCode, string? signal)
    {
        if (run is null) return "No VSTest receipt was recorded.";
        if (run.IncompleteReason is not null) return run.IncompleteReason;
        if (selection.Filter != run.Filter) return "The VSTest filter differs from the frozen selection.";
        if (!Completed(run, exitCode, signal)) return "The VSTest receipt does not prove a completed test run.";
        var executed = run.Cases.Where(IsExecuted).Select(test => test.Class).ToHashSet(StringComparer.Ordinal);
        var missing = selection.Classes.Where(name => !executed.Contains(name)).ToArray();
        if (missing.Length > 0) return $"No completed cases for {string.Join(", ", missing)}.";
        if (run.Cases.Any(test => !selection.Classes.Contains(test.Class, StringComparer.Ordinal)))
            return "The VSTest receipt contains cases outside the frozen selection.";
        return null;
    }

    public static bool Completed(ReviewTestRunEvidenceDto? run, int? exitCode, string? signal)
        => run is { IncompleteReason: null, TrxSha256.Length: 64, Cases.Count: > 0 }
           && run.TrxSha256.All(char.IsAsciiHexDigit) && signal is null && exitCode is 0 or 1
           && run.Cases.All(test => test is not null && !string.IsNullOrWhiteSpace(test.Class)
               && test.Name?.StartsWith(test.Class + ".", StringComparison.Ordinal) == true
               && (IsExecuted(test) || test.Outcome is "NotExecuted" or "Skipped"))
           && run.Cases.Any(test => test.Outcome == "Failed") == (exitCode == 1)
           && run.Cases.Any(IsExecuted);

    public static bool MatchesCheckout(ReviewCommandEvidenceDto command)
        => command.TestRun is { } run && run.Head == command.HeadBefore && run.Tree == command.TreeBefore;

    public static bool ObservedExactCase(ReviewCommandEvidenceDto command, string test, string outcome)
        => MatchesCheckout(command) && Completed(command.TestRun, command.ExitCode, command.Signal)
           && command.TestRun!.Cases.All(row => Method(row.Name) == Method(test))
           && command.TestRun.Cases.Count(row => row.Name == test && row.Outcome == outcome) == 1;

    private static string Method(string test) => test.Split('(', 2)[0];

    private static bool IsExecuted(ReviewTestCaseEvidenceDto test) => test.Outcome is "Passed" or "Failed";

    public static string? Missing(ReviewCommandDto planned, ReviewReportRequest report)
    {
        var candidates = report.Commands.Where(command => command.StepId == planned.StepId
            && command is { Phase: "verification", WorkspaceRole: "candidate" }).Take(2).ToArray();
        if (candidates is not [var candidate]) return "The planned command needs one candidate result.";
        if (candidate.HeadBefore != report.Workspace.ExpectedResultSha || candidate.TreeBefore != report.Workspace.TreeHash
            || candidate.ExpectedResultSha != report.Workspace.ExpectedResultSha)
            return "Candidate evidence refers to a different checkout.";
        var missing = MissingReceipt(planned, candidate);
        if (missing is not null || candidate.ExitCode == 0) return missing;
        if (TestQuarantinePolicy.CoversReviewFailure(candidate)) return null;

        var baseline = report.Commands.FirstOrDefault(command => command.StepId == planned.StepId
            && command is { Phase: "verification" } && command.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
            && command.HeadBefore == candidate.BaselineSha && command.BaselineSha == candidate.BaselineSha
            && command.ExitCode == candidate.BaselineExitCode);
        if (candidate.BaselineSha != report.Workspace.MergeBaseSha || baseline is null)
            return "The failed command has no result on the recorded merge base.";
        if (MissingReceipt(planned, baseline) is { } baselineMissing) return $"Merge base: {baselineMissing}";

        var repeat = report.Commands.FirstOrDefault(command => command.StepId == planned.StepId
            && command is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" });
        if (repeat is null || repeat.HeadBefore != candidate.HeadBefore || repeat.TreeBefore != candidate.TreeBefore)
            return "The failed command has no clean repeat on the candidate checkout.";
        if (MissingReceipt(planned, repeat) is { } repeatMissing) return $"Clean repeat: {repeatMissing}";

        if (report.Commands.FirstOrDefault(command => command.StepId == planned.StepId
                && command is { Phase: "clean-repeat", WorkspaceRole: ReviewRepeatFilterPolicy.ConfirmationRole }) is { } confirmation)
        {
            if (confirmation.HeadBefore != candidate.HeadBefore || confirmation.TreeBefore != candidate.TreeBefore)
                return "The confirmation ran on a different candidate checkout.";
            if (MissingReceipt(planned, confirmation) is { } confirmationMissing)
                return $"Candidate confirmation: {confirmationMissing}";
            repeat = ReviewRepeatFilterPolicy.DecidingRepeat(candidate, report.Commands)!;
        }

        var reproduced = FailedCases(candidate).Intersect(FailedCases(repeat), StringComparer.Ordinal)
            .Except(FailedCases(baseline), StringComparer.Ordinal)
            .Except((candidate.QuarantinedFailures ?? []).Select(hit => hit.Test), StringComparer.Ordinal).ToArray();
        if (reproduced.Length == 0) return null;
        return candidate.Diagnosis?.ChargesCard == true
            && candidate.AssertionEvidence.Any(proof => reproduced.Contains(proof.Test, StringComparer.Ordinal)
                && ReviewRepeatFilterPolicy.HasCompleteAssertionProof(proof, candidate, report.Commands))
            ? null : "A reproduced candidate-only assertion lacks a matching exact-test control.";
    }

    private static string? MissingReceipt(ReviewCommandDto planned, ReviewCommandEvidenceDto command)
    {
        if (command.FileName != planned.FileName || !command.Arguments.SequenceEqual(planned.Arguments, StringComparer.Ordinal)
            || command.Aspect != planned.Aspect || command.VerifyReusedFromAttemptId is not null
            || command.BaselineCacheHit || !MatchesCheckout(command)
            || Filter(command.Arguments) != planned.RequiredTests!.Filter)
            return "The VSTest receipt does not match the command or checkout.";
        return Missing(planned.RequiredTests!, command.TestRun, command.ExitCode, command.Signal);
    }

    private static IEnumerable<string> FailedCases(ReviewCommandEvidenceDto command)
        => command.TestRun!.Cases.Where(test => test.Outcome == "Failed").Select(test => test.Name);

    [GeneratedRegex(" --filter \\\"([^\\\"]+)\\\"", RegexOptions.CultureInvariant)]
    private static partial Regex TestFilter();
}
