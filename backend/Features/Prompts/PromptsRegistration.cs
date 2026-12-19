namespace AgentStudio.Prompts;

internal static class PromptsRegistration
{
    internal static void AddPrompts(this IServiceCollection registrations)
    {
        registrations.AddSingleton<PromptCallTelemetryService>();
        registrations.AddSingleton<RuntimePromptService>();
        registrations.AddSingleton<PromptReviewService>();
        registrations.AddSingleton<PromptAdminService>();
        registrations.AddSingleton<PromptEnhancementService>();
    }
}
