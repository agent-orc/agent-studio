namespace AgentRunner;

public sealed record ReviewSlotAdmissionDecision(
    bool Admitted,
    string Reason,
    double? LoadPerCore,
    bool ActiveSlotsContinue = true,
    HostMemoryAdmissionDecision? Memory = null);

/// <summary>
/// Immediate load-aware admission for new Review Executor slots. This policy
/// never owns or cancels an active review; it decides only whether the daemon
/// may ask the Task Server for one more attempt. ActiveSlotsContinue makes that
/// boundary explicit for restart-recovery and load-gate matrix tests.
/// </summary>
public static class ReviewSlotAdmissionPolicy
{
    public static ReviewSlotAdmissionDecision Decide(
        HostTelemetrySample? sample,
        int activeSlots,
        int slotCeiling,
        double maxLoadPerCore,
        WorkerResourceEnvelope? envelope = null,
        double? roleQuotaCores = null,
        AgentStudio.TaskServer.Contracts.HostDiskPressureDecision? diskPressure = null,
        DateTime? now = null,
        IReadOnlyList<WorkerMemoryPressure>? workers = null)
    {
        var decision = HostAdmissionPolicy.DecideResources(sample, activeSlots, slotCeiling, maxLoadPerCore,
            envelope, roleQuotaCores, diskPressure, isReview: true, now ?? DateTime.UtcNow,
            workers: workers);
        return new(decision.Admitted, decision.Reason, decision.LoadPerCore, Memory: decision.Memory);
    }
}

public static class ReviewPlaneCapacity
{
    /// <summary>Minimum CPU supply required for one review worker.</summary>
    public const double MinimumCoresPerReview = 2.0;

    public static int SupportedWorkers(double planeCpuCores)
        => (int)Math.Floor(Math.Max(0, planeCpuCores) / MinimumCoresPerReview);
}
