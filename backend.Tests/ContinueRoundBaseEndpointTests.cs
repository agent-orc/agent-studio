using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3483 (operator-agent-level Dossier, OP-3) at the HTTP boundary:
/// <c>POST /api/tasks/{id}/continue</c> starts from the card's latest result
/// ref, refuses a <c>baseRef</c> the card does not own, and refuses continue,
/// steer and requeue for a member of an isolating batch while eject stays
/// allowed. The cases use only the wire shape, so they also describe the
/// behaviour before the change: there the ref was ignored and every round was
/// accepted.
/// </summary>
public sealed class ContinueRoundBaseEndpointTests : IDisposable
{
    private const string Project = "base-ref";
    private static readonly DateTimeOffset Reviewed = new(2026, 11, 4, 8, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "continue-base-" + Guid.NewGuid().ToString("N"));
    private string WatchPath => Path.Combine(_root, "projects", Project);

    [Theory]
    [InlineData("continue")]
    [InlineData("steer")]
    [InlineData("extend")]
    public async Task Repair_round_defaults_to_its_recorded_resolution_and_can_claim_it(string mode)
    {
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (repair, branch, resolution) = SeedOwnedConflict(factory);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        Assert.NotNull(leases.ConflictHold(repair, branch));

        var response = await client.PostAsJsonAsync(Route(repair.Id, "continue"),
            new { mode, prompt = "Redeliver the repair." });

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var selected = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("base");
        Assert.Equal(resolution.Ref, selected.GetProperty("ref").GetString());
        Assert.Equal(resolution.CommitSha, selected.GetProperty("sha").GetString());
        Assert.Equal("conflict-resolution", selected.GetProperty("source").GetString());
        var saved = ContinuationBaseStore.Read(repair.FolderPath);
        Assert.Equal(resolution.Ref, saved?.Ref);
        Assert.Equal(resolution.AttemptId, saved?.AttemptId);
        Assert.True(saved?.RetainUntilIntegrated);
        var recorded = Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(repair.FolderPath),
            row => row.Kind == TimelineEventKinds.ContinuationBaseRecorded);
        Assert.Equal("conflict-resolution", recorded.Details!["base"]);
        Assert.Contains("the recorded conflict resolution", recorded.Summary);

        Assert.Null(leases.ConflictHold(repair, branch));
        var claim = ClaimCard(leases, repair, branch, "next-runner");
        Assert.True(claim.Granted, claim.Message);
        Assert.NotNull(factory.Services.GetRequiredService<IntegrationConflictOwnership>()
            .Owned(repair, claim.Lease!.AttemptId!, claim.Lease.FencingToken, branch));
        Assert.Equal(saved, ContinuationBaseStore.ConsumeForClaim(repair.FolderPath));
        Assert.Equal(saved, ContinuationBaseStore.Read(repair.FolderPath));
    }

    [Theory]
    [InlineData("continue")]
    [InlineData("steer")]
    [InlineData("extend")]
    public async Task Original_round_defaults_to_its_recorded_resolution_and_can_claim_it(string mode)
    {
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (original, branch, resolution) = SeedOwnedConflict(factory, originalOwns: true);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var previous = ContinuationBaseStore.Read(original.FolderPath);
        Assert.NotEqual(resolution.CommitSha, previous!.CommitSha);
        Assert.Contains("does not match the recorded resolution", leases.ConflictHold(original, branch));

        var response = await client.PostAsJsonAsync(Route(original.Id, "continue"),
            new { mode, prompt = "Redeliver the resolution." });

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var selected = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("base");
        Assert.Equal(resolution.Ref, selected.GetProperty("ref").GetString());
        Assert.Equal(resolution.CommitSha, selected.GetProperty("sha").GetString());
        Assert.Equal("conflict-resolution", selected.GetProperty("source").GetString());
        var saved = ContinuationBaseStore.Read(original.FolderPath);
        Assert.Equal(resolution.Ref, saved?.Ref);
        Assert.Equal(resolution.CommitSha, saved?.CommitSha);
        Assert.Equal(resolution.AttemptId, saved?.AttemptId);
        Assert.True(saved?.RetainUntilIntegrated);

        Assert.Null(leases.ConflictHold(original, branch));
        var claim = ClaimCard(leases, original, branch, "next-runner");
        Assert.True(claim.Granted, claim.Message);
        Assert.NotNull(factory.Services.GetRequiredService<IntegrationConflictOwnership>()
            .Owned(original, claim.Lease!.AttemptId!, claim.Lease.FencingToken, branch));
        Assert.Equal(saved, ContinuationBaseStore.ConsumeForClaim(original.FolderPath));
    }

    [Fact]
    public async Task Original_round_does_not_use_the_resolution_owned_by_the_repair_card()
    {
        await using var factory = BuildFactory();
        var (repair, branch, _) = SeedOwnedConflict(factory);
        var original = factory.Services.GetRequiredService<TaskScannerService>().FindJob("AGT-ORIGINAL", WatchPath)!;
        var previous = ContinuationBaseStore.Read(repair.FolderPath)!;
        Assert.True(ContinuationBaseStore.Save(original.FolderPath, previous));

        var ownership = factory.Services.GetRequiredService<IntegrationConflictOwnership>();
        Assert.NotNull(ownership.ResolutionForContinue(repair, branch, previous));
        Assert.Null(ownership.ResolutionForContinue(original, branch, previous));
    }

    [Fact]
    public async Task Original_round_does_not_use_a_published_resolution()
    {
        await using var factory = BuildFactory();
        var (original, branch, resolution) = SeedOwnedConflict(factory, originalOwns: true);
        var previous = ContinuationBaseStore.Read(original.FolderPath)!;
        var ownership = factory.Services.GetRequiredService<IntegrationConflictOwnership>();
        Assert.Equal(resolution, ownership.ResolutionForContinue(original, branch, previous));
        var subject = ReviewSubjectStore.Read(original.FolderPath)!;
        var conflict = ownership.Owned(original, subject.RunAttemptId, subject.FencingToken, branch)!.Value.Conflict;
        var publication = new ConflictPublication(resolution.CommitSha, "gate", "Exact tree passed.");
        Assert.True(ownership.Approve(original, conflict, publication));
        Assert.True(ownership.Confirm(original, conflict, publication));
        Assert.Equal(publication, ownership.ReadPublication(original, branch));

        Assert.Null(ownership.ResolutionForContinue(original, branch, previous));
    }

    [Fact]
    public async Task Repair_round_honors_an_explicit_ref_over_its_recorded_resolution()
    {
        const string explicitRef = "refs/heads/salvage/repair";
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (repair, _, resolution) = SeedOwnedConflict(factory, explicitRef);

        var response = await client.PostAsJsonAsync(Route(repair.Id, "continue"),
            new { prompt = "Continue on the salvage branch.", baseRef = explicitRef });

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var selected = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("base");
        Assert.Equal(explicitRef, selected.GetProperty("ref").GetString());
        Assert.Equal("explicit", selected.GetProperty("source").GetString());
        var saved = ContinuationBaseStore.ConsumeForClaim(repair.FolderPath);
        Assert.Equal(explicitRef, saved?.Ref);
        Assert.Equal(resolution.CommitSha, saved?.CommitSha);
        Assert.Null(ContinuationBaseStore.Read(repair.FolderPath));
    }

    [Theory]
    [InlineData(TaskStates.AutoReview, true)]
    [InlineData(TaskStates.AutoReview, false)]
    [InlineData(TaskStates.HumanReview, false)]
    [Trait("Category", "MachineBound")]
    public async Task Second_gate_failure_fix_round_claims_the_first_repairs_delivery(string lane, bool gate)
    {
        const string id = "AGT-5784";
        using var repo = new CheckoutFileFixture("gate-repair");
        SeedReviewedCard(id, lane);
        var review = Path.Combine(WatchPath, lane, id);
        var ready = Path.Combine(WatchPath, TaskStates.Ready, id);
        await using var factory = BuildFactory(repository: repo.Root);
        var runner = factory.Services.GetRequiredService<TaskRunnerService>();

        ReviewSubjectRecord Deliver(string attempt, int generation)
        {
            repo.Write("repair.txt", attempt);
            repo.Commit();
            var sha = CheckoutFileFixture.Git(repo.Root, "rev-parse", "HEAD").Trim();
            var reference = AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult(attempt, generation, sha);
            CheckoutFileFixture.Git(repo.Root, "update-ref", reference, sha);
            var subject = new ReviewSubjectRecord
            {
                TaskKey = id,
                Project = Project,
                AttemptChainId = "chain-" + id,
                RunAttemptId = attempt,
                ResultSha = sha,
                ImmutableResultRef = reference,
                CompletedAtUtc = Reviewed.AddMinutes(generation),
            };
            ReviewSubjectStore.Write(review, subject);
            return subject;
        }

        Task<ContinueJobResponse> QueueRepair(string failure)
            => gate
                ? runner.ContinueJobAsync(id, failure, WatchPath, mode: ContinueModes.Extend,
                    triggeredBy: GateFailureRouter.FixRoundSource)
                : runner.ContinueJobAsync(id, failure, WatchPath);

        var conflict = Deliver("conflict", 1);
        var pin = new ContinuationBaseRecord(conflict.ImmutableResultRef!, conflict.ResultSha,
            ContinueRoundBasePolicy.Reason, conflict.RunAttemptId, Reviewed.UtcDateTime, RetainUntilIntegrated: true);
        Assert.True(ContinuationBaseStore.Save(review, pin));
        var reviewingTask = File.ReadAllText(Path.Combine(review, "task.json"));
        await QueueRepair("Repair the first failing test.");
        Assert.Equal(pin, ContinuationBaseStore.ConsumeForClaim(ready));
        ContinuationBaseStore.ClearAfterCompletion(ready);
        Directory.Move(ready, review);
        File.WriteAllText(Path.Combine(review, "task.json"), reviewingTask);
        var repair = Deliver("first-repair", 2);

        var queued = await QueueRepair("Repair the next failing test.");

        var claimed = Assert.IsType<ContinuationBaseRecord>(ContinuationBaseStore.ConsumeForClaim(ready));
        Assert.Equal(repair.ResultSha, claimed.CommitSha);
        Assert.Equal(repair.ImmutableResultRef, claimed.Ref);
        Assert.Equal(repair.RunAttemptId, claimed.AttemptId);
        Assert.True(claimed.RetainUntilIntegrated);
        Assert.Equal(repair.ResultSha, queued.Base?.Sha);
        Assert.Equal(claimed, ContinuationBaseStore.Read(ready));
    }

    [Theory]
    [InlineData(false, "not-ancestor")]
    [InlineData(true, "ancestry-check-failed")]
    [Trait("Category", "MachineBound")]
    public async Task Continue_keeps_the_resolution_and_reports_both_commits_when_ancestry_is_unproven(
        bool missingCommit, string reason)
    {
        const string id = "AGT-PROTECTED";
        using var repo = new CheckoutFileFixture("protected-result");
        repo.Commit();
        var delivery = CheckoutFileFixture.Git(repo.Root, "rev-parse", "HEAD").Trim();
        repo.Commit();
        var resolution = CheckoutFileFixture.Git(repo.Root, "rev-parse", "HEAD").Trim();
        SeedReviewedCard(id, TaskStates.HumanReview);
        var folder = Path.Combine(WatchPath, TaskStates.HumanReview, id);
        var subject = ReviewSubjectStore.Read(folder)!;
        var candidate = missingCommit ? subject.ResultSha : delivery;
        ReviewSubjectStore.Write(folder, subject with
        {
            ResultSha = candidate,
            ImmutableResultRef = AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult("other", 2, candidate),
        });
        var saved = new ContinuationBaseRecord("refs/heads/resolution", resolution, ContinueRoundBasePolicy.Reason,
            "conflict", Reviewed.UtcDateTime, RetainUntilIntegrated: true);
        Assert.True(ContinuationBaseStore.Save(folder, saved));
        await using var factory = BuildFactory(repository: repo.Root);
        using var client = Client(factory);

        var response = await client.PostAsJsonAsync(Route(id, "continue"), new { prompt = "Fix the findings." });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var ready = Path.Combine(WatchPath, TaskStates.Ready, id);
        Assert.Equal(saved, ContinuationBaseStore.ConsumeForClaim(ready));
        var row = Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(ready),
            item => item.Kind == TimelineEventKinds.ContinuationBaseRecorded);
        Assert.Equal(resolution, row.Details!["sha"]);
        Assert.Equal(candidate, row.Details["candidateSha"]);
        Assert.Equal(reason, row.Details["ancestry"]);
    }

    [Fact]
    public async Task Continue_without_a_ref_starts_from_the_cards_latest_result_ref()
    {
        var (resultRef, sha) = SeedReviewedCard("AGT-LATEST", TaskStates.HumanReview);
        await using var factory = BuildFactory();
        using var client = Client(factory);

        var response = await client.PostAsJsonAsync(Route("AGT-LATEST", "continue"),
            new { prompt = "Tighten the wording of the summary." });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("queued", body.GetProperty("status").GetString());
        Assert.True(body.TryGetProperty("base", out var resolved) && resolved.ValueKind == JsonValueKind.Object,
            "the response names the resolved base: " + body);
        Assert.Equal(resultRef, resolved.GetProperty("ref").GetString());
        Assert.Equal(sha, resolved.GetProperty("sha").GetString());
        Assert.Equal("latest-result", resolved.GetProperty("source").GetString());

        // The claim reads this record and hands it to the runner as the run base.
        var readyFolder = Path.Combine(WatchPath, TaskStates.Ready, "AGT-LATEST");
        var claimed = ContinuationBaseStore.ConsumeForClaim(readyFolder);
        Assert.Equal(resultRef, claimed?.Ref);
        Assert.Equal(sha, claimed?.CommitSha);
        var recorded = Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(readyFolder),
            row => row.Kind == TimelineEventKinds.ContinuationBaseRecorded);
        Assert.Equal(sha, recorded.Details!["sha"]);
    }

    [Fact]
    public async Task Continue_with_a_base_ref_the_card_does_not_own_returns_400()
    {
        SeedReviewedCard("AGT-FOREIGN", TaskStates.HumanReview);
        await using var factory = BuildFactory();
        using var client = Client(factory);

        var response = await client.PostAsJsonAsync(Route("AGT-FOREIGN", "continue"), new
        {
            prompt = "Continue from the other delivery.",
            baseRef = "refs/heads/agent-studio/results/run_other/fence-1/" + new string('e', 40),
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("base-ref-not-on-card", body.GetProperty("error").GetString());
        var folder = Path.Combine(WatchPath, TaskStates.HumanReview, "AGT-FOREIGN");
        Assert.True(Directory.Exists(folder), "a refused round leaves the card in its lane");
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.json")));
        Assert.Null(ContinuationBaseStore.Read(folder));
    }

    [Fact]
    public async Task Continue_with_a_base_ref_of_the_card_starts_from_it()
    {
        var (_, sha) = SeedReviewedCard("AGT-NAMED", TaskStates.HumanReview, legacyRef: "agent-studio/salvage/AGT-NAMED");
        await using var factory = BuildFactory();
        using var client = Client(factory);

        var response = await client.PostAsJsonAsync(Route("AGT-NAMED", "continue"),
            new { prompt = "Continue on the salvage branch.", mode = "extend", baseRef = "agent-studio/salvage/AGT-NAMED" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var resolved = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("base");
        Assert.Equal("refs/heads/agent-studio/salvage/AGT-NAMED", resolved.GetProperty("ref").GetString());
        Assert.Equal(sha, resolved.GetProperty("sha").GetString());
        Assert.Equal("explicit", resolved.GetProperty("source").GetString());
    }

    [Fact]
    public async Task Member_of_an_isolating_batch_refuses_continue_steer_extend_failure_continue_and_requeue_while_eject_succeeds()
    {
        SeedReviewedCard("AGT-ISO", TaskStates.AutoReview);
        await using var factory = BuildFactory(isolationFlightActive: true);
        using var client = Client(factory);
        var flight = SeedIsolatingFlight(factory, "AGT-ISO");

        foreach (var mode in new[] { "continue", "steer", "extend" })
        {
            var round = await client.PostAsJsonAsync(Route("AGT-ISO", "continue"),
                new { prompt = "Fix the failing test.", mode });
            await AssertIsolationRefusalAsync(round, flight.BatchId);
        }
        var failureCheck = await client.GetAsync(Route("AGT-ISO", "failure/continue"));
        Assert.Equal(HttpStatusCode.OK, failureCheck.StatusCode);
        var checkBody = await failureCheck.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(checkBody.GetProperty("available").GetBoolean());
        Assert.True(checkBody.GetProperty("isolationActive").GetBoolean());
        Assert.Equal(BatchIsolationGuardPolicy.Message(new BatchIsolationMembership(Project, "AGT-ISO", flight.BatchId)),
            checkBody.GetProperty("reason").GetString());
        var failureRound = await client.PostAsJsonAsync(Route("AGT-ISO", "failure/continue"), new { });
        var failureBody = await AssertIsolationRefusalAsync(failureRound, flight.BatchId);
        Assert.Equal(checkBody.GetProperty("reason").GetString(), failureBody.GetProperty("message").GetString());
        Assert.Equal(Project, failureBody.GetProperty("project").GetString());
        Assert.Equal("AGT-ISO", failureBody.GetProperty("taskKey").GetString());
        var requeue = await client.PostAsJsonAsync(Route("AGT-ISO", "move"),
            new { targetState = TaskStates.Ready, reason = "Run it again" });
        await AssertIsolationRefusalAsync(requeue, flight.BatchId);
        var batchMove = await factory.Services.GetRequiredService<IBatchMoveItemExecutor>().ExecuteAsync(
            new BatchMoveItem { JobId = "AGT-ISO", WatchPath = WatchPath, TargetState = TaskStates.Ready },
            default, "human:operator");
        Assert.Equal("rejected", batchMove.Status);
        Assert.StartsWith("batch-isolation-active", batchMove.Message, StringComparison.Ordinal);

        var folder = Path.Combine(WatchPath, TaskStates.AutoReview, "AGT-ISO");
        Assert.True(Directory.Exists(folder), "a refused round leaves the member in its lane");
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.json")));

        var eject = await client.PostAsync(
            $"/api/projects/{Project}/batch-gate/members/AGT-ISO/eject", content: null);
        Assert.Equal(HttpStatusCode.Accepted, eject.StatusCode);
        Assert.True(factory.Services.GetRequiredService<BatchGateStore>().HasEject(Project, "AGT-ISO"));

        // When isolation ends without a verdict the batch pauses; the member takes rounds again.
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        BatchGateStates.Reach(store, new BatchGateState(flight.BatchId, flight.MembershipDigest, BatchPhase.Paused,
            new string('b', 40), 1, Reviewed.AddMinutes(30), "unresolved-cohort:AGT-ISO"));
        var after = await client.PostAsJsonAsync(Route("AGT-ISO", "continue"),
            new { prompt = "Fix the failing test." });
        Assert.Equal(HttpStatusCode.Accepted, after.StatusCode);
    }

    [Fact]
    public async Task Isolation_that_starts_after_the_first_check_refuses_the_continue_under_the_gate()
    {
        SeedReviewedCard("AGT-ISO-LATE", TaskStates.AutoReview);
        var checks = 0;
        await using var factory = BuildFactory(isolationFlightActive: true, _ => Interlocked.Increment(ref checks) > 1);
        using var client = Client(factory);
        var flight = SeedIsolatingFlight(factory, "AGT-ISO-LATE");

        var round = await client.PostAsJsonAsync(Route("AGT-ISO-LATE", "continue"), new { prompt = "Fix the failing test." });

        await AssertIsolationRefusalAsync(round, flight.BatchId);
        Assert.Equal(2, checks);
        var folder = Path.Combine(WatchPath, TaskStates.AutoReview, "AGT-ISO-LATE");
        Assert.True(Directory.Exists(folder));
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.json")));
    }

    [Fact]
    public async Task Red_parent_without_a_live_flight_allows_a_continue_round()
    {
        SeedReviewedCard("AGT-RED-IDLE", TaskStates.AutoReview);
        await using var factory = BuildFactory();
        using var client = Client(factory);
        SeedIsolatingFlight(factory, "AGT-RED-IDLE");

        var response = await client.PostAsJsonAsync(Route("AGT-RED-IDLE", "continue"),
            new { prompt = "Fix the failing test." });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    /// <summary>
    /// AGT-3582: the task detail's Continue form shows the run base before the
    /// operator sends the round. The preview names the base the round would
    /// get and writes nothing.
    /// </summary>
    [Fact]
    public async Task Base_preview_names_the_latest_result_ref_and_leaves_the_card_unchanged()
    {
        var (resultRef, sha) = SeedReviewedCard("AGT-PREVIEW", TaskStates.Completed);
        await using var factory = BuildFactory();
        using var client = Client(factory);

        var response = await client.GetAsync(Route("AGT-PREVIEW", "continue/base"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var resolved = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("base");
        Assert.Equal(resultRef, resolved.GetProperty("ref").GetString());
        Assert.Equal(sha, resolved.GetProperty("sha").GetString());
        Assert.Equal("latest-result", resolved.GetProperty("source").GetString());
        var folder = Path.Combine(WatchPath, TaskStates.Completed, "AGT-PREVIEW");
        Assert.True(Directory.Exists(folder), "the preview leaves the card in its lane");
        Assert.Null(ContinuationBaseStore.Read(folder));
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.json")));
    }

    [Fact]
    public async Task Base_preview_is_null_for_a_card_without_a_result_ref()
    {
        var folder = Path.Combine(WatchPath, TaskStates.HumanReview, "AGT-NOREF");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = "AGT-NOREF", ["title"] = "AGT-NOREF", ["state"] = TaskStates.HumanReview, ["order"] = 1,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "# AGT-NOREF\n");
        await using var factory = BuildFactory();
        using var client = Client(factory);

        var response = await client.GetAsync(Route("AGT-NOREF", "continue/base"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, body.GetProperty("base").ValueKind);
    }

    /// <summary>
    /// AGT-3582: the failure check answers with the refusal text the failure
    /// continuation would answer, so the task detail hides the action and the
    /// operator never meets the 409.
    /// </summary>
    [Fact]
    public async Task Failure_check_names_the_refusal_without_continuing()
    {
        SeedReviewedCard("AGT-NOFAIL", TaskStates.Backlog);
        await using var factory = BuildFactory();
        using var client = Client(factory);

        var response = await client.GetAsync(Route("AGT-NOFAIL", "failure/continue"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("available").GetBoolean());
        Assert.Equal("A failure continuation requires a delivered task.", body.GetProperty("reason").GetString());
        var folder = Path.Combine(WatchPath, TaskStates.Backlog, "AGT-NOFAIL");
        Assert.True(Directory.Exists(folder), "the check leaves the card in its lane");
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.json")));
    }

    private static async Task<JsonElement> AssertIsolationRefusalAsync(HttpResponseMessage response, string flight)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("batch-isolation-active", body.GetProperty("error").GetString());
        Assert.Equal(flight, body.GetProperty("flight").GetString());
        return body;
    }

    private (TaskInfo Card, string Branch, ContinuationBaseRecord Resolution) SeedOwnedConflict(
        WebApplicationFactory<Program> factory, string? legacyRef = null, bool originalOwns = false)
    {
        const string originalId = "AGT-ORIGINAL";
        const string repairId = "AGT-REPAIR";
        SeedReviewedCard(originalId, originalOwns ? TaskStates.Ready : TaskStates.AutoReview);
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        index.ForceRefresh();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var original = scanner.FindJob(originalId, WatchPath)!;
        var delivery = ReviewSubjectStore.Read(original.FolderPath)!;
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        settings.SetExecutionRunner(Project, "repair-runner", remoteExecutionEnabled: true);
        var branch = settings.Get(Project).IntegrationBranch;
        var source = IntegrationConflictOwnership.SourceFor(original, branch);
        var card = original;
        if (!originalOwns)
        {
            SeedReviewedCard(repairId, TaskStates.Ready, creationSource: source);
            index.ForceRefresh();
            card = scanner.FindJob(repairId, WatchPath)!;
            File.Delete(ReviewSubjectStore.PathFor(card.FolderPath));
            IntegrationConflictOwnership.LinkRepair(card, original);
        }
        IntegrationConflictOwnership.WriteQuarantine(original, new QuarantinedIntegrationDelivery(
            1, "repair-recorded", delivery, MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict)
                with { PreviousIntegrationSha = new string('a', 40) },
            branch, ["shared.txt"], originalOwns ? null : card.Id, source, null));
        Assert.True(ContinuationBaseStore.Save(card.FolderPath,
            new ContinuationBaseRecord(delivery.ImmutableResultRef!, delivery.ResultSha, ContinueRoundBasePolicy.Reason,
                delivery.RunAttemptId, Reviewed.UtcDateTime, RetainUntilIntegrated: true)));
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var claim = ClaimCard(leases, card, branch, "repair-runner");
        Assert.True(claim.Granted, claim.Message);
        var lease = claim.Lease!;
        leases.Release(new RunLeaseReleaseRequest(lease.TaskKey, lease.LeaseId, lease.FencingToken,
            lease.RunnerId, lease.AttemptId, lease.AuthorityEpoch, "repair-release"));
        var resolution = IntegrationConflictOwnershipTests.SeedRecordedResolution(original, lease);
        ReviewSubjectStore.Write(card.FolderPath, delivery with
        {
            TaskKey = card.TaskKey, RunAttemptId = resolution.AttemptId, FencingToken = lease.FencingToken,
            ImmutableResultRef = resolution.Ref, ResultSha = resolution.CommitSha, ResultRef = legacyRef,
        });
        return (card, branch, resolution);
    }

    private static RunLeaseResponse ClaimCard(RunLeaseService leases, TaskInfo card, string branch, string runner)
        => leases.GuardClaim(card, branch, () => leases.TryAcquire(new RunLeaseAcquireRequest(
            card.TaskKey, runner, runner, "fixture-host", 7, "remote-runner")));

    private (string Ref, string Sha) SeedReviewedCard(string id, string state, string? legacyRef = null,
        string creationSource = "human")
    {
        var folder = Path.Combine(WatchPath, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["title"] = id,
            ["state"] = state,
            ["order"] = 1,
            ["agent"] = "claude",
            ["creationSource"] = creationSource,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# {id}\n\nOriginal task.\n");
        var sha = new string('b', 40);
        var resultRef = AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult("run-" + id, 3, sha);
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = id,
            RunAttemptId = "run-" + id,
            AttemptChainId = "chain-" + id,
            Project = Project,
            ResultSha = sha,
            ImmutableResultRef = resultRef,
            ResultRef = legacyRef,
            CompletedAtUtc = Reviewed,
        });
        return (resultRef, sha);
    }

    private BatchGateManifest SeedIsolatingFlight(WebApplicationFactory<Program> factory, string id)
    {
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var folder = Path.Combine(WatchPath, TaskStates.AutoReview, id);
        var baseSha = new string('a', 40);
        var resultSha = new string('b', 40);
        var scope = new BatchGateScope(Project, "repo", "develop", "full", "digest", "v1");
        var subject = new BatchGateSubject(id, Project, "repo", "develop", "full", "digest", "v1",
            AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult("run-" + id, 3, resultSha),
            resultSha, "run-" + id, 1, 3, resultSha, true, true, true, true, false, null, false, Reviewed, 1);
        var manifest = new BatchGateManifest("flight-" + id.ToLowerInvariant(), scope, baseSha,
            BatchGatePolicy.MembershipDigest(baseSha, scope, [subject]), Reviewed, [subject], [], [id]);
        store.CloseManifest(manifest);
        store.Enqueue(new BatchGatePendingRecord("rev-" + id, subject, "repo", WatchPath, folder,
            "merge", "default", Reviewed));
        BatchGateOwnershipStore.Write(folder, new BatchGateOwnership("rev-" + id, subject, BatchId: manifest.BatchId));
        BatchGateStates.Reach(store, new BatchGateState(manifest.BatchId, manifest.MembershipDigest, BatchPhase.Red,
            resultSha, 1, Reviewed.AddMinutes(10), "deterministic suite red"));
        return manifest;
    }

    private string Route(string id, string action)
        => $"/api/tasks/{id}/{action}?watchPath={Uri.EscapeDataString(WatchPath)}";

    private WebApplicationFactory<Program> BuildFactory(bool isolationFlightActive = false,
        Func<string, bool>? activeFlight = null, string? repository = null)
    {
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(WatchPath, state));
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root,
                    ["WatchPaths:0:Name"] = Project,
                    ["WatchPaths:0:Path"] = WatchPath,
                    ["WatchPaths:0:RootPath"] = repository ?? WatchPath,
                }));
            // No periodic worker may move the seeded cards between the requests,
            // and the batch store lives in this fixture's root, not in the
            // machine's local state directory.
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<BatchGateStore>();
                services.AddSingleton(new BatchGateStore(Path.Combine(_root, "batch-gates")));
                if (isolationFlightActive)
                {
                    // The hosted pilot is disabled in this HTTP fixture; model
                    // its live flight while exercising the endpoint guard.
                    services.RemoveAll<BatchIsolationGuard>();
                    services.AddSingleton(sp => new BatchIsolationGuard(
                        sp.GetRequiredService<BatchGateStore>(), activeFlight: activeFlight ?? (_ => true)));
                }
            });
        });
        // Hosted services are removed, so activate the project's runner as the
        // host start would. A persisted orchestrator session keeps its boot a
        // no-op, so no CLI is reached.
        factory.Services.GetRequiredService<OrchestratorSessionStore>().Write(WatchPath, new OrchestratorSession(
            SessionId: "test-session", Model: "test-model", BootedAt: Reviewed.UtcDateTime,
            BootPromptPreview: string.Empty, BootReplyPreview: string.Empty,
            CumulativeInputTokens: 0, CumulativeOutputTokens: 0, CumulativeCacheReadTokens: 0,
            CumulativeCacheCreationTokens: 0, Calls: 1, LastUsedAt: Reviewed.UtcDateTime, LastError: null));
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        Assert.True(factory.Services.GetRequiredService<TaskRunnerService>()
            .EnsureRunner(scanner.GetWatchPaths().First(entry => entry.Name == Project)), "the project runner must activate");
        return factory;
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "test teardown is best-effort"); }
    }
}
