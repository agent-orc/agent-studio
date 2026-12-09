using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

internal static class ReviewRestartOutcomePolicy
{
    internal static bool IsDefinitiveLoss(Contract.RunnerAttemptAdoption adoption)
        => string.Equals(
            adoption.Kind,
            Contract.RunnerAttemptKinds.Review,
            StringComparison.Ordinal)
           && string.Equals(adoption.Status, "worker-not-reported", StringComparison.Ordinal);
}
