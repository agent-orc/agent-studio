namespace AgentStudio.Tokens;

internal static class TokensRegistration
{
    internal static void AddTokens(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<ContextUsageParser>();
        registrations.AddTokenUsage();
        registrations.AddSingleton<ModelInvocationPublisher>();
        registrationOrder.Add(730, () => registrations.AddHostedService(sp => sp.GetRequiredService<ModelInvocationPublisher>()));
        registrations.AddSingleton<TokenAnalysisService>();
        registrations.AddSingleton<CardCostService>();
    }
}
