using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5567: what makes a release a quick release. <c>baseCommit</c> is the
/// commit that was live before.
/// </summary>
/// <param name="PreviousReleaseId">The release that was live before.</param>
/// <param name="OrderAtUtc">
/// When the newest normal release below it was created. In the order of
/// releases a quick release stands directly after that one, so every later
/// normal release is newer.
/// </param>
public sealed record QuickReleaseDetails(string CardKey, string BaseCommit, string PreviousReleaseId, DateTime OrderAtUtc);

/// <summary>
/// AGT-5567: when a quick change may go live and where its release may go.
/// Pure: the callers read the record, the settings and the declarations.
/// </summary>
public static class QuickReleasePolicy
{
    public const string Kind = "quick";
    public const string Off = "Quick changes are off for this application.";
    public const string OnHold = "The Owner placed automatic deployment on hold.";
    public const string NoBeta = "This application has no Beta. Declare one in the deploy settings.";
    public const string Container = "Quick changes work only for applications with static files.";
    public const string NeedsApproval = "The Beta needs an approval for each deploy.";
    public const string BetaChanged = "The Beta changed during the check. Start the quick change again.";
    public const string NotChecked = "A quick release needs the green short check of this commit and its built files.";
    public const string OnlyBeta = "A quick release goes only to Beta. Production needs a normal release.";
    public const string OnlyThroughCard = "A quick release goes live only through the quick change of its card.";

    /// <summary>
    /// Why this commit with these built files is no quick release; null when it
    /// is one. This is the only rule that lets a commit outside the integration
    /// branch become a release.
    /// </summary>
    public static string? ReleaseRefusal(QuickChangeRecord? record, string commit, string siteSha256)
        => record is { Target: QuickMarkTargets.Beta, State: QuickChangeStates.CheckGreen, BaseCommit: not null }
            && Same(record.QuickCommit, commit) && Same(record.Check?.SiteSha256, siteSha256) ? null : NotChecked;

    /// <summary>Why the project takes no quick change now; null when it does.</summary>
    public static string? SwitchRefusal(DeploySettingsResponse settings, EnvironmentDeclaration? beta)
        => settings.QuickChanges == QuickChangeModes.Off ? Off
            : settings.HoldAutomatic ? OnHold
            : BetaRefusal(beta)
            ?? (beta is { Protected: true } or { Automatic: false } ? NeedsApproval : null);

    /// <summary>Why the declared Beta cannot take a quick change; null when it can.</summary>
    public static string? BetaRefusal(EnvironmentDeclaration? beta)
        => beta is null ? NoBeta
            : ProjectEnvironmentService.ArtifactTemplate(beta.Template, beta.SshSteps) == "static" ? null : Container;

    /// <summary>
    /// Why the release may not start in the environment; null when it may. A
    /// person can redeploy a quick release that is live in Beta. Everything
    /// else is left to the quick change, which checks the live version first.
    /// </summary>
    public static string? StartRefusal(Release release, string environmentKind, DeployIntent intent)
        => release.Quick is null ? null
            : environmentKind != EnvironmentKinds.Staging ? OnlyBeta
            : intent == DeployIntent.Deploy ? OnlyThroughCard : null;

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
