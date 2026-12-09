namespace AgentStudio.Concept;

internal static class ConceptRegistration
{
    internal static void AddConcept(this IServiceCollection registrations)
    {
        registrations.AddSingleton<ConceptDeliveryPostSteps>();
        registrations.AddSingleton<ConceptPromotionService>();
    }
}
