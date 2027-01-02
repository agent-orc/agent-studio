using AgentStudio.Security;

namespace AgentStudio.Tasks;

/// <summary>How an operator archive with a usable reason runs.</summary>
internal enum OperatorArchiveRoute
{
    /// <summary>It discards nothing and runs as a plain archive.</summary>
    Plain,
    /// <summary>It runs at once as an archive override the level <c>free</c> admits.</summary>
    FreeOverride,
    /// <summary>It discards delivery and waits for the Owner.</summary>
    NeedsOwner,
}

/// <summary>
/// The decision of an operator archive over plain facts (AGT-5883).
/// <see cref="OperatorArchivePolicy"/> collects the facts and applies the result.
/// </summary>
internal static class OperatorArchiveRule
{
    /// <summary>
    /// The level of an archive that discards delivery. The access middleware
    /// gates tokens and sessions at <c>card.archive</c> already; for any other
    /// principal a raised <c>card.archive</c> counts here.
    /// </summary>
    public static string EffectiveLevel(string overrideLevel, string archiveLevel, bool gatedByMiddleware)
        => gatedByMiddleware ? overrideLevel : OperatorConfirmationLevels.Stricter(overrideLevel, archiveLevel);

    /// <param name="level">The effective level; only <c>free</c> admits an override.</param>
    /// <param name="discardsDelivery">The archive would discard unintegrated delivery, or that cannot be ruled out.</param>
    /// <param name="staleDelivery">The lane guard would refuse a plain archive for a changed or lost accepted delivery.</param>
    public static OperatorArchiveRoute Decide(string level, bool discardsDelivery, bool staleDelivery)
    {
        if (level == OperatorConfirmationLevels.Free)
            return discardsDelivery || staleDelivery ? OperatorArchiveRoute.FreeOverride : OperatorArchiveRoute.Plain;
        return discardsDelivery ? OperatorArchiveRoute.NeedsOwner : OperatorArchiveRoute.Plain;
    }
}
