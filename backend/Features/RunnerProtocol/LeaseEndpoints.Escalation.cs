using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;

namespace AgentStudio.RunnerProtocol;

public static partial class LeaseEndpoints
{
    private static (string Category, string Reason) RemoteEscalation(
        string outcome,
        string? reportedReason,
        string? needsInputMessage,
        IReadOnlyList<string>? gateItems,
        RunSalvageReference? salvage = null,
        int automaticContinuationRoundsUsed = 0)
    {
        var reason = CredentialRedactor.Redact(reportedReason)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if ((gateItems ?? []).Any(item =>
                item.TrimStart().StartsWith(
                    HumanReviewEscalationCategories.WorktreeBlocked + ":",
                    StringComparison.OrdinalIgnoreCase)))
        {
            return (
                HumanReviewEscalationCategories.WorktreeBlocked,
                reason.Length == 0
                    ? "The remote runner retained an unsecured worktree because its salvage fence could not be published."
                    : reason);
        }
        return outcome switch
        {
            "blocked" when reason.StartsWith(
                "Remote environment preparation failed after ",
                StringComparison.OrdinalIgnoreCase)
                => (
                    HumanReviewEscalationCategories.RemoteEnvironmentPreparation,
                    reason),
            "blocked" => (
                HumanReviewEscalationCategories.AgentBlocked,
                reason.Length == 0
                    ? "The remote agent reported that it could not continue."
                    : $"The remote agent reported a blocker: {reason}"),
            "needsinput" => (
                HumanReviewEscalationCategories.NeedsHumanInput,
                FirstNonEmptyLine(needsInputMessage) is { } question
                    ? question
                    : reason.Length == 0
                    ? "The remote agent requires operator input before it can continue."
                    : $"The remote agent requires operator input: {reason}"),
            // A parked non-terminal outcome names its salvage and the automatic
            // rounds already spent, so the manual recovery path needs no journal
            // reading (AGT-2861).
            _ => (
                HumanReviewEscalationCategories.RemoteOutcomeUnknown,
                MonolithTransitionAdapter.RunTimeoutSalvageContinuationPolicyComposeEscalationReason(
                    reason, salvage, automaticContinuationRoundsUsed)),
        };
    }

    private static string? FirstNonEmptyLine(string? text)
        => text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0);
}
