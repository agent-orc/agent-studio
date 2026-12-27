namespace AgentStudio.Watcher;

internal static class WatcherRegistration
{
    internal static void AddWatcher(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<QueueEvidenceProjection>();

        // Global Orchestrator Watcher (orchestrator-waechter dossier §10, W1+W2):
        // detector sweep + ticket-proposal drafting. Off by default (Watcher:Enabled),
        // same convention as Supervisor:SoftReasoningEnabled - it drafts real task
        // cards, so a workspace opts in explicitly.
        registrations.AddSingleton<WatcherCaseStore>();
        registrations.AddSingleton<WatcherProposalStore>();
        registrations.AddSingleton<WatcherSuppressionStore>();
        registrations.AddSingleton<WatcherContingentService>();
        registrations.AddSingleton<WatcherCaseEngine>();
        registrations.AddSingleton<WatcherEvidencePackBuilder>();
        registrations.AddSingleton<WatcherAnalysisService>();
        registrations.AddSingleton<WatcherProposalDraftingService>();
        registrations.AddSingleton<WatcherActivityProjector>();
        registrations.AddSingleton<IWatcherSignalProbe, HygieneDescriptorProbe>();
        registrations.AddSingleton<IWatcherSignalProbe, IntegrationFailureRepetitionProbe>();
        registrations.AddSingleton<IWatcherSignalProbe, TaskLaneIntegrationContradictionProbe>();
        registrations.AddSingleton<IWatcherSignalProbe, QuotaProbeSignalProbe>();
        registrations.AddSingleton<IWatcherSignalProbe, OperationalStallProbe>();
        registrations.AddSingleton<IWatcherSignalProbe, CacheWithoutEffectProbe>();
        registrations.AddSingleton<WatcherHostedService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1160, () => registrations.AddHostedService(sp => sp.GetRequiredService<WatcherHostedService>()));

        // AGT-3207: the AI Operator acts on the stall events (A0/A1), proposes A2
        // actions and never takes A3 ones; receipts, follow-up checks, rate limits.
        registrations.AddSingleton<StallInterventionStore>();
        registrations.AddSingleton<ProviderRouteExclusions>();
        registrations.AddSingleton<IHostAdmissionControl, ClientIdentityAdmissionControl>();
        registrationOrder.Add(1440, () =>
        {
            registrations.AddHttpClient(AgentStudio.Watcher.OperationsServerRestartControl.HttpClientName,
                client => client.Timeout = TimeSpan.FromSeconds(15));
        });
        registrations.AddSingleton<IServiceRestartControl, OperationsServerRestartControl>();
        registrations.AddSingleton<IServiceWorkload, ServiceWorkloadReader>();
        registrations.AddSingleton<IProviderRouteControl, ReviewProviderRouteControl>();
        registrations.AddSingleton<IBatchGateControl, BatchGateInterventionControl>();
        registrations.AddSingleton<IContinuationControl, DeliveryContinuationControl>();
        registrations.AddSingleton<IProviderSignIns, ProviderSignInReader>();
        registrations.AddSingleton<StallInterventionFactsBuilder>();
        registrations.AddSingleton<StallInterventionReceipts>();
        registrations.AddSingleton<StallInterventionEffect>();
        registrations.AddSingleton<StallInterventionService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1460, () => registrations.AddHostedService<StallInterventionHostedService>());
    }
}
