using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

internal static partial class TeamMembersRegistration
{
    internal static void AddTeamMembers(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        // Team member team PT-1: built-in catalogue and per-workspace activations.
        registrations.AddSingleton<TeamMemberCatalogue>(_ => new TeamMemberCatalogue());
        registrations.AddSingleton<SteeringScopeResolver>();
        registrations.AddSingleton<SteeringEvidence>();
        registrations.AddSingleton<SteeringCaseLedger>();
        registrations.AddSingleton<ISteeringProjectRevision, GitSteeringProjectRevision>();
        registrations.AddSingleton<ISteeringRevisionHistory, GitSteeringRevisionHistory>();
        registrations.AddSingleton<SteeringCaseCards>();
        registrations.AddSingleton<TeamMemberActivationStore>();
        registrations.AddSingleton<TeamMemberSchedulingService>();
        registrations.AddSingleton<TeamMemberPlannedModel>();
        registrations.AddSingleton<StudioDataRepository>();
        registrations.AddSingleton(sp => new TeamMemberNamingSettings(sp.GetRequiredService<StudioDataRepository>()));
        registrations.AddSingleton<IStudioDataValidator, TeamMemberNamingSettingsValidator>();
        registrations.AddSingleton<IStudioDataValidator, TeamMemberNotesDataValidator>();
        registrations.AddSingleton<IStudioDataValidator, TeamMemberNotesMigrationValidator>();
        registrations.AddSingleton<IStudioDataValidator, TeamDefinitionValidator>();
        registrations.AddSingleton<IStudioDataValidator, TeamPortraitValidator>();
        registrations.AddSingleton<TeamDefinitionReader>();
        registrations.AddSingleton<ITeamMemberChatModels, TeamMemberChatModels>();
        registrations.AddSingleton<ITeamMemberPresentations, TeamMemberPresentations>();
        registrations.AddSingleton<PresentationSamples>();
        registrations.AddTeamDecisions();
        registrations.AddChronicler(publicDemoExecutionProfile, registrationOrder);
        registrations.AddSingleton<TeamChangeLog>();
        registrations.AddSingleton<TeamHandover>();
        registrations.AddSingleton<TeamRetirements>();
        registrations.AddSingleton<TeamDefinitionEditor>();
        registrations.AddSingleton<HiringStore>();
        registrations.AddSingleton<PeoplePartner>();
        registrations.AddSingleton<PeoplePartnerReviews>();
        registrations.AddSingleton<HiringTrials>();
        registrations.AddSingleton<TeamHiring>();
        registrations.AddSingleton<ChangeImpactService>();
        registrations.AddSingleton<WorkspaceSkillStore>();
        registrations.AddSingleton<SkillLibraryService>();
        registrations.AddSingleton<ProjectSkillPinStore>();
        registrations.AddSingleton<ProjectSkillPinService>();
        registrations.AddHttpClient(HiringTrials.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1436, () => registrations.AddHostedService<PeoplePartnerWorker>());
        registrations.AddSingleton<IStudioDataValidator, TeamTemplateValidator>();
        registrations.AddSingleton<TeamTemplateCatalog>();
        registrations.AddSingleton(sp => new TeamMemberNotesService(sp.GetRequiredService<GitService>(),
            sp.GetRequiredService<ManagedRepositoryMutationService>(), sp.GetRequiredService<ProjectRegistry>(),
            sp.GetRequiredService<TaskScannerService>(), sp.GetRequiredService<TeamMemberSchedulingService>(),
            sp.GetRequiredService<StudioDataRepository>(), sp.GetRequiredService<ILogger<TeamMemberNotesService>>(),
            sp.GetRequiredService<AgentStudio.DecisionRecords.StudioDecisionStore>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1435, () => registrations.AddHostedService<TeamMemberNotesWorker>());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1434, () => registrations.AddHostedService<TeamMemberRunNowWorker>());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1433, () => registrations.AddHostedService<TeamMemberRoleUpdateWorker>());
        registrations.AddSingleton<TeamMemberItemStore>();
        registrations.AddSingleton<TeamMemberManagerService>();
        registrations.AddSingleton<TeamMemberProposalLifecycle>();
        registrations.AddSingleton<TeamMemberReportStore>();
        registrations.AddSingleton<TeamMemberHistory>();
        registrations.AddSingleton<TeamBriefReadModel>();
        registrations.AddSingleton<AgentStudio.Deploy.IDeployResponsibleMembers, ReleaseManagerResponsibility>();
        // AGT-5640: the page speed measurements and the deploys of Studio for the Performance engineer.
        registrations.AddSingleton(sp => new PerformanceEngineerSources(
            sp.GetRequiredService<AgentStudio.Diagnostics.PageSpeedHistory>(),
            AgentStudio.Diagnostics.PageSpeedPolicy.Load(), () => sp.GetRequiredService<AgentStudio.Diagnostics.PageSpeedService>().SetUp,
            () => sp.GetRequiredService<AgentStudio.Deploy.DeployRecordStore>().Records(),
            () => sp.GetRequiredService<ProjectRegistry>()
                .FindByIdOrDisplayName(sp.GetRequiredService<AgentStudio.Deploy.InstanceDeployService>().SourceProject)));
        registrations.AddSingleton<DepartmentSources>();
        registrations.AddSingleton<TeamMemberGoals>();
        registrations.AddSingleton<TeamMemberGoalDecisionStore>();
        registrations.AddSingleton<TeamMemberReportRatingStore>();
        registrations.AddSingleton<OpsPostureSnapshotStore>();
        registrations.AddSingleton(sp => new TeamMemberCardPlanning(
            sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<StudioDataRepository>(),
            sp.GetRequiredService<TeamMemberActivationStore>(), sp.GetRequiredService<AccessSecurityStore>(),
            sp.GetRequiredService<AgentStudio.Benchmarks.BenchRunStore>(), sp.GetRequiredService<AgentStudio.Benchmarks.BenchLimitEnforcer>(),
            sp.GetRequiredService<ProjectSettingsService>(), sp.GetRequiredService<IModelSelectionService>(),
            sp.GetRequiredService<TaskScannerService>(), sp.GetRequiredService<TaskMutationService>(),
            sp.GetRequiredService<TaskStateMachine>(), sp.GetRequiredService<TimeProvider>()));
        // AGT-5247: the Quota steward's side of a team distribution round.
        registrations.AddSingleton(sp => new QuotaStewardRounds(sp.GetRequiredService<Func<AgentStudio.Cli.DistributionRoundService>>(),
            sp.GetRequiredService<TeamDecisionCoordinator>(), sp.GetRequiredService<AccessSecurityStore>()));
        registrations.AddSingleton<TeamMemberOccurrenceService>();
        registrations.AddSingleton<DesignWalkHistory>();
        if (!publicDemoExecutionProfile)
        {
            registrations.AddSingleton<DesignWalkCapture>();
            registrationOrder.Add(1446, () => registrations.AddHostedService<DesignWalkWorker>());
        }
        // AGT-5466: the idle pause of team grants without an end date, and the notice before a dated one ends.
        registrations.AddSingleton(sp => new TeamGrantReview(sp.GetRequiredService<AccessSecurityStore>(),
            sp.GetRequiredService<TeamMemberActivationStore>(), sp.GetRequiredService<TeamMemberSchedulingService>(),
            sp.GetRequiredService<TeamMemberReportStore>(), sp.GetRequiredService<SteeringCaseLedger>(),
            sp.GetRequiredService<AgentStudio.Milestones.MilestoneStore>(), sp.GetRequiredService<HiringStore>(),
            sp.GetRequiredService<ProjectRegistry>()));
        registrations.AddSingleton<TeamStandingReader>();
        registrations.AddSingleton<TeamStandstillReader>();
        registrationOrder.Add(15, () => registrations.AddSingleton<IOperatorDecisionFactSource, TeamGrantEndFactSource>());
        registrationOrder.Add(16, () => registrations.AddSingleton<IOperatorDecisionFactSource, TeamStandstillFactSource>());
        registrations.AddSingleton<TeamMemberSweepCoordinator>();
        registrations.AddSingleton<FleetDiagnosisGrounds>();
        registrations.AddSingleton<InstallationModelWatch>();
        registrations.AddSingleton<InstallationDuties>();
        registrations.AddSingleton(sp => new InstallationChiefOfStaff(
            sp.GetRequiredService<InstallationModelWatch>(), sp.GetRequiredService<AccessSecurityStore>(),
            sp.GetRequiredService<TeamMemberSchedulingService>(), sp.GetRequiredService<DecisionDeskReadModel>(),
            sp.GetRequiredService<DecisionDeskJournal>(), sp.GetRequiredService<OperatorCoordinationStore>(),
            sp.GetRequiredService<AgentStudio.Magazine.MagazineStore>(),
            sp.GetRequiredService<ILogger<InstallationChiefOfStaff>>(),
            sp.GetRequiredService<AgentStudio.DecisionRecords.StudioDecisionStore>()));
        registrations.AddSingleton<InstallationTeam>();
        registrations.AddSingleton<InstallationOperationsDuty>();
        registrations.AddSingleton<InstallationOperationsSources>();
        registrationOrder.Add(10, () => registrations.AddSingleton<IOperatorDecisionFactSource, InstallationWardenHandoffs>());
        registrations.AddSingleton<InstallationSpendSources>();
        registrations.AddSingleton<InstallationQualitySources>();
        registrations.AddSingleton<InstallationResearchCards>();
        registrations.AddSingleton<InstallationAssignments>();
        registrations.AddSingleton<InstallationAssignmentModel>();
        registrations.AddSingleton<InstallationAssignmentFacts>();
        registrationOrder.Add(20, () =>
        {
            registrations.AddHttpClient(AgentStudio.TeamMembers.InstallationAssignmentModel.ClientName, client =>
                client.Timeout = TimeSpan.FromMinutes(3))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        });
        registrations.AddSingleton<ModelWatchInventory>();
        registrations.AddSingleton<ModelWatchSources>();
        registrationOrder.Add(30, () =>
        {
            registrations.AddHttpClient(AgentStudio.TeamMembers.ModelWatchSources.HttpClientName, client =>
                client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentStudio-ModelWatch/1.0"))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        });
        registrations.AddSingleton<ILineGuardianClassifier, LineGuardianClassifier>();
        registrations.AddSingleton(sp => new LineGuardianStore(
            Path.Combine(sp.GetRequiredService<AgentStudio.Integration.PostMergeRunStore>().Root, "..", "line-guardian"),
            sp.GetRequiredService<ILineGuardianClassifier>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1170, () => registrations.AddHostedService<InstallationAssignmentRunner>());
        if (!publicDemoExecutionProfile)
            registrations.AddSingleton<IFleetOperatorFacts, FleetOperatorFacts>();
        if (!publicDemoExecutionProfile)
            registrations.AddSingleton<FleetOperatorScope>();
        if (!publicDemoExecutionProfile)
            registrations.AddSingleton<FleetOperatorJournal>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1420, () => registrations.AddHostedService<FleetOperatorSubscriber>());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1430, () => registrations.AddHostedService<SteeringCaseSubscriber>());
    }
}
