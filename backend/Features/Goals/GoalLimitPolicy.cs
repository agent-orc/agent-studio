namespace AgentStudio.Goals;

public enum GoalActionPermission
{
    Allowed,
    OwnerNeeded,
    Forbidden,
}

/// <summary>Classifies intended team actions under the Owner's goal limits.</summary>
public static class GoalLimitPolicy
{
    private static readonly HashSet<string> ForbiddenActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "firewall-change",
        "network-policy-change",
        "production-switch-over",
        "purchase",
        "paid-plan",
        "credential-create",
        "credential-rotate",
    };

    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "create-card",
        "order-ready",
        "start-follow-up",
        "request-owner-decision",
        "move-milestone",
        "write-journal",
    };

    /// <summary>
    /// The caller supplies whether any affected Guardrail is a hard limit.
    /// Allowed action ids presume the brief check, reason and other prerequisites
    /// have been satisfied. Unrecognized actions require an Owner decision.
    /// </summary>
    public static GoalActionPermission Classify(string action, GoalLimits? limits = null,
        bool touchesHardLimit = false)
    {
        action = action.Trim();
        if (ForbiddenActions.Contains(action) ||
            limits?.Forbidden.Contains(action, StringComparer.OrdinalIgnoreCase) == true)
            return GoalActionPermission.Forbidden;

        if (touchesHardLimit ||
            limits?.OwnerOnly.Contains(action, StringComparer.OrdinalIgnoreCase) == true)
            return GoalActionPermission.OwnerNeeded;

        return AllowedActions.Contains(action)
            ? GoalActionPermission.Allowed
            : GoalActionPermission.OwnerNeeded;
    }
}
