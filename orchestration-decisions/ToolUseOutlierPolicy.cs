namespace AgentStudio.OrchestrationDecisions;

public sealed record ToolUseShare(string Id, double Value, double Threshold)
{
    public bool Crossed => Value > Threshold;
}

public static class ToolUseOutlierPolicy
{
    public const string EventType = "tool-use.outlier";
    public const int MinimumAttempts = 20;
    public const int WeeklyLimit = 2;
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);
    public static readonly TimeSpan Calibration = TimeSpan.FromDays(14);

    public const string TimeoutRerunShareId = "timeout-rerun-share";
    public const string RepeatedStatusShareId = "repeated-status-share";
    public const string FailedCallShareId = "failed-call-share";
    public const string CheckWallTimeShareId = "check-wall-time-share";

    public const double TimeoutRerunThreshold = 0.10;
    public const double RepeatedStatusThreshold = 0.30;
    public const double FailedCallThreshold = 0.15;
    public const double CheckWallTimeThreshold = 0.85;

    public static IReadOnlyList<string> Classes { get; } =
        Array.AsReadOnly(new[] { TimeoutRerunShareId, RepeatedStatusShareId, FailedCallShareId, CheckWallTimeShareId });

    public static IReadOnlyList<ToolUseShare> Measures(double timeoutReruns, double repeatedStatus,
        double failedCalls, double checkWallTime) =>
    [
        new(TimeoutRerunShareId, timeoutReruns, TimeoutRerunThreshold),
        new(RepeatedStatusShareId, repeatedStatus, RepeatedStatusThreshold),
        new(FailedCallShareId, failedCalls, FailedCallThreshold),
        new(CheckWallTimeShareId, checkWallTime, CheckWallTimeThreshold),
    ];

    public static IReadOnlyList<ToolUseShare> Crossings(int attempts, IReadOnlyList<ToolUseShare> measures)
        => attempts < MinimumAttempts ? [] : measures.Where(row => row.Crossed).ToArray();

    public static bool RecordingOnly(DateTime deployedAt, DateTime now) => now < deployedAt + Calibration;

    public static bool MayAdmit(int sessionsThisWeek) => sessionsThisWeek < WeeklyLimit;
}
