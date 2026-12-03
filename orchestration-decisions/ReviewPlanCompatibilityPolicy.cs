namespace AgentStudio.OrchestrationDecisions;

public sealed record ReviewPlanReaderHold(
    int ReaderVersion, string InputRevision, string RequiredCapability, DateTime Since);

public static class ReviewPlanCompatibilityPolicy
{
    public static bool MayBuild(ReviewPlanReaderHold hold, int readerVersion, string? inputRevision)
        => inputRevision is not null
            && (hold.ReaderVersion != readerVersion || hold.InputRevision != inputRevision);
}
