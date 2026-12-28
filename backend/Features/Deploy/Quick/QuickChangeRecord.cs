namespace AgentStudio.Deploy;

/// <summary>How far one quick change came.</summary>
public static class QuickChangeStates
{
    /// <summary>
    /// The live version would not be sure enough with this change (AGT-5585).
    /// Studio starts the change when a full check has closed enough others.
    /// </summary>
    public const string Waiting = "waiting";

    /// <summary>The quick commit exists on top of the live version; nothing is live yet.</summary>
    public const string Prepared = "prepared";

    /// <summary>The change does not qualify or did not go live; the card goes on as a normal card.</summary>
    public const string Refused = "refused";

    /// <summary>The short check waits for a gate host or runs there (AGT-5566).</summary>
    public const string Checking = "checking";

    /// <summary>The short check passed. The built files of its run are stored.</summary>
    public const string CheckGreen = "check-green";

    /// <summary>The short check failed. The quick way ends; the card goes on as a normal card.</summary>
    public const string CheckRed = "check-red";

    /// <summary>
    /// The change is live at its target (AGT-5567, AGT-5571); review, integration and tests of
    /// the card go on. A reason means that Studio is taking it back.
    /// </summary>
    public const string Live = "live";

    /// <summary>The change is integrated and a full test run that contains it is green.</summary>
    public const string Tested = "tested";

    /// <summary>The target no longer runs the change. The reason says why.</summary>
    public const string TakenBack = "taken-back";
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

/// <summary>AGT-5567: the switch of the Beta or the Master to a quick change.</summary>
/// <param name="AtUtc">When the healthy deploy finished.</param>
/// <param name="PreviousReleaseId">The release that was live before; a take back returns to it.</param>
/// <param name="Address">The declared address of the target at the switch.</param>
public sealed record QuickChangeLive(string ReleaseId, DateTime AtUtc, string PreviousReleaseId, string Address);

/// <summary>AGT-5571: the first healthy Staging release Studio saw that contains a change of the Master.</summary>
/// <param name="AtUtc">When the healthy deploy of that release finished.</param>
public sealed record QuickChangeInBeta(string ReleaseId, DateTime AtUtc);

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

    /// <summary>Null until the change went live and in records written before AGT-5567.</summary>
    public QuickChangeLive? Live { get; init; }

    /// <summary>
    /// AGT-5585: when Studio saw a green full check that contains a change to
    /// the Master of Studio itself. Such a change does not go live yet and stays
    /// <c>check-green</c>, but no fault of it is open any more. Null for every
    /// other change.
    /// </summary>
    public DateTime? TestedAtUtc { get; init; }

    /// <summary>Only for the target Master: null until a healthy Staging release contains the card (AGT-5571).</summary>
    public QuickChangeInBeta? InBeta { get; init; }

    /// <summary>Who set the quick mark; null in records written before AGT-5571.</summary>
    public string? MarkedBy { get; init; }
}
