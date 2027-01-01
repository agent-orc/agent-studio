namespace AgentStudio.Docs;

internal static class DocsRegistration
{
    internal static void AddDocs(
        this IServiceCollection registrations,
        bool underTestHost,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<DecisionRecordService>();
        registrations.AddSingleton<AgentStudio.Docs.FileGenerationIndex>();

        // Hosted wiki publication (AGT-2278): the deployment checkout advances to the
        // accepted documentation revision through a supervised fetch + atomic
        // promotion instead of a manual file copy. Registered BEFORE ProjectDocsService
        // so the docs surface resolves reads against the published commit.
        registrations.AddSingleton<WikiPublicationService>();
        registrations.AddSingleton<ProjectDocsService>();
        registrations.AddSingleton<WikiContentCache>();
        // Warms the central wiki cache off the startup path and logs the periodic
        // hit/miss/fill rollup. See WikiCacheWarmupService for why this must not block
        // StartAsync.
        registrationOrder.Add(1540, () => registrations.AddHostedService<WikiCacheWarmupService>());
        // Scheduled publication trigger. Off unless WikiPublication:Enabled is set, so
        // a local dev seat and the stable supervisor seat never fetch for the wiki.
        registrationOrder.Add(1550, () => registrations.AddHostedService<WikiPublicationSyncService>());
        // Lexical wiki search (BM25 in-memory index, lazily rebuilt on a docs
        // fingerprint change) with the fail-open semantic query-expansion layer.
        registrations.AddSingleton<WikiSearchService>();
        registrations.AddSingleton<ProjectStyleGuideService>();
        registrations.AddSingleton<WorkbenchCatalogueService>();
        registrations.AddSingleton<DossierCardsService>();
        registrations.AddSingleton<DossierItemReferenceService>();
        registrations.AddSingleton<DossierMaintenanceService>();
        registrations.AddSingleton<WorkbenchChangeNotifier>();
        registrations.AddSingleton<IWorkbenchSpawnedCardCleanup, WorkbenchSpawnedCardCleanup>();
        registrations.AddSingleton<WorkbenchDecisionService>();
        registrations.AddSingleton<DecisionCardStartService>();
        registrations.AddSingleton<DecisionProgressService>();
        registrations.AddSingleton<WorkbenchRevisionRoundService>();
        registrations.AddSingleton<WorkbenchPromotionService>();
        registrations.AddSingleton<WorkbenchReviewService>();
        registrations.AddSingleton<WorkbenchTagService>();
        // AGT-4768: goal objects and the Dossier goals[] link; AGT-4983: the goal files live
        // in the installation data repository.
        AgentStudio.StudioData.StudioProjectDataRegistration.AddStudioProjectData(
            registrations, publicDemoExecutionProfile, registrationOrder);
        registrations.AddSingleton(sp => new AgentStudio.Goals.GoalService(sp.GetRequiredService<TaskScannerService>(),
            sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<ProjectDocsService>(),
            sp.GetRequiredService<AgentStudio.TeamMembers.TeamMemberCatalogue>(),
            sp.GetRequiredService<AgentStudio.StudioData.StudioProjectData>(), sp.GetService<TimeProvider>(),
            sp.GetService<AgentStudio.TeamMembers.TeamMemberReportStore>(), sp.GetService<AgentStudio.TeamMembers.TeamMemberActivationStore>(),
            sp.GetService<AgentStudio.TeamMembers.TeamMemberGoalDecisionStore>(),
            sp.GetService<AgentStudio.DecisionRecords.StudioDecisionStore>(),
            sp.GetService<ILogger<AgentStudio.Goals.GoalService>>(),
            // AGT-5279: a reached goal milestone proposes its chronicle milestone.
            sp.GetService<AgentStudio.Goals.IGoalChronicle>(),
            // AGT-5558: the page of a goal follows it into the archive and back.
            sp.GetRequiredService<DocumentStateService>()));
        // AGT-5282: the computed Outcome state (owner decision E3).
        registrations.AddSingleton(sp => new AgentStudio.Goals.GoalStateService(sp.GetRequiredService<AgentStudio.Goals.GoalService>(),
            sp.GetRequiredService<TaskScannerService>(), sp.GetRequiredService<ProjectRegistry>(),
            sp.GetRequiredService<TimelineLog>(), sp.GetRequiredService<AgentStudio.DecisionRecords.StudioDecisionStore>(),
            sp.GetService<TimeProvider>(), sp.GetService<AgentStudio.Gates.BatchGateStore>(), sp.GetRequiredService<AgentStudio.Goals.GoalJournalStore>()));
        // AGT-5281: the paused-goal facts of the pickup paths.
        registrations.AddSingleton<AgentStudio.Goals.GoalPauseReader>();
        // AGT-5284: the goal journal over derived records and the stored authored entries.
        registrations.AddSingleton<AgentStudio.Goals.GoalJournalStore>();
        registrations.AddSingleton<AgentStudio.Goals.GoalJournal>();
        registrations.AddSingleton<WorkbenchGoalService>();
        registrations.AddSingleton<WorkbenchLifecycleService>();
        registrations.AddSingleton<DocumentStateService>();
        registrations.AddSingleton<DossierAuthoringService>();
        registrations.AddSingleton<DocumentDecisionAcceptance>();
        if (!underTestHost && !publicDemoExecutionProfile)
            registrationOrder.Add(1560, () => registrations.AddHostedService(services => services.GetRequiredService<DocumentDecisionAcceptance>()));
        // AGT-5558: repeats a page move that failed or was interrupted after its goal commit.
        if (!underTestHost && !publicDemoExecutionProfile)
            registrationOrder.Add(1565, () => registrations.AddHostedService<AgentStudio.Goals.GoalPageReconciler>());

        // Wiki-grading maintenance run (AGT-2051): the maintenance-model default (its own
        // config class in the CLI-management area), the companion sidecar writer, the
        // grader seam (production = the one-shot CLI rail), and the run orchestrator.
        registrations.AddSingleton<AgentStudio.Docs.WikiMaintenanceModelService>();
        registrations.AddSingleton<AgentStudio.Docs.WikiAgentReadStore>();
        registrations.AddSingleton<AgentStudio.Docs.WikiCompanionStore>();
        registrations.AddSingleton<AgentStudio.Docs.WikiAgentReadService>();
        registrations.AddSingleton<AgentStudio.Docs.IWikiPageGrader, AgentStudio.Docs.CliWikiPageGrader>();
        registrations.AddSingleton<AgentStudio.Docs.WikiGradingService>();
        registrations.AddSingleton<ProjectSteeringDocsService>();
        registrations.AddSingleton<AgentDocsReadAnalyticsService>();
        registrations.AddSingleton<ConceptDocsService>();
    }
}
