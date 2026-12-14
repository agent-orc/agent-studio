namespace AgentStudio.Pipeline;

internal static class PipelineRegistration
{
    internal static void AddPipeline(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<PipelineStepRecordedRelay>();
        registrations.AddSingleton<PipelineExecutionLog>();
        registrations.AddSingleton<PipelineHealthDetector>();
        registrations.AddSingleton<PipelineHealthService>();
        registrations.AddSingleton<IPipelineHealthSensor>(sp =>
            sp.GetRequiredService<PipelineHealthService>());
        registrationOrder.Add(790, () =>
        {
            registrations.AddHostedService(sp =>
                sp.GetRequiredService<PipelineHealthService>());
        });
        registrations.AddSingleton<IPipelineModelCatalogueProvider,
            CliPipelineModelCatalogueProvider>();
        registrations.AddSingleton<PipelineStepEconomyAdvisor>();
        registrations.AddSingleton<ProjectPipelineCostService>();
        registrationOrder.Add(820, () => registrations.AddHttpClient("quality-studio-analysis", client => client.Timeout = TimeSpan.FromMinutes(5)));
        registrations.AddTransient<IQualityStudioAnalysisCore>(sp =>
            new QualityStudioAnalysisCoreAdapter(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("quality-studio-analysis"),
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<AgentStudio.QualityStudio.QualityStudioConnectionStore>(),
                sp.GetRequiredService<AgentStudio.Secrets.ISecretProvider>(),
                sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<ProjectSettingsService>(),
                sp.GetRequiredService<ILogger<QualityStudioAnalysisCoreAdapter>>()));
        registrations.AddSingleton<IQualityAnalysisStepRunner,
            QualityAnalysisStepRunner>();
        registrations.AddSingleton<PipelineStepProbeService>();
        registrations.AddSingleton<OnDemandPostStepService>();

        // Opt-in task-spawner post-step (AGT-2028): relevance judgment + follow-up
        // card creation into a configured target project. Injected into the review
        // orchestrator; default-OFF per project (ProjectSettings.TaskSpawner + the
        // post-task-spawner pipeline-step enable flag).
        registrations.AddSingleton<TaskSpawnerPostStepRunner>();
    }
}
