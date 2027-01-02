using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.BatchGate;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// Members that leave without a gate, patch-equivalent containment, green
/// publication and red isolation.
/// </summary>
public sealed class BatchGatePilotPublicationTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Member_already_on_the_integration_branch_leaves_as_integrated_without_a_gate()
    {
        // AGT-3103: an operator pushed the delivery before its review settled.
        // The member needs neither a candidate nor a per-task gate.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-CONTAINED", "docs/contained.md");
        Git(_repo, "push", "-q", "origin", $"{member.ResultSha}:refs/heads/develop");
        var containedIn = RemoteTip();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListManifests());
        Assert.Empty(store.ListPending());
        AssertLane(member.Key, TaskStates.HumanReview);
        var ownership = Ownership(member.Key);
        Assert.Equal(containedIn, ownership?.ContainedInSha);
        Assert.True(ownership!.FallbackIntegrated);
        Assert.True(File.Exists(Path.Combine(TaskPaths.LogsDir(
            Path.Combine(_watchPath, TaskStates.HumanReview, member.Key)), ownership.FallbackEvidencePath!)));
        Assert.Equal(containedIn, RemoteTip());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ejected_member_published_under_another_sha_leaves_as_integrated_without_a_gate(
        bool interruptedGate)
    {
        // AGT-3143: the eject handoff skips formation, so it must apply the
        // containment check itself. A patch-equal copy on the branch counts.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-EJECT-CONTAINED", "docs/eject-contained.md");
        var containedIn = PublishPatchEquivalent(member.ResultSha);
        _gate.Batch = _ => throw new InvalidOperationException("Ejected member reached the batch suite.");
        _gate.Fallback = _ => throw new InvalidOperationException("Contained member ran a per-task gate.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        if (interruptedGate)
        {
            var pending = Assert.Single(store.ListPending());
            BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
                new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                    FallbackGateActive: true, FallbackGateStarts: 1));
        }
        Assert.True(pilot.RequestEject(ProjectName, member.Key));

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
        Assert.False(store.HasEject(ProjectName, member.Key));
        var ownership = HumanReviewOwnership(member.Key);
        Assert.Equal(containedIn, ownership?.ContainedInSha);
        Assert.True(ownership!.FallbackIntegrated);
        Assert.False(ownership.FallbackGateActive);
        Assert.Equal(Git(_origin, "rev-parse", containedIn + "^{tree}"),
            Git(_origin, "rev-parse", "refs/heads/develop^{tree}"));
    }

    [Fact]
    public async Task Member_ejected_from_a_red_base_hold_and_already_published_runs_no_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var ejected = SeedMember(factory, "DOC-HELD-CONTAINED", "docs/held-contained.md");
        SeedMember(factory, "DOC-HELD-RETAINED", "docs/held-retained.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha);
        _gate.Fallback = request => request.ExpectedSha == ejected.ResultSha
            ? throw new InvalidOperationException("Contained member ran a per-task gate.")
            : Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Paused);
        var containedIn = PublishPatchEquivalent(ejected.ResultSha);

        Assert.True(pilot.RequestEject(ProjectName, ejected.Key));
        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(containedIn, HumanReviewOwnership(ejected.Key)?.ContainedInSha);
        Assert.DoesNotContain(store.ListPending(), item => item.Subject.TaskKey == ejected.Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acceptance_repairs_an_unintegrated_fallback_marker_when_delivery_is_published(
        bool patchEquivalent)
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-FALLBACK-CONTAINED", "docs/fallback-contained.md",
            initialState: TaskStates.HumanReview);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, member.Key);
        var marker = BatchGateOwnershipStore.Read(folder)!;
        BatchGateOwnershipStore.Write(folder, marker with
        {
            FallbackTestedSha = member.ResultSha,
            FallbackIntegrated = false,
        });
        if (patchEquivalent) PublishPatchEquivalent(member.ResultSha);
        else Git(_repo, "push", "-q", "origin", $"{member.ResultSha}:refs/heads/develop");
        var containedIn = RemoteTip();

        if (patchEquivalent)
            Assert.Equal(Git(_repo, "show", $"{member.ResultSha}:docs/fallback-contained.md"),
                Git(_repo, "show", $"{containedIn}:docs/fallback-contained.md"));
        else
            Git(_origin, "merge-base", "--is-ancestor", member.ResultSha, "refs/heads/develop");

        // This test exercises fallback-marker repair. The published graph was
        // verified above; supply that containment fact so the unrelated Git
        // reachability projection cannot time out under suite load.
        ReportIntegrated(factory, member.Key, containedIn);

        using var response = await http.PostAsJsonAsync(
            $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed, operatorOverride = true,
                reason = "Published delivery verified by operator." });

        Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        AssertLane(member.Key, TaskStates.Completed);
        var ownership = Ownership(member.Key)!;
        Assert.Equal(containedIn, ownership.ContainedInSha);
        Assert.True(ownership.FallbackIntegrated);
        Assert.True(File.Exists(Path.Combine(TaskPaths.LogsDir(
            Path.Combine(_watchPath, TaskStates.Completed, member.Key)),
            ownership.FallbackEvidencePath!)));
        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);

        // AGT-3139: the reconciler reads the same containment as acceptance.
        await factory.Services.GetRequiredService<DeliveryChainReconciler>().RunOnceAsync();

        AssertLane(member.Key, TaskStates.Completed);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Acceptance_fetches_the_published_branch_before_the_claim_gate_and_not_again_under_it()
    {
        // AGT-5691: a network fetch under the claim gate makes every claim,
        // completion and move on the server wait for the remote.
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-FETCH-AHEAD", "docs/fetch-ahead.md",
            initialState: TaskStates.HumanReview);
        Git(_repo, "push", "-q", "origin", $"{member.ResultSha}:refs/heads/develop");
        var containedIn = RemoteTip();
        ReportIntegrated(factory, member.Key, containedIn);
        const string trackingRef = "refs/remotes/origin/develop";
        Git(_repo, "update-ref", "-d", trackingRef);

        Task<HttpResponseMessage> move;
        await LeaseEndpoints.ClaimGate.WaitAsync();
        try
        {
            move = http.PostAsJsonAsync(
                $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
                new { targetState = TaskStates.Completed, operatorOverride = true,
                    reason = "Published delivery verified by operator." });
            var waited = Stopwatch.StartNew();
            while (Git(_repo, "for-each-ref", "--format=%(objectname)", trackingRef) != containedIn
                && waited.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50);
            Assert.Equal(containedIn, Git(_repo, "for-each-ref", "--format=%(objectname)", trackingRef));
            // The preparation wrote nothing, and the move still waits for the gate.
            Assert.False(move.IsCompleted);
            AssertLane(member.Key, TaskStates.HumanReview);
            Assert.Null(HumanReviewOwnership(member.Key)?.ContainedInSha);
            // From here a second fetch would fail and refuse the move.
            Git(_repo, "remote", "set-url", "origin", Path.Combine(_origin, "gone"));
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }

        using var response = await move;
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        AssertLane(member.Key, TaskStates.Completed);
        Assert.Equal(containedIn, Ownership(member.Key)!.ContainedInSha);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Acceptance_does_not_fetch_for_a_refused_lane_and_is_refused_when_its_fetch_fails()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-FETCH-FAILS", "docs/fetch-fails.md",
            initialState: TaskStates.HumanReview);
        Git(_repo, "push", "-q", "origin", $"{member.ResultSha}:refs/heads/develop");
        var containedIn = RemoteTip();
        ReportIntegrated(factory, member.Key, containedIn);
        const string trackingRef = "refs/remotes/origin/develop";
        Task<HttpResponseMessage> Accept(string expectedSourceState) => http.PostAsJsonAsync(
            $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed, expectedSourceState, operatorOverride = true,
                reason = "Published delivery verified by operator." });

        // The caller saw another lane: refused without a call to the remote.
        Git(_repo, "update-ref", "-d", trackingRef);
        using (var wrongLane = await Accept(TaskStates.Ready))
            Assert.Equal(System.Net.HttpStatusCode.Conflict, wrongLane.StatusCode);
        Assert.Empty(Git(_repo, "for-each-ref", trackingRef));

        // The known tip holds the delivery, but the remote does not confirm it now.
        Git(_repo, "update-ref", trackingRef, containedIn);
        var origin = Git(_repo, "remote", "get-url", "origin");
        Git(_repo, "remote", "set-url", "origin", Path.Combine(_origin, "gone"));
        using (var unconfirmed = await Accept(TaskStates.HumanReview))
            Assert.False(unconfirmed.IsSuccessStatusCode);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Null(HumanReviewOwnership(member.Key)?.ContainedInSha);

        // The same acceptance succeeds once the remote answers again.
        Git(_repo, "remote", "set-url", "origin", origin);
        using var accepted = await Accept(TaskStates.HumanReview);
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        AssertLane(member.Key, TaskStates.Completed);
        Assert.Equal(containedIn, Ownership(member.Key)!.ContainedInSha);
    }

    private static void ReportIntegrated(WebApplicationFactory<Program> factory, string key, string containedIn)
        => factory.Services.GetRequiredService<TaskIntegrationStatusService>().TestStatusOverride = job =>
            job.Id == key
                ? new TaskIntegrationStatus
                {
                    Status = IntegrationStatuses.Integrated,
                    Sha = containedIn[..7],
                    IntegrationBranch = "develop",
                    TargetRefFingerprint = containedIn,
                    Detail = "Published fixture delivery.",
                }
                : null;

    [Fact]
    public async Task Patch_equivalent_member_leaves_through_its_containment_record_without_a_gate()
    {
        // AGT-3139: an operator candidate merge or a rebase published the
        // delivery's patches under another SHA. The per-task coordinator
        // checks ancestry only, so it would merge and gate the tree again.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-EQUIVALENT", "docs/equivalent.md");
        var containedIn = PublishPatchEquivalent(member.ResultSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListManifests());
        Assert.Empty(store.ListPending());
        Assert.Equal(containedIn, RemoteTip());
        AssertLane(member.Key, TaskStates.HumanReview);
        var ownership = Ownership(member.Key)!;
        Assert.Equal(containedIn, ownership.ContainedInSha);
        Assert.True(ownership.FallbackIntegrated);
        var mapping = Assert.Single(Card(factory, member.Key).IntegrationRecords,
            record => record.Classification == IntegrationRecordClasses.CuratedMapping);
        Assert.Equal(member.ResultSha, mapping.SourceSha);
        Assert.Equal(containedIn, mapping.IntegrationSha);
        Assert.Equal(member.RunAttemptId, mapping.DeliveryEpoch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Patch_equivalent_fallback_leaves_through_its_containment_record_without_a_gate(
        bool interruptedGate)
    {
        // AGT-3139: batch gating disabled after the member queued, or a per-task
        // gate the previous process lost, hands the member to a fallback. Its
        // patches are already published, so neither path may gate it again.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-EQUIVALENT-FALLBACK", "docs/equivalent-fallback.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        if (interruptedGate)
            BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
                new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                    FallbackGateActive: true, FallbackGateStarts: 1));
        else
            factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
                .SetBatchGate(ProjectName, new BatchGateFormationOptions(Enabled: false));
        var containedIn = PublishPatchEquivalent(member.ResultSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
        Assert.Equal(containedIn, RemoteTip());
        AssertLane(member.Key, TaskStates.HumanReview);
        var ownership = Ownership(member.Key)!;
        Assert.Equal(containedIn, ownership.ContainedInSha);
        Assert.True(ownership.FallbackIntegrated);
        Assert.False(ownership.FallbackGateActive);
    }

    [Fact]
    public async Task Accepted_patch_equivalent_member_stays_completed_through_a_reconciler_pass()
    {
        // AGT-3139: the delivery reconciler recomputes the integration status.
        // Read by ancestry alone, it returned the released card to Auto Review
        // and treated the accepted card's integrated-delivery claim as stale.
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-EQUIVALENT-ACCEPTED", "docs/equivalent-accepted.md");
        var containedIn = PublishPatchEquivalent(member.ResultSha);
        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);
        var reconciler = factory.Services.GetRequiredService<DeliveryChainReconciler>();

        await reconciler.RunOnceAsync();

        AssertLane(member.Key, TaskStates.HumanReview);
        using var response = await http.PostAsJsonAsync(
            $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed, operatorOverride = true,
                reason = "Published equivalent delivery verified by operator." });
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var accepted = Card(factory, member.Key);
        Assert.Equal(member.ResultSha, accepted.CompletionClaim?.ResultSha);
        var status = factory.Services.GetRequiredService<TaskIntegrationStatusService>()
            .BuildLookup([accepted])[accepted.TaskKey];
        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        // A passed content review records the claim on the integrated delivery
        // instead of the override; the reconciler must keep that claim fresh.
        Assert.Null(OperatorDecisionHarness.ReconciliationTarget(accepted with
        {
            CompletionClaim = accepted.CompletionClaim! with
            {
                Basis = CompletionClaimBases.IntegratedDelivery,
            },
        }, status));

        await reconciler.RunOnceAsync();

        AssertLane(member.Key, TaskStates.Completed);
        Assert.Equal(containedIn, RemoteTip());
        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
    }

    [Fact]
    public async Task Acceptance_with_uncontained_fallback_marker_returns_typed_conflict()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-FALLBACK-MISSING", "docs/fallback-missing.md",
            initialState: TaskStates.HumanReview);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, member.Key);
        BatchGateOwnershipStore.Write(folder, BatchGateOwnershipStore.Read(folder)! with
        {
            FallbackTestedSha = string.Empty,
            FallbackIntegrated = false,
        });

        using var response = await http.PostAsJsonAsync(
            $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed, operatorOverride = true,
                reason = "Operator reviewed the delivery." });

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("batch-gate-evidence-missing", body.RootElement.GetProperty("code").GetString());
        Assert.Equal("batch-gate-evidence-missing", body.RootElement.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("hint").GetString()));
        Assert.Null(Ownership(member.Key)?.ContainedInSha);
        AssertLane(member.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Published_batch_releases_admitted_member_and_starts_conflict_round()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var admitted = SeedMember(factory, "DOC-RECOVER-ADMITTED", "docs/admitted.md");
        var ejected = SeedMember(factory, "DOC-RECOVER-EJECTED", "README.md");
        var originalBase = RemoteTip();
        Git(_repo, "checkout", "-q", "--detach", originalBase);
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Integration changed this line.\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-qm", "integration conflict");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        _gate.Batch = request => Green(request.ExpectedSha);
        _gate.Fallback = _ => throw new InvalidOperationException("A conflicted member ran a per-task gate.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var closed = ClosePendingBatch(factory);
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        Assert.Contains(store.ListManifests(), manifest =>
            store.LatestState(manifest.BatchId).Phase == BatchPhase.Published);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.True(Directory.Exists(Path.Combine(_watchPath,
            TaskStates.HumanReview, admitted.Key)));
        await pilot.TickAsync(CancellationToken.None);
        AssertLane(admitted.Key, TaskStates.HumanReview);
        AssertLane(ejected.Key, TaskStates.Ready);
        var fact = Assert.Single(store.ListExecutions(ProjectName).Where(f => f.BatchRunId is not null));
        Assert.Equal([admitted.Key], fact.MemberKeys);
        Assert.Equal(closed.BatchId, fact.BatchId);
        Assert.Equal(2, store.ReadManifest(fact.BatchId!).Members.Count);
        var row = GateEconomicsEndpoints.ProjectRow(ProjectName, [],
            since: fact.StartedAtUtc.AddDays(-1), now: fact.CompletedAtUtc,
            retest: null, batchMetrics:
            [new BatchGateMetric(ProjectName, fact.MemberKeys!.Count, fact, Published: true)]);
        Assert.Equal(1, row.GatedMerges);
    }

    [Fact]
    public async Task Green_batch_publishes_the_tested_candidate_and_releases_every_member()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-GREEN-1", "docs/first.md");
        // The second delivery was cut on top of the first, so both replay with
        // identity SHA mappings onto one candidate.
        var second = SeedMember(factory, "DOC-GREEN-2", "docs/second.md",
            parentSha: first.ResultSha);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        var publication = store.ReadPublication(manifest.BatchId)!;
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.Equal(1, _gate.BatchRuns);
        foreach (var member in new[] { first, second })
        {
            AssertLane(member.Key, TaskStates.HumanReview);
            var record = store.TryReadMember(manifest.BatchId, member.Key, publication.BatchRunId);
            Assert.NotNull(record);
            Assert.Equal(member.RunAttemptId, record!.RunAttempt);
            Assert.Equal(publication.TestedCandidateSha, record.TestedCandidateSha);
        }
        Assert.Empty(store.ListPending());
        Assert.True(pilot.Report(ProjectName).CorrectnessFloorMet);
    }

    [Fact]
    public async Task Fix_round_member_with_a_develop_merge_joins_the_batch_by_a_candidate_merge()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var oldBase = RemoteTip();
        AdvanceOriginDevelop("docs/drift.md");
        var linear = SeedMember(factory, "DOC-LINEAR", "docs/linear.md");
        var fixRound = SeedMember(factory, "DOC-FIX-ROUND", "docs/fix-round.md",
            parentSha: oldBase, mergeFrom: "refs/remotes/origin/develop");
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        var publication = store.ReadPublication(manifest.BatchId)!;
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Equal("linear", store.ReadReplay(manifest.BatchId, linear.Key).Strategy);
        AssertMergedMember(store, manifest.BatchId, publication.BatchRunId, fixRound);
        AssertLane(linear.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Red_isolation_ejects_a_linear_offender_and_publishes_a_merged_fix_round_survivor()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var oldBase = RemoteTip();
        AdvanceOriginDevelop("docs/drift.md");
        var offender = SeedMember(factory, "DOC-OFFENDER", "docs/offender.md");
        var fixRound = SeedMember(factory, "DOC-FIX-SURVIVOR", "docs/fix-survivor.md",
            parentSha: oldBase, mergeFrom: "refs/remotes/origin/develop");
        // Only a candidate that carries the offender's file is red.
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/offender.md")
            ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        _gate.Fallback = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var primary = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        AssertPhase(store, primary.BatchId, BatchPhase.Red);
        var survivor = Assert.Single(store.ListManifests(), item =>
            store.LatestState(item.BatchId).Phase == BatchPhase.Published);
        Assert.Equal([fixRound.Key], survivor.Members.Select(member => member.TaskKey));
        var publication = store.ReadPublication(survivor.BatchId)!;
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.False(TreeHas(RemoteTip(), "docs/offender.md"));
        AssertMergedMember(store, survivor.BatchId, publication.BatchRunId, fixRound);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == offender.Key && finding.Status == "proven-red");
        AssertLane(offender.Key, TaskStates.Escalated);
    }

    [Fact]
    public async Task Isolation_publishes_green_child_and_continues_after_other_member_changes_delivery()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 3);
        var a = SeedMember(factory, "DOC-ISO-A", "docs/iso-a.md");
        var b = SeedMember(factory, "DOC-ISO-B", "docs/iso-b.md");
        var c = SeedMember(factory, "DOC-ISO-C", "docs/iso-c.md");
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var changed = false;
        _gate.Batch = request =>
        {
            var hasA = TreeHas(request.ExpectedSha!, "docs/iso-a.md");
            var hasB = TreeHas(request.ExpectedSha!, "docs/iso-b.md");
            var hasC = TreeHas(request.ExpectedSha!, "docs/iso-c.md");
            // AGT-3752: after A publishes, later children start on its tip.
            var ownA = hasA && TreeHas(RemoteTip(), "docs/iso-a.md");
            if (hasB && hasC && (!hasA || ownA) && !changed)
            {
                changed = true;
                Supersede(authority, b.Key);
            }
            return hasB ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        };
        _gate.Fallback = _ => throw new InvalidOperationException("Isolation member ran fallback.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.True(changed);
        AssertLane(a.Key, TaskStates.HumanReview);
        Assert.Null(Ownership(b.Key));
        Assert.Contains(store.ListManifests(), child => child.ParentBatchId is not null
            && child.Members.Select(member => member.TaskKey).SequenceEqual([c.Key])
            && store.ListRuns(child.BatchId).Count > 0);
        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == b.Key && finding.Status == "superseded");
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.NotEqual(store.ListManifests().Single(parent => parent.ParentBatchId is null).BaseSha,
            RemoteTip());
    }

    [Fact]
    public async Task Red_pair_and_green_child_persist_the_culprit_across_restart()
    {
        using var factory = BuildFactory();
        var client = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var a = SeedMember(factory, "DOC-PAIR-A", "docs/pair-a.md");
        var b = SeedMember(factory, "DOC-PAIR-B", "docs/pair-b.md");
        SeedMember(factory, "DOC-PAIR-C", "docs/pair-c.md");
        SeedMember(factory, "DOC-PAIR-D", "docs/pair-d.md");
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/pair-b.md")
            ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        _gate.Fallback = _ => throw new InvalidOperationException("Proven culprit ran fallback.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var findings = store.ListIsolationFindings(ProjectName);
        Assert.Contains(findings, finding => finding.TaskKey == b.Key
            && finding.Status == "proven-red");
        Assert.Contains(findings, finding => finding.TaskKey == a.Key
            && finding.Status == "proven-green");
        AssertLane(b.Key, TaskStates.Escalated);
        AssertLane(a.Key, TaskStates.HumanReview);
        using var state = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/state"));
        var culprit = Assert.Single(state.RootElement.GetProperty("isolationFindings").EnumerateArray(),
            finding => finding.GetProperty("status").GetString() == "proven-red");
        // AGT-3577: the finding names the child run that proved it and opens its evidence.
        var proving = culprit.GetProperty("provingBatchId").GetString();
        Assert.Contains(store.ListManifests(), manifest => manifest.BatchId == proving
            && manifest.ParentBatchId == culprit.GetProperty("parentBatchId").GetString()
            && manifest.Members.Any(member => member.TaskKey == b.Key));
        Assert.Contains(store.ListRuns(proving!), run =>
            run.BatchRunId == culprit.GetProperty("provingRunId").GetString());
        Assert.True(culprit.GetProperty("evidenceAvailable").GetBoolean());
        using var evidence = await client.GetAsync(
            $"/api/projects/{ProjectName}/batch-gate/isolation-evidence?parentBatchId="
            + Uri.EscapeDataString(culprit.GetProperty("parentBatchId").GetString()!)
            + "&taskKey=" + Uri.EscapeDataString(b.Key));
        Assert.Equal(System.Net.HttpStatusCode.OK, evidence.StatusCode);
        Assert.StartsWith("text/plain", evidence.Content.Headers.ContentType?.ToString());
        using var report = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/report"));
        Assert.Contains(report.RootElement.GetProperty("isolationFindings").EnumerateArray(),
            finding => finding.GetProperty("status").GetString() == "proven-green");

        factory.Dispose();
        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 4);
        Assert.Contains(restarted.Services.GetRequiredService<BatchGateStore>()
            .ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == b.Key && finding.Status == "proven-red");
    }

    [Fact]
    public async Task Interrupted_isolation_replans_from_child_findings()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 3);
        var a = SeedMember(factory, "DOC-RECOVER-A", "docs/recover-a.md");
        var b = SeedMember(factory, "DOC-RECOVER-B", "docs/recover-b.md");
        var c = SeedMember(factory, "DOC-RECOVER-C", "docs/recover-c.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var parent = ClosePendingBatch(factory);
        BatchGateStates.Reach(store, new BatchGateState(parent.BatchId, parent.MembershipDigest,
            BatchPhase.Running, null, 1, _clock));
        CloseChild([a.Key, b.Key], BatchPhase.Red);
        CloseChild([a.Key], BatchPhase.Green);
        CloseChild([b.Key, c.Key], BatchPhase.Running);
        _gate.Batch = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == b.Key && finding.Status == "proven-red");
        Assert.Contains(store.ListManifests(), manifest =>
            manifest.ParentBatchId is null && manifest.BatchId != parent.BatchId
            && manifest.Members.Select(member => member.TaskKey).SequenceEqual([a.Key, c.Key]));
        AssertLane(b.Key, TaskStates.Escalated);

        void CloseChild(string[] keys, BatchPhase phase)
        {
            var members = parent.Members.Where(member => keys.Contains(member.TaskKey)).ToArray();
            var digest = BatchGatePolicy.MembershipDigest(parent.BaseSha, parent.Scope, members);
            var child = parent with
            {
                BatchId = Guid.NewGuid().ToString("N"),
                MembershipDigest = digest,
                Members = members,
                ParentBatchId = parent.BatchId,
            };
            store.CloseManifest(child);
            if (phase == BatchPhase.Red)
            {
                var runId = Guid.NewGuid().ToString("N");
                var evidence = Path.Combine(_workspace, runId + ".jsonl");
                File.WriteAllText(evidence, JsonSerializer.Serialize(Red(child.BaseSha)));
                BatchGateStates.Reach(store, new BatchGateState(child.BatchId, digest,
                    BatchPhase.Assembled, child.BaseSha, 1, _clock));
                store.RecordRun(new BatchGateRunRecord(runId, child.BatchId, digest,
                    child.BaseSha, child.BaseSha, child.Scope.GateProfile,
                    child.Scope.GateProfileDigest, "fixture", 1, ["echo test"], _clock, evidence));
                store.RecordVerdict(new BatchGateRunVerdict(runId, child.BatchId, digest,
                    child.BaseSha, child.Scope.GateProfileDigest, "red",
                    "DeterministicSuiteRed", evidence, _clock));
            }
            BatchGateStates.Reach(store, new BatchGateState(child.BatchId, digest, phase,
                phase == BatchPhase.Red ? child.BaseSha : null, 1, _clock));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Red_parent_is_paused_and_members_released_after_restart(bool childRunning)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var members = Enumerable.Range(1, 4)
            .Select(index => SeedMember(factory, $"DOC-RED-RESTART-{index}", $"docs/red-restart-{index}.md"))
            .ToArray();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var parent = ClosePendingBatch(factory);
        _gate.Batch = request => Green(request.ExpectedSha);
        BatchGateStates.Reach(store, new BatchGateState(parent.BatchId, parent.MembershipDigest,
            BatchPhase.Red, null, 1, _clock, "deterministic suite red"));
        if (childRunning)
        {
            var subset = parent.Members.Take(2).ToArray();
            var digest = BatchGatePolicy.MembershipDigest(parent.BaseSha, parent.Scope, subset);
            var child = parent with { BatchId = Guid.NewGuid().ToString("N"),
                MembershipDigest = digest, Members = subset, ParentBatchId = parent.BatchId,
                Diagnostic = true };
            store.CloseManifest(child);
            BatchGateStates.Reach(store, new BatchGateState(child.BatchId, digest,
                BatchPhase.Running, null, 1, _clock));
            // The abandoned child may already have cleared every parent's
            // ownership marker before the restarted host sees the red parent.
            foreach (var item in store.ListPending())
                BatchGateOwnershipStore.Write(item.JobFolderPath,
                    new BatchGateOwnership(item.ReviewAttemptId, item.Subject));
        }
        else
        {
            // The red verdict can be durable while the old process still
            // owns a two-minute coordinator lease. Its dead PID is reclaimable.
            var held = factory.Services.GetRequiredService<BatchGateLeaseService>()
                .TryAcquire(parent.Scope, "old-process")!;
            var path = Assert.Single(Directory.GetFiles(
                Path.Combine(_workspace, "batch-gate-leases"), "lease.json",
                SearchOption.AllDirectories));
            File.WriteAllText(path, JsonSerializer.Serialize(held with { ProcessId = int.MaxValue }));
        }

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 4);
        var guard = restarted.Services.GetRequiredService<BatchIsolationGuard>();
        var scanner = restarted.Services.GetRequiredService<TaskScannerService>();
        foreach (var member in members)
            Assert.Null(guard.Find(scanner.FindJob(member.Key, _watchPath)!));
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Equal(BatchPhase.Paused, store.LatestState(parent.BatchId).Phase);
        Assert.Equal("isolation interrupted", store.LatestState(parent.BatchId).Reason);
        if (childRunning)
            Assert.Equal(BatchPhase.Abandoned, store.LatestState(Assert.Single(
                store.ListManifests(), manifest => manifest.ParentBatchId == parent.BatchId).BatchId).Phase);
        foreach (var member in members)
        {
            Assert.NotEqual(parent.BatchId, Ownership(member.Key)?.BatchId);
            Assert.Null(guard.Find(scanner.FindJob(member.Key, _watchPath)!));
        }
    }

}
