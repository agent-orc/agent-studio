using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3002 - direct matrix tests for the contained-delivery rule, its card
/// projection, and the two completion paths that read it (the
/// accepted-integration backstop and the acceptance rail).
/// </summary>
public sealed class IntegrationVerificationPolicyTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public void OperatorCandidateRecord_VerifiesTheExactNoOpTreeAndShowsItsEvidence()
    {
        var record = new TaskIntegrationRecord
        {
            Id = "operator-candidate-0123456789ab-abcdef012345",
            Classification = IntegrationRecordClasses.IntegratedVerified,
            IntegrationSha = Sha,
            SourceSha = "abcdef0123456789abcdef0123456789abcdef01",
            IntegrationBranch = "develop",
            VerificationHost = "gate-host",
            SuiteSummary = "dotnet test: 120 passed, 0 failed, 2 skipped",
            LogHash = new string('a', 64),
        };
        var projected = IntegrationVerificationProjection.Resolve(null, null, [record],
            Sha, "develop", record.SourceSha);
        Assert.Equal(IntegrationVerificationStates.Verified, projected.State);
        Assert.Contains($"Verified by operator candidate {Sha}", projected.Reason);
        Assert.Contains("gate-host", projected.Reason);
        Assert.Contains("120 passed", projected.Reason);
        Assert.Equal(IntegrationVerificationAction.CompleteVerified,
            Decide(noOp: true, verifiedRecord: true).Action);
    }

    [Theory]
    [InlineData(MergeIntoIntegrationOutcome.Merged)]
    [InlineData(MergeIntoIntegrationOutcome.MergedAfterRebase)]
    [InlineData(MergeIntoIntegrationOutcome.GateFailed)]
    [InlineData(MergeIntoIntegrationOutcome.Conflict)]
    public void NonContainedOutcome_IsNotThisRulesDecision(MergeIntoIntegrationOutcome outcome)
    {
        var decision = Decide(outcome);

        Assert.Equal(IntegrationVerificationAction.NotApplicable, decision.Action);
    }

    [Theory]
    [InlineData(MergeIntoIntegrationOutcome.AlreadyMerged)]
    [InlineData(MergeIntoIntegrationOutcome.AlreadyOnIntegrationBranch)]
    public void ContainedWithoutEvidence_RecordsUnverifiedAndRunsTheGate(MergeIntoIntegrationOutcome outcome)
    {
        var decision = Decide(outcome);

        Assert.Equal(IntegrationVerificationAction.RunGate, decision.Action);
        Assert.Equal(IntegrationVerificationStates.Unverified, decision.State);
        Assert.Contains(Sha[..7], decision.Reason);
        Assert.False(decision.GateFailed);
    }

    [Theory]
    [InlineData(MergeIntoIntegrationOutcome.AlreadyMerged)]
    [InlineData(MergeIntoIntegrationOutcome.AlreadyOnIntegrationBranch)]
    public void NoOpWithoutEvidence_CompletesUnverifiedWithoutAGate(MergeIntoIntegrationOutcome outcome)
    {
        // AGT-3103: the published branch already carries the delivery. The
        // integration completes, no gate runs, and the card stays unverified.
        var decision = Decide(outcome, noOp: true);

        Assert.Equal(IntegrationVerificationAction.CompleteUnverified, decision.Action);
        Assert.Equal(IntegrationVerificationStates.Unverified, decision.State);
        Assert.Equal(IntegrationVerificationEvidence.None, decision.Evidence);
        Assert.Contains("no-op", decision.Reason);
        Assert.False(decision.GateFailed);
    }

    [Fact]
    public void NoOpCarryingAVerifiedTree_CompletesVerifiedWithoutAGate()
    {
        var decision = Decide(noOp: true, carriedTree: CarriedSha);

        Assert.Equal(IntegrationVerificationAction.CompleteVerified, decision.Action);
        Assert.Equal(IntegrationVerificationEvidence.CarriedTree, decision.Evidence);
        Assert.Contains(CarriedSha[..7], decision.Reason);
    }

    [Fact]
    public void NoOpThatNoGateAppliesTo_IsVerifiedByItsNotApplicableScope()
    {
        // Path classification, not a gate run: the explicit NotApplicable
        // receipt verifies a delivery no gate applies to, as before AGT-3103.
        var decision = Decide(noOp: true, gateRun: Gate(BuildTestGateVerdict.NotApplicable));

        Assert.Equal(IntegrationVerificationAction.CompleteVerified, decision.Action);
        Assert.Equal(IntegrationVerificationEvidence.GateRun, decision.Evidence);
        Assert.Contains("No gate applies", decision.Reason);
    }

    [Fact]
    public void CarriedTreeOnTheUnpublishedLane_StillRunsTheGateBeforeThePush()
    {
        // A push of the lane tip follows; it never extends past a gated tree.
        var decision = Decide(noOp: false, carriedTree: CarriedSha);

        Assert.Equal(IntegrationVerificationAction.RunGate, decision.Action);
    }

    [Fact]
    public void NoOpWithRedReceiptForTheExactTree_KeepsTheVerdictWithoutARerun()
    {
        var decision = Decide(
            receipt: Gate(BuildTestGateVerdict.Fail, BuildTestGateFailureKind.Code),
            noOp: true,
            carriedTree: CarriedSha);

        Assert.Equal(IntegrationVerificationAction.FailUnverified, decision.Action);
        Assert.True(decision.GateFailed);
    }

    [Theory]
    [InlineData(BuildTestGateVerdict.Ok)]
    [InlineData(BuildTestGateVerdict.NotApplicable)]
    public void NoOpWithGreenReceiptForTheExactTree_UsesTheExactReceipt(BuildTestGateVerdict verdict)
    {
        var decision = Decide(receipt: Gate(verdict), noOp: true, carriedTree: CarriedSha);

        Assert.Equal(IntegrationVerificationAction.CompleteVerified, decision.Action);
        Assert.Equal(IntegrationVerificationEvidence.GateReceipt, decision.Evidence);
    }

    [Fact]
    public void ContainedWithUnresolvableSha_NeverCompletesAndBlamesNoBranch()
    {
        var decision = Decide(sha: null);

        Assert.Equal(IntegrationVerificationAction.GateUnresolved, decision.Action);
        Assert.Equal(IntegrationVerificationStates.Unverified, decision.State);
        Assert.False(decision.GateFailed);
    }

    [Theory]
    [InlineData(BuildTestGateVerdict.Ok)]
    [InlineData(BuildTestGateVerdict.NotApplicable)]
    public void GreenReceiptForTheExactTree_CompletesWithoutAGateRun(BuildTestGateVerdict verdict)
    {
        var decision = Decide(receipt: Gate(verdict));

        Assert.Equal(IntegrationVerificationAction.CompleteVerified, decision.Action);
        Assert.Equal(IntegrationVerificationStates.Verified, decision.State);
        Assert.Equal(IntegrationVerificationEvidence.GateReceipt, decision.Evidence);
    }

    [Fact]
    public void RedReceiptForTheExactTree_IsTheOnceRunVerdict()
    {
        // The observed incident: the only gate that ran on the pushed tree failed.
        var decision = Decide(receipt: Gate(BuildTestGateVerdict.Fail, BuildTestGateFailureKind.Code));

        Assert.Equal(IntegrationVerificationAction.FailUnverified, decision.Action);
        Assert.Equal(IntegrationVerificationEvidence.GateReceipt, decision.Evidence);
        Assert.True(decision.GateFailed);
    }

    [Fact]
    public void VerifiedRecordForTheExactTree_SettlesAnOlderRedReceipt_LikeTheProjection()
    {
        // The lane and the board must agree: a later integrated-verified record
        // for the current tree outranks the failed receipt on both paths.
        var decision = Decide(
            receipt: Gate(BuildTestGateVerdict.Fail, BuildTestGateFailureKind.Code),
            verifiedRecord: true);
        var projected = IntegrationVerificationProjection.Resolve(
            new IntegrationVerificationRecord
            {
                State = IntegrationVerificationStates.Unverified,
                Sha = Sha,
                IntegrationBranch = "develop",
                Evidence = IntegrationVerificationEvidence.GateReceipt,
                GateVerdict = "Fail",
                GateFailed = true,
                Reason = "red",
            },
            null,
            [new TaskIntegrationRecord { Classification = IntegrationRecordClasses.IntegratedVerified, IntegrationSha = Sha, IntegrationBranch = "develop" }],
            Sha,
            "develop");

        Assert.Equal(IntegrationVerificationAction.CompleteVerified, decision.Action);
        Assert.Equal(IntegrationVerificationEvidence.IntegrationRecord, decision.Evidence);
        Assert.False(decision.GateFailed);
        Assert.Equal(projected.State, decision.State);
    }

    [Theory]
    [InlineData(BuildTestGateFailureKind.Environment)]
    [InlineData(BuildTestGateFailureKind.Timeout)]
    [InlineData(BuildTestGateFailureKind.MissingSource)]
    public void ReceiptWithoutATreeVerdict_DoesNotSettleTheTree(BuildTestGateFailureKind kind)
    {
        var decision = Decide(receipt: Gate(BuildTestGateVerdict.Fail, kind));

        Assert.Equal(IntegrationVerificationAction.RunGate, decision.Action);
    }

    [Fact]
    public void VerifiedIntegrationRecord_CompletesWithoutAGateRun()
    {
        var decision = Decide(verifiedRecord: true);

        Assert.Equal(IntegrationVerificationAction.CompleteVerified, decision.Action);
        Assert.Equal(IntegrationVerificationEvidence.IntegrationRecord, decision.Evidence);
    }

    [Theory]
    [InlineData(BuildTestGateVerdict.Ok)]
    [InlineData(BuildTestGateVerdict.NotApplicable)]
    public void GreenGateRun_Completes(BuildTestGateVerdict verdict)
    {
        var decision = Decide(gateRun: Gate(verdict));

        Assert.Equal(IntegrationVerificationAction.CompleteVerified, decision.Action);
        Assert.Equal(IntegrationVerificationEvidence.GateRun, decision.Evidence);
    }

    [Fact]
    public void RedGateRun_FailsUnverifiedAndOpensTheBranchCause()
    {
        var decision = Decide(gateRun: Gate(BuildTestGateVerdict.Fail, BuildTestGateFailureKind.Code, "3 tests failed"));

        Assert.Equal(IntegrationVerificationAction.FailUnverified, decision.Action);
        Assert.Equal(IntegrationVerificationStates.Unverified, decision.State);
        Assert.Contains("3 tests failed", decision.Reason);
        Assert.True(decision.GateFailed);
    }

    [Fact]
    public void GateRunStoppedOnItsHost_IsUnresolvedNotABranchVerdict()
    {
        var decision = Decide(gateRun: Gate(BuildTestGateVerdict.Fail, BuildTestGateFailureKind.Environment));

        Assert.Equal(IntegrationVerificationAction.GateUnresolved, decision.Action);
        Assert.False(decision.GateFailed);
    }

    [Fact]
    public void Projection_LaneRecordWinsOverTheMergeStep()
    {
        var record = new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Unverified,
            Sha = Sha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
            GateVerdict = "Fail",
            GateFailed = true,
            Reason = "red",
        };

        var projected = IntegrationVerificationProjection.Resolve(record, Step(PipelineStepStatus.Passed, "merged"), [], Sha, "develop");

        Assert.NotNull(projected);
        Assert.Equal(IntegrationVerificationStates.Unverified, projected!.State);
        Assert.Equal(Sha, projected.Sha);
        Assert.True(projected.GateFailed);
    }

    [Theory]
    [InlineData(PipelineStepStatus.Passed, "merged", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Passed, "merged-after-rebase", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Passed, "already-merged", true, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Passed, "already-merged", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Passed, "already-on-integration-branch", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Failed, "gate-failed", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Failed, "conflict", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Failed, "operator-override", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Skipped, "no-branch", false, IntegrationVerificationStates.Unverified)]
    [InlineData(PipelineStepStatus.Pending, null, false, IntegrationVerificationStates.Unverified)]
    public void Projection_LegacyCardsReadTheirLastMergeStep(
        PipelineStepStatus status, string? verdict, bool gateVerdict, string? expected)
    {
        var step = Step(status, verdict) with
        {
            GateVerdictSource = gateVerdict ? GateVerdictSource.Executed : null,
        };

        var projected = IntegrationVerificationProjection.Resolve(null, step, [], Sha, "develop");

        Assert.Equal(expected, projected?.State);
    }

    [Fact]
    public void Projection_WithoutStepOrExactTreeRecord_IsUnverified()
    {
        Assert.False(IntegrationVerificationStates.PermitsCompletion(null));
        Assert.False(IntegrationVerificationStates.PermitsCompletion(
            new TaskIntegrationVerification { State = IntegrationVerificationStates.Verified }));
        Assert.Equal(IntegrationVerificationStates.Unverified,
            IntegrationVerificationProjection.Resolve(null, null, [], Sha, "develop").State);
        var verified = IntegrationVerificationProjection.Resolve(
            null,
            null,
            [new TaskIntegrationRecord { Classification = IntegrationRecordClasses.IntegratedVerified, IntegrationSha = Sha, IntegrationBranch = "develop" }],
            Sha,
            "develop");
        Assert.Equal(IntegrationVerificationStates.Verified, verified?.State);
    }

    private const string Delivery = "dddddddddddddddddddddddddddddddddddddddd";
    private const string LaterTip = "abcdef0123456789abcdef0123456789abcdef01";

    private static IntegrationVerificationRecord VerifiedOnTreeA(params string[] deliveryShas) => new()
    {
        State = IntegrationVerificationStates.Verified,
        Sha = Sha,
        IntegrationBranch = "develop",
        Evidence = IntegrationVerificationEvidence.GateRun,
        GateVerdict = nameof(BuildTestGateVerdict.Ok),
        Reason = "The gate ran once on the current branch tip 0123456 and returned Ok.",
        DeliveryShas = [.. deliveryShas],
    };

    /// <summary>
    /// The tip advanced past the tree the gate passed on. The branch still
    /// carries that tree and the record covers this card's delivery, so the
    /// verdict stands for that exact tree; re-gating every completed card on
    /// each tip change would let an unrelated red tip reopen them.
    /// </summary>
    [Theory]
    [InlineData(Delivery)]
    [InlineData("ddddddd")]
    public void Projection_VerifiedTreeTheBranchStillCarries_StaysVerifiedForThatTree(string currentDelivery)
    {
        var projected = IntegrationVerificationProjection.Resolve(
            VerifiedOnTreeA(Delivery), null, [], LaterTip, "origin/develop", currentDelivery, sha => sha == Sha);

        Assert.Equal(IntegrationVerificationStates.Verified, projected.State);
        Assert.Equal(Sha, projected.Sha);
        Assert.Contains(LaterTip, projected.Reason);
        Assert.True(IntegrationVerificationStates.PermitsCompletion(projected));
    }

    [Fact]
    public void Projection_NetChangeRecordCoversItsSourceAfterTheTipMoves()
    {
        var record = VerifiedOnTreeA(Sha, Delivery);
        var projected = IntegrationVerificationProjection.Resolve(record, null, [], LaterTip,
            "develop", Delivery, sha => sha == Sha);
        var other = IntegrationVerificationProjection.Resolve(record, null, [], LaterTip,
            "develop", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", sha => sha == Sha);

        Assert.Equal(IntegrationVerificationStates.Verified, projected.State);
        Assert.Equal(IntegrationVerificationStates.Unverified, other.State);
    }

    [Fact]
    public void Projection_LegacyNetChangeRecordReadsSourceFromTrailer()
    {
        var record = VerifiedOnTreeA(Sha);
        var projected = IntegrationVerificationProjection.Resolve(record, null, [], LaterTip,
            "develop", Delivery, sha => sha == Sha,
            sha => sha == Sha ? Delivery : null);
        var unrelated = IntegrationVerificationProjection.Resolve(record, null, [], LaterTip,
            "develop", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", sha => sha == Sha,
            sha => sha == Sha ? Delivery : null);

        Assert.Equal(IntegrationVerificationStates.Verified, projected.State);
        Assert.Equal(IntegrationVerificationStates.Unverified, unrelated.State);
    }

    [Fact]
    public void Projection_NetChangeRecordWithRedGateCannotBeCarried()
    {
        var record = VerifiedOnTreeA(Sha, Delivery) with
        {
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Fail),
        };

        var projected = IntegrationVerificationProjection.Resolve(record, null, [], LaterTip,
            "develop", Delivery, sha => sha == Sha);

        Assert.Equal(IntegrationVerificationStates.Unverified, projected.State);
    }

    private const string Replayed = "cccccccccccccccccccccccccccccccccccccccc";

    private static TaskIntegrationRecord BatchMapping(string sourceSha = Delivery, string branch = "develop") => new()
    {
        Id = "batch-map:b:r:KEY-1",
        Classification = IntegrationRecordClasses.CuratedMapping,
        IntegrationBranch = branch,
        SourceSha = sourceSha,
        IntegrationSha = Replayed,
    };

    private static TaskIntegrationRecord BatchGateRecord(string branch = "develop", string commit = Replayed) => new()
    {
        Id = "batch-gate:b:r:KEY-1",
        Classification = IntegrationRecordClasses.IntegratedVerified,
        IntegrationBranch = branch,
        CommitShas = [commit],
        Evidence = "Batch b, run r, tested candidate and verified remote tip.",
    };

    /// <summary>
    /// A published batch records its verdict by replayed commit. Later commits
    /// from other cards moved the tip, and the card must stay acceptable.
    /// </summary>
    [Fact]
    public void Projection_BatchGateRecord_VerifiesTheDeliveryWhileTheBranchCarriesItsCommit()
    {
        var projected = IntegrationVerificationProjection.Resolve(
            null, null, [BatchMapping(), BatchGateRecord()], LaterTip, "origin/develop", Delivery, sha => sha == Replayed);

        Assert.Equal(IntegrationVerificationStates.Verified, projected.State);
        Assert.Equal(Replayed, projected.Sha);
        Assert.Contains("Batch b", projected.Reason);
        Assert.Contains(LaterTip, projected.Reason);
        Assert.True(IntegrationVerificationStates.PermitsCompletion(projected));
    }

    public static TheoryData<string, TaskIntegrationRecord[], string?, bool> UnprovenBatchCases => new()
    {
        { "rewritten", [BatchMapping(), BatchGateRecord()], Delivery, false },
        { "newer-delivery", [BatchMapping(), BatchGateRecord()], "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", true },
        { "no-delivery", [BatchMapping(), BatchGateRecord()], null, true },
        { "other-branch-mapping", [BatchMapping(branch: "main"), BatchGateRecord()], Delivery, true },
        { "other-branch-gate", [BatchMapping(), BatchGateRecord(branch: "main")], Delivery, true },
        { "gate-names-another-commit", [BatchMapping(), BatchGateRecord(commit: LaterTip)], Delivery, true },
        { "mapping-only", [BatchMapping()], Delivery, true },
        { "gate-only", [BatchGateRecord()], Delivery, true },
    };

    [Theory]
    [MemberData(nameof(UnprovenBatchCases))]
    public void Projection_BatchGateRecord_VerifiesOnlyTheMappedDeliveryOnTheSameHistory(
        string scenario, TaskIntegrationRecord[] records, string? currentDelivery, bool branchCarriesCommit)
    {
        var projected = IntegrationVerificationProjection.Resolve(
            null, null, records, LaterTip, "develop", currentDelivery, sha => branchCarriesCommit && sha == Replayed);

        Assert.True(IntegrationVerificationStates.Unverified == projected.State, scenario);
    }

    public static TheoryData<string, IntegrationVerificationRecord, string?, bool> StaleCarryCases => new()
    {
        // The branch was rewritten: tree A is no longer in its history.
        { "rewritten", VerifiedOnTreeA(Delivery), Delivery, false },
        // A newer delivery replaced the one tree A contained.
        { "newer-delivery", VerifiedOnTreeA(Delivery), "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", true },
        // A record from before DeliveryShas cannot name the delivery it covered.
        { "legacy-record", VerifiedOnTreeA(), Delivery, true },
        // No current delivery identity to compare.
        { "no-delivery", VerifiedOnTreeA(Delivery), null, true },
        // An abbreviation too short to identify a commit.
        { "short-delivery", VerifiedOnTreeA(Delivery), "dddd", true },
        // Only a verified verdict is carried; a failed one is not evidence.
        { "unverified", VerifiedOnTreeA(Delivery) with { State = IntegrationVerificationStates.Unverified, GateFailed = true }, Delivery, true },
        // Another branch's verdict is not this branch's evidence.
        { "other-branch", VerifiedOnTreeA(Delivery) with { IntegrationBranch = "main" }, Delivery, true },
    };

    [Theory]
    [MemberData(nameof(StaleCarryCases))]
    public void Projection_VerifiedRecordOnAnotherTree_IsCarriedOnlyForTheSameDeliveryOnTheSameHistory(
        string scenario, IntegrationVerificationRecord record, string? currentDelivery, bool branchCarriesTreeA)
    {
        var projected = IntegrationVerificationProjection.Resolve(
            record, null, [], LaterTip, "develop", currentDelivery, sha => branchCarriesTreeA && sha == Sha);

        Assert.True(IntegrationVerificationStates.Unverified == projected.State, scenario);
        Assert.Equal(LaterTip, projected.Sha);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(projected), scenario);
    }

    [Fact]
    public void Projection_WithoutBranchHistory_MatchesTheExactTipOnly()
    {
        var projected = IntegrationVerificationProjection.Resolve(
            VerifiedOnTreeA(Delivery), null, [], LaterTip, "develop", Delivery, branchCarries: null);

        Assert.Equal(IntegrationVerificationStates.Unverified, projected.State);
    }

    [Fact]
    public void Projection_StaleVerifiedRecordForTreeA_DoesNotCompleteTreeB()
    {
        var treeB = "abcdef0123456789abcdef0123456789abcdef01";
        var record = new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = Sha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
        };

        var projected = IntegrationVerificationProjection.Resolve(record, null, [], treeB, "develop");

        Assert.Equal(IntegrationVerificationStates.Unverified, projected.State);
        Assert.Equal(treeB, projected.Sha);
        Assert.Contains(Sha, projected.Reason);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(projected));
    }

    [Fact]
    public void Projection_StaleFileForTreeA_DoesNotMaskVerifiedIntegrationRecordForTreeB()
    {
        var treeB = "abcdef0123456789abcdef0123456789abcdef01";
        var record = new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = Sha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
        };
        var integrationRecords = new[]
        {
            new TaskIntegrationRecord
            {
                Classification = IntegrationRecordClasses.IntegratedVerified,
                IntegrationSha = treeB,
                IntegrationBranch = "develop",
            },
        };

        var projected = IntegrationVerificationProjection.Resolve(
            record, null, integrationRecords, treeB, "develop");

        Assert.Equal(IntegrationVerificationStates.Verified, projected.State);
        Assert.Equal(treeB, projected.Sha);
        Assert.Equal(IntegrationVerificationEvidence.IntegrationRecord, projected.Evidence);
        Assert.True(IntegrationVerificationStates.PermitsCompletion(projected));
    }

    [Fact]
    public void Projection_UnverifiedFileForCurrentTree_DoesNotMaskLaterVerifiedIntegrationRecord()
    {
        var record = new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Unverified,
            Sha = Sha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
            GateVerdict = "Fail",
            GateFailed = true,
            Reason = "An earlier gate failed.",
        };
        var integrationRecords = new[]
        {
            new TaskIntegrationRecord
            {
                Classification = IntegrationRecordClasses.IntegratedVerified,
                IntegrationSha = Sha,
                IntegrationBranch = "develop",
            },
        };

        var projected = IntegrationVerificationProjection.Resolve(
            record, null, integrationRecords, Sha, "develop");

        Assert.Equal(IntegrationVerificationStates.Verified, projected.State);
        Assert.Equal(Sha, projected.Sha);
        Assert.Equal(IntegrationVerificationEvidence.IntegrationRecord, projected.Evidence);
        Assert.False(projected.GateFailed);
        Assert.True(IntegrationVerificationStates.PermitsCompletion(projected));
    }

    [Fact]
    public void Projection_UnverifiedFileIsNotOverruledByAnotherBranchRecord()
    {
        var record = new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Unverified,
            Sha = Sha,
            IntegrationBranch = "develop",
            GateFailed = true,
            Reason = "The gate failed.",
        };
        var integrationRecords = new[]
        {
            new TaskIntegrationRecord
            {
                Classification = IntegrationRecordClasses.IntegratedVerified,
                IntegrationSha = Sha,
                IntegrationBranch = "main",
            },
        };

        var projected = IntegrationVerificationProjection.Resolve(
            record, null, integrationRecords, Sha, "develop");

        Assert.Equal(IntegrationVerificationStates.Unverified, projected.State);
        Assert.True(projected.GateFailed);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(projected));
    }

    [Fact]
    public void Projection_PreDevelopVerificationForSameTree_DoesNotVerifyMain()
    {
        var record = new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = Sha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateReceipt,
        };
        var integrationRecords = new[]
        {
            new TaskIntegrationRecord
            {
                Classification = IntegrationRecordClasses.IntegratedVerified,
                IntegrationSha = Sha,
                IntegrationBranch = "develop",
            },
        };

        var projected = IntegrationVerificationProjection.Resolve(
            record, null, integrationRecords, Sha, "main");

        Assert.Equal(IntegrationVerificationStates.Unverified, projected.State);
        Assert.Equal(Sha, projected.Sha);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(projected));
        Assert.False(IntegrationVerificationProjection.NamesVerifiedTree(integrationRecords, Sha, "main"));
    }

    [Theory]
    [InlineData("develop", "refs/heads/develop", true)]
    [InlineData("origin/develop", "develop", true)]
    [InlineData("develop", "main", false)]
    [InlineData(null, "develop", false)]
    public void SameBranch_NormalizesRefSpellingWithoutAcceptingAnotherBranch(
        string? recorded, string current, bool expected)
    {
        Assert.Equal(expected, IntegrationVerificationProjection.SameBranch(recorded, current));
    }

    [Fact]
    public void NamesVerifiedTree_RequiresTheExactIntegrationSha()
    {
        TaskIntegrationRecord[] records =
        [
            new() { Classification = IntegrationRecordClasses.IntegratedVerified, CommitShas = [Sha] },
            new() { Classification = IntegrationRecordClasses.IntegratedHistorical, IntegrationSha = Sha },
        ];

        Assert.False(IntegrationVerificationProjection.NamesVerifiedTree(records, Sha, "develop"));
        Assert.True(IntegrationVerificationProjection.NamesVerifiedTree(
            [.. records, new TaskIntegrationRecord { Classification = IntegrationRecordClasses.IntegratedVerified, IntegrationSha = Sha, IntegrationBranch = "develop" }],
            Sha,
            "develop"));
    }

    [Theory]
    [InlineData(null, false, TaskStates.Completed, "Retry")]
    [InlineData(IntegrationVerificationStates.Verified, false, TaskStates.Completed, "Finalize")]
    [InlineData(IntegrationVerificationStates.Unverified, false, TaskStates.Completed, "Retry")]
    [InlineData(IntegrationVerificationStates.Unverified, false, TaskStates.HumanReview, "Retry")]
    [InlineData(IntegrationVerificationStates.Unverified, true, TaskStates.Completed, "ReturnToReview")]
    [InlineData(IntegrationVerificationStates.Unverified, false, TaskStates.Archive, "Ignore")]
    // An archived card is never reopened, even when a gate failed on its tree.
    [InlineData(IntegrationVerificationStates.Unverified, true, TaskStates.Archive, "Ignore")]
    [InlineData(null, false, TaskStates.Archive, "Ignore")]
    [InlineData(IntegrationVerificationStates.Verified, false, TaskStates.Archive, "Finalize")]
    public void Backstop_FinalizesAMergedCardOnlyWhenVerificationPermitsIt(
        string? state, bool gateFailed, string lane, string expected)
    {
        var verification = state is null
            ? null
            : new TaskIntegrationVerification { State = state, Sha = Sha, GateFailed = gateFailed };

        var decision = TaskIntegrationStatusService.ResolveMergedRecovery(
            new TaskInfo { Id = "card", State = lane },
            verification,
            Step(PipelineStepStatus.Passed, "already-merged"));

        Assert.Equal(expected, decision.Action.ToString());
    }

    /// <summary>
    /// AGT-5338: the lane's gate stopped without a verdict on the current tip.
    /// That tip's one run is spent; only a new tip (which the projection
    /// reports without gate evidence) or a crash before the gate finished
    /// (no verdict recorded) asks for another run.
    /// </summary>
    [Theory]
    [InlineData(IntegrationVerificationEvidence.GateRun, "Fail", TaskStates.Completed, "AwaitBranchChange")]
    [InlineData(IntegrationVerificationEvidence.GateRun, "Fail", TaskStates.HumanReview, "AwaitBranchChange")]
    [InlineData(IntegrationVerificationEvidence.GateRun, null, TaskStates.Completed, "Retry")]
    [InlineData(IntegrationVerificationEvidence.None, null, TaskStates.Completed, "Retry")]
    [InlineData(IntegrationVerificationEvidence.GateRun, "Fail", TaskStates.Archive, "Ignore")]
    public void Backstop_RunsAnUnresolvedGateOncePerBranchTip(
        string evidence, string? gateVerdict, string lane, string expected)
    {
        var verification = new TaskIntegrationVerification
        {
            State = IntegrationVerificationStates.Unverified,
            Sha = Sha,
            Evidence = evidence,
            GateVerdict = gateVerdict,
            GateFailed = false,
            Reason = "The gate on the current branch tip stopped before it reached a verdict (Timeout).",
        };

        var decision = TaskIntegrationStatusService.ResolveMergedRecovery(
            new TaskInfo { Id = "card", State = lane },
            verification,
            Step(PipelineStepStatus.Failed, "gate-failed"));

        Assert.Equal(expected, decision.Action.ToString());
        if (decision.Action == AcceptedIntegrationRecoveryAction.AwaitBranchChange)
            Assert.Contains(Sha, decision.Reason);
    }

    [Fact]
    public void Backstop_GivesANewBranchTipOneRunAfterAnUnresolvedGate()
    {
        var record = new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Unverified,
            Sha = Sha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
            GateVerdict = "Fail",
            Reason = "The gate on the current branch tip stopped before it reached a verdict (Timeout).",
        };
        var card = new TaskInfo { Id = "card", State = TaskStates.Completed };
        var step = Step(PipelineStepStatus.Failed, "gate-failed");

        var sameTip = IntegrationVerificationProjection.Resolve(record, step, [], Sha, "develop");
        var newTip = IntegrationVerificationProjection.Resolve(record, step, [], new string('b', 40), "develop");

        Assert.Equal(AcceptedIntegrationRecoveryAction.AwaitBranchChange,
            TaskIntegrationStatusService.ResolveMergedRecovery(card, sameTip, step).Action);
        Assert.Equal(AcceptedIntegrationRecoveryAction.Retry,
            TaskIntegrationStatusService.ResolveMergedRecovery(card, newTip, step).Action);
    }

    [Theory]
    [InlineData(IntegrationStatuses.Integrated)]
    [InlineData(IntegrationStatuses.MergedLocally)]
    public void AcceptanceRail_DoesNotAcceptAContainedButUnverifiedDelivery(string status)
    {
        var card = new TaskInfo
        {
            Id = "rail-card",
            Key = "AGT-1",
            TaskKey = "fixture::rail-card",
            State = TaskStates.HumanReview,
            Mode = TaskModes.Coding,
            TaskType = TaskTypes.Chore,
        };
        var options = new AcceptanceRailOptions(true, TimeSpan.FromMinutes(3), 2, 3, new HashSet<string>());
        var now = DateTimeOffset.UnixEpoch;
        var integration = new TaskIntegrationStatus { Status = status, IntegrationBranch = "develop" };

        var unverified = OperatorDecisionHarness.RailDecide(
            card,
            integration with { Verification = new TaskIntegrationVerification { State = IntegrationVerificationStates.Unverified } },
            0,
            options,
            now);
        var unknown = OperatorDecisionHarness.RailDecide(card, integration, 0, options, now);
        var verified = OperatorDecisionHarness.RailDecide(
            card,
            integration with { Verification = new TaskIntegrationVerification { State = IntegrationVerificationStates.Verified, Sha = Sha } },
            0,
            options,
            now);

        Assert.Equal(AcceptanceRailAction.Ignore, unverified.Action);
        Assert.Equal(AcceptanceRailAction.Ignore, unknown.Action);
        Assert.Equal("integrated-unverified", unverified.Reason);
        Assert.Equal(AcceptanceRailAction.Accept, verified.Action);
    }

    [Fact]
    public void CauseCardClassification_DedupesPerBranchAcrossCardsAndVerdicts()
    {
        var first = FailureInterventionPolicy.Classify(new FailureCommandEvidence(
            "IntegrationUnverified", "GateFailed", 1, 10,
            "unverified integration branch develop", "The gate ran once on the current branch tip abc1234: 3 tests failed"));
        var second = FailureInterventionPolicy.Classify(new FailureCommandEvidence(
            "IntegrationUnverified", "GateFailed", 1, 10,
            "unverified integration branch develop", "command not found: the gate on def5678 failed differently"));
        var other = FailureInterventionPolicy.Classify(new FailureCommandEvidence(
            "IntegrationUnverified", "GateFailed", 1, 10,
            "unverified integration branch main", "3 tests failed"));

        Assert.NotNull(first);
        Assert.Equal(FailureDomains.Product, first!.Domain);
        Assert.Equal("integration/unverified-branch", first.FailureClass);
        Assert.Equal(first.Fingerprint, second!.Fingerprint);
        Assert.NotEqual(first.Fingerprint, other!.Fingerprint);
    }

    private const string CarriedSha = "fedcba9876543210fedcba9876543210fedcba98";

    private static IntegrationVerificationDecision Decide(
        MergeIntoIntegrationOutcome outcome = MergeIntoIntegrationOutcome.AlreadyMerged,
        string? sha = Sha,
        BuildTestGateResult? receipt = null,
        bool verifiedRecord = false,
        BuildTestGateResult? gateRun = null,
        bool noOp = false,
        string? carriedTree = null)
        => IntegrationVerificationPolicy.Decide(new IntegrationVerificationFacts(
            outcome, sha, receipt, verifiedRecord, gateRun, noOp, carriedTree));

    private static BuildTestGateResult Gate(
        BuildTestGateVerdict verdict,
        BuildTestGateFailureKind kind = BuildTestGateFailureKind.None,
        string reason = "gate reason")
        => new(verdict, verdict == BuildTestGateVerdict.Ok ? 0 : 1, 10, string.Empty, reason, true, false)
        {
            ExpectedSha = Sha,
            TestedSha = Sha,
            FailureKind = kind,
        };

    private static PipelineStepExecution Step(PipelineStepStatus status, string? verdict) => new()
    {
        StepId = PipelineCatalogue.MergeIntoDevelopStepId,
        Kind = StepKind.Tool,
        Status = status,
        Verdict = verdict,
    };
}
