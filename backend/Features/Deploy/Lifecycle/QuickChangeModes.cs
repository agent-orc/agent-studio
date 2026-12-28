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

    /// <summary>Why the choice puts nothing live; null when it does, and for <see cref="Off"/>.</summary>
    public static string? Note(string value, EnvironmentDeclaration? beta)
        => value == Off ? null : QuickReleasePolicy.BetaRefusal(beta);
}
