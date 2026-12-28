namespace AgentStudio.Deploy;

/// <summary>How far one quick change came. AGT-5567 adds the states of the deploy.</summary>
public static class QuickChangeStates
{
    /// <summary>The quick commit exists on top of the live version; nothing is live yet.</summary>
    public const string Prepared = "prepared";

    /// <summary>The change does not qualify; the card goes on as a normal card.</summary>
    public const string Refused = "refused";

    /// <summary>The short check waits for a gate host or runs there (AGT-5566).</summary>
    public const string Checking = "checking";

    /// <summary>The short check passed. The built files of its run are stored.</summary>
    public const string CheckGreen = "check-green";

    /// <summary>The short check failed. The quick way ends; the card goes on as a normal card.</summary>
    public const string CheckRed = "check-red";
}

public sealed record QuickChangeStateEntry(string State, DateTime AtUtc);

/// <summary>AGT-5566: the short check of a quick change. All values stay empty until they are known.</summary>
/// <param name="RunId">The gate run; null while none was offered to a gate host.</param>
/// <param name="SiteSha256">SHA-256 of the built files, <c>site.tar.gz</c>.</param>
/// <param name="FailedStep">The step that ended a red check, when one is known.</param>
public sealed record QuickChangeCheck(string? RunId, string? SiteSha256, string? FailedStep,
    IReadOnlyList<QuickCheckStep> Steps, IReadOnlyList<QuickCheckPicture> Pictures)
{
    public static readonly QuickChangeCheck Empty = new(null, null, null, [], []);
}

/// <summary>
/// AGT-5565: one quick change of a project, keyed by its card.
/// <c>quickCommit</c> is <c>baseCommit</c>, the version that was live at the
/// target, plus this change only.
/// </summary>
public sealed record QuickChangeRecord(string Project, string CardKey, string Target, string? DeliveryCommit,
    string? QuickCommit, string? BaseCommit, string State, string? Reason,
    IReadOnlyList<QuickChangeStateEntry> States)
{
    /// <summary>Null before the short check begins and in records written before AGT-5566.</summary>
    public QuickChangeCheck? Check { get; init; }
}
