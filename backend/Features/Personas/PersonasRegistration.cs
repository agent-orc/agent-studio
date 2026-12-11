namespace AgentStudio.Personas;

internal static class PersonasRegistration
{
    internal static void AddPersonas(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        // Persona team PT-1: built-in catalogue and per-workspace activations.
        registrations.AddSingleton<PersonaCatalogue>(_ => new PersonaCatalogue());
        registrations.AddSingleton<SteeringScopeResolver>();
        registrations.AddSingleton<SteeringEvidence>();
        registrations.AddSingleton<SteeringCaseLedger>();
        registrations.AddSingleton<ISteeringProjectRevision, GitSteeringProjectRevision>();
        registrations.AddSingleton<ISteeringRevisionHistory, GitSteeringRevisionHistory>();
        registrations.AddSingleton<SteeringCaseCards>();
        registrations.AddSingleton<PersonaActivationStore>();
        registrations.AddSingleton<PersonaSchedulingService>();
        registrations.AddSingleton<PersonaNotesService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1435, () => registrations.AddHostedService<PersonaNotesWorker>());
        registrations.AddSingleton<PersonaItemStore>();
        registrations.AddSingleton<PersonaManagerService>();
        registrations.AddSingleton<PersonaProposalLifecycle>();
        registrations.AddSingleton<PersonaReportStore>();
        registrations.AddSingleton<PersonaHistory>();
        registrations.AddSingleton<DepartmentSources>();
        registrations.AddSingleton<PersonaGoals>();
        registrations.AddSingleton<PersonaGoalDecisionStore>();
        registrations.AddSingleton<PersonaReportRatingStore>();
        registrations.AddSingleton<OpsPostureSnapshotStore>();
        registrations.AddSingleton<PersonaOccurrenceService>();
        registrations.AddSingleton<PersonaSweepCoordinator>();
        registrations.AddSingleton<FleetDiagnosisGrounds>();
        registrations.AddSingleton<InstallationModelWatch>();
        registrations.AddSingleton<InstallationDuties>();
        registrations.AddSingleton(sp => new InstallationChiefOfStaff(
            sp.GetRequiredService<InstallationModelWatch>(), sp.GetRequiredService<AccessSecurityStore>(),
            sp.GetRequiredService<PersonaSchedulingService>(), sp.GetRequiredService<DecisionDeskReadModel>(),
            sp.GetRequiredService<DecisionDeskJournal>(), sp.GetRequiredService<OperatorCoordinationStore>(),
            sp.GetRequiredService<AgentStudio.Magazine.MagazineStore>(),
            sp.GetRequiredService<ILogger<InstallationChiefOfStaff>>()));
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
            registrations.AddHttpClient(AgentStudio.Personas.InstallationAssignmentModel.ClientName, client =>
                client.Timeout = TimeSpan.FromMinutes(3))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        });
        registrations.AddSingleton<ModelWatchInventory>();
        registrations.AddSingleton<ModelWatchSources>();
        registrationOrder.Add(30, () =>
        {
            registrations.AddHttpClient(AgentStudio.Personas.ModelWatchSources.HttpClientName, client =>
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
