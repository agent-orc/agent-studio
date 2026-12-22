namespace AgentStudio.Gates;

/// <summary>
/// What a new attempt after a run-budget stop would test besides the reviewed
/// delivery: the integration branch tip it merges onto and the gate-run budget
/// it gets. The test selection follows from the merged tree and the project
/// definition inside it, so a changed tip covers a changed selection.
/// </summary>
/// <param name="TargetRefFingerprint">The published integration branch head (<see cref="TaskIntegrationStatus.TargetRefFingerprint"/>).</param>
/// <param name="BudgetSeconds">The configured gate-run budget.</param>
public sealed record GateRunBudgetSubject(string? TargetRefFingerprint, int BudgetSeconds);

/// <summary>
/// Reads one run-budget stop (AGT-5316) for the router and the replay ladder,
/// so both judge the same failure and the same subject the same way.
/// </summary>
public static class GateRunBudgetStops
{
    /// <summary>
    /// The configured gate-run budget, in the order
    /// <see cref="MergeIntoDevelopRunner"/> resolves it: the server setting,
    /// then the project override, then the platform default.
    /// </summary>
    public static int ConfiguredBudgetSeconds(IConfiguration? configuration, int? projectOverrideSeconds)
        => configuration?.GetValue<int?>(MergeIntoDevelopRunner.GateTimeoutConfigKey) is { } configured
            ? Math.Max(1, configured)
            : GateRunBudgetPolicy.ResolveSeconds(projectOverrideSeconds);

    public static GateRunBudgetSubject Current(TaskIntegrationStatus? status, IConfiguration? configuration,
        int? projectOverrideSeconds)
        => new(status?.TargetRefFingerprint, ConfiguredBudgetSeconds(configuration, projectOverrideSeconds));

    /// <summary>
    /// The subject changed since the stop was routed. Without a recorded
    /// subject nothing is known to have changed. An unreadable tip on either
    /// side is no evidence of a change.
    /// </summary>
    public static bool Changed(GateRunBudgetSubject? recorded, GateRunBudgetSubject current)
        => recorded is not null
           && (recorded.BudgetSeconds != current.BudgetSeconds
               || recorded.TargetRefFingerprint is not null && current.TargetRefFingerprint is not null
                  && !string.Equals(recorded.TargetRefFingerprint, current.TargetRefFingerprint, StringComparison.Ordinal));

    /// <summary>
    /// The latest integration failure is a gate-run budget used up without a
    /// red test, and the router's receipt for that failure, if it was routed.
    /// The receipt decides when it belongs to the same merge record; before the
    /// router ran, the gate's own reason does.
    /// </summary>
    public static (bool Stop, GateFailureTriageReceipt? Receipt) Read(
        string folderPath, TaskIntegrationStatus? status, string? deliverySha, DateTime? mergeCompletedAt)
    {
        if (status?.Failure?.Code != AcceptedIntegrationFailureCodes.GateEnvironmentFailure
            || GateEnvironmentRetryFactsReader.IsTransportFailure(status)
            || GateEnvironmentRetryFactsReader.IsOomKilled(status))
            return (false, null);
        var receipt = GateFailureRouter.ReadReceipt(folderPath);
        if (receipt?.Triage is { } triage && deliverySha is not null
            && string.Equals(receipt.DeliverySha, deliverySha, StringComparison.OrdinalIgnoreCase)
            && receipt.MergeCompletedAt == mergeCompletedAt)
            return triage.Kind == GateEnvironmentKinds.RunBudget && triage.RunBudget is not null
                ? (true, receipt) : (false, null);
        return (GateFailureTriagePolicy.NamesRunBudgetStop(status.Failure.Reason), null);
    }
}
