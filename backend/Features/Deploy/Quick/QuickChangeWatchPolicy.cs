using AgentStudio.Integration;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Deploy;

/// <summary>What the normal way of a card says about its quick change that is live.</summary>
/// <param name="GateRed">The newest build and test gate of the card failed because of the code.</param>
/// <param name="RefusedBecause">Why the integration is finally refused; null while it is open or done.</param>
/// <param name="NamedAsCause">A test run after integration names the card as the cause of a red test.</param>
/// <param name="FullRunGreen">A green run of all tests contains the integrated change.</param>
public sealed record QuickChangeFacts(bool GateRed, string? RefusedBecause, bool NamedAsCause, bool FullRunGreen);

/// <summary>AGT-5567: when a live quick change is taken back and when it counts as tested. Pure.</summary>
public static class QuickChangeWatchPolicy
{
    public const string GateRed = "The build and test gate of this card is red.";
    public const string NamedAsCause = "A test run after the integration named this card as the cause of a failure.";

    /// <summary>Failures that judge the delivery itself. A host or repository fault is not among them.</summary>
    private static readonly HashSet<string> RefusesDelivery = new(StringComparer.Ordinal)
    {
        AcceptedIntegrationFailureCodes.BuildGateFailed, AcceptedIntegrationFailureCodes.DeliveryGateFailed,
        AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible,
        AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit,
        AcceptedIntegrationFailureCodes.ConceptDossierRejected, AcceptedIntegrationFailureCodes.SteeringScopeRefused,
    };

    /// <summary>The state the live change moves to, or null while the tests are still running.</summary>
    public static (string State, string? Reason)? Decide(QuickChangeFacts facts)
        => facts.GateRed ? (QuickChangeStates.TakenBack, GateRed)
            : facts.RefusedBecause is { } refused ? (QuickChangeStates.TakenBack, $"The integration was refused: {refused}.")
            : facts.NamedAsCause ? (QuickChangeStates.TakenBack, NamedAsCause)
            : facts.FullRunGreen ? (QuickChangeStates.Tested, null) : null;

    public static string BuiltOn(string cardKey) => $"It was built on {cardKey}, which was taken back.";

    /// <summary>
    /// Why the integration is finally refused, or null. The card must be parked,
    /// because before that Studio may still try again. A conflict is final only
    /// after Studio used up its automatic rebase rounds.
    /// </summary>
    public static string? FinalRefusal(TaskIntegrationStatus status, string lane, int rebaseRounds, int maxRebaseRounds)
        => status is { Status: IntegrationStatuses.ConflictSkipped, Failure: { } failure }
            && lane is TaskStates.Escalated or TaskStates.HumanReview
            && failure.FailureClass is not (RunFailureClass.Infrastructure or RunFailureClass.Quota)
            && (failure.RebaseRecoveryAvailable ? rebaseRounds >= maxRebaseRounds : RefusesDelivery.Contains(failure.Code))
                ? failure.Label : null;
}
