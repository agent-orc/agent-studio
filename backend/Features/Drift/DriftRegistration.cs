namespace AgentStudio.Drift;

internal static class DriftRegistration
{
    internal static void AddDrift(this IServiceCollection registrations)
    {
        registrations.AddSingleton<CodePatternDriftAnalysisService>();
        registrations.AddSingleton<RegressionRadarService>();
        registrations.AddSingleton<AdrCodeDriftAnalysisService>();
        registrations.AddSingleton<DocsMarketingDriftAnalysisService>();
        registrations.AddSingleton<SpecTaskDriftAnalysisService>();
        registrations.AddSingleton<SoftwareArchitectureDriftAnalysisService>();
        registrations.AddSingleton<ArchitectureElementStateStore>();
        registrations.AddSingleton<DriftPostStepRunner>(sp =>
            ActivatorUtilities.CreateInstance<DriftPostStepRunner>(sp,
                sp.GetRequiredService<AgentStudio.Cli.IModelSelectionService>()));
    }
}
