namespace AgentStudio.Gates;

internal static class GatesRegistration
{
    internal static void AddGates(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        IHostEnvironment hostEnvironment,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<TaskGateCancellationRegistry>();
        registrations.AddSingleton<GateSlotUsageTracker>();
        registrationOrder.Add(270, () => registrations.AddHostedService<AuthorCheckProtectedWorkPublisher>());
        registrations.AddSingleton(sp => new GateCapacitySettings(
            sp.GetRequiredService<IConfiguration>(),
            Path.Combine(AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "settings"),
                "gate-capacity.json"),
            sp.GetRequiredService<AgentStudio.Security.ControlPlaneAuditLog>()));
        registrations.AddSingleton<GateDurationHistory>();
        registrations.AddSingleton(sp => new PullGateStore(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "pull-gates"),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<GateCapacitySettings>()));
        registrations.AddSingleton(sp => new BatchGateStore(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "batch-gates")));
        registrations.AddSingleton<ActiveBatchMemberGuard>();
        registrations.AddSingleton<BatchIsolationGuard>();
        registrations.AddSingleton(sp => new BatchGateLeaseService(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "batch-gate-leases")));
        registrations.AddSingleton<RefMutationLeaseService>();

        // AGT-3055: BatchGate:Execution=claimed opts the batch suite into claimable
        // gate work; unset keeps the SSH bridge. The claimed subject lives where runner
        // gate claims land: the standalone Task Server when the versioned plane is
        // proxied, else the monolith gate store.
        AgentStudio.Gates.ClaimedBatchGateRunner.Mode(hostConfiguration);
        registrations.AddSingleton<IBatchGateSubjectAuthority>(sp =>
            TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                ? new TaskServerBatchGateSubjectAuthority(() => sp
                    .GetRequiredService<IHttpClientFactory>().CreateClient(TaskServerPlaneProxy.ClientName))
                : new MonolithBatchGateSubjectAuthority(
                    sp.GetRequiredService<AgentStudio.Runner.MonolithGateStore>()));
        registrations.AddSingleton<ClaimedBatchGateRunner>();
        registrations.AddSingleton<BatchGatePilotService>();
        registrations.AddSingleton<GateEconomicsProjection>();
        registrations.AddSingleton(sp => new TestQuarantineStore(
            Path.Combine(sp.GetRequiredService<AgentStudio.Integration.PostMergeRunStore>().Root, "..", "test-quarantines")));
        registrations.AddSingleton<BatchGateAdvisorService>();
        registrations.AddSingleton(sp => new BatchIntegrationReservationService(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"],
                "batch-push-reservations"),
            timeProvider: sp.GetRequiredService<TimeProvider>(),
            alertAfter: TimeSpan.FromMinutes(Math.Clamp(
                hostConfiguration.GetValue<int?>("BatchGate:PendingPushAlertMinutes") ?? 3,
                1, 24 * 60))));
        registrations.AddSingleton<ILintScssRunner,
            RemoteRequiredLintScssRunner>();

        // AGT-3792: the one gate host health state. Gate transport attempts, the
        // orphan sweep and the batch gate report to it; the SSH probe checks an
        // unreachable host with backoff instead of a gate run.
        registrations.AddSingleton<SshGateHostProbe>();
        registrations.AddSingleton<IGateHostProbe>(sp => sp.GetRequiredService<SshGateHostProbe>());
        registrations.AddSingleton(sp => new GateHostOutageMonitor(
            sp.GetRequiredService<TimeProvider>(), sp.GetService<IGateHostProbe>(),
            sp.GetRequiredService<IConfiguration>().GetValue<int?>(
                AgentStudio.OrchestrationDecisions.GateHostOutagePolicy.UnreachableAfterConfigKey)
                ?? AgentStudio.OrchestrationDecisions.GateHostOutagePolicy.DefaultUnreachableAfterFailures));
        registrations.AddSingleton<RemoteGateTransport>();
        registrationOrder.Add(830, () => registrations.AddHostedService<RemoteGateOrphanSweepService>());
        registrations.AddSingleton<PullGateTransport>();
        registrations.AddSingleton<ConventionalGateTransport>();
        registrations.AddSingleton(new QuickCheckOutputStore(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "quick-checks")));
        registrations.AddSingleton<QuickCheckTransport>();
        registrations.AddSingleton<GateShardTimingStore>();
        // AGT-3232: the conventional pull-or-SSH transport stays the primary gate host;
        // a subject that declares a sharded suite also spreads shards across
        // RemoteGate:ShardHosts (SSH) with a free slot.
        registrations.AddSingleton<ShardedRemoteGateTransport>();
        // DP-S4: RemoteGate:Transport selects the SSH bridge (default), a claimed
        // canary, or claimed merge/promotion/batch gates at the Task Server. An unknown
        // mode, or a claimed mode without TaskServer:BaseUrl, fails closed here.
        AgentStudio.Gates.GateTransportSelectionPolicy.Mode(hostConfiguration,
            TaskServerPlaneProxy.IsConfigured(hostConfiguration));
        registrations.AddSingleton(sp => new ClaimedGateCanaryLedger(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "claimed-gate-canary"),
            sp.GetRequiredService<IConfiguration>()));
        registrations.AddSingleton<ClaimedGateTransport>();
        registrations.AddSingleton<GateTransportSelector>();
        registrations.AddSingleton<IRemoteGateTransport>(services =>
            services.GetRequiredService<GateTransportSelector>());
        registrations.AddSingleton(sp => new GateRunLedger(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "gate-run-ledger"),
            logger: sp.GetRequiredService<ILogger<GateRunLedger>>(),
            structure: sp.GetRequiredService<AgentStudio.Management.StructureHistoryBuffer>(),
            history: sp.GetRequiredService<TestRuns.FullCheckRecorder>(),
            checks: sp.GetRequiredService<TestRuns.FullCheckStore>()));
        registrations.AddSingleton<RemoteBuildTestGateRunner>();
        // AGT-3856: while a batch gate runs, at most one other full suite starts.
        registrations.AddSingleton<BatchLaneAdmission>(sp =>
            new BatchLaneAdmission(
                logger: sp.GetRequiredService<ILogger<BatchLaneAdmission>>()));
        registrations.AddSingleton<IBuildTestGateRunner>(sp =>
            new LedgeredBuildTestGateRunner(
                new BatchLaneAdmissionGateRunner(
                    sp.GetRequiredService<RemoteBuildTestGateRunner>(),
                    sp.GetRequiredService<BatchLaneAdmission>()),
                sp.GetRequiredService<GateRunLedger>(),
                sp.GetRequiredService<BatchGateStore>(),
                sp.GetRequiredService<ILogger<LedgeredBuildTestGateRunner>>()));
        registrations.AddSingleton<PreMainTestGate>();
        registrations.AddSingleton<PreDevelopBuildGate>();
        registrations.AddSingleton<FailureInterventionService>();

        // AGT-2824: a gate environment failure rolls the merge back and says it will
        // be retried. The accepted-integration backstop only re-drives accepted cards
        // and the acceptance rail only reacts to conflict-skipped, so the bounded
        // ladder that actually performs that retry lives in its own service. It replays
        // the integration for the unchanged delivery SHA and never starts a review.
        registrations.AddSingleton<GateEnvironmentRetryService>();

        // AGT-3009: a red merge gate is classified (environment, product, integration
        // branch, undecidable) and routed by the delivery-chain reconciler before it may
        // park. The fingerprint counter is the Task Server store the cause breaker reads;
        // without a standalone Task Server it is the local store (AGT-5420).
        if (TaskServerPlaneProxy.IsConfigured(hostConfiguration))
            registrations.AddSingleton<IGateFailureFingerprintCounter,
                TaskServerGateFailureFingerprintCounter>();
        else
        {
            registrations.AddSingleton<FailureFingerprintStore>();
            registrations.AddSingleton<LocalFailureFingerprints>();
            registrations.AddSingleton<IGateFailureFingerprintCounter,
                LocalGateFailureFingerprintCounter>();
        }
        registrations.AddSingleton<GateFailureRouter>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1140, () => registrations.AddHostedService<GateEnvironmentRetryHostedService>());
    }
}
