namespace AgentStudio.TaskServer.Contracts;

/// <summary>Checks class repeats and exact assertion controls against the failed run.</summary>
public static class ReviewRepeatFilterPolicy
{
    public const string ConfirmationRole = "clean-repeat-confirmation";
    public const string CandidateReportRetryRolePrefix = "candidate-report-retry-";

    // Old reports have one clean repeat. A completed passing repeat can be followed
    // by one confirmation on the same tree to resolve the split.
    public static ReviewCommandEvidenceDto? DecidingRepeat(ReviewCommandEvidenceDto candidate,
        IReadOnlyList<ReviewCommandEvidenceDto> commands)
    {
        var first = commands.FirstOrDefault(item => item.StepId == candidate.StepId
            && item is { Phase: "clean-repeat", WorkspaceRole: "clean-repeat" });
        if (first is not { ExitCode: 0, Signal: null } || candidate.BaselineExitCode != 0)
            return first;
        var confirmation = commands.FirstOrDefault(item => item.StepId == candidate.StepId
            && item is { Phase: "clean-repeat", WorkspaceRole: ConfirmationRole });
        bool MatchesCandidate(ReviewCommandEvidenceDto run) =>
            run.Aspect == candidate.Aspect && run.FileName == candidate.FileName
            && run.Arguments.SequenceEqual(candidate.Arguments) && run.ExpectedResultSha == candidate.ExpectedResultSha
            && run.HeadBefore == candidate.HeadBefore && run.TreeBefore == candidate.TreeBefore && IsValid(run, commands);
        return confirmation is { ExitCode: > 0 and < 124, Signal: null }
            && candidate is { ExitCode: > 0 and < 124, Signal: null }
            && !string.IsNullOrEmpty(candidate.BaselineSha) && !string.IsNullOrEmpty(candidate.TreeBefore)
            && MatchesCandidate(first) && MatchesCandidate(confirmation)
            && commands.Any(item => item.StepId == candidate.StepId && item.Phase == "verification"
                && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
                && item.BaselineSha == candidate.BaselineSha && item.HeadBefore == candidate.BaselineSha
                && item.FileName == candidate.FileName && item.Arguments.SequenceEqual(candidate.Arguments)
                && item is { Signal: null, ExitCode: 0 })
            && (candidate.InitialFailures ?? []).Intersect(confirmation.InitialFailures ?? [], StringComparer.Ordinal).Any()
            ? confirmation : first;
    }

    public static bool IsValid(ReviewCommandEvidenceDto repeat, IReadOnlyList<ReviewCommandEvidenceDto> commands)
    {
        if (repeat.Phase != "clean-repeat")
            return repeat.RepeatFilter is null && repeat.RepeatObservedTests is null
                && repeat.RepeatObservation is null;
        if (repeat.RepeatObservation is not null
            && (repeat.ExitCode != 0 || !ReviewRepeatObservation.IsKnown(repeat.RepeatObservation)))
            return false;
        if (repeat.RepeatFilter is null)
            return repeat.RepeatObservedTests is null;

        var candidate = commands.FirstOrDefault(command => command.StepId == repeat.StepId
            && command.Phase == "verification" && command.WorkspaceRole == "candidate");
        if (candidate is null || repeat.RepeatObservedTests is null) return false;
        var failed = (candidate.InitialFailures ?? (candidate.NewFailures ?? [])
            .Concat(candidate.PreExistingFailures ?? [])
            .Concat(candidate.FlakyQuarantinedFailures ?? []).ToArray())
            .Select(WithoutParameters)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (failed.Length is 0 or > 10 || failed.Any(name => !ValidTestName(name))) return false;
        var classes = failed.Select(name => name[..name.LastIndexOf('.')])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (classes.Length is 0 or > 5) return false;
        var expectedFilter = string.Join('|', classes.Select(name => $"FullyQualifiedName~{name}."));
        if (!string.Equals(repeat.RepeatFilter, expectedFilter, StringComparison.Ordinal)
            || repeat.RepeatObservedTests.Any(name => !failed.Contains(name, StringComparer.Ordinal)))
            return false;
        return repeat.ExitCode != 0 || repeat.RepeatObservedTests.Order(StringComparer.Ordinal)
            .SequenceEqual(failed.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    /// <summary>The method filter for a theory also requires evidence for the individual row.</summary>
    public static string? ExactTestFilter(string test, bool allowTheoryRows = false)
    {
        var method = allowTheoryRows ? WithoutParameters(test) : test;
        return ValidTestName(method) ? $"FullyQualifiedName={method}" : null;
    }

    public const int MaximumAssertionControls = 3;

    // A method filter runs all theory rows. Only the selected row can supply
    // the proof, and a failure outside the selected method invalidates the run.
    public static bool ObservedSelectedFailure(string test, IReadOnlyList<string>? failures)
    {
        if (string.IsNullOrWhiteSpace(test) || failures is null || failures.Count(name => name == test) != 1)
            return false;
        var method = WithoutParameters(test);
        if (method == test) return failures.Count == 1;
        var prefix = method + "(";
        return failures.All(name => name is not null && name.StartsWith(prefix, StringComparison.Ordinal)
            && name.EndsWith(')'));
    }

    private static bool IsDotNetTest(ReviewCommandEvidenceDto candidate)
    {
        var invocation = (candidate.FileName + " " + string.Join(' ', candidate.Arguments)).Replace('\\', '/');
        var tool = Path.GetFileNameWithoutExtension(candidate.FileName.Replace('\\', '/'));
        return (tool.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && candidate.Arguments.FirstOrDefault() == "test")
            || invocation.Contains("dotnet test", StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<string> CandidateOnlyFailures(ReviewCommandEvidenceDto candidate)
        => (candidate.InitialFailures ?? candidate.NewFailures ?? [])
            .Except(candidate.PreExistingFailures ?? [], StringComparer.Ordinal);

    public static bool RequiresAssertionProof(ReviewCommandEvidenceDto candidate, ReviewCommandEvidenceDto? repeat)
    {
        if (repeat is { ExitCode: 0, Signal: null }) return false;
        var candidateOnly = CandidateOnlyFailures(candidate).ToArray();
        if (repeat is null)
            return candidateOnly.Length > 0
                || (candidate.Diagnosis?.ChargesCard == true && candidate.NewFailures is { Count: > 0 });
        // NewFailures can include failures first seen in the repeat. Reconstruct
        // the original set from partitions only when it was not recorded.
        var initial = (candidate.InitialFailures ?? (candidate.NewFailures ?? [])
            .Concat(candidate.PreExistingFailures ?? []).ToArray())
            .Distinct(StringComparer.Ordinal).ToArray();
        var repeated = repeat.InitialFailures;
        var dotnetTest = IsDotNetTest(candidate);
        // A product claim based on a repeat-only failure still needs proof of
        // an original assertion before it can charge the delivery.
        if (dotnetTest && candidate.Diagnosis?.ChargesCard == true
            && candidate.InitialFailures is not null
            && (candidate.NewFailures ?? []).Except(initial, StringComparer.Ordinal).Any())
            return true;
        var mixedBaseline = dotnetTest && candidate.BaselineExitCode is > 0 && candidateOnly.Length > 0;
        if (repeated is null or { Count: 0 } || (mixedBaseline && candidate.Diagnosis?.ChargesCard == true))
            return mixedBaseline;
        return (mixedBaseline || !initial.ToHashSet(StringComparer.Ordinal).SetEquals(repeated))
            && candidateOnly.Intersect(repeated, StringComparer.Ordinal).Any();
    }

    public static bool HasCompleteAssertionProof(
        ReviewAssertionEvidenceDto proof, ReviewCommandEvidenceDto candidate,
        IReadOnlyList<ReviewCommandEvidenceDto> commands)
    {
        if (proof.IncompleteReason is not null || string.IsNullOrWhiteSpace(proof.Fingerprint)
            || proof.Fingerprint != proof.RepeatFingerprint
            || proof.Filter is null
            || proof.Filter != ExactTestFilter(proof.Test, candidate.TestRun is not null || IsDotNetTest(candidate))
            || candidate.InitialFailures?.Contains(proof.Test, StringComparer.Ordinal) != true
            || candidate.NewFailures?.Contains(proof.Test, StringComparer.Ordinal) != true
            || candidate.PreExistingFailures?.Contains(proof.Test, StringComparer.Ordinal) == true
            || proof.Repeat is not { Signal: null, ExitCode: > 0 and < 124 } repeat
            || proof.Control is not { Signal: null, ExitCode: 0 } control)
            return false;
        var clean = DecidingRepeat(candidate, commands);
        if (clean is not { Signal: null, ExitCode: > 0 and < 124 }
            || clean.InitialFailures?.Contains(proof.Test, StringComparer.Ordinal) != true)
            return false;
        var baseline = commands.FirstOrDefault(item => item.StepId == candidate.StepId
            && item.Phase == "verification" && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
            && item.BaselineSha == candidate.BaselineSha);
        return baseline?.Envelope is not null
            && control.Envelope?.DeclaredEnvironmentDigest == baseline.Envelope.DeclaredEnvironmentDigest
            && control.Envelope?.AllowlistDigest == baseline.Envelope.AllowlistDigest
            && control.TreeBefore == baseline.TreeBefore
            && repeat.ExpectedResultSha == candidate.ExpectedResultSha && control.ExpectedResultSha == candidate.ExpectedResultSha
            && !string.IsNullOrEmpty(candidate.AttemptId)
            && repeat.AttemptId == candidate.AttemptId && control.AttemptId == candidate.AttemptId
            && repeat.HostId == candidate.HostId && control.HostId == candidate.HostId
            && repeat.ExecutorId == candidate.ExecutorId && control.ExecutorId == candidate.ExecutorId
            && !repeat.BaselineCacheHit && !control.BaselineCacheHit
            && !repeat.DependencyCacheHit && !control.DependencyCacheHit
            && (candidate.TestRun is not null
                ? HasExactTestReceipts(proof, candidate, repeat, control)
                : ObservedSelectedFailure(proof.Test, repeat.InitialFailures))
            && control.RepeatObservedTests?.SequenceEqual([proof.Test], StringComparer.Ordinal) == true
            && repeat.RepeatFilter == proof.Filter && control.RepeatFilter == proof.Filter
            && repeat.AssertionEvidence.Count == 0 && control.AssertionEvidence.Count == 0
            && repeat.StepId == candidate.StepId && control.StepId == candidate.StepId
            && repeat.FileName == candidate.FileName
            && repeat.Arguments.SequenceEqual(candidate.Arguments, StringComparer.Ordinal)
            && repeat.FileName == control.FileName
            && repeat.Arguments.SequenceEqual(control.Arguments, StringComparer.Ordinal)
            && repeat.HeadBefore == candidate.HeadBefore && repeat.TreeBefore == candidate.TreeBefore
            && control.HeadBefore == candidate.BaselineSha && !string.IsNullOrEmpty(control.TreeBefore)
            && repeat.Envelope is not null && control.Envelope is not null && candidate.Envelope is not null
            && repeat.Envelope.DeclaredEnvironmentDigest == candidate.Envelope.DeclaredEnvironmentDigest
            && repeat.Envelope.AllowlistDigest == candidate.Envelope.AllowlistDigest
            && repeat.Envelope.ProcessorCount == candidate.Envelope.ProcessorCount
            && repeat.Envelope.ProcessorCount == control.Envelope.ProcessorCount
            && repeat.Envelope.CgroupKind == control.Envelope.CgroupKind
            && repeat.Envelope.CpuMax == control.Envelope.CpuMax;
    }

    private static bool HasExactTestReceipts(ReviewAssertionEvidenceDto proof, ReviewCommandEvidenceDto candidate,
        ReviewCommandEvidenceDto repeat, ReviewCommandEvidenceDto control)
    {
        var expected = $"({candidate.TestRun!.Filter})&({proof.Filter})";
        return repeat.TestRun?.Filter == expected && control.TestRun?.Filter == expected
            && ReviewRequiredTestPolicy.ObservedExactCase(repeat, proof.Test, "Failed")
            && ReviewRequiredTestPolicy.ObservedExactCase(control, proof.Test, "Passed");
    }

    private static string WithoutParameters(string name) => name.Split('(', 2)[0];

    private static bool ValidTestName(string name)
    {
        var separator = name.LastIndexOf('.');
        return separator > 0 && separator < name.Length - 1
            && name.All(character => char.IsAsciiLetterOrDigit(character)
                || character is '_' or '.' or '+' or '`');
    }
}
