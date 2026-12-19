extern alias EngineAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.TestSupport;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using EngineOperatorLoop = EngineAssembly::AgentStudio.OrchestratorEngine.AiOperatorDecisionLoop;

using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The dated dossier records are fixture data used to verify published Git evidence.

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Fact]
    public async Task ContainedDelivery_WithIntegratedVerifiedRecordForTheExactTree_CompletesWithoutAGateRun()
    {
        var deliverySha = PublishDelivery("recorded.txt", "verified by an earlier gate\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, gateRunner: gate);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        TaskJsonFile.UpdateFieldOrThrow(
            card.FolderPath,
            "integrationRecords",
            new[]
            {
                new TaskIntegrationRecord
                {
                    Id = "gate-verified-" + deliverySha[..8],
                    Classification = IntegrationRecordClasses.IntegratedVerified,
                    RecordedAtUtc = VerificationFixtureAtUtc,
                    IntegrationBranch = "develop",
                    IntegrationSha = deliverySha,
                    Evidence = "The pre-develop gate passed on this exact tree.",
                },
            });
        var result = await VerifyingRunner(deps, gate).RunAsync(
            Project, Slug, card.FolderPath, _watchPath, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.Equal(deliverySha, result.MergedSha);
        Assert.Equal(0, gate.Invocations);
        var verification = IntegrationVerificationStore.Read(card.FolderPath);
        Assert.Equal(IntegrationVerificationStates.Verified, verification?.State);
        Assert.Equal(IntegrationVerificationEvidence.IntegrationRecord, verification?.Evidence);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Acceptance_OwnGateSurvivesLaterPublications(
        bool gateFirstPublication, bool gateSecondPublication)
    {
        var deliverySha = PublishDelivery("ancestor-delivery.txt", "verified delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = deliverySha,
            IntegrationBranch = "develop",
            DeliveryShas = [deliverySha],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "The pre-develop build gate passed on this delivery tree.",
        });

        var first = PublishLaterCommit("later-first.txt");
        if (gateFirstPublication)
            Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
                PassedPublishedGate(first, "AGT-LATER-1")));
        var second = PublishLaterCommit("later-second.txt");
        if (gateSecondPublication)
            Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
                PassedPublishedGate(second, "AGT-LATER-2")));

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(deliverySha, completed.CompletionClaim?.Evidence);
        Assert.Contains(IntegrationGateJournal.PreDevelopBuildGateStep, completed.CompletionClaim?.Evidence);
        Assert.Contains(TaskKey, completed.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData("pass", true, true, true)]
    [InlineData("fail", true, true, false)]
    [InlineData("pass", false, true, false)]
    [InlineData("pass", true, false, false)]
    public void Acceptance_NetChangePublication_UsesExactFullSuiteBatchBaseVerdict(
        string outcome, bool currentProfile, bool evidenceExists, bool accepted)
    {
        var deliverySha = PublishDelivery("base-verdict-delivery.txt", "verified delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        deps.Settings.SetBatchGate(Project, new BatchGateFormationOptions(
            Enabled: true, DocumentationOnly: false, Scope: "code"));
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var netChangeSha = PublishLaterCommit("net-change-publication.txt", deliverySha);
        var laterSha = PublishLaterCommit("after-net-change.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "net-change-base-gates"));
        var evidencePath = Path.Combine(_tempDir, "net-change-base-gate.json");
        if (evidenceExists) File.WriteAllText(evidencePath, "passed");
        var digest = BatchGatePilotService.GateProfile(deps.Settings.Get(Project).BuildProfile, _repo);
        batches.RecordBaseVerdict(new BatchGateBaseVerdict(Project, netChangeSha,
            currentProfile ? digest : "obsolete-profile", outcome, null,
            "verify gate passed; test-level=full; full-suite=required-and-run",
            evidencePath, DateTimeOffset.UnixEpoch.AddDays(1), BatchGateBaseCheckSources.FullSuite));
        var status = Service(deps, batches).BuildForAcceptance(card);
        Assert.Equal(accepted ? IntegrationVerificationStates.Verified
            : IntegrationVerificationStates.Unverified, status.Verification?.State);
        Assert.Equal(accepted ? netChangeSha : laterSha, status.Verification?.Sha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acceptance_BatchPublicationFollowedByManagedDocumentKeyCommit_IsAccepted(
        bool useManagedTrailer)
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(useManagedTrailer: useManagedTrailer);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(keySha, completed.CompletionClaim?.Evidence);
        Assert.Contains("Verification-neutral commits", completed.CompletionClaim?.Evidence);
    }

    [Fact]
    public async Task Acceptance_ManagedDocumentKeyCommitBetweenPassedBatches_IsAccepted()
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(useManagedTrailer: true);
        var laterBatch = PublishLaterCommit("later-gated-batch.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
            PassedPublishedGate(laterBatch, "AGT-LATER-KEY")));

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(laterBatch, completed.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Acceptance_WorkbenchOwnerDecisionCommit_IsGateNeutralOnlyForDecisionMetadata(
        bool changesDossierTitle, bool accepted)
    {
        const string path = "docs/acceptance-dossier/workbench.json";
        PublishVerifiedDescriptorAndKey(useManagedTrailer: true);
        RunGit(_repo, "checkout", "-q", "-B", "owner-decision", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, path), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "acceptance-dossier",
            title = changesDossierTitle ? "Changed" : "Before",
            key = "FIX-W1",
            status = "decided",
            decision = new { outcome = "feature-spawn" },
        }) + "\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "chore(workbench): record decision for acceptance-dossier\n\n"
            + ManagedRepositoryMutationService.DecisionReceiptCommitTrailer);
        var decisionSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");

        const string decision = "owner-decision-card";
        var decisionDeps = Build(decisionSha, batchGates: new BatchGateStore(Path.Combine(_tempDir, "batch-gates")),
            taskKey: "FIX-DECISION", slug: decision);
        var result = await decisionDeps.Transitions.MoveAsync(decision, TaskStates.Completed, _watchPath);

        Assert.Equal(accepted ? MoveJobStatus.Success : MoveJobStatus.IntegrationFailed, result.Status);
        if (accepted)
            Assert.Contains(decisionSha, decisionDeps.Scanner.FindJob(decision, _watchPath)?.CompletionClaim?.Evidence);
        else
            Assert.Contains(decisionSha[..7], result.Message);
    }

    [Fact]
    public async Task Acceptance_LaterPassedPublicationCoversAnEarlierUngatedCodeChange()
    {
        var (deps, _) = PublishVerifiedDescriptorAndKey(useManagedTrailer: true);
        PublishLaterCommit("still-ungated.txt");
        var later = PublishLaterCommit("later-gated-batch.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath, PassedPublishedGate(later, "AGT-LATER-KEY")));

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        Assert.Contains(later, deps.Scanner.FindJob(Slug, _watchPath)?.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Acceptance_UnverifiedCodeDoesNotInheritKeyCommitReceipt(bool otherChangeInKeyCommit)
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(otherChangeInKeyCommit);
        var unverified = otherChangeInKeyCommit ? keySha : PublishLaterCommit("ungated-after-key.cs");
        var slug = Slug;
        if (!otherChangeInKeyCommit)
        {
            slug = "ungated-code";
            deps = Build(unverified, batchGates: new BatchGateStore(Path.Combine(_tempDir, "batch-gates")),
                taskKey: "FIX-CODE", slug: slug);
        }
        var refused = await deps.Transitions.MoveAsync(slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains($"An owner can record a verification for develop tip {unverified}", refused.Message);
    }

    [Fact]
    public async Task Acceptance_DocumentKeyCommitChangingAnotherDescriptorField_IsRefused()
    {
        var (deps, keySha) = PublishVerifiedDescriptorAndKey(alterTitle: true);

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        // AGT-3753: the refusal names the uncovered commit instead of project.yml.
        Assert.Contains(keySha, refused.Message);
        Assert.DoesNotContain("`.agent-studio/project.yml`", refused.Message);
    }

    [Fact]
    public async Task Acceptance_BatchPublicationFollowedByManagedDecisionReceiptCommit_IsAccepted()
    {
        var (deps, receiptSha) = PublishVerifiedDescriptorAndDecisionReceipt();

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, accepted.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Contains(receiptSha, completed.CompletionClaim?.Evidence);
        Assert.Contains("Verification-neutral commits", completed.CompletionClaim?.Evidence);
    }

    [Theory]
    [InlineData("other-file")]
    [InlineData("title")]
    [InlineData("history-rewrite")]
    [InlineData("no-trailer")]
    public async Task Acceptance_DecisionReceiptCommitBeyondTheReceipt_IsRefused(string variant)
    {
        var (deps, receiptSha) = PublishVerifiedDescriptorAndDecisionReceipt(
            otherChange: variant == "other-file",
            alterTitle: variant == "title",
            rewriteHistory: variant == "history-rewrite",
            useManagedTrailer: variant != "no-trailer");

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains(receiptSha, refused.Message);
    }

    /// <summary>
    /// AGT-3703: the shape <see cref="WorkbenchDecisionService"/> commits for a
    /// rework request on top of a gated Dossier descriptor.
    /// </summary>
    private (Deps Deps, string ReceiptSha) PublishVerifiedDescriptorAndDecisionReceipt(
        bool otherChange = false, bool alterTitle = false, bool rewriteHistory = false,
        bool useManagedTrailer = true)
    {
        const string path = "docs/acceptance-dossier/workbench.json";
        var deliverySha = PublishDelivery(path,
            """
            {"schemaVersion":1,"id":"acceptance-dossier","title":"Before","key":"FIX-W1","status":"decision-pending","lifecycleHistory":[{"state":"in-progress","editedBy":"agent","editedAt":"2026-11-09T10:00:00Z","note":null}]}
            """ + "\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var batchSha = PublishLaterCommit("batch-publication.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        WriteBatchEvidence(batches, "descriptor-batch", deliverySha, batchSha);
        RunGit(_repo, "checkout", "-q", "-B", "decision-receipt", "origin/develop");
        var history = rewriteHistory
            ? "[]"
            : """[{"state":"in-progress","editedBy":"agent","editedAt":"2026-11-09T10:00:00Z","note":null},{"state":"review-requested","editedBy":"Owner","editedAt":"2026-11-10T09:00:00Z","note":"Revision requested from FIX-1"}]""";
        File.WriteAllText(Path.Combine(_repo, path),
            $$"""
            {
              "schemaVersion": 1,
              "id": "acceptance-dossier",
              "title": "{{(alterTitle ? "After" : "Before")}}",
              "key": "FIX-W1",
              "status": "decision-pending",
              "lifecycleHistory": {{history}},
              "updatedAt": "2026-11-10T09:00:00Z",
              "editedBy": "Owner",
              "decision": {"outcome":"rework","action":"rework-requested","state":"pending","operationId":"workbench-ui-receipt","request":"Add a privacy section.","revisionTaskKey":"FIX-1"}
            }
            """ + "\n");
        if (otherChange) File.WriteAllText(Path.Combine(_repo, "other.txt"), "ungated\n");
        RunGit(_repo, "add", "-A");
        var message = "chore(workbench): request revision for acceptance-dossier"
            + (useManagedTrailer ? "\n\n" + ManagedRepositoryMutationService.DecisionReceiptCommitTrailer : "");
        RunGit(_repo, "commit", "-q", "-m", message);
        var receiptSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        return (Build(receiptSha, batchGates: batches), receiptSha);
    }

    private (Deps Deps, string KeySha) PublishVerifiedDescriptorAndKey(
        bool otherChange = false, bool useManagedTrailer = false, bool alterTitle = false)
    {
        const string path = "docs/acceptance-dossier/workbench.json";
        var deliverySha = PublishDelivery(path,
            """
            {"schemaVersion":1,"id":"acceptance-dossier","title":"Before"}
            """ + "\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var batchSha = PublishLaterCommit("batch-publication.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        WriteBatchEvidence(batches, "descriptor-batch", deliverySha, batchSha);
        RunGit(_repo, "checkout", "-q", "-B", "document-keys", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, path),
            $$"""
            {
              "schemaVersion": 1,
              "id": "acceptance-dossier",
              "title": "{{(alterTitle ? "After" : "Before")}}",
              "key": "FIX-W1"
            }
            """ + "\n");
        if (otherChange) File.WriteAllText(Path.Combine(_repo, "other.txt"), "ungated\n");
        RunGit(_repo, "add", "-A");
        var message = "chore(workbench): assign document keys"
            + (useManagedTrailer ? "\n\n" + ManagedRepositoryMutationService.DocumentKeyCommitTrailer : "");
        if (useManagedTrailer)
            RunGit(_repo, "commit", "-q", "-m", message);
        else
            RunGit(_repo, "-c", "user.name=Agent Studio",
                "-c", "user.email=agent-studio@users.noreply.github.com",
                "commit", "-q", "-m", message);
        var keySha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        return (Build(keySha, batchGates: batches), keySha);
    }

    [Fact]
    public async Task Acceptance_VerificationTreeOutsideThePublishedBranch_IsRefused()
    {
        var deliverySha = PublishDelivery("different-tree.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        RunGit(_repo, "checkout", "-q", "-b", "unrelated-verification", "main");
        File.WriteAllText(Path.Combine(_repo, "unrelated-verification.txt"), "unrelated\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "unrelated verification tree");
        var unrelated = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = unrelated,
            IntegrationBranch = "develop",
            DeliveryShas = [deliverySha],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
        });

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains("An owner can record a verification", refused.Message);
        // AGT-3756: the refusal names the recorded tree that does not carry the delivery.
        Assert.Contains($"verification tree {unrelated}", refused.Message);
    }

    [Fact]
    public void Acceptance_SideBranchReceiptRequiresAPassedPublishedCandidate()
    {
        var deliverySha = PublishDelivery("batch-side-delivery.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;

        RunGit(_repo, "checkout", "-q", "-b", "verified-side", deliverySha);
        File.WriteAllText(Path.Combine(_repo, "side.txt"), "verified side\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "verified side commit");
        var verifiedSide = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "-B", "published-batch", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "verified-side", "-m", "batch publication");
        var batchSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");

        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok), Sha = verifiedSide,
            IntegrationBranch = "develop", DeliveryShas = [deliverySha],
        });
        var service = Service(deps, batches);
        Assert.Equal(IntegrationVerificationStates.Unverified, service.BuildForAcceptance(card).Verification?.State);
        WriteBatchEvidence(batches, "side-batch", deliverySha, batchSha);
        Assert.Equal(batchSha, service.BuildForAcceptance(card).Verification?.Sha);
        Assert.Equal(IntegrationVerificationStates.Verified, service.BuildForAcceptance(card).Verification?.State);
    }

    [Fact]
    public void Acceptance_BatchGateCoversMappedVerifiedCommitOnFirstParentLine()
    {
        var deliverySha = PublishDelivery("mapped-batch-delivery.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var replaySha = PublishLaterCommit("mapped-batch-replay.txt");
        var candidateSha = PublishLaterCommit("mapped-batch-candidate.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        WriteBatchEvidence(batches, "mapped-batch", deliverySha, candidateSha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)! with
        {
            IntegrationRecords =
            [
                new TaskIntegrationRecord
                {
                    Id = $"batch-map:mapped-batch:run:{TaskKey}",
                    Classification = IntegrationRecordClasses.CuratedMapping,
                    SourceSha = deliverySha,
                    IntegrationSha = replaySha,
                },
            ],
        };
        var service = Service(deps, batches);

        var status = service.BuildForAcceptance(card);

        Assert.Equal(IntegrationVerificationStates.Verified, status.Verification?.State);
        Assert.Contains("Batch gate mapped-batch run run", status.Verification?.Reason);
    }

    [Fact]
    public void Acceptance_MissingRepositoryOrTip_PreservesEarlierVerification()
    {
        var deliverySha = PublishDelivery("missing-facts.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var service = new TaskIntegrationStatusService(git, deps.Settings, deps.Pipeline,
            NullLogger<TaskIntegrationStatusService>.Instance)
        {
            TestStatusOverride = _ => VerifiedStatus(deliverySha, deliverySha),
        };

        var missingRoot = service.BuildForAcceptance(card with { WatchPath = Path.Combine(_tempDir, "missing") });
        Assert.Equal(IntegrationVerificationStates.Verified, missingRoot.Verification?.State);

        RunGit(_repo, "update-ref", "-d", "refs/remotes/origin/develop");
        var missingTip = service.BuildForAcceptance(card);
        Assert.Equal(IntegrationVerificationStates.Verified, missingTip.Verification?.State);
    }

    [Fact]
    public void Acceptance_StaleGateEvidence_DoesNotAddGitCallsPerEntry()
    {
        var deliverySha = PublishDelivery("bounded-gates.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(deliverySha);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var laterSha = PublishLaterCommit("bounded-later.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
            PassedPublishedGate(laterSha, "AGT-LATER")));
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        var service = Service(deps, batches);
        int CountCalls()
        {
            using var telemetry = GitProcessTelemetry.BeginRequest(
                "acceptance-publication-budget", NullLogger.Instance, includeNested: true);
            Assert.Equal(IntegrationVerificationStates.Verified,
                service.BuildForAcceptance(card).Verification?.State);
            return GitProcessTelemetry.CurrentTally()!.Value.Spawns;
        }
        var baseline = CountCalls();
        for (var i = 0; i < 40; i++)
        {
            var staleSha = i.ToString("x40");
            Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
                PassedPublishedGate(staleSha, $"AGT-STALE-{i}")));
            WriteBatchEvidence(batches, $"stale-{i}", deliverySha, staleSha);
        }

        var withStaleEvidence = CountCalls();

        Assert.True(withStaleEvidence <= baseline,
            $"Stale evidence added Git calls: baseline={baseline}, with evidence={withStaleEvidence}.");
        Assert.InRange(withStaleEvidence, 0, baseline);
    }

    private static TaskIntegrationStatus VerifiedStatus(string deliverySha, string verificationSha) => new()
    {
        Status = IntegrationStatuses.Integrated,
        Sha = deliverySha,
        IntegrationBranch = "develop",
        Verification = new TaskIntegrationVerification
        {
            State = IntegrationVerificationStates.Verified,
            Sha = verificationSha,
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "Gate pre-develop-build-gate passed.",
        },
    };

    [Fact]
    public async Task Acceptance_CurrentGenerationCoveredByOwnVerifiedMerge_IsAccepted()
    {
        var older = PublishDelivery("earlier-generation.txt", "earlier delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{older}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deliverySha = PublishDelivery("current-generation.txt", "current delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        RunGit(_repo, "checkout", "-q", "-b", "fenced-result", deliverySha);
        RunGit(_repo, "commit", "-q", "--allow-empty", "-m", "fenced result snapshot");
        var fencedResult = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", $"{fencedResult}:refs/heads/{DeliveryRef}");
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(fencedResult);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        TaskJsonFile.UpdateFieldOrThrow(card.FolderPath, "commits", new[]
        {
            card.Commits[0] with { Sha = older, DeliveryGeneration = 1, SupersededBySha = deliverySha },
            card.Commits[0] with { Sha = deliverySha, DeliveryGeneration = 4 },
        });
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = deliverySha,
            IntegrationBranch = "develop",
            DeliveryShas = [older],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "Merge gate passed.",
        });
        var later = PublishLaterCommit("current-generation-later.txt");
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath,
            PassedPublishedGate(later, "AGT-LATER")));

        var classified = deps.Integration.BuildForCompletion(deps.Scanner.FindJob(Slug, _watchPath)!);
        Assert.Contains("superseded by", classified.Detail);
        Assert.Equal(IntegrationVerificationStates.Verified, classified.Verification?.State);

        var moved = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, moved.Status);
        Assert.Contains(deliverySha,
            deps.Scanner.FindJob(Slug, _watchPath)!.CompletionClaim?.Evidence);
    }

    [Fact]
    public async Task Acceptance_NewerDeliveryOutsideOwnVerifiedTree_IsRefused()
    {
        var oldTree = PublishDelivery("older-verified.txt", "older delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{oldTree}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var newerDelivery = PublishDelivery("newer-unverified.txt", "newer delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{newerDelivery}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(newerDelivery);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = oldTree,
            IntegrationBranch = "develop",
            DeliveryShas = [oldTree],
            Evidence = IntegrationVerificationEvidence.MergeGate,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
        });

        var moved = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, moved.Status);
        Assert.Contains("An owner can record a verification", moved.Message);
    }

    [Theory]
    [InlineData("superseded-a")]
    [InlineData("superseded-b")]
    [InlineData("already-integrated")]
    public async Task Acceptance_ContainedDeliveryCoveredByPublishedBatchBaseVerdict_IsAccepted(string outcome)
    {
        var deliverySha = PublishDelivery($"{outcome}.txt", "delivered\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var verifiedTree = PublishLaterCommit($"{outcome}-batch.txt");
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gates"));
        batches.RecordBaseVerdict(new BatchGateBaseVerdict(Project, verifiedTree,
            "profile", "pass", null, $"batch fixture-{outcome} verified and published this tip",
            Path.Combine(_tempDir, "gate.log"), new DateTimeOffset(VerificationFixtureAtUtc),
            BatchGateBaseCheckSources.PublishedBatch, 0, verifiedTree));
        var deps = Build(deliverySha, batchGates: batches);
        if (outcome.Contains("superseded", StringComparison.Ordinal))
        {
            var card = deps.Scanner.FindJob(Slug, _watchPath)!;
            IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
            {
                State = IntegrationVerificationStates.Unverified,
                Sha = verifiedTree,
                IntegrationBranch = "develop",
                Reason = "The last merge outcome was superseded.",
            });
        }

        var moved = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.Success, moved.Status);
        var evidence = deps.Scanner.FindJob(Slug, _watchPath)!.CompletionClaim?.Evidence;
        Assert.Contains($"fixture-{outcome}", evidence);
        Assert.Contains(verifiedTree, evidence);
    }

    private static void WriteBatchEvidence(BatchGateStore batches, string batchId,
        string baseSha, string candidateSha, string? outcome = "pass", bool published = true)
    {
        var folder = batches.BatchDirectory(batchId);
        var runs = Path.Combine(folder, "runs");
        Directory.CreateDirectory(runs);
        var evidence = Path.Combine(folder, "gate.log");
        File.WriteAllText(evidence, "passed");
        var scope = new BatchGateScope(Project, "fixture", "develop", "profile", "digest", "version");
        var at = DateTimeOffset.UnixEpoch.AddDays(1);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(
            new BatchGateManifest(batchId, scope, baseSha, "membership", at, [], [], []), options));
        if (published)
            File.WriteAllText(Path.Combine(folder, "publication.json"), JsonSerializer.Serialize(
                new BatchGatePublication(batchId, "membership", "run", baseSha, candidateSha,
                    candidateSha, 1, 1, at), options));
        var runName = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("run")));
        File.WriteAllText(Path.Combine(runs, runName + ".json"), JsonSerializer.Serialize(
            new BatchGateRunRecord("run", batchId, "membership", baseSha, candidateSha,
                "profile", "digest", "gate-host", 1, ["dotnet test"], at, evidence), options));
        if (outcome is not null)
            File.WriteAllText(Path.Combine(runs, runName + ".verdict.json"), JsonSerializer.Serialize(
                new BatchGateRunVerdict("run", batchId, "membership", candidateSha, "digest",
                    outcome, outcome, evidence, at), options));
    }

    private string PublishLaterCommit(string name, string? netChangeOf = null)
    {
        RunGit(_repo, "checkout", "-q", "-B", "later-publications", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, name), name + "\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", netChangeOf is null
            ? "later published delivery"
            : $"Integrate net change from {netChangeOf[..8]}\n\nAgent-Studio-Net-Change-Of: {netChangeOf}");
        var sha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        return sha;
    }

    private static PublishedGateEvidence PassedPublishedGate(string sha, string sourceJobId)
        => new(Project, "develop", sha, IntegrationGateJournal.PreDevelopBuildGateStep,
            sourceJobId, nameof(BuildTestGateVerdict.Ok), "passed", sha,
            DateTimeOffset.UnixEpoch.AddDays(1));
}
