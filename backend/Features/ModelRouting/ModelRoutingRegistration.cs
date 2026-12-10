namespace AgentStudio.ModelRouting;

internal static class ModelRoutingRegistration
{
    internal static void AddModelRouting(this IServiceCollection registrations)
    {
        registrations.AddSingleton<IModelEconomyAdvisor,
            CatalogueModelEconomyAdvisor>();
        registrations.AddSingleton<ModelRoutingPolicyRegistry>();
        registrations.AddSingleton<BetterCandidateService>();
        registrations.AddSingleton<IModelMigrationCatalogSource,
            EmbeddedModelMigrationCatalogSource>();
        registrations.AddSingleton<ModelMigrationCatalogRegistry>();
        registrations.AddSingleton<ModelRoutingPolicyStateStore>();
        registrations.AddSingleton<IModelRoutingModeProvider>(sp =>
            sp.GetRequiredService<ModelRoutingPolicyStateStore>());
        registrations.AddSingleton<ModelQualificationService>();
    }
}
