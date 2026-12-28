namespace AgentStudio.Deploy;

/// <summary>How far one quick change came. AGT-5566 and AGT-5567 add the states of the check and the deploy.</summary>
public static class QuickChangeStates
{
    /// <summary>The quick commit exists on top of the live version; nothing is live yet.</summary>
    public const string Prepared = "prepared";

    /// <summary>The change does not qualify; the card goes on as a normal card.</summary>
    public const string Refused = "refused";
}

public sealed record QuickChangeStateEntry(string State, DateTime AtUtc);

/// <summary>
/// AGT-5565: one quick change of a project, keyed by its card.
/// <c>quickCommit</c> is <c>baseCommit</c>, the version that was live at the
/// target, plus this change only.
/// </summary>
public sealed record QuickChangeRecord(string Project, string CardKey, string Target, string? DeliveryCommit,
    string? QuickCommit, string? BaseCommit, string State, string? Reason,
    IReadOnlyList<QuickChangeStateEntry> States);
