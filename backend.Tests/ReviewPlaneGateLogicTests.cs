using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;

using AgentStudio.Runner;
using AgentStudio.Tasks;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

// clock-independent: the fixed delivery times only order queue entries and never meet "now".

/// <summary>
/// AGT-3100: the decisions behind the MachineBound
/// <c>AutoReviewRestartDrillTests</c>, the <c>Monolith_v1_review_plane_*</c>
/// rows of <c>RemoteRunnerEndToEndTests</c> and the AGT-3091
/// <c>ReviewSettlementReissueRaceTests</c>, without a process, socket or git
/// repository. Every gate filters <c>Category!=MachineBound</c>, so those tests
/// went red unnoticed when the behaviour below changed on purpose; this class
/// keeps the same decisions on the gate.
/// </summary>
public sealed class ReviewPlaneGateLogicTests
{
    [Theory]
    [InlineData("ToolUnavailable", true, "verification", ParkedBlockerCatalog.ReviewInfrastructureExhausted)]
    [InlineData("PreparationFailed", true, "preparation", ParkedBlockerCatalog.ReviewInfrastructureExhausted)]
    [InlineData("ProjectPreparationFailed", true, "preparation", ParkedBlockerCatalog.ReviewInfrastructureExhausted)]
    [InlineData("SnapshotUnavailable", true, "after workspace materialization", ParkedBlockerCatalog.ReviewInfrastructureExhausted)]
    [InlineData("BaselineUnavailable", true, "baseline verification", ParkedBlockerCatalog.ReviewBaselineUnavailable)]
    [InlineData("SourceUnavailable", false, "source materialization", ParkedBlockerCatalog.ReviewSourceUnavailable)]
    [InlineData("SnapshotUnavailable", false, "source materialization", ParkedBlockerCatalog.ReviewSourceUnavailable)]
    [InlineData("UnexpectedFailure", false, "unrecorded phase", ParkedBlockerCatalog.ReviewInfrastructureExhausted)]
    public void Exhausted_review_uses_the_reported_phase_and_condition(string cause, bool workspaceProven,
        string phase, string blocker)
    {
        var report = Report("ReviewInfra", CitedPath, new("build-tests", "concerns", cause, "detail")) with
        {
            FailureClassification = cause,
            Summary = "Runner diagnosis.",
        };
        if (!workspaceProven) report = report with { Workspace = report.Workspace with { TreeHash = "unknown" } };
        var park = V1ReviewPlaneEndpoints.DescribeInfrastructureExhaustion(report);
        Assert.Equal(blocker, park.Category);
        Assert.Contains(phase, park.Reason);
        Assert.Contains(cause, park.Reason);
        Assert.DoesNotContain("current integration branch", ParkedBlockerCatalog.ConditionFor(park.Category).Description);
        Assert.Equal(blocker == ParkedBlockerCatalog.ReviewSourceUnavailable,
            park.Reason.Contains("cannot be materialized", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "after workspace materialization")]
    [InlineData(true, "during clean-repeat")]
    public void Exhaustion_uses_only_command_phase_evidence_tied_to_the_terminal_cause(
        bool hasMatchingDiagnosis, string location)
    {
        const string cause = "TransientInfrastructureFailure";
        var unrelated = new Contract.ReviewCommandEvidenceDto(
            "base-check", "build-tests", "dotnet", ["test"], ResultSha, ResultSha, new string('c', 40),
            DeliveredAt.UtcDateTime, DeliveredAt.UtcDateTime, 1, null, new string('d', 64), new string('e', 64),
            Phase: "baseline");
        var matching = unrelated with
        {
            StepId = "repeat-check",
            Phase = "clean-repeat",
            Diagnosis = new(cause, 1, []),
        };
        var report = Report("ReviewInfra", CitedPath, new("build-tests", "concerns", cause, "detail")) with
        {
            FailureClassification = cause,
            Commands = hasMatchingDiagnosis ? [matching, unrelated] : [unrelated],
        };

        var park = V1ReviewPlaneEndpoints.DescribeInfrastructureExhaustion(report);

        Assert.Equal(ParkedBlockerCatalog.ReviewInfrastructureExhausted, park.Category);
        Assert.Contains(location, park.Reason);
        Assert.DoesNotContain("during baseline", park.Reason);
    }

    private const string ResultSha = "589c462f589c462f589c462f589c462f589c462f";
    private const string CitedPath = "backend/Features/Runner/ProjectRunner.cs";
    private static readonly DateTimeOffset DeliveredAt = new(2026, 10, 13, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(10);

    // ---- Report classification (AGT-2916) ----------------------------------

    /// <summary>
    /// A semantic block charges the card only when its aspect is a planned
    /// agent aspect, it names the checked evidence and the missing gap, and the
    /// evidence cites a path the delivery changed. Every other block degrades to
    /// a concern and the report settles as Pass.
    /// </summary>
    [Theory]
    [InlineData(true, CitedPath, "Preserve pending state.", "ProductFailure", "block")]
    [InlineData(false, CitedPath, "Preserve pending state.", "Pass", "block")]
    [InlineData(true, "backend/Features/Other.cs", "Preserve pending state.", "Pass", "concerns")]
    [InlineData(true, CitedPath, "none", "Pass", "concerns")]
    public void A_semantic_block_charges_the_card_only_on_a_planned_aspect_citing_a_changed_path(
        bool planned, string changedPath, string missing, string expectedOutcome, string expectedStatus)
    {
        var plan = planned ? CodeQualityPlan() : null;
        var report = Report("ProductFailure", changedPath,
            new Contract.ReviewVerdictDto("code-quality", "block", "RemoteAspectVerdict",
                "Infra crash recovery loses pending state", CitedPath, missing));

        var normalized = NormalizeLikeTheReportEndpoint(report, plan);

        Assert.Equal(expectedOutcome, normalized.Outcome);
        Assert.Equal(expectedStatus, Assert.Single(normalized.Verdicts).Status);
    }

    /// <summary>
    /// The infrastructure rows of the classification test: an aspect reply the
    /// runner could not parse is a retry of that aspect, never a coding round.
    /// </summary>
    [Theory]
    [InlineData("review:unparseable", Contract.ReviewFollowUpAction.RetryAspect)]
    [InlineData("ReviewInfra", Contract.ReviewFollowUpAction.RetryAspect)]
    [InlineData("RemoteAspectVerdict", Contract.ReviewFollowUpAction.ReviewFindingRound)]
    public void An_unparseable_aspect_reply_retries_the_aspect_instead_of_reopening_the_card(
        string classification, Contract.ReviewFollowUpAction expected)
    {
        var decision = AgentStudio.OrchestrationDecisions.ReviewFollowUpPolicy.Decide(
            [new Contract.ReviewFollowUpFinding("code-quality", "block", "Reviewer unavailable.",
                CitedPath, "Preserve pending state.", classification)],
            concernRoundsUsed: 0,
            maxConcernRounds: 1);

        Assert.Equal(expected, decision.Action);
    }

    /// <summary>
    /// A deterministic build-tests block has no planned agent aspect to cite
    /// against. It charges the card only through a failed command that passed
    /// on the merge base and failed again in the clean repeat.
    /// </summary>
    [Theory]
    [InlineData(true, "ProductFailure")]
    [InlineData(false, "Pass")]
    public void A_build_tests_block_charges_the_card_only_through_a_diagnosed_failed_command(
        bool diagnosed, string expectedOutcome)
    {
        var candidate = new Contract.ReviewCommandEvidenceDto(
            "verify-build-tests", "build-tests", "dotnet", ["test", "backend.Tests"],
            ResultSha, ResultSha, new string('c', 40),
            DeliveredAt.UtcDateTime, DeliveredAt.UtcDateTime, 1, null,
            new string('d', 64), new string('e', 64),
            BaselineSha: new string('b', 40),
            BaselineExitCode: 0,
            Diagnosis: new Contract.DeliveryFailureDiagnosisResult(
                Contract.DeliveryFailureDiagnosis.Product, 1, ["merge base passed", "clean repeat failed"]));
        var report = Report("ProductFailure", CitedPath,
            new Contract.ReviewVerdictDto("build-tests", "block", "RemoteAspectVerdict",
                "The finding persists.", CitedPath, "Fix it.")) with
        {
            Commands = diagnosed
                ? [candidate, candidate with { Phase = "clean-repeat", WorkspaceRole = "clean-repeat", Diagnosis = null }]
                : [],
        };

        Assert.Equal(expectedOutcome, NormalizeLikeTheReportEndpoint(report, plan: null).Outcome);
    }

    [Fact]
    public void Incomplete_measurements_and_uncited_verdicts_preserve_the_checkout_read_diagnostic()
    {
        var plan = CodeQualityPlan();
        const string summary = "The reviewer could not read the checkout on host 'review-host': bwrap: Operation not permitted";
        var report = Report("ReviewInfra", CitedPath,
            new Contract.ReviewVerdictDto("code-quality", "block", "RemoteAspectVerdict", "Uncited finding")) with
        {
            FailureClassification = Contract.ReviewCheckoutReadPolicy.FailureClassification,
            Summary = summary,
            Commands = [new Contract.ReviewCommandEvidenceDto(
                "verify-build-tests", "build-tests", "dotnet", ["test"],
                ResultSha, ResultSha, new string('c', 40),
                DeliveredAt.UtcDateTime, DeliveredAt.UtcDateTime, 1, null,
                new string('d', 64), new string('e', 64))],
        };

        var cited = Contract.ReviewVerdictCitationPolicy.NormalizeReport(report, ["code-quality"]);
        var normalized = MonolithTransitionAdapter.ReviewMeasurements(cited, plan);

        Assert.Equal("ReviewInfra", normalized.Outcome);
        Assert.Equal(Contract.ReviewCheckoutReadPolicy.FailureClassification, normalized.FailureClassification);
        Assert.Equal(summary, normalized.Summary);
        Assert.Equal("concerns", Assert.Single(normalized.Verdicts).Status);
    }

    // ---- Finding round continuation (AGT-3054) -----------------------------

    /// <summary>
    /// Only a delivered round opens a finding round. A pre-diagnosis worker's
    /// report is normalized to ReviewInfra but keeps its build-tests block; it
    /// escalates (AGT-3089) instead of journaling a continuation without a
    /// delivered round, which the settlement journal refuses as corrupt.
    /// </summary>
    [Theory]
    [InlineData(ReviewTerminalOutcome.ProductFailure, Contract.ReviewFollowUpAction.ReviewFindingRound, true)]
    [InlineData(ReviewTerminalOutcome.Pass, Contract.ReviewFollowUpAction.ReviewFindingRound, true)]
    [InlineData(ReviewTerminalOutcome.IntegrationBranchDefect, Contract.ReviewFollowUpAction.ReviewFindingRound, true)]
    [InlineData(ReviewTerminalOutcome.InfrastructureFailure, Contract.ReviewFollowUpAction.ReviewFindingRound, false)]
    [InlineData(ReviewTerminalOutcome.ProductFailure, Contract.ReviewFollowUpAction.ReviewConcernRound, false)]
    [InlineData(ReviewTerminalOutcome.ProductFailure, Contract.ReviewFollowUpAction.RetryAspect, false)]
    public void Only_a_delivered_round_opens_a_finding_round(
        ReviewTerminalOutcome outcome, Contract.ReviewFollowUpAction followUp, bool expected)
        => Assert.Equal(expected, RemoteReviewContinuationPolicy.OpensFindingRound(outcome, followUp));

    // ---- Claim admission and report admission of sealed plans --------------

    /// <summary>
    /// A plan <c>RemoteReviewPlanBuilder</c> builds is sealed as library
    /// version 1. The registration the end-to-end fixture sent before the
    /// review library lacks exactly the keys that left its attempts unclaimable
    /// (claim status <c>empty</c>, reason <c>unclaimable-plan-requirements</c>).
    /// </summary>
    [Fact]
    public void A_sealed_library_plan_is_claimable_only_by_a_current_review_registration()
    {
        var plan = Contract.ReviewLibraryStepPolicy.Seal(CodeQualityPlan(), ResultSha);
        var preLibrary = new HashSet<string>(StringComparer.Ordinal)
        {
            Contract.ReviewCapabilities.ReviewExecutor,
            Contract.ReviewCapabilities.BaselineComparison,
            Contract.ReviewCapabilities.DependencyPreparation,
            Contract.ReviewCapabilities.GitMaterialization,
            Contract.ReviewCapabilities.SemanticReview,
        };
        var current = new HashSet<string>(preLibrary, StringComparer.Ordinal)
        {
            Contract.ReviewCapabilities.LibraryStepV1,
            Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
            Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
        };

        Assert.False(Contract.ReviewLibraryStepPolicy.Supports(plan, preLibrary));
        Assert.Equal(
            new[]
            {
                Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
                Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
                Contract.ReviewCapabilities.LibraryStepV1,
            },
            Contract.ReviewLibraryStepPolicy.MissingCapabilities(plan, preLibrary));
        Assert.True(Contract.ReviewLibraryStepPolicy.Supports(plan, current));
    }

    /// <summary>
    /// A Pass on a sealed plan must account for every required step with the
    /// step's own envelope; a failure outcome may report without evidence.
    /// </summary>
    [Fact]
    public void A_pass_on_a_sealed_plan_needs_evidence_for_every_required_step()
    {
        var plan = Contract.ReviewLibraryStepPolicy.Seal(CodeQualityPlan(), ResultSha);
        var evidence = plan.Commands.Select(command => new Contract.ReviewCommandEvidenceDto(
                command.StepId, command.Aspect, command.FileName, command.Arguments,
                ResultSha, ResultSha, new string('c', 40),
                DeliveredAt.UtcDateTime, DeliveredAt.UtcDateTime, 0, null,
                new string('d', 64), new string('e', 64),
                ExecutionKind: command.ExecutionKind,
                LibraryStep: command.LibraryStep))
            .ToArray();

        Assert.False(Contract.ReviewLibraryStepPolicy.ValidReport(plan, [], "Pass"));
        Assert.True(Contract.ReviewLibraryStepPolicy.ValidReport(plan, [], "ReviewInfra"));
        Assert.True(Contract.ReviewLibraryStepPolicy.ValidReport(plan, evidence, "Pass"));
        Assert.False(Contract.ReviewLibraryStepPolicy.ValidReport(
            plan, [evidence[0] with { LibraryStep = null }], "Pass"));
    }

    // ---- Retry budget versus cause breaker (AGT-W57) -----------------------

    /// <summary>
    /// Three identical infrastructure failures are one cause: the third opens
    /// the breaker and parks the card instead of scheduling another retry.
    /// The bounded retry chain therefore only runs out on distinct causes.
    /// </summary>
    [Fact]
    public void Three_identical_infrastructure_failures_open_the_breaker_and_distinct_ones_keep_retrying()
    {
        var thresholds = CauseBreakerPolicy.Clamp(
            CauseBreakerPolicy.DefaultAttemptThreshold,
            CauseBreakerPolicy.DefaultCardThreshold,
            CauseBreakerPolicy.DefaultWindowHours);
        var now = DeliveredAt.UtcDateTime;
        var identical = Enumerable.Range(0, 3)
            .Select(attempt => new CauseBreakerCount("AGT-RUNNER-E2E", now.AddMinutes(attempt)))
            .ToArray();

        Assert.Equal(CauseBreakerAction.Retry,
            CauseBreakerPolicy.Decide(false, identical[..2], thresholds, now.AddMinutes(2)).Action);
        Assert.Equal(CauseBreakerAction.Open,
            CauseBreakerPolicy.Decide(false, identical, thresholds, now.AddMinutes(2)).Action);

        string[] causes = ["SnapshotUnavailable", "PreparationFailed", "BaselineUnavailable", "CommandStalled"];
        var fingerprints = causes
            .Select(cause => CauseFingerprintPolicy.Compute(
                "ReviewInfra", cause, "The immutable snapshot was unavailable.", null, CauseFingerprintPolicy.NoToolchain).Value)
            .ToArray();
        Assert.Equal(causes.Length, fingerprints.Distinct(StringComparer.Ordinal).Count());
    }

    // ---- Integration lane (AGT-2996) ---------------------------------------

    /// <summary>
    /// The lane, not the checkout's develop, follows origin. A local-only
    /// develop commit is no input at all; an unpublished lane merge that origin
    /// moved past is a divergence and parks the card as branch-sync-failed.
    /// </summary>
    [Fact]
    public void An_unpublished_lane_merge_that_origin_moved_past_parks_as_branch_sync_failed()
    {
        Assert.Equal(
            IntegrationLaneSyncAction.Diverged,
            IntegrationLanePolicy.DecideSync(new IntegrationLaneSyncState(
                "lane", "published", LaneContainsPublished: false, PublishedContainsLane: false)));
        Assert.Equal(
            RemoteDeliveryParkReason.ForCode(AcceptedIntegrationFailureCodes.BranchSyncFailed),
            RemoteDeliveryParkReason.For(MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.BranchSyncFailed,
                "Integration branch 'develop' diverged from origin.")));
    }

    // ---- AGT-3091: the coordinator re-checks at dequeue --------------------

    [Fact]
    public async Task A_queued_review_driven_delivery_that_lost_its_admission_completes_without_integrating()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var integrated = new List<string>();
        var admissible = new HashSet<string>(StringComparer.Ordinal)
        {
            "blocker", "reissued", "still-owed", "batch-member", "batch-withdrawn",
        };
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            async request =>
            {
                lock (integrated) integrated.Add(request.JobId);
                if (request.JobId == "blocker")
                {
                    entered.TrySetResult();
                    await hold.Task;
                }
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged, mergedSha: new string('c', 40));
            },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            isAdmissibleDelivery: request =>
            {
                lock (admissible) return admissible.Contains(request.JobId);
            });

        // Since AGT-5487 every queued delivery is re-checked at dequeue, also a batch member without a ReviewAttemptId.
        var blocker = coordinator.EnqueueAsync(Request("blocker", minute: 0, reviewAttemptId: null));
        await entered.Task.WaitAsync(Bounded);
        var reissued = coordinator.EnqueueAsync(Request("reissued", minute: 1, "review-reissued"));
        var stillOwed = coordinator.EnqueueAsync(Request("still-owed", minute: 2, "review-still-owed"));
        var batchMember = coordinator.EnqueueAsync(Request("batch-member", minute: 3, reviewAttemptId: null));
        var batchWithdrawn = coordinator.EnqueueAsync(Request("batch-withdrawn", minute: 4, reviewAttemptId: null));

        // One card is reissued and one batch member is taken out of review while the blocker holds the gate.
        lock (admissible)
        {
            admissible.Remove("reissued");
            admissible.Remove("batch-withdrawn");
        }
        hold.SetResult();

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, (await blocker.WaitAsync(Bounded)).Outcome);
        var refused = await reissued.WaitAsync(Bounded);
        Assert.Equal(MergeIntoIntegrationOutcome.Error, refused.Outcome);
        Assert.StartsWith(RemoteDeliveryIntegrationCoordinator.ReviewedDeliverySupersededError, refused.Error);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, (await stillOwed.WaitAsync(Bounded)).Outcome);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, (await batchMember.WaitAsync(Bounded)).Outcome);
        var withdrawn = await batchWithdrawn.WaitAsync(Bounded);
        Assert.Equal(MergeIntoIntegrationOutcome.Error, withdrawn.Outcome);
        Assert.StartsWith(RemoteDeliveryIntegrationCoordinator.ReviewedDeliverySupersededError, withdrawn.Error);
        lock (integrated) Assert.Equal(new[] { "blocker", "still-owed", "batch-member" }, integrated);
    }

    /// <summary>
    /// A recovery sweep never joins an integration another caller drives for
    /// the same card; another card, or the same card once that integration
    /// completed, is enqueued as usual.
    /// </summary>
    [Fact]
    public async Task A_sweep_does_not_join_an_integration_of_the_same_card_that_is_still_in_flight()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            async request =>
            {
                if (request.JobId == "report-driven" && !hold.Task.IsCompleted)
                {
                    entered.TrySetResult();
                    await hold.Task;
                }
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged, mergedSha: new string('f', 40));
            },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance);

        var reportDriven = coordinator.EnqueueAsync(Request("report-driven", minute: 0, "review-report"));
        await entered.Task.WaitAsync(Bounded);

        Assert.False(coordinator.TryEnqueueUnlessInFlight(
            Request("report-driven", minute: 0, "review-report"), discardCompletedReplay: false, out var joined));
        Assert.Null(joined);
        Assert.True(coordinator.TryEnqueueUnlessInFlight(
            Request("other-card", minute: 1, "review-other"), discardCompletedReplay: false, out var other));

        hold.SetResult();
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, (await reportDriven.WaitAsync(Bounded)).Outcome);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, (await other!.WaitAsync(Bounded)).Outcome);
        Assert.True(coordinator.TryEnqueueUnlessInFlight(
            Request("report-driven", minute: 0, "review-report"), discardCompletedReplay: true, out var replay));
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, (await replay!.WaitAsync(Bounded)).Outcome);
    }

    [Fact]
    public async Task Queued_monolith_resume_rechecks_owner_at_dequeue_and_retries_after_rollback()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var integrated = new List<string>();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            async request =>
            {
                if (request.JobId == "blocker")
                {
                    entered.TrySetResult();
                    await release.Task;
                }
                integrated.Add(request.JobId);
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged,
                    mergedSha: new string('f', 40));
            },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            configuration: configuration);
        var blocker = coordinator.EnqueueAsync(Request("blocker", minute: 0, reviewAttemptId: null));
        await entered.Task.WaitAsync(Bounded);
        var request = Request("owner-switch", minute: 1, "review-owner-switch")
            with { MonolithOwnedResume = true };
        var pending = coordinator.EnqueueAsync(request);
        configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        release.SetResult();

        await blocker.WaitAsync(Bounded);
        var refused = await pending.WaitAsync(Bounded);
        Assert.Equal(MergeIntoIntegrationOutcome.Error, refused.Outcome);
        Assert.StartsWith(RemoteDeliveryIntegrationCoordinator.ReviewedDeliverySupersededError,
            refused.Error);
        Assert.DoesNotContain("owner-switch", integrated);

        // Completion must also publish the replay as finished before a retry
        // can discard it. Otherwise this joins the old owner refusal.
        configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
        Assert.Equal(MergeIntoIntegrationOutcome.Merged,
            (await coordinator.EnqueueAsync(request, discardCompletedReplay: true).WaitAsync(Bounded)).Outcome);
        Assert.Contains("owner-switch", integrated);
    }

    /// <summary>The order in which <c>V1ReviewPlaneEndpoints</c> normalizes a report before it settles.</summary>
    private static Contract.ReviewReportRequest NormalizeLikeTheReportEndpoint(
        Contract.ReviewReportRequest request, Contract.ReviewPlanDto? plan)
    {
        request = Contract.ReviewCommandVerdictPolicy.NormalizeReport(request, plan);
        request = Contract.ReviewVerdictCitationPolicy.NormalizeReport(
            request,
            plan?.Commands
                .Where(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))
                .Select(command => command.Aspect)
            ?? []);
        return Contract.ReviewReportDiagnosisPolicy.Normalize(request, plan);
    }

    private static Contract.ReviewPlanDto CodeQualityPlan() => new(
        [
            new Contract.ReviewCommandDto(
                "aspect-code-quality",
                "code-quality",
                CliTypes.Codex,
                [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                Prompt: "Review the code quality of the delivery.",
                CliType: CliTypes.Codex),
        ],
        ["code-quality"],
        LibraryVersion: Contract.ReviewLibraryStepPolicy.Version);

    private static Contract.ReviewReportRequest Report(
        string outcome, string changedPath, Contract.ReviewVerdictDto verdict)
        => new(
            "review-runner",
            "review-host:4243",
            "lease",
            1,
            "report",
            outcome,
            null,
            "Code quality blocked the delivery.",
            new Contract.ReviewWorkspaceProofDto(
                "repo", ResultSha, ResultSha, new string('b', 40), false, false, new string('c', 64), "ns",
                ChangedPaths: [changedPath]),
            new Contract.ReviewEnvironmentDto(
                "review-host", "review-runner", "review-host:4243", "linux", "x64", "10.0",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [],
            [],
            [verdict]);

    private static RemoteDeliveryIntegrationRequest Request(string jobId, int minute, string? reviewAttemptId)
        => new(
            "Fixture",
            jobId,
            Path.Combine("project-store", TaskStates.AutoReview, jobId),
            "project-store",
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            DeliveredAt.AddMinutes(minute),
            reviewAttemptId);
}
