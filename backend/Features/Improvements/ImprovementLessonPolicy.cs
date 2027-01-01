namespace AgentStudio.Improvements;

public static class ImprovementLessonDecisions
{
    public const string Standard = "standard";
    public const string TakenBack = "taken-back";
    public const string TryOther = "try-other";
    public static readonly IReadOnlyList<string> All = [Standard, TakenBack, TryOther];
}

/// <summary>Exactly one of the lesson to store, without author and time, and the error is set.</summary>
public sealed record ImprovementLessonDecision(TaskImprovementLesson? Lesson, string? Error);

/// <summary>Pure rules for the lesson of a closed check (AGT-5598).</summary>
public static class ImprovementLessonPolicy
{
    public const int MaxReason = 200;
    public const int MaxStandardText = 120;
    private const int MaxDocumentPath = 300;

    public static ImprovementLessonDecision Decide(SetImprovementLessonRequest? request)
    {
        var decision = Text(request?.Decision) ?? "";
        if (!ImprovementLessonDecisions.All.Contains(decision, StringComparer.Ordinal))
            return Refuse($"Unknown decision '{decision}'. Use {string.Join(", ", ImprovementLessonDecisions.All)}.");
        if (Text(request!.Reason) is not { Length: <= MaxReason } reason)
            return Refuse($"The reason is required and has at most {MaxReason} characters.");
        var standardText = Text(request.StandardText);
        if (standardText is { Length: > MaxStandardText })
            return Refuse($"The standardText has at most {MaxStandardText} characters.");
        if ((decision == ImprovementLessonDecisions.Standard) != (standardText is not null))
            return Refuse("The decision 'standard' needs a standardText; the other decisions have none.");
        var documentPath = Text(request.DocumentPath);
        if (documentPath is not null && !IsRepositoryFile(documentPath))
            return Refuse("The documentPath must be a file path relative to the repository.");
        return new(new TaskImprovementLesson
        {
            Decision = decision, Reason = reason, StandardText = standardText, DocumentPath = documentPath,
            FollowUpCard = Text(request.FollowUpCard),
        }, null);
    }

    /// <summary>True when both say the same. The follow-up card, the author and the time do not count.</summary>
    internal static bool SameDecision(TaskImprovementLesson left, TaskImprovementLesson right)
        => (left.Decision, left.Reason, left.StandardText, left.DocumentPath)
            == (right.Decision, right.Reason, right.StandardText, right.DocumentPath);

    private static bool IsRepositoryFile(string path)
        => path.Length <= MaxDocumentPath && !path.Any(c => char.IsControl(c) || c is '\\' or ':')
            && path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..")
                && !segment.Equals(".git", StringComparison.OrdinalIgnoreCase));

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static ImprovementLessonDecision Refuse(string error) => new(null, error);
}
