namespace AgentStudio.Design;

internal static class DesignRegistration
{
    internal static void AddDesign(this IServiceCollection registrations)
    {
        registrations.AddSingleton<ProjectProposalService>();
        registrations.AddSingleton<ProjectProposalDraftingService>();
        registrations.AddSingleton<DesignEvidenceService>();
    }
}
