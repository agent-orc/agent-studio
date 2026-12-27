namespace AgentStudio.Shared;

public static class HostCodingPauseStates
{
    /// <summary>No coding work until <see cref="HostCodingPause.EndsAt"/>.</summary>
    public const string Paused = "paused";
    /// <summary>The time is over; the next claim gets one card.</summary>
    public const string AwaitsCard = "awaits-card";
    /// <summary>One card is preparing; its result ends or lengthens the pause.</summary>
    public const string TestsCard = "tests-card";
}

/// <summary>
/// AGT-5478: a host gets no new coding work because the environment preparation
/// of several cards failed there. Review work and running work continue.
/// </summary>
/// <param name="Reason">Why the host is paused, in one sentence.</param>
/// <param name="Cards">The cards that failed, oldest first.</param>
/// <param name="TestCard">The one card that tests the host after the pause.</param>
public sealed record HostCodingPause(
    string Host,
    string State,
    string Reason,
    DateTime StartedAt,
    DateTime EndsAt,
    int DurationMinutes,
    IReadOnlyList<HostCodingPauseCard> Cards,
    string? TestCard = null);

/// <param name="Reason">The error of the card's last failure, on one line.</param>
public sealed record HostCodingPauseCard(string TaskKey, DateTime FailedAt, string Reason);
