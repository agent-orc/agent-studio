namespace AgentStudio.OrchestrationDecisions;

/// <summary>One reserved merge check beside the bounded regular gate lanes.</summary>
public static class MergeCheckAdmissionPolicy
{
    public static bool MayClaim(bool integration, int regularActive, int integrationActive, int regularSlots)
        => integration ? integrationActive == 0 : regularActive < regularSlots;

    /// <summary>Lower goes first. A short check of a quick change (AGT-5566) precedes every other waiting run.</summary>
    public static int Priority(bool integration, bool quickCheck = false) => quickCheck ? -1 : integration ? 0 : 1;

    /// <summary>A run whose host went silent may move to another host; a short check is never started twice.</summary>
    public static bool MayReclaimExpired(bool quickCheck) => !quickCheck;
}
