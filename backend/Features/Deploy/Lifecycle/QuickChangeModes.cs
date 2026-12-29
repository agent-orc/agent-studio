using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>How far a quick change may go live in one project (AGT-5563). Only the Owner changes it.</summary>
public static class QuickChangeModes
{
    public const string Off = "off";
    public const string Beta = "beta";
    public const string BetaAndMaster = "beta-and-master";

    /// <summary>The choice Studio stores when it creates a project. Existing projects stay off.</summary>
    public const string NewProjectDefault = Beta;

    public static bool IsValid(string? value) => value is Off or Beta or BetaAndMaster;
    public static string Effective(string? value) => IsValid(value) ? value! : Off;

    /// <summary>
    /// Why the choice puts nothing live; null when it does, and for <see cref="Off"/>.
    /// "Beta and Master" speaks about the Master, and only without any Beta and Master about the Beta.
    /// </summary>
    public static string? Note(string value, EnvironmentDeclaration? beta, EnvironmentDeclaration? master)
        => value == Off ? null
            : value == BetaAndMaster && (beta is not null || master is not null)
                ? QuickReleasePolicy.EnvironmentRefusal(master, QuickMarkTargets.Master)
                : QuickReleasePolicy.EnvironmentRefusal(beta, QuickMarkTargets.Beta);
}
