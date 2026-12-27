using AgentStudio.DecisionRecords;

namespace AgentStudio.TeamMembers;

/// <summary>Decides what a run without a verdict changes for its member (AGT-5471).</summary>
internal static class TeamVerdictRetryPolicy
{
    /// <summary>Failed calls, timeouts and invalid answers of one member before the decision goes to the Owner.</summary>
    internal const int MaxFailedAttempts = 3;

    internal static bool Exhausted(StudioMissingVerdict missing) => missing.FailedAttempts >= MaxFailedAttempts;

    /// <summary>Keeps the start time while the reason stays the same and counts the run unless it was refused.</summary>
    internal static StudioMissingVerdict Next(StudioMissingVerdict? previous, Exception error, DateTime atUtc)
    {
        var refused = error is TeamVerdictMissingException { CountsAsAttempt: false };
        var reason = error is TimeoutException or OperationCanceledException ? "the model call timed out" : OneLine(error.Message);
        return new(reason, previous?.Reason == reason ? previous.SinceUtc : atUtc,
            (previous?.FailedAttempts ?? 0) + (refused ? 0 : 1));
    }

    private static string OneLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim().TrimEnd('.');
        return line.Length <= 300 ? line : line[..300];
    }
}
