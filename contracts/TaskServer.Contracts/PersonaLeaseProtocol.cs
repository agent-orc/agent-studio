namespace AgentStudio.TaskServer.Contracts;

/// <summary>Compatibility between the original single-CLI lease and provider-aware runners.</summary>
public static class PersonaLeaseProtocol
{
    public const string RoutedExecutor = "executor:persona-routed";
    public const string LegacyProvider = "claude";

    public static bool Supports(string provider, bool providerAware)
        => provider == LegacyProvider || providerAware && provider == "codex";
}
