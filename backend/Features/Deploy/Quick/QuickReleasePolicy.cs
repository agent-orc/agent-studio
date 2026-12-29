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
/// <param name="Target">Beta or Master (AGT-5571). Releases from before have no value and went to Beta.</param>
public sealed record QuickReleaseDetails(string CardKey, string BaseCommit, string PreviousReleaseId, DateTime OrderAtUtc,
    string Target = QuickMarkTargets.Beta);

/// <summary>
/// AGT-5567, AGT-5571: when a quick change may go live in Beta or Master and
/// where its release may go. Pure: the callers read the record, the settings
/// and the declarations.
/// </summary>
public static class QuickReleasePolicy
{
    public const string Kind = "quick";
    public const string Off = "Quick changes are off for this application.";
    public const string NotToMaster = "Quick changes of this application may only go to Beta.";
    public const string OnHold = "The Owner placed automatic deployment on hold.";
    public const string NoBeta = "This application has no Beta. Declare one in the deploy settings.";
    public const string NoMaster = "This application has no Master. Declare one in the deploy settings.";
    public const string Container = "Quick changes work only for applications with static files.";
    public const string NeedsApproval = "The Beta needs an approval for each deploy.";
    public const string ClassNeedsApproval = "This application needs an approval for every release.";
    public const string NotChecked = "A quick release needs the green short check of this commit and its built files.";
    public const string OnlyBeta = "A quick release goes only to Beta. Production needs a normal release.";
    public const string OnlyMaster = "This quick release goes only to Master. Every other environment needs a normal release.";
    public const string OnlyThroughCard = "A quick release goes live only through the quick change of its card.";

    public static string NameOf(string target) => target == QuickMarkTargets.Master ? "Master" : "Beta";

    /// <summary>The kind of the environment a target names, as releases and runs know it.</summary>
    public static string EnvironmentKind(string target)
        => target == QuickMarkTargets.Master ? EnvironmentKinds.Production : EnvironmentKinds.Staging;

    /// <summary>The kind of the same environment in its declaration.</summary>
    public static string DeclarationKind(string target) => target == QuickMarkTargets.Master ? "production" : "stage";

    public static string Changed(string target) => $"The {NameOf(target)} changed during the check. Start the quick change again.";

    public static string Missing(string target) => target == QuickMarkTargets.Master ? NoMaster : NoBeta;

    /// <summary>
    /// Why this commit with these built files is no quick release; null when it
    /// is one. This is the only rule that lets a commit outside the integration
    /// branch become a release.
    /// </summary>
    public static string? ReleaseRefusal(QuickChangeRecord? record, string commit, string siteSha256)
        => record is { State: QuickChangeStates.CheckGreen, BaseCommit: not null } && QuickMarkTargets.IsValid(record.Target)
            && Same(record.QuickCommit, commit) && Same(record.Check?.SiteSha256, siteSha256) ? null : NotChecked;

    /// <summary>
    /// Why the settings of the Owner let no quick change go live at the target;
    /// null when they do. For Master the choice "Beta and Master" is the
    /// approval, except in class K3, which asks for one for every release.
    /// </summary>
    public static string? SettingsRefusal(DeploySettingsResponse settings, string target)
        => settings.QuickChanges == QuickChangeModes.Off ? Off
            : target == QuickMarkTargets.Master && settings.QuickChanges != QuickChangeModes.BetaAndMaster ? NotToMaster
            : target == QuickMarkTargets.Master && settings.DeployClass == DeployClasses.K3 ? ClassNeedsApproval
            : settings.HoldAutomatic ? OnHold : null;

    /// <summary>Why the project takes no quick change at the target now; null when it does.</summary>
    /// <param name="declared">The declared environment of the target.</param>
    public static string? SwitchRefusal(DeploySettingsResponse settings, EnvironmentDeclaration? declared, string target)
        => SettingsRefusal(settings, target)
            ?? EnvironmentRefusal(declared, target)
            ?? (target == QuickMarkTargets.Beta && declared is { Protected: true } or { Automatic: false } ? NeedsApproval : null);

    /// <summary>Why the declared environment cannot take a quick change; null when it can.</summary>
    public static string? EnvironmentRefusal(EnvironmentDeclaration? declared, string target)
        => declared is null ? Missing(target)
            : ProjectEnvironmentService.ArtifactTemplate(declared.Template, declared.SshSteps) == "static" ? null : Container;

    /// <summary>
    /// Why the release may not start in the environment; null when it may. A
    /// person can redeploy a quick release that is live at its target.
    /// Everything else is left to the quick change, which checks the live
    /// version first.
    /// </summary>
    public static string? StartRefusal(Release release, string environmentKind, DeployIntent intent)
        => release.Quick is not { } quick ? null
            : environmentKind != EnvironmentKind(quick.Target) ? quick.Target == QuickMarkTargets.Master ? OnlyMaster : OnlyBeta
            : intent == DeployIntent.Deploy ? OnlyThroughCard : null;

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
