using AgentStudio.Diagnostics;
using AgentStudio.DecisionRecords;
using AgentStudio.Dispatch;
using AgentStudio.Operator;
using AgentStudio.Magazine;
using AgentStudio.Deploy;
using AgentStudio.GitHubApp;
using AgentStudio.Projects.HostedGit;
using AgentStudio.Management;
using AgentStudio.Improvements;
using AgentStudio.Integration;
using AgentStudio.Search;
using AgentStudio.Design;
using AgentStudio.Quota;
using AgentStudio.Telemetry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.QualityStudio;

namespace AgentStudio.Host;

/// <summary>
/// Composition root for all HTTP routes. <see cref="Program"/> calls
/// <see cref="MapAllEndpoints"/> once at startup; this method does
/// nothing on its own beyond delegating to the per-feature mappers
/// in <see cref="AgentStudio.Tasks"/> and the sibling
/// classes in this namespace. Splitting the routes by feature keeps
/// each file under ~150 lines and makes "where is the handler for
/// X" answerable in one grep.
/// </summary>
public static class EndpointMapping
{
    public static void MapAllEndpoints(this WebApplication app)
    {
        var mapsLocalV1 = MapsLocalV1(app.Configuration);
        if (!mapsLocalV1) app.MapTaskServerPlaneProxy();
        else app.MapModelCallLedgerProxy();
        app.MapAccessSecurityEndpoints();
        app.MapRouteUsageEndpoints();
        app.MapSecurityPostureEndpoints();
        app.MapHostCertificateEndpoints();
        app.MapHostOperationEndpoints();
        app.MapQualityStudioEndpoints();
        app.MapWorkloadIdentityEndpoints();
        app.MapStudioHostIdentity();
        app.MapSecretEndpoints();
        app.MapPullGateEndpoints();
        app.MapGateCapacityEndpoints();
        var tasks = app.MapGroup("/api/tasks")
            .AddEndpointFilter<TaskOperationTimingFilter>()
            .AddEndpointFilter<OperatorAttentionFilter>();
        tasks.MapTaskCrudEndpoints();
        tasks.MapTaskAttentionEndpoints();
        tasks.MapTaskCoreEndpoint();
        tasks.MapTaskDetailResources();
        tasks.MapShortBriefEndpoints();
        tasks.MapBriefCheckTaskEndpoints();
        tasks.MapBatchMoveEndpoints();
        tasks.MapAcceptanceReadinessEndpoints();
        tasks.MapTaskFilesEndpoints();
        tasks.MapTaskRunnerEndpoints();
        tasks.MapTaskGitEndpoints();
        tasks.MapTaskClaudeEndpoints();
        tasks.MapTaskReviewEvidenceEndpoints();
        tasks.MapHumanReviewDecisionEndpoints();
        tasks.MapTaskReviewObservationEndpoints();
        tasks.MapTaskExternalCompletionEndpoints();
        tasks.MapTaskCodeReviewEndpoints();
        tasks.MapReviewProjectionEndpoints();
        tasks.MapCardTestsEndpoints();
        tasks.MapCardStructureEndpoints();
        tasks.MapCardFiguresEndpoints();
        tasks.MapCardTeamEndpoints();
        tasks.MapTaskRegressionRadarEndpoints();
        tasks.MapTaskPipelineEndpoints();
        tasks.MapTaskMergeEndpoints();
        tasks.MapTaskIntegrationRecordEndpoints();
        app.MapExternalPublishedVerificationEndpoints();
        app.MapOperatorCandidateVerificationEndpoints();
        tasks.MapTaskDeliveryClaimEndpoint();
        tasks.MapTaskIntegrationRecoveryEndpoints();
        tasks.MapTaskIntegrationRetryEndpoints();
        tasks.MapTaskReviewRetryEndpoints();
        tasks.MapTaskFailureContinuationEndpoints();

        app.MapCompletedLaneAuditEndpoints();
        app.MapDeliveryClaimEndpoints();
        app.MapParkedCardEndpoints();
        app.MapPickupHoldEndpoints();
        app.MapRunnerEndpoints();
        app.MapRemoteQueueStarvationEndpoints();
        app.MapAutoReviewQueueEndpoints();
        app.MapAdaptiveReviewParallelismEndpoints();
        app.MapCodingYieldEndpoints();
        app.MapAcceptedIntegrationBackstopEndpoints();
        app.MapAcceptanceRailEndpoints();
        app.MapWatcherEndpoints();
        app.MapOperatorEndpoints();
        app.MapOperatorCapacityEndpoints();
        app.MapOperatorNowEndpoints();
        app.MapOperatorCardBriefEndpoints();
        app.MapOperatorPushEndpoints();
        app.MapProjectBriefEndpoints();
        app.MapServersBriefEndpoints();
        AgentStudio.Journal.JournalEndpoints.MapJournalEndpoints(app);
        app.MapCodingCapacityEndpoints();
        app.MapClaimDecisionEndpoints();
        app.MapOperatorHostsEndpoints();
        app.MapRuntimeCompatibilityEndpoints();
        app.MapOperatorBackupEndpoints();
        app.MapOperatorLogEndpoints();
        app.MapOperatorAdmission();
        app.MapMagazineEndpoints();
        app.MapModelCallUsageReportEndpoints();
        app.MapDeployPreflightEndpoints();
        app.MapOrchestratorSessionEndpoints();
        app.MapOrchestratorContextEndpoints();
        app.MapOrchestrationRolloutEndpoints();
        app.MapLeaseEndpoints();
        app.MapAttemptAuthorityEndpoints();
        app.MapCredentialInventoryEndpoints();
        if (mapsLocalV1)
        {
            app.MapV1ReviewPlaneEndpoints();
            app.MapRunnerCleanContextEndpoints();
            app.MapReviewVerifyReceiptEndpoints();
            app.MapCombinedOneShotJobEndpoints();
            app.MapReviewPackagePlaneEndpoints();
            app.MapMonolithOrchestrationEndpoints();
            app.MapMonolithGateEndpoints();
            app.MapFailureFingerprintEndpoints();
            app.MapGitHubAppEndpoints();
            app.MapHostSetupEndpoints();
        }
        // Studio keeps the decision receipt plane in both profiles. With a
        // standalone Task Server, rule and host-occurrence routes refuse with 409.
        app.MapOrchestratorDecisionEndpoints(proxyProfile: !mapsLocalV1);
        app.MapDecisionRuleEndpoints(proxyProfile: !mapsLocalV1);
        app.MapIntegrationLeaseEndpoints();
        app.MapLogIngestionEndpoints();
        app.MapRunnerEventIngestionEndpoints();
        app.MapDemoReplayEndpoints();
        app.MapArtifactIngestionEndpoints();
        app.MapRegistryEndpoints();
        app.MapHostedGitEndpoints();
        if (SecurityProfiles.IsLocal(app.Configuration))
        {
            app.MapLocalFirstRunRepositoryEndpoints();
            app.MapLocalFirstRunGitSetupEndpoints();
        }
        if (!SecurityProfiles.IsPublicDemo(app.Configuration))
            app.MapProjectServerCheckoutEndpoints();
        app.MapWorkspaceEndpoints();
        app.MapWorkspaceSettingsEndpoints();
        app.MapWorkspaceQuotaEndpoints();
        AgentStudio.TeamMembers.TeamMemberEndpoints.MapTeamMemberEndpoints(app);
        AgentStudio.TeamMembers.TeamDefinitionEndpoints.MapTeamDefinitionEndpoints(app);
        AgentStudio.TeamMembers.TeamDefinitionEditorEndpoints.MapTeamDefinitionEditorEndpoints(app);
        AgentStudio.TeamMembers.TeamPortraitEndpoints.MapTeamPortraitEndpoints(app);
        AgentStudio.TeamMembers.TeamTemplateEndpoints.MapTeamTemplateEndpoints(app);
        AgentStudio.TeamMembers.SkillLibraryEndpoints.MapSkillLibraryEndpoints(app);
        AgentStudio.TeamMembers.ProjectSkillPinEndpoints.MapProjectSkillPinEndpoints(app);
        AgentStudio.TeamMembers.SkillLibraryEndpoints.MapWorkspaceSkillEndpoints(app);
        AgentStudio.TeamMembers.InstallationModelWatchEndpoints.Map(app);
        AgentStudio.TeamMembers.InstallationDutyEndpoints.Map(app);
        AgentStudio.TeamMembers.InstallationAssignmentEndpoints.Map(app);
        AgentStudio.TeamMembers.InstallationTeamEndpoints.Map(app);
        app.MapProjectSettingsEndpoints();
        app.MapGreenDeployReleaseSettingEndpoints();
        app.MapStepRouteEndpoints();
        app.MapDispatchEndpoints();
        app.MapOperatorBatchTriageEndpoints();
        app.MapProjectCheckoutEndpoints();
        app.MapCrashRecoveryEndpoints();
        app.MapProjectRegressionRadarEndpoints();
        app.MapProjectDocsEndpoints();
        app.MapDossierAuthoringEndpoints();
        AgentStudio.Goals.GoalEndpoints.MapGoalEndpoints(app);
        AgentStudio.StudioData.ProjectRuleEndpoints.MapProjectRuleEndpoints(app);
        AgentStudio.StudioData.ChatArtifactEndpoints.MapChatArtifactEndpoints(app);
        AgentStudio.FocusGraph.FocusGraphEndpoints.MapFocusGraphEndpoints(app);
        app.MapBriefCheckProjectEndpoints();
        app.MapStudioDecisionEndpoints();
        app.MapStudioChangeEffectEndpoints();
        app.MapStudioChangeComparisonEndpoints();
        app.MapStudioRevertProposalEndpoints();
        app.MapStudioVersionEndpoints();
        AgentStudio.Milestones.MilestoneEndpoints.MapMilestoneEndpoints(app);
        AgentStudio.CodeQuality.CodeQualityEndpoints.MapCodeQualityEndpoints(app);
        AgentStudio.MorningRound.MorningRoundEndpoints.MapMorningRoundEndpoints(app);
        AgentStudio.Speech.GeminiEndpoints.MapGeminiEndpoints(app);
        AgentStudio.MorningRound.RoundSpeechEndpoints.MapRoundSpeechEndpoints(app);
        AgentStudio.Speech.SpeechEndpoints.MapSpeechEndpoints(app);
        AgentStudio.DailyUpdate.DailyUpdateEndpoints.MapDailyUpdateEndpoints(app);
        AgentStudio.Benchmarks.BenchRunEndpoints.MapBenchRunEndpoints(app);
        AgentStudio.TeamMembers.DesignWalkEndpoints.MapDesignWalkEndpoints(app);
        AgentStudio.TeamMembers.ChangeImpactEndpoints.MapChangeImpactEndpoints(app);
        app.MapProjectProposalEndpoints();
        app.MapWikiGradingEndpoints();
        app.MapWikiPublicationEndpoints();
        app.MapProjectSteeringDocsEndpoints();
        app.MapSkillReadinessEndpoints();
        app.MapSecurityReviewEndpoints();
        app.MapDesignSurfaceEndpoints();
        app.MapProjectTokenUsageEndpoints();
        app.MapReviewStatisticsEndpoints();
        app.MapReviewObservationEndpoints();
        app.MapReviewPackageEndpoints();
        app.MapUsageCockpitEndpoints();
        app.MapTokenAnalysisEndpoints();
        app.MapPipelineHealthEndpoints();
        app.MapGateEconomicsEndpoints();
        app.MapPostMergeRunEndpoints();
        app.MapPostMergeStopEndpoints();
        app.MapTestQuarantineEndpoints();
        AgentStudio.TeamMembers.LineGuardianEndpoints.MapLineGuardianEndpoints(app);
        app.MapOperatorSweepEndpoints();
        app.MapPostWorkEndpoints();
        app.MapFailureInterventionEndpoints();
        app.MapCauseBreakerEndpoints();
        app.MapTokenPricingEndpoints();
        app.MapModelMigrationProjectEndpoints();
        app.MapReviewDecisionsEndpoints();
        app.MapProjectSnapshotEndpoints();
        app.MapProjectOperatorDashboardEndpoints();
        app.MapDeployEndpoints();
        app.MapDeployRecordEndpoints();
        app.MapStudioVersionStartEndpoints();
        app.MapInstanceDeployEndpoints();
        app.MapQuickMasterEndpoints();
        app.MapProdPromotionEndpoints();
        app.MapStudioReleasesEndpoints();
        app.MapProductStateEndpoints();
        app.MapProjectPipelineDefinitionEndpoints();
        app.MapEnvironmentHealthEndpoints();
        app.MapHostedVolumeBackupEndpoints();
        app.MapManagedDatabaseEndpoints();
        if (app.Configuration.GetValue<bool?>("Telemetry:Enabled") != false)
            app.MapTelemetryEndpoints();
        app.MapProjectCycleTimeEndpoints();
        app.MapImprovementLossEndpoints();
        app.MapProjectBugsEndpoints();
        app.MapTestRunEndpoints();
        app.MapImpactedTestsEndpoints();
        app.MapProjectGraphEndpoints();
        app.MapPublishEndpoints();
        if (SecurityProfiles.IsLocal(app.Configuration)) app.MapFilesystemLayerEndpoints();
        app.MapSystemEndpoints();
        AgentStudio.Readiness.ServerReadinessEndpoints.MapServerReadinessEndpoints(app);
        AgentStudio.Diagnostics.HostRecovery.HostRecoveryEndpoints.MapHostRecoveryEndpoints(app);
        app.MapCliEndpoints();
        if (SecurityProfiles.IsLocal(app.Configuration)) app.MapDevToolsEndpoints();
        if (SecurityProfiles.IsLocal(app.Configuration)) app.MapUpdateServiceTokenEndpoints();
        app.MapAdminConfigEndpoints();
        AgentStudio.Instructions.InstructionEndpoints.MapInstructionEndpoints(app);
        app.MapGitTelemetryAdminEndpoints();
        app.MapBoardSourceEndpoints();
        app.MapBranchSweepEndpoints();
        app.MapSupervisorEndpoints();
        if (SecurityProfiles.IsLocal(app.Configuration)) app.MapDiagnosticsEndpoints();
        app.MapApiStallEndpoints();
        app.MapApiLatencyEndpoints();
        app.MapApiMemoryEndpoints();
        app.MapPageSpeedEndpoints();
        app.MapCpuSampleEndpoints();
        if (SecurityProfiles.IsLocal(app.Configuration)) app.MapInternalProbeEndpoints();
        app.MapTitleGenerationEndpoints();
        app.MapPromptEnhancementEndpoints();
        app.MapAdHocUsageEndpoints();
        app.MapBusEndpoints();
        app.MapRuntimeEventEndpoints();
        app.MapClientEndpoints();
        app.MapAnalysisReportEndpoints();
        app.MapDriftReportEndpoints();
        app.MapTagEndpoints();
        app.MapAreaEndpoints();
        app.MapTagMaintenanceEndpoints();
        app.MapAutoTaggingEndpoints();
        app.MapProjectChatEndpoints();
        app.MapConceptDocsEndpoints();
        app.MapGlobalSearchEndpoints();
        // Interim v1 adapters such as AGT-2325's review plane must remain
        // inside this ownership branch. Never mount a local v1 writer beside
        // the standalone proxy.
        if (mapsLocalV1) app.MapManagementEndpoints();
        // Environment describes this control host, so its exact read route
        // remains local even when the rest of /api/v1 is proxied.
        app.MapEnvironmentEndpoint();
    }

    internal static bool MapsLocalV1(IConfiguration configuration)
        => !TaskServerPlaneProxy.IsConfigured(configuration);
}
