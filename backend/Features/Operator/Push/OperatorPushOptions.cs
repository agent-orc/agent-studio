using AgentStudio.Security;

namespace AgentStudio.Operator;

internal static class OperatorPushOptions
{
    /// <summary><c>Push:Enabled</c>, on by default; the public demo never sends.</summary>
    internal static bool IsEnabled(IConfiguration configuration)
        => configuration.GetValue("Push:Enabled", true) && !SecurityProfiles.IsPublicDemo(configuration);
}
