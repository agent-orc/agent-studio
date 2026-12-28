namespace AgentStudio.Deploy;

/// <summary>Who releases the Beta of a project to Master (AGT-5572). Only the Owner changes it.</summary>
public static class BetaReleaseModes
{
    public const string Owner = "owner";
    public const string ReleaseManager = "release-manager";

    /// <summary>The choice Studio stores when it creates a project. Existing projects stay with the Owner.</summary>
    public const string NewProjectDefault = ReleaseManager;

    public static bool IsValid(string? value) => value is Owner or ReleaseManager;

    /// <summary>The value that counts: a class K3 project always stays with the Owner.</summary>
    public static string Effective(string? value, string deployClass)
        => deployClass != DeployClasses.K3 && IsValid(value) ? value! : Owner;
}
