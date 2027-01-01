namespace AgentStudio.Cli;

internal static class CliRegistration
{
    internal static void WarnIfLegacyGeminiPathConfigured(IConfiguration configuration, ILogger logger)
    {
        if (configuration["GeminiCli:Path"] is not null)
        {
            logger.LogWarning("GeminiCli:Path is retired and ignored. Use AntigravityCli:Path to configure agy.");
        }
    }

    internal static void AddCli(
        this IServiceCollection registrations,
        IHostEnvironment hostEnvironment,
        bool underTestHost,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<CliEnvironment>();
        registrations.AddSingleton<CodexModelDiscovery>();
        registrations.AddSingleton<ClaudeModelDiscovery>();
        // The per-CLI execution engines: one concrete GenericCliExecutionService per
        // CLI, parameterized by a CliBehavior from BuiltInCliBehaviors. Keyed by CLI
        // type so the router + the Claude-specific consumers (orchestrator runner,
        // session-info endpoint) resolve the exact engine. The log category is kept
        // stable (per-CLI) via a named logger so existing log filters still match.
        registrations.AddKeyedSingleton<GenericCliExecutionService>(CliTypes.Claude, (sp, _) =>
        {
            var cli = GenericCliExecutionService.ForClaude(
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("ClaudeCliService"),
                sp.GetRequiredService<IConfiguration>(),
                sp.GetService<CliUsageParserRegistry>(),
                sp.GetService<ICliModelRegistry>(),
                sp.GetService<ClaudeModelDiscovery>());
            cli.ModelCalls = sp.GetRequiredService<ModelInvocationPublisher>();
            return cli;
        });
        registrations.AddKeyedSingleton<GenericCliExecutionService>(CliTypes.Codex, (sp, _) =>
        {
            var cli = GenericCliExecutionService.ForCodex(
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("CodexCliService"),
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<CodexModelDiscovery>(),
                sp.GetRequiredService<CliUsageParserRegistry>(),
                sp.GetRequiredService<ICliModelRegistry>());
            cli.ModelCalls = sp.GetRequiredService<ModelInvocationPublisher>();
            return cli;
        });
        registrations.AddKeyedSingleton<GenericCliExecutionService>(CliTypes.Gemini, (sp, _) =>
        {
            var cli = GenericCliExecutionService.ForAntigravity(
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("AntigravityCliService"),
                sp.GetRequiredService<IConfiguration>());
            cli.ModelCalls = sp.GetRequiredService<ModelInvocationPublisher>();
            return cli;
        });
        registrations.AddSingleton<ClaudeSessionInspector>();
        registrations.AddSingleton<CliRouter>(sp => new CliRouter(
            sp.GetRequiredKeyedService<GenericCliExecutionService>(CliTypes.Claude),
            sp.GetRequiredKeyedService<GenericCliExecutionService>(CliTypes.Codex),
            sp.GetRequiredKeyedService<GenericCliExecutionService>(CliTypes.Gemini)));
        registrations.AddSingleton<SessionToTaskIndex>();
        registrations.AddSingleton<SessionRegistry>();
        registrations.AddSingleton<ICliModelRegistry, CliModelRegistry>();
        registrations.AddSingleton<ICliUsageParser, ClaudeUsageParser>();
        registrations.AddSingleton<ICliUsageParser, CodexUsageParser>();
        registrations.AddSingleton<CliUsageParserRegistry>();
        // Central step-call dispatch: the concrete Claude runner is wrapped by the
        // PromptLoggingCliOneShot decorator so every one-shot step prompt (aspects,
        // code-review-grade, orchestrator-decision, drift, ...) is captured raw into
        // the task's .metadata/prompts.jsonl when the call site sets JobFolderPath +
        // StepId. ICliOneShot resolves to the decorator; the registry enumerates it.
        registrations.AddSingleton<StepPromptLog>();
        registrations.AddSingleton<ClaudeOneShot>();
        registrations.AddSingleton<CodexOneShot>();
        registrations.AddSingleton<CombinedOneShotJobs>();
        registrations.AddSingleton<ICliOneShot>(sp =>
            new PromptLoggingCliOneShot(
                !SecurityProfiles.IsLocal(sp.GetRequiredService<IConfiguration>())
                ? new RemoteCliOneShot(CliTypes.Claude,
                    sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IConfiguration>(),
                    sp.GetService<AdHocUsageRecorder>(), combinedJobs:
                        TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                            ? null : sp.GetRequiredService<CombinedOneShotJobs>(),
                    requestContext: sp.GetRequiredService<IHttpContextAccessor>(),
                    modelCalls: sp.GetRequiredService<ModelInvocationPublisher>())
                :
                new LoadAwareCliOneShot(
                    sp.GetRequiredService<ClaudeOneShot>(),
                    sp.GetRequiredService<AgentStudio.Runner.ILoadThrottleGate>(),
                    sp.GetRequiredService<ILogger<LoadAwareCliOneShot>>()),
                sp.GetRequiredService<StepPromptLog>()));
        registrations.AddSingleton<ICliOneShot>(sp =>
            new PromptLoggingCliOneShot(
                !SecurityProfiles.IsLocal(sp.GetRequiredService<IConfiguration>())
                ? new RemoteCliOneShot(CliTypes.Codex,
                    sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IConfiguration>(),
                    sp.GetService<AdHocUsageRecorder>(), combinedJobs:
                        TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                            ? null : sp.GetRequiredService<CombinedOneShotJobs>(),
                    requestContext: sp.GetRequiredService<IHttpContextAccessor>(),
                    modelCalls: sp.GetRequiredService<ModelInvocationPublisher>())
                :
                new LoadAwareCliOneShot(
                    sp.GetRequiredService<CodexOneShot>(),
                    sp.GetRequiredService<AgentStudio.Runner.ILoadThrottleGate>(),
                    sp.GetRequiredService<ILogger<LoadAwareCliOneShot>>()),
                sp.GetRequiredService<StepPromptLog>()));
        registrations.AddSingleton<OneShotHostAvailability>();
        registrations.AddSingleton<CliOneShotRegistry>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1480, () => registrations.AddHostedService<CleanContextRetentionHostedService>());

        // Quota probes: each CLI gets its own probe instance, all surfaced through QuotaService.
        registrations.AddSingleton<IQuotaProbe, ClaudeQuotaProbe>();
        registrations.AddSingleton<IQuotaProbe, CodexQuotaProbe>();
        registrations.AddSingleton<IQuotaProbe, AntigravityQuotaProbe>();
        registrations.AddSingleton<QuotaCacheStore>();
        registrations.AddSingleton<QuotaHistoryStore>();
        registrations.AddSingleton<ModelSelectionLedger>();
        registrations.AddSingleton<CliVersionTracker>();
        registrations.AddSingleton<NpmGlobalInstaller>();
        registrations.AddSingleton<LocalCliRepairService>();
        registrations.AddSingleton<QuotaService>();

        // Device sign-in and Git setup sessions are volatile; the monolith audits only the code-free outcome.
        registrations.AddSingleton(services =>
        {
            var audit = services.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.HostSetup.DeviceLogin");
            return new AgentStudio.TaskServer.Contracts.DeviceLoginSessions(services.GetRequiredService<TimeProvider>(),
                (request, actor, _) =>
                {
                    audit.LogInformation("Device sign-in {Result}: host {HostId}, provider {Provider}, actor {Actor}",
                        request.Status, request.HostId, request.Provider, actor);
                    return Task.CompletedTask;
                });
        });
        if (!hostEnvironment.IsEnvironment("Test") && !underTestHost)
            registrationOrder.Add(1580, () => registrations.AddHostedService<CliVersionMonitorHostedService>());
        registrations.AddSingleton<CliQuotaCapsService>();
        registrations.AddSingleton<CliQuotaWaitPolicyService>();
        registrations.AddSingleton<CliFallbackPreferenceService>();
        registrations.AddSingleton<ModelSelectionEffectiveService>();
        registrations.AddSingleton<IModelEquivalenceCatalog, ModelEquivalenceCatalog>();
        registrations.AddSingleton<CliQuotaFallbackService>();
        registrations.AddSingleton<ModelSelectionPolicyStore>();
        // MS-5: one selection service decides CLI, model and thinking level for every
        // launch path; QuotaAdmissionService is its legacy adapter until MS-6.
        registrations.AddSingleton<IModelSelectionLedger>(sp =>
            new LoggingModelSelectionLedger(
                sp.GetRequiredService<ILogger<LoggingModelSelectionLedger>>(),
                sp.GetRequiredService<IConfiguration>(),
                ledger: sp.GetRequiredService<ModelSelectionLedger>()));
        registrations.AddSingleton<ProviderRoutingHealth>();
        registrations.AddSingleton<ModelRoutingDrill>();
        registrations.AddSingleton<CardMoveStore>();
        registrations.AddSingleton<CardMoveService>();
        registrations.AddSingleton<DistributionFeed>();
        registrations.AddSingleton<StepMoveService>();
        registrations.AddSingleton<ResetTailAllowanceService>();
        // TaskScannerService depends on the one-shot registry, which itself uses selection.
        // Resolve card facts only when an actual coding selection needs them.
        registrations.AddSingleton<Func<CardMoveService>>(sp => () => sp.GetRequiredService<CardMoveService>());
        if (!underTestHost && !publicDemoExecutionProfile) registrationOrder.Add(1585, () => registrations.AddHostedService<CardMoveExpiryService>());
        // AGT-5246: distribution rounds and their quota signals; the mode switch starts at off.
        registrations.AddSingleton<IDistributionRoundInputs, DistributionRoundInputs>();
        registrations.AddSingleton<IDistributionMoveApplier, DistributionMoveApplier>();
        registrations.AddSingleton<DistributionRoundService>();
        registrations.AddSingleton<Func<DistributionRoundService>>(sp => () => sp.GetRequiredService<DistributionRoundService>());
        registrationOrder.Add(1365, () => registrations.AddSingleton<AgentStudio.Operator.IOperatorDecisionFactSource, QuotaDistributionSignalSource>());
        if (!underTestHost && !publicDemoExecutionProfile) registrationOrder.Add(1586, () => registrations.AddHostedService<DistributionRoundHostedService>());
        // AGT-5249: fit outcomes and the monthly fit table proposals; nothing edits the table file.
        registrations.AddSingleton<IFitOutcomeSource, FitOutcomeSource>();
        registrations.AddSingleton<FitOutcomeService>();
        if (!underTestHost && !publicDemoExecutionProfile) registrationOrder.Add(1587, () => registrations.AddHostedService<FitOutcomeHostedService>());
        registrations.AddSingleton<ModelSelectionService>();
        registrations.AddSingleton<IModelSelectionService>(sp =>
            sp.GetRequiredService<ModelSelectionService>());
        registrations.AddSingleton(sp =>
            new QuotaAdmissionService(sp.GetRequiredService<IModelSelectionService>()));
        registrations.AddSingleton<QuotaAdmissionRecorder>();

        // F22: server-rendered conversation projection. The projector serves the
        // GET /api/tasks/{id}/conversation endpoint and (when the feature flag is
        // on) broadcasts deltas over TaskHub. Sources are registered so the
        // IEnumerable<IConversationEventSource> ctor gets a deterministic order.
        registrations.AddSingleton<IMarkdownRenderer, MarkdigRenderer>();
    }
}
