namespace AgentStudio.Deploy;

public static class DeployClasses
{
    public const string K1 = "K1";
    public const string K2 = "K2";
    public const string K3 = "K3";

    public static bool IsValid(string? value) => value is K1 or K2 or K3;
    public static string Effective(string? value) => IsValid(value) ? value! : K2;
}

public enum DeployClassOutcome { Start, Hold, RequestApproval, Refuse }

public sealed record DeployClassDecision(DeployClassOutcome Outcome, string? Reason = null)
{
    /// <summary>The Owner lets the release manager approve this Beta release (AGT-5572).</summary>
    public bool ReleaseManagerApproves { get; init; }

    /// <summary>Whether <paramref name="actor"/> may give the approval this class requires.</summary>
    public bool Admits(DeployActor actor) => actor.IsApprover && (actor.ApprovalRole == "Owner"
        || ReleaseManagerApproves && actor.ApprovalRole == BetaReleasePolicy.ApprovalRole);
}

public static class DeployClassPolicy
{
    public static DeployClassDecision Decide(string? deployClass, bool checkGreen, bool stageSucceeded,
        bool backupPassed, bool hold)
    {
        if (!checkGreen)
            return new(DeployClassOutcome.Refuse, "A green check for this commit is required.");
        return DeployClasses.Effective(deployClass) switch
        {
            DeployClasses.K1 when hold => new(DeployClassOutcome.Hold, "The Owner placed automatic deployment on hold."),
            DeployClasses.K1 => new(DeployClassOutcome.Start),
            DeployClasses.K2 when !stageSucceeded =>
                new(DeployClassOutcome.Refuse, "A successful Stage run of this commit is required."),
            DeployClasses.K2 when !backupPassed =>
                new(DeployClassOutcome.Refuse, "A passed production backup step is required."),
            _ => new(DeployClassOutcome.RequestApproval),
        };
    }
}

public static class QuickScopes
{
    public const string Interface = "interface";
    public const string InterfaceAndServer = "interface-and-server";
}

public sealed record DeploySettingsResponse(string DeployClass, bool HoldAutomatic, string QuickChanges,
    string BetaReleaseBy, int QuickChangeGoal = QuickChangeLimits.DefaultGoal,
    int QuickChangeHoldLine = QuickChangeLimits.DefaultHoldLine)
{
    /// <summary>Set for a read of the settings; it depends on the declared Beta.</summary>
    public string QuickScope { get; init; } = QuickScopes.Interface;
    public bool IsStudio { get; init; }
    public string? QuickChangesNote { get; init; }
    /// <summary>Why Studio holds this project itself; null while the stored settings apply.</summary>
    public string? HoldReason { get; init; }
}

/// <summary>An omitted value keeps the stored one.</summary>
public sealed record DeploySettingsRequest(string? DeployClass, bool? HoldAutomatic, string? QuickChanges = null,
    string? BetaReleaseBy = null, int? QuickChangeGoal = null, int? QuickChangeHoldLine = null, string? QuickScope = null);

/// <summary>The choices Studio stores when it creates a project.</summary>
public sealed record DeployProjectChoices(string QuickChanges, string BetaReleaseBy)
{
    public static DeployProjectChoices NewProject { get; } =
        new(QuickChangeModes.NewProjectDefault, BetaReleaseModes.NewProjectDefault);
}

public sealed record DeployApprovalEvidence(string GreenCheck, string? StageRunId, IReadOnlyList<string> BackupIds);
public sealed record DeployApprovalDetails(string CommitSha, IReadOnlyList<string> CardKeys, DeployApprovalEvidence Evidence);
