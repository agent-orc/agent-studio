namespace AgentStudio.OrchestrationDecisions;

public sealed record HostPreparationPauseSettings(
    TimeSpan Window, int FailedCards, TimeSpan FirstPause, TimeSpan LongestPause);

/// <summary>
/// One preparation result on a host, in the order the server learned it.
/// <paramref name="Settled"/> marks a result that an earlier pause already used.
/// </summary>
public sealed record HostPreparationResult(string CardId, bool Failed, DateTime At, bool Settled = false);

public enum HostPreparationAdmission
{
    /// <summary>The host is not paused.</summary>
    Open,
    /// <summary>The pause time is still running.</summary>
    Paused,
    /// <summary>The pause time is over; the host may take exactly one card.</summary>
    OneCard,
    /// <summary>That one card is still preparing.</summary>
    WaitsForCard,
}

/// <summary>
/// When a host stops getting coding work because the environment preparation of
/// several different cards failed there, for how long, and how it comes back.
/// </summary>
public static class HostPreparationPausePolicy
{
    /// <summary>The indexes of the failures that start a pause, or an empty list.</summary>
    public static IReadOnlyList<int> FailuresThatPause(
        IReadOnlyList<HostPreparationResult> results, HostPreparationPauseSettings settings, DateTime now)
    {
        var streak = new List<int>();
        for (var index = results.Count - 1; index >= 0 && results[index].Failed; index--)
            if (!results[index].Settled && now - results[index].At <= settings.Window)
                streak.Insert(0, index);
        return streak.Select(index => results[index].CardId)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() >= settings.FailedCards ? streak : [];
    }

    /// <summary>Twice the previous pause, at most the longest one.</summary>
    public static TimeSpan NextPause(TimeSpan previous, HostPreparationPauseSettings settings)
        => previous * 2 < settings.LongestPause ? previous * 2 : settings.LongestPause;

    public static HostPreparationAdmission Admit(DateTime? pauseEndsAt, bool cardIsPreparing, DateTime now)
        => pauseEndsAt is not { } endsAt ? HostPreparationAdmission.Open
            : now < endsAt ? HostPreparationAdmission.Paused
            : cardIsPreparing ? HostPreparationAdmission.WaitsForCard
            : HostPreparationAdmission.OneCard;

    /// <summary>
    /// The attempts a card keeps on its own budget once the failures of a paused
    /// host no longer count.
    /// </summary>
    public static int RemainingAttempts(int recorded, int causedByHost) => Math.Max(0, recorded - causedByHost);
}
