using AgentStudio.Integration;

namespace AgentStudio.Deploy;

internal static class DeployRegistration
{
    internal static void AddDeploy(
        this IServiceCollection registrations,
        IHostEnvironment hostEnvironment,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<RunHostDirectory>();
        registrations.AddSingleton<ReleaseArtifactRegistry>();
        registrations.AddSingleton<DeployStore>();
        registrations.AddSingleton<StudioReleasesService>();
        registrations.AddSingleton<ObservedInstallation>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(360, () => registrations.AddHostedService<StudioReleasesWorker>());
        registrations.AddSingleton<DeployRecordStore>();
        registrations.AddSingleton<InstanceDeployStore>();
        registrations.AddSingleton<InstanceDeployService>();
        registrations.AddSingleton<StudioVersionStore>();
        registrations.AddSingleton<StudioVersionService>();
        registrations.AddSingleton<StudioVersionMessages>();
        registrations.AddSingleton<ProdPromotionService>();
        registrations.AddSingleton<ReleaseVerdictRunner>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(370, () => registrations.AddHostedService<InstanceDeployWorker>());
        registrations.AddSingleton<DeployService>();
        registrations.AddSingleton<GateReleaseCheckRunner>();
        registrations.AddSingleton<IReleaseCheckRunner>(sp => sp.GetRequiredService<GateReleaseCheckRunner>());
        registrations.AddSingleton<ReleaseCheckService>();
        registrations.AddSingleton<DeployClassEvidence>();
        registrations.AddSingleton<ReleaseChangeIndex>();
        registrations.AddSingleton<ReleasePageService>();
        registrations.AddSingleton<ProductStateService>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(380, () => registrations.AddHostedService<ProductStateWorker>());
        registrations.AddSingleton<DeploySecretReadiness>();
        registrations.AddSingleton<ReleaseCandidateGate>();
        registrations.AddSingleton<IntegrationReleaseService>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(390, () => registrations.AddHostedService<IntegrationReleaseReconciler>());
        registrations.AddSingleton<ReleaseCandidateEvidence>();
        registrations.AddSingleton<FullCheckEvidence>();
        registrations.AddSingleton<ProductionReleaseEvidence>();
        registrations.AddSingleton<RunbookVerifier>();
        registrations.AddSingleton<RunbookService>();
        registrations.AddSingleton<QuickChangeLiveVersion>();
        registrations.AddSingleton<MissingQuickChanges>();
        registrations.AddSingleton<QuickChangeFigures>();
        registrations.AddSingleton<IFullCheckPriority>(sp => sp.GetRequiredService<QuickChangeFigures>());
        registrations.AddSingleton<QuickChangeService>();
        registrations.AddSingleton<QuickCheckService>();
        registrations.AddSingleton<QuickChangeEvidence>();
        registrations.AddSingleton<QuickChangeLiveService>();
        registrations.AddSingleton<QuickMasterService>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(395, () => registrations.AddHostedService<QuickChangeWorker>());
        registrations.AddSingleton<BetaReleaseService>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(396, () => registrations.AddHostedService<BetaReleaseWorker>());
        registrations.AddSingleton<CardPreviewService>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(400, () => registrations.AddHostedService<CardPreviewSweep>());
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(410, () => registrations.AddHostedService<DeploymentInterventionWorker>());
        registrations.AddSingleton<ReleaseCardAttributionSource>();
        registrations.AddSingleton<ReleaseKnowledgeService>();
    }
}
