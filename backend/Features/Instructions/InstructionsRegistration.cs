namespace AgentStudio.Instructions;

internal static class InstructionsRegistration
{
    internal static void AddInstructions(this IServiceCollection registrations)
    {
        // Instructions family (AGT-4787): one catalogue of prompts, skills, agent docs and charters.
        registrations.AddSingleton(_ => new InstructionOwnerMap());
        registrations.AddSingleton<InstructionHistoryService>();
        // AGT-4817: the catalogue reads the product state of its files from the AGT-4785 service in one batch.
        registrations.AddSingleton<InstructionProductStates>();
        registrations.AddSingleton<InstructionCatalogService>();
    }
}
