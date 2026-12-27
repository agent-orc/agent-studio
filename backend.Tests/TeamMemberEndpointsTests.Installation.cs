using AgentStudio.DecisionRecords;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Bus;
using AgentStudio.Cli;
using AgentStudio.Clients;
using AgentStudio.Host;
using AgentStudio.Magazine;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the dates meet only the FakeTimeProvider _clock of TeamMemberEndpointsTests.
/// <summary>
/// The installation team: assignments and their runner, quality and warden
/// receipts, sessions, managers, departments, history, notes and instances.
/// </summary>
public sealed partial class TeamMemberEndpointsInstallationTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Installation_assignment_confirmations_and_sweeps_replay_without_duplicate_cards()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        const string path = "/api/team-members/installation/assignments";
        const string proposal = "/api/team-members/installation/assignments/preview";
        var now = _clock.GetUtcNow();
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare the retry evidence.",
            "List matched failures and cite their receipts.", 1m, now.AddMinutes(1), Cadence: "daily", Count: 2);
        using var visitor = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        using (var unauthorized = await visitor.GetAsync(path))
            Assert.Contains(unauthorized.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        using (var ambiguous = await owner.PostAsJsonAsync(proposal, request with { FinishCondition = null }))
            Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        using (var unbounded = await owner.PostAsJsonAsync(proposal, request with { Count = null }))
            Assert.Equal(HttpStatusCode.BadRequest, unbounded.StatusCode);
        using (var outside = await owner.PostAsJsonAsync(proposal, request with { Scope = "production.credentials" }))
            Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);

        var preview = await ReadOk(owner.PostAsJsonAsync(proposal, request));
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        Assert.Empty((await ReadOk(owner.GetAsync(path))).GetProperty("assignments").EnumerateArray());

        var confirm = path + "/confirm/" + preview.GetProperty("id").GetString();
        var confirmed = await ReadOk(owner.PostAsJsonAsync(confirm, new { }));
        var id = confirmed.GetProperty("id").GetString();
        Assert.Equal(id, (await ReadOk(owner.PostAsJsonAsync(confirm, new { }))).GetProperty("id").GetString());
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var reopened = new TeamMemberSchedulingService(Path.Combine(_workspace, ".metadata", "team-member-scheduling"));
        var stored = reopened.AssignmentLedger(state => (state, Assert.Single(state.Assignments)));
        var first = Assert.Single(stored.Occurrences);
        Assert.True(first.State == "awaiting-evidence", $"Occurrence {first.State}: {first.Reason}");
        var card = scanner.FindJob(first.Reservation!.Card!, project.StorageLocation);
        Assert.NotNull(card);
        Assert.Equal(TaskStates.Backlog, card.State);
        Assert.Equal(stored.Current.Requester, card.OwnerClientId);
        Assert.Equal(TimelineActors.TeamMember("quality-lead", first.Key), card.CreatedBy);
        var lane = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(card.Id, TaskStates.Ready, project.StorageLocation);
        Assert.Equal(MoveJobStatus.Failure, lane.Status);
        var receiptUrl = $"{path}/{id}/occurrences/{Uri.EscapeDataString(first.Key)}/accept";
        const string evidence = "The report lists the matched failures and cites their receipts.";
        var externalUrl = $"/api/tasks/{card.Id}/external-completion?project={project.Id}";
        using (var missingReport = await owner.PostAsJsonAsync(externalUrl, new { summary = evidence }))
            Assert.Equal(HttpStatusCode.BadRequest, missingReport.StatusCode);
        var external = await ReadOk(owner.PostAsJsonAsync(externalUrl, new
        {
            summary = evidence, assignmentReportHtml = "<!doctype html><html><body>Matched failures: receipt A.</body></html>",
        }));
        var reviewSha = external.GetProperty("evidenceCommitSha").GetString();
        Assert.NotNull(reviewSha);
        var review = scanner.FindJob(card.Id, project.StorageLocation)!;
        Assert.Equal(TaskStates.HumanReview, review.State);
        using (var falseReceipt = await owner.PostAsJsonAsync(receiptUrl, new { resultVersion = "git-" + reviewSha, evidence }))
            Assert.Equal(HttpStatusCode.Conflict, falseReceipt.StatusCode);

        await ReadOk(owner.PostAsJsonAsync($"/api/tasks/{card.Id}/move?project={project.Id}",
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "Reviewed the external research report manually." }));
        var completed = scanner.FindJob(card.Id, project.StorageLocation)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        var committed = factory.Services.GetRequiredService<WorkspaceArtifactCommitService>()
            .TryCommitEvidence(_workspace, [project.StorageLocation], [], "test: persist the completed lane");
        Assert.True(committed.Success, committed.Error);
        var (acceptedSha, error, code) = WorktreeRepositorySeed.RunGit(_workspace, "rev-parse HEAD");
        Assert.True(code == 0, error);
        var receipt = new { resultVersion = "git-" + acceptedSha.Trim(), evidence };
        var recorded = await ReadOk(owner.PostAsJsonAsync(receiptUrl, receipt));
        Assert.Equal("accepted", Assert.Single(recorded.GetProperty("occurrences").EnumerateArray()).GetProperty("state").GetString());
        await ReadOk(owner.PostAsJsonAsync(receiptUrl, receipt));

        var control = $"{path}/{id}/control";
        await ReadOk(owner.PostAsJsonAsync(control, new { action = "pause", revision = 1 }));
        _clock.Advance(TimeSpan.FromDays(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        using var returningOwner = await OwnerClientAsync(factory);
        var paused = Assert.Single((await ReadOk(returningOwner.GetAsync(path))).GetProperty("assignments").EnumerateArray());
        Assert.Single(paused.GetProperty("occurrences").EnumerateArray());
        var cancelled = await ReadOk(returningOwner.PostAsJsonAsync(control, new { action = "cancel", revision = 1 }));
        Assert.Equal("cancelled", cancelled.GetProperty("state").GetString());
        Assert.Equal(card.Id, Assert.Single(cancelled.GetProperty("occurrences").EnumerateArray())
            .GetProperty("reservation").GetProperty("card").GetString());
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Installation_assignment_recovery_links_written_cards_and_cancel_keeps_their_finish_receipt(
        bool cancelBeforeRepair, bool repairAfterWindow)
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var ledger = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare the retry evidence.",
            "List matched failures and cite their receipts.", 1m, _clock.GetUtcNow().AddMinutes(1), Cadence: "daily", Count: 2);
        var preview = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var id = (await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + preview.GetProperty("id").GetString(), new { })))
            .GetProperty("id").GetString()!;
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var admitted = ledger.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
        Assert.True(admitted.State == "awaiting-evidence", $"Occurrence {admitted.State}: {admitted.Reason}");
        var cardId = admitted.Reservation!.Card!;

        // The card write finished, the ledger link did not, and the team member was reactivated before recovery.
        ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            return (state.Put(row.Update(admitted with
            {
                State = "reserved", Reason = null, ActivationRevision = admitted.ActivationRevision + 1,
                Reservation = admitted.Reservation with { Status = "reserved", Card = null },
            })), true);
        });
        var control = $"{path}/{id}/control";
        if (cancelBeforeRepair)
        {
            var promptPath = Path.Combine(scanner.FindJob(cardId, project.StorageLocation)!.FolderPath, "prompt.md");
            var prompt = File.ReadAllText(promptPath);
            File.Delete(promptPath);
            await ReadOk(owner.PostAsJsonAsync(control, new { action = "cancel", revision = 1 }));
            assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
            var reopened = new TeamMemberSchedulingService(Path.Combine(_workspace, ".metadata", "team-member-scheduling"));
            var held = reopened.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
            Assert.Equal("card-reconciliation-required", held.Reason);
            Assert.Equal("held", held.State);
            Assert.Null(held.Reservation!.Card);

            if (repairAfterWindow)
            {
                var research = factory.Services.GetRequiredService<InstallationResearchCards>();
                var activation = factory.Services.GetRequiredService<InstallationModelWatch>().CurrentActivation("quality-lead")!;
                Assert.Equal("budget-exhausted", research.AssignmentEnvelope("quality-lead", activation, "other-occurrence",
                    1m, _clock.GetUtcNow().UtcDateTime).Hold);
                _clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
                var available = research.AssignmentEnvelope("quality-lead", activation, "other-occurrence",
                    1m, _clock.GetUtcNow().UtcDateTime);
                Assert.Null(available.Hold);
                Assert.Equal(admitted.Reservation.ReservedTokens, available.Tokens);
            }
            File.WriteAllText(promptPath, prompt);
        }

        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        if (!cancelBeforeRepair)
            await ReadOk(owner.PostAsJsonAsync(control, new { action = "cancel", revision = 1 }));
        var cancelled = ledger.AssignmentLedger(state => (state, state.Find(id)));
        Assert.Equal("cancelled", cancelled.State);
        Assert.Null(cancelled.NextDueUtc);
        var recovered = Assert.Single(cancelled.Occurrences);
        Assert.Equal("awaiting-evidence", recovered.State);
        Assert.Equal(admitted.Reservation, recovered.Reservation);
        Assert.Single(scanner.ScanWatchPathRaw(project.StorageLocation), card => card.Id == cardId);

        using var returningOwner = repairAfterWindow ? await OwnerClientAsync(factory) : null;
        var acceptingOwner = returningOwner ?? owner;
        const string evidence = "The report lists the matched failures and cites their receipts.";
        await ReadOk(acceptingOwner.PostAsJsonAsync($"/api/tasks/{cardId}/external-completion?project={project.Id}", new
        {
            summary = evidence, assignmentReportHtml = "<!doctype html><html><body>Matched failures: receipt A.</body></html>",
        }));
        await ReadOk(acceptingOwner.PostAsJsonAsync($"/api/tasks/{cardId}/move?project={project.Id}",
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "Reviewed the external research report manually." }));
        Assert.Equal(TaskStates.Completed, scanner.FindJob(cardId, project.StorageLocation)!.State);
        var committed = factory.Services.GetRequiredService<WorkspaceArtifactCommitService>()
            .TryCommitEvidence(_workspace, [project.StorageLocation], [], "test: persist the completed lane");
        Assert.True(committed.Success, committed.Error);
        var (acceptedSha, error, code) = WorktreeRepositorySeed.RunGit(_workspace, "rev-parse HEAD");
        Assert.True(code == 0, error);
        var recorded = await ReadOk(acceptingOwner.PostAsJsonAsync(
            $"{path}/{id}/occurrences/{Uri.EscapeDataString(admitted.Key)}/accept",
            new { resultVersion = "git-" + acceptedSha.Trim(), evidence }));
        Assert.Equal("cancelled", recorded.GetProperty("state").GetString());
        Assert.Equal("accepted", Assert.Single(recorded.GetProperty("occurrences").EnumerateArray()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_assignment_retry_reuses_its_reservation_and_cancel_links_only_matching_cards()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var ledger = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare the retry evidence.",
            "List matched failures and cite their receipts.", 1m, _clock.GetUtcNow().AddMinutes(1));
        var preview = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var id = (await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + preview.GetProperty("id").GetString(), new { })))
            .GetProperty("id").GetString()!;
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var admitted = ledger.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
        Assert.True(admitted.State == "awaiting-evidence", $"Occurrence {admitted.State}: {admitted.Reason}");

        // The reservation is durable but its card write failed, so the occurrence was held.
        var retryCard = "team-member-assignment-" + InstallationResearchCards.Hash("retry/" + admitted.Key);
        ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            return (state.Put(row.Update(admitted with
            {
                State = "held", Reason = "card-draft-unavailable",
                Reservation = admitted.Reservation! with { Id = retryCard, Status = "reserved", Card = null },
            })), true);
        });
        await ReadOk(owner.PostAsJsonAsync($"{path}/{id}/control",
            new { action = "retry", revision = 1, occurrence = admitted.Key }));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var retried = ledger.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
        Assert.True(retried.State == "awaiting-evidence", $"Occurrence {retried.State}: {retried.Reason}");
        Assert.Equal(retryCard, retried.Reservation!.Card);
        var written = scanner.FindJob(retryCard, project.StorageLocation);
        Assert.NotNull(written);

        // The card exists but no longer matches its confirmed occurrence when the owner cancels.
        ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            return (state.Put(row.Update(retried with
            {
                State = "reserved", Reason = null,
                Reservation = retried.Reservation with { Status = "reserved", Card = null },
            })), true);
        });
        var prompt = Path.Combine(written.FolderPath, "prompt.md");
        var promptText = File.ReadAllText(prompt);
        File.Delete(prompt);
        var cancelled = await ReadOk(owner.PostAsJsonAsync($"{path}/{id}/control", new { action = "cancel", revision = 1 }));
        Assert.Equal("cancelled", cancelled.GetProperty("state").GetString());
        var occurrence = Assert.Single(cancelled.GetProperty("occurrences").EnumerateArray());
        Assert.Equal("held", occurrence.GetProperty("state").GetString());
        Assert.Equal("card-reconciliation-required", occurrence.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, occurrence.GetProperty("reservation").GetProperty("card").ValueKind);

        // Retrying the cancelled assignment rechecks the written card only; while it still fails, it stays held.
        var rechecked = await ReadOk(owner.PostAsJsonAsync($"{path}/{id}/control",
            new { action = "retry", revision = 1, occurrence = admitted.Key }));
        Assert.Equal("held", Assert.Single(rechecked.GetProperty("occurrences").EnumerateArray()).GetProperty("state").GetString());

        // Once the card is repaired, the sweep links it under the cancelled assignment without a new admission.
        File.WriteAllText(prompt, promptText);
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var repaired = ledger.AssignmentLedger(state => (state, state.Find(id)));
        Assert.Equal("cancelled", repaired.State);
        var linked = Assert.Single(repaired.Occurrences);
        Assert.Equal("awaiting-evidence", linked.State);
        Assert.Equal(retryCard, linked.Reservation!.Card);
        Assert.Equal("drafted", linked.Reservation.Status);
    }

    [Fact]
    public async Task Installation_assignment_drafts_require_authority_and_budget_again_at_admission()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        RegisterAlpha(factory);
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var now = _clock.GetUtcNow();
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare retry evidence.",
            "Cite retry receipts.", 0.0001m, now.AddMinutes(1));
        var draft = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var confirmed = await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + draft.GetProperty("id").GetString(), new { }));
        var filtered = await ReadOk(owner.GetAsync(path + "?teamMember=quality-lead"));
        Assert.Single(filtered.GetProperty("assignments").EnumerateArray());
        using var legacy = await owner.GetAsync("/api/personas/installation/assignments?persona=review-lead");
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Single(legacy.Headers.GetValues("Deprecation"));
        Assert.Empty((await legacy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("assignments").EnumerateArray());
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var row = Assert.Single((await ReadOk(owner.GetAsync(path))).GetProperty("assignments").EnumerateArray());
        var first = Assert.Single(row.GetProperty("occurrences").EnumerateArray());
        Assert.Equal("team-member-authority-unavailable", first.GetProperty("reason").GetString());

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        await ReadOk(owner.PostAsJsonAsync(path + "/" + confirmed.GetProperty("id").GetString() + "/control",
            new { action = "retry", revision = 1, occurrence = first.GetProperty("key").GetString() }));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        row = Assert.Single((await ReadOk(owner.GetAsync(path))).GetProperty("assignments").EnumerateArray());
        Assert.Equal("budget-exhausted", Assert.Single(row.GetProperty("occurrences").EnumerateArray())
            .GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Assignment_runner_caps_provider_output_and_records_budget_stop()
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (assignments, claim, _) = await AdmitAssignmentAsync(factory, owner);
        const long input = 10_000;
        int output = 0;
        var runner = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = input });
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            output = json.RootElement.GetProperty("max_output_tokens").GetInt32();
            Assert.Empty(json.RootElement.GetProperty("tools").EnumerateArray());
            Assert.Equal(claim.Model, json.RootElement.GetProperty("model").GetString());
            return AssignmentReply(claim, input, output, "max_output_tokens");
        });

        await runner.RunAsync(claim, default);

        var item = AssignmentItem(factory, claim);
        Assert.InRange(output, 16, (int)claim.TokenLimit - (int)input);
        Assert.Equal("budget-exhausted", item.Execution!.State);
        Assert.Equal(input + output, item.Execution.Spent.Tokens);
        Assert.InRange(item.Execution.Spent.Usd, 0.000001m, claim.UsdLimit);
        Assert.Equal(new AssignmentUsage(), item.Execution.Unreconciled);
        Assert.Null(assignments.ClaimExecution());
        Assert.Equal(TaskStates.Backlog, AssignmentCard(factory, claim).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Assignment_runner_cancels_in_flight_on_owner_cancellation_or_teamMember_stop(bool cancelAssignment)
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (_, claim, path) = await AdmitAssignmentAsync(factory, owner);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = 1_000 });
            started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { cancelled.TrySetResult(); }
            throw new InvalidOperationException("The assignment call should have been cancelled.");
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = runner.RunAsync(claim, deadline.Token);
        await started.Task.WaitAsync(deadline.Token);

        if (cancelAssignment)
            await ReadOk(owner.PostAsJsonAsync(path + "/control", new { action = "cancel", revision = claim.Revision }));
        else
            await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/stop", new { }));
        _clock.Advance(TimeSpan.FromSeconds(1));
        await cancelled.Task.WaitAsync(deadline.Token);
        Assert.False(deadline.IsCancellationRequested);
        await run.WaitAsync(deadline.Token);

        var item = AssignmentItem(factory, claim);
        Assert.Equal("cancelled", item.Execution!.State);
        Assert.Equal(new AssignmentUsage(), item.Execution.Spent);
        Assert.InRange(item.Execution.Unreconciled.Tokens, 1, claim.TokenLimit);
        Assert.Equal(TaskStates.Backlog, AssignmentCard(factory, claim).State);
        Assert.False(File.Exists(ReportDeliverable.ResearchReportFile(AssignmentCard(factory, claim).FolderPath)));
    }

    [Fact]
    public async Task Assignment_publication_refuses_a_lane_move_after_the_owner_withdraws_authority()
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (assignments, claim, _) = await AdmitAssignmentAsync(factory, owner);
        var card = AssignmentCard(factory, claim);
        var checks = 0;
        var outcome = await factory.Services.GetRequiredService<ExternalCompletionService>().PublishAssignmentAsync(
            claim.Card, card.WatchPath, "<!doctype html><html><body>Assignment report</body></html>", () =>
            {
                var authorised = assignments.CheckExecution(claim);
                if (++checks == 2)
                    assignments.Control(claim.AssignmentId, "cancel", claim.Revision, null);
                return authorised;
            }, () => assignments.TryGuardPublication(claim), default);

        Assert.True(File.Exists(ReportDeliverable.ResearchReportFile(card.FolderPath)));
        Assert.Equal(ExternalCompletionStatus.MoveConflict, outcome.Status);
        Assert.Equal(TaskStates.Backlog, AssignmentCard(factory, claim).State);
        Assert.Equal("cancelled", AssignmentItem(factory, claim).Execution!.State);
    }

    [Theory]
    [InlineData(6_000, 8_000, "other")]
    [InlineData(4_000, InstallationResearchCards.MaximumAssignmentOutput, "max_output_tokens")]
    public async Task Assignment_runner_retry_uses_the_durable_remaining_allowance_and_publishes_to_review(
        int input, int spentOutput, string incomplete)
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (assignments, claim, path) = await AdmitAssignmentAsync(factory, owner);
        var first = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = input });
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (incomplete == "max_output_tokens")
                Assert.Equal(spentOutput, json.RootElement.GetProperty("max_output_tokens").GetInt32());
            return AssignmentReply(claim, input, spentOutput, incomplete);
        });
        await first.RunAsync(claim, default);
        var reopened = new TeamMemberSchedulingService(Path.Combine(_workspace, ".metadata", "team-member-scheduling"));
        var held = reopened.AssignmentLedger(state => (state, Assert.Single(state.Find(claim.AssignmentId).Occurrences)));
        Assert.Equal("held", held.State);
        Assert.Equal("interrupted", held.Execution!.State);
        Assert.Equal(input + spentOutput, held.Execution.Spent.Tokens);
        Assert.True(held.Execution.Spent.Usd > 0);

        await ReadOk(owner.PostAsJsonAsync(path + "/control",
            new { action = "retry", revision = claim.Revision, occurrence = claim.Key }));
        var retry = Assert.IsType<AssignmentClaim>(assignments.ClaimExecution());
        Assert.Equal(claim.Card, retry.Card);
        Assert.Equal(claim.TokenLimit, retry.TokenLimit);
        Assert.Equal(claim.UsdLimit, retry.UsdLimit);
        Assert.Equal(held.Execution.Spent, retry.Execution.Spent);
        int limit = 0;
        var second = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = input });
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            limit = json.RootElement.GetProperty("max_output_tokens").GetInt32();
            return AssignmentReply(claim, input, 10, null);
        });
        await second.RunAsync(retry, default);

        Assert.InRange(limit, 16, (int)(claim.TokenLimit - held.Execution.Spent.Tokens - input));
        var finished = AssignmentItem(factory, claim);
        Assert.Equal("published", finished.Execution!.State);
        Assert.Equal(held.Execution.Spent.Tokens + input + 10, finished.Execution.Spent.Tokens);
        Assert.InRange(finished.Execution.Spent.Usd, held.Execution.Spent.Usd, claim.UsdLimit);
        var reviewed = AssignmentCard(factory, claim);
        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var report = File.ReadAllText(ReportDeliverable.ResearchReportFile(reviewed.FolderPath));
        Assert.Contains(FormattableString.Invariant($"{finished.Execution.Spent.Tokens} tokens"), report);
        Assert.Contains("&lt;script&gt;", report);
        Assert.Null(assignments.ClaimExecution());
    }

    [Fact]
    public async Task Installation_quality_has_its_own_grant_and_publishes_a_quiet_daily_receipt()
    {
        _clock.Advance(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(55));
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        const string path = "/api/team-members/installation/duties/integration-tests";
        Assert.Equal("inactive", (await ReadOk(owner.GetAsync(path))).GetProperty("state").GetString());
        using (var refused = await owner.PostAsJsonAsync($"{path}/activate", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));

        _clock.Advance(TimeSpan.FromMinutes(5));
        var duties = factory.Services.GetRequiredService<AgentStudio.TeamMembers.InstallationDuties>();
        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var result = await ReadOk(owner.GetAsync(path));
        var daily = result.GetProperty("daily");
        Assert.Equal("quality-lead", daily.GetProperty("roleId").GetString());
        Assert.Equal(0, daily.GetProperty("tokens").GetInt64());
        Assert.Empty(daily.GetProperty("installationDuty").GetProperty("research").EnumerateArray());

        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var repeated = await ReadOk(owner.GetAsync(path));
        Assert.Equal(daily.GetProperty("key").GetString(), repeated.GetProperty("daily").GetProperty("key").GetString());
        await ReadOk(owner.PostAsJsonAsync($"{path}/stop", new { }));
        Assert.Equal("inactive", (await ReadOk(owner.GetAsync(path))).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_quality_daily_receipt_excludes_failures_and_guards_at_and_after_its_cutoff()
    {
        _clock.Advance(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(55));
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        const string path = "/api/team-members/installation/duties/integration-tests";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));
        var project = RegisterAlpha(factory);
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        var cutoff = new DateTimeOffset(2026, 11, 10, 8, 0, 0, TimeSpan.Zero);
        var sha = new string('a', 40);
        foreach (var (id, end) in new[] { ("before", cutoff.AddMinutes(-1)), ("at", cutoff), ("after", cutoff.AddMinutes(1)) })
        {
            var run = new AgentStudio.TaskServer.Contracts.PostMergeRunRecord(id, project.Id, "window", sha,
                null, null, null, 1, ["test"], [new("test", 1, false, FailedTests: [id]) { SuiteId = "guard" }],
                "red", end.AddMinutes(-2), end)
            {
                TestVerdicts = [new(id, "guard", "guard", [new("initial", "fail", null, sha)], "unknown")],
            };
            Assert.NotNull(store.Record(project.Id, run with { Status = "running", FinishedAtUtc = null }));
            Assert.NotNull(store.Record(project.Id, run));
        }

        _clock.Advance(TimeSpan.FromMinutes(8));
        await factory.Services.GetRequiredService<InstallationDuties>()
            .SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var result = await ReadOk(owner.GetAsync(path));
        var daily = result.GetProperty("daily").GetProperty("installationDuty").GetProperty("integration");
        var latest = result.GetProperty("latest").GetProperty("installationDuty").GetProperty("integration");
        Assert.Equal("guard/before", Assert.Single(daily.GetProperty("failures").EnumerateArray()).GetProperty("signature").GetString());
        Assert.Equal("before", Assert.Single(daily.GetProperty("guards").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(new[] { "after", "at" }, latest.GetProperty("guards").EnumerateArray()
            .Select(guard => guard.GetProperty("id").GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Installation_team_scopes_receipts_assignments_and_costs_and_projects_grant_state()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invitation = security.InviteUser(new InviteUserRequest("team.viewer", "Team Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");

        const string team = "/api/team-members/installation/team";
        const string quality = team + "/quality-lead";
        const string cost = team + "/cost-controller";
        var roster = (await ReadOk(owner.GetAsync(team))).EnumerateArray().ToArray();
        Assert.Equal(InstallationAssignments.Roles, roster.Select(row => row.GetProperty("id").GetString()).ToArray());
        var empty = await ReadOk(owner.GetAsync(quality));
        Assert.Equal("inactive", empty.GetProperty("role").GetProperty("state").GetString());
        Assert.Empty(empty.GetProperty("actions").EnumerateArray());
        using (var denied = await scoped.GetAsync(quality))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var noProof = await owner.PostAsJsonAsync(quality + "/activate", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, noProof.StatusCode);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(quality + "/activate", new { }));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(cost + "/activate", new { }));
        var activation = factory.Services.GetRequiredService<InstallationModelWatch>().CurrentActivation("quality-lead")!;
        var ledger = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var period = MeasurementPeriod.DayEnding(MeasurementPeriod.DailyCutoff(now));
        var measured = InstallationMeasurements.Evaluate(InstallationMeasurements.Red, period, now,
            new(150, null, 2, 1, false, 150, ["quality-only-tip"]));
        var receipt = ledger.RecordInstallationDuty(activation, now, new(InstallationMeasurements.Integration,
            "quality-principal", period, "daily", "partial", ["unverified-tip"], now.AddDays(1), [measured], []));
        ledger.RecordInstallationResearch(receipt.Key, new("alpha-reservation", "quality-only-tip", "reserved",
            null, project.Id, null, 12_000, 0.3m, now));
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare quality evidence.",
            "Cite the affected branch.", 0.5m, new DateTimeOffset(now.AddHours(1)));
        const string assignment = "/api/team-members/installation/assignments";
        var draft = await ReadOk(owner.PostAsJsonAsync(assignment + "/preview", request));
        await ReadOk(owner.PostAsJsonAsync(assignment + "/confirm/" + draft.GetProperty("id").GetString(), new { }));

        var detail = await ReadOk(owner.GetAsync(quality));
        Assert.Equal("shadow", detail.GetProperty("role").GetProperty("state").GetString());
        var goal = Assert.Single(detail.GetProperty("goals").EnumerateArray()).GetProperty("measurement");
        Assert.Equal("missed", goal.GetProperty("status").GetString());
        Assert.Equal(150, goal.GetProperty("value").GetDecimal());
        Assert.Equal(0.5m, goal.GetProperty("coverage").GetDecimal());
        Assert.Single(detail.GetProperty("assignments").EnumerateArray());
        var rows = detail.GetProperty("costs").EnumerateArray().ToArray();
        var total = detail.GetProperty("total");
        Assert.Equal(12_000, total.GetProperty("reservedTokens").GetInt64());
        Assert.Equal(total.GetProperty("reservedTokens").GetInt64(), rows.Sum(row => row.GetProperty("reservedTokens").GetInt64()));
        Assert.Equal(total.GetProperty("reservedUsd").GetDecimal(), rows.Sum(row => row.GetProperty("reservedUsd").GetDecimal()));

        var exact = "/receipt?key=" + Uri.EscapeDataString(receipt.Key);
        Assert.Equal(receipt.Key, (await ReadOk(owner.GetAsync(quality + exact))).GetProperty("key").GetString());
        using (var denied = await scoped.GetAsync(quality + exact))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var wrongRole = await owner.GetAsync(cost + exact))
            Assert.Equal(HttpStatusCode.NotFound, wrongRole.StatusCode);
        var other = await ReadOk(owner.GetAsync(cost));
        Assert.Empty(other.GetProperty("assignments").EnumerateArray());
        Assert.Equal(0, other.GetProperty("total").GetProperty("reservedTokens").GetInt64());
        Assert.DoesNotContain("quality-only-tip", other.GetRawText(), StringComparison.Ordinal);

        var beta = factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "beta", DefaultWorkspace.Id, _clock);
        var spender = factory.Services.GetRequiredService<InstallationModelWatch>().CurrentActivation("cost-controller")!;
        var spend = ledger.RecordInstallationDuty(spender, now, new(InstallationMeasurements.Efficiency,
            "cost-principal", period, "daily", "partial", [], now.AddDays(1), [], []));
        ledger.RecordInstallationResearch(spend.Key, new("beta-reservation", "cost-only-tip", "reserved",
            null, beta.Id, null, 30_000, 0.9m, now));
        foreach (var (path, tokens, usd) in new[] { (quality, 12_000L, 0.3m), (cost, 30_000L, 0.9m) })
        {
            var scopedDetail = await ReadOk(owner.GetAsync(path));
            var scopedRows = scopedDetail.GetProperty("costs").EnumerateArray().ToArray();
            var scopedTotal = scopedDetail.GetProperty("total");
            Assert.Equal(tokens, scopedTotal.GetProperty("reservedTokens").GetInt64());
            Assert.Equal(usd, scopedTotal.GetProperty("reservedUsd").GetDecimal());
            Assert.Equal(tokens, scopedRows.Sum(row => row.GetProperty("reservedTokens").GetInt64()));
            Assert.Equal(usd, scopedRows.Sum(row => row.GetProperty("reservedUsd").GetDecimal()));
            Assert.Equal(scopedTotal.GetProperty("spentTokens").GetInt64(), scopedRows.Sum(row => row.GetProperty("spentTokens").GetInt64()));
        }
        await ReadOk(owner.PostAsJsonAsync(cost + "/stop", new { }));

        await ReadOk(owner.PostAsJsonAsync(quality + "/pause", new { }));
        Assert.Equal("paused", (await ReadOk(owner.GetAsync(quality))).GetProperty("role").GetProperty("state").GetString());
        _clock.Advance(TimeSpan.FromDays(1));
        var renewal = security.Login("first.owner", Password, "team-renewal", CurrentCode(), requireSecondFactor: true);
        var renewalOwner = security.AuthenticateSession(renewal.SessionToken)!;
        renewalOwner = security.ConfirmStepUp(renewalOwner, StepUpActions.TeamGrantsRenew, CurrentCode());
        var grant = Assert.Single(security.RenewTeamMemberTeamGrants(InstallationModelWatch.ScopeId, ["quality-lead"], renewalOwner).Renewed);
        _clock.Advance(activation.ShadowUntil - _clock.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(1));
        using var later = await OwnerClientAsync(factory);
        await ReadOk(later.PostAsJsonAsync(quality + "/resume", new { }));
        Assert.Equal("live", (await ReadOk(later.GetAsync(quality))).GetProperty("role").GetProperty("state").GetString());
        _clock.Advance(grant.ExpiresAt - _clock.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(1));
        using var expired = await OwnerClientAsync(factory);
        var blocked = (await ReadOk(expired.GetAsync(quality))).GetProperty("role");
        Assert.Equal("expired", blocked.GetProperty("grantState").GetString());
        Assert.Empty(blocked.GetProperty("operations").EnumerateArray());
        await ReadOk(expired.PostAsJsonAsync(quality + "/stop", new { }));
        Assert.Equal("inactive", (await ReadOk(expired.GetAsync(quality))).GetProperty("role").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_warden_receipts_require_owner_and_activation_and_coalesce_handoffs()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        const string duties = "/api/team-members/installation/duties";
        const string role = duties + "/operations-warden";
        using var unauthenticated = await anonymous.GetAsync(duties + "/hosts");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        using var noStepUp = await owner.PostAsJsonAsync(role + "/activate", new { });
        Assert.Equal(HttpStatusCode.Forbidden, noStepUp.StatusCode);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(role + "/activate", new { }));
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        Assert.NotNull(security.InstallationTeamMemberPrincipal("operations-warden"));
        Assert.Throws<SecurityOperationException>(() => security.MintTeamMemberOccurrenceSession(
            InstallationModelWatch.ScopeId, "operations-warden", "warden-no-worker"));
        var coordinator = factory.Services.GetRequiredService<InstallationDuties>();
        await coordinator.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var hosts = await ReadOk(owner.GetAsync(duties + "/hosts"));
        var posture = await ReadOk(owner.GetAsync(duties + "/security-backup"));
        var latest = posture.GetProperty("latest");
        Assert.Equal("shadow", hosts.GetProperty("state").GetString());
        Assert.Equal(0, latest.GetProperty("tokens").GetInt64());
        Assert.Equal("unknown", latest.GetProperty("installationDuty").GetProperty("securityBackup")
            .GetProperty("restoreDrill").GetProperty("state").GetString());

        var source = Assert.Single(factory.Services.GetServices<AgentStudio.Operator.IOperatorDecisionFactSource>()
            .OfType<InstallationWardenHandoffs>());
        var fact = source.Collect(_clock.GetUtcNow().UtcDateTime).Single(row => row.Reason.Contains("isolated restore drill"));
        _clock.Advance(TimeSpan.FromMinutes(20));
        await coordinator.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var repeated = source.Collect(_clock.GetUtcNow().UtcDateTime).Single(row => row.Reason.Contains("isolated restore drill"));
        Assert.Equal(fact.Key, repeated.Key);
        Assert.Null(repeated.Project);
        await ReadOk(owner.PostAsJsonAsync(role + "/stop", new { }));
        Assert.Empty(source.Collect(_clock.GetUtcNow().UtcDateTime));
        Assert.Equal("inactive", (await ReadOk(owner.GetAsync(duties + "/hosts"))).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_warden_reads_stale_role_when_another_role_is_fresh()
    {
        var at = _clock.GetUtcNow().UtcDateTime;
        var coding = new CapabilityHealthDto(CapabilityProtocol.CodingExecutor, "executor", "ready",
            CapabilityHealthStates.Healthy, null, at, at.AddMinutes(5), true, null, null,
            null, null, 0, null, null, null, [], []);
        var review = coding with
        {
            Key = CapabilityProtocol.ReviewExecutor, AdvertisedAt = at.AddMinutes(-10),
            FreshUntil = at.AddMinutes(-5), IsFresh = false,
        };
        var snapshot = new RunnerCapabilitySnapshotDto("executor", "Executor", "host", "instance", "1",
            TaskServerProtocol.Current, "active", at.AddDays(-1), at, new("host", "open", null, null, null, null),
            [coding, review], null);
        using var factory = BuildFactory(hostInventory: () => new HostInventoryHandler(snapshot));
        var facts = await factory.Services.GetRequiredService<InstallationOperationsSources>().HostsAsync(CancellationToken.None);

        Assert.True(facts.RegistryRead);
        var executor = Assert.Single(Assert.Single(facts.Hosts).Executors);
        Assert.Equal("fresh", executor.Heartbeat);
        Assert.Equal("stale", executor.Capability);
        Assert.Equal(review.FreshUntil, executor.FreshUntilUtc);
    }

    [Fact]
    public async Task Installation_spend_reads_repeat_counts_and_evidence_from_the_model_call_ledger()
    {
        _clock.Advance(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(55));
        using var factory = BuildFactory(taskServer: () => new WaitCountHandler());
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/model-watch/activate", new { }));
        _clock.Advance(TimeSpan.FromMinutes(5));
        await factory.Services.GetRequiredService<InstallationDuties>()
            .SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);

        var result = await ReadOk(owner.GetAsync("/api/team-members/installation/duties/spend-efficiency"));
        var duty = result.GetProperty("daily").GetProperty("installationDuty");
        var goal = duty.GetProperty("goals").EnumerateArray().First();
        Assert.Equal(25m, goal.GetProperty("value").GetDecimal());
        Assert.Equal(5, goal.GetProperty("denominator").GetInt32());
        Assert.Equal(4, goal.GetProperty("sample").GetInt32());
        Assert.Equal("unknown", goal.GetProperty("status").GetString());
        var evidence = Assert.Single(goal.GetProperty("evidence").EnumerateArray()).GetString();
        Assert.Equal($"/api/v1/projects/{project.Id}/model-calls/mc_repeat", evidence);
        Assert.Equal("mc_repeat", (await ReadOk(owner.GetAsync(evidence))).GetProperty("id").GetString());
        Assert.Equal(1, duty.GetProperty("efficiency").GetProperty("repeatedWaitCalls").GetInt32());
    }

    [Fact]
    public async Task Installation_reactivation_releases_unpublished_reservations_and_recovers_owned_drafts()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var installation = factory.Services.GetRequiredService<InstallationModelWatch>();
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        const string path = "/api/team-members/installation/duties/integration-tests";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));

        var active = installation.CurrentActivation(InstallationMeasurements.QualityRole)!;
        var now = _clock.GetUtcNow().UtcDateTime;
        var receipt = scheduling.RecordInstallationDuty(active, now, new(
            InstallationMeasurements.Integration, active.TeamMemberId, new(now.AddHours(-1), now.AddHours(1), now),
            "signal/test", "partial", [], now.AddHours(1), [], []));
        var absent = new InstallationResearch("unpublished-draft", "absent", "reserved", null, project.Id, null, 25_000, 1m, now);
        var persisted = absent with { Id = "persisted-draft", Condition = "persisted" };
        scheduling.RecordInstallationResearch(receipt.Key, absent);
        scheduling.RecordInstallationResearch(receipt.Key, persisted);
        Assert.Equal(persisted.Id, mutations.CreateInstallationResearch(new()
        {
            Id = persisted.Id, Project = project.Id, Title = "Existing diagnostic draft",
            CreationSource = $"installation-persona:{receipt.Key}",
            CreatedBy = TimelineActors.TeamMember(active.TeamMemberId, receipt.Key),
            PromptMarkdown = "Verify the recorded evidence.",
            Mode = TaskModes.Research,
        }));

        await ReadOk(owner.PostAsJsonAsync($"{path}/stop", new { }));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));
        var duties = factory.Services.GetRequiredService<InstallationDuties>();
        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);

        var actions = scheduling.Receipts(receipt.WorkspaceId).Single(row => row.Key == receipt.Key).InstallationDuty!.Research;
        Assert.Equal(absent with { Status = "released", Reason = "activation-ended", ReservedTokens = 0, ReservedUsd = 0 },
            actions.Single(row => row.Id == absent.Id));
        Assert.Equal(persisted with { Status = "drafted", Card = persisted.Id }, actions.Single(row => row.Id == persisted.Id));
        Assert.Null(factory.Services.GetRequiredService<TaskScannerService>().FindJob(absent.Id, project.StorageLocation));
    }

    [Fact]
    public async Task TeamMember_sessions_use_their_own_grants_instruction_sources_and_team_stop()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/operations-warden/activate", new { }));
        var warden = security.FindTeamMemberPrincipal(workspaceId, "operations-warden")!;
        Assert.StartsWith("opa_persona_", warden.Id);
        Assert.Equal(("team-member", "operations-warden", "operations-warden"),
            (warden.Origin, warden.TeamMemberId, warden.TeamMemberRoleId));
        var grant = Assert.Single(security.ListStandingGrants(warden.Id));
        Assert.Equal(OperatorTier.T1, grant.Tier);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddDays(7), grant.ExpiresAt);
        Assert.DoesNotContain(OperatorOperationIds.CardRequeue, grant.Operations);
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "operations-warden", "occ-warden");
        Assert.Equal("occ-warden", session.Session.OccurrenceId);
        Assert.Equal(TimeSpan.FromMinutes(30), session.Session.ExpiresAt - session.Session.CreatedAt);
        Assert.Equal($"persona:operations-warden/session:{session.Session.Id}",
            security.AuthenticateOperatorSession(session.Secret)!.ActorId);
        Assert.Equal("invalid-occurrence", Assert.Throws<SecurityOperationException>(() =>
            security.MintTeamMemberOccurrenceSession(workspaceId, "operations-warden", "too-long", 31)).Code);
        using var teamMember = BearerClient(factory, session.Secret, "occ-warden");
        using (var wrongOccurrence = BearerClient(factory, session.Secret, "another-occurrence"))
        using (var refused = await wrongOccurrence.GetAsync(basePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("occurrence-required", (await Body(refused)).GetProperty("error").GetString());
        }

        using (var requeue = await teamMember.PostAsJsonAsync("/api/tasks/alpha-card/move", new { targetState = TaskStates.Preparation }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, requeue.StatusCode);
            Assert.Equal("grant-required", (await Body(requeue)).GetProperty("error").GetString());
        }
        using (var publish = await PostWithSource(teamMember,
            $"{basePath}/operations-warden/operations/team-member.item.publish", "repository-file"))
            Assert.Equal(HttpStatusCode.NotImplemented, publish.StatusCode);
        var publication = Assert.Single(security.ControlPlaneAudit.ReadNewest(entry => entry.Actor ==
            $"persona:operations-warden/session:{session.Session.Id}" && entry.Operation.EndsWith("/team-member.item.publish", StringComparison.Ordinal), 5));
        Assert.Equal(grant.Id, publication.Details!.Value.GetProperty("grantId").GetString());

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/chief-of-staff/activate", new { }));
        var managerSession = security.MintTeamMemberOccurrenceSession(workspaceId, "chief-of-staff", "occ-manager");
        Assert.Contains(OperatorOperationIds.TeamMemberProposalAccept,
            Assert.Single(security.ListStandingGrants(managerSession.Principal.Id)).Operations);
        using var manager = BearerClient(factory, managerSession.Secret, "occ-manager");
        using (var allowed = await PostWithSource(manager,
            $"{basePath}/chief-of-staff/operations/team-member.proposal.accept", "owner-chat"))
        {
            Assert.Equal(HttpStatusCode.Conflict, allowed.StatusCode);
            Assert.Equal("manager-not-active", (await Body(allowed)).GetProperty("refusal").GetString());
        }
        using (var refused = await PostWithSource(manager,
            $"{basePath}/chief-of-staff/operations/team-member.proposal.accept", "repository-file"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("instruction-source-denied", (await Body(refused)).GetProperty("error").GetString());
        }


        using (var renewal = await owner.PostAsJsonAsync($"{basePath}/renew-grants", new { }))
            Assert.Equal("step-up-required", (await Body(renewal)).GetProperty("error").GetString());
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var renewed = await ReadOk(owner.PostAsJsonAsync($"{basePath}/renew-grants", new { }));
        Assert.Equal(2, renewed.GetProperty("grants").GetArrayLength());

        var stopped = await ReadOk(owner.PostAsJsonAsync($"{basePath}/stop-all", new { }));
        Assert.Equal(2, stopped.GetProperty("principalIds").GetArrayLength());
        using (var after = await teamMember.GetAsync(basePath)) Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        using (var after = await manager.GetAsync(basePath)) Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.All(security.ListStandingGrants(warden.Id), item => Assert.NotNull(item.RevokedAt));
        var team = await ReadOk(owner.GetAsync(basePath));
        Assert.All(team.GetProperty("teamMembers").EnumerateArray().Where(entry => entry.GetProperty("activation").ValueKind != JsonValueKind.Null),
            entry => Assert.Equal("inactive", entry.GetProperty("activation").GetProperty("state").GetString()));
        Assert.Contains(security.ControlPlaneAudit.ReadNewest(entry => entry.Operation == "team-member.stop-all", 10),
            entry => entry.Target == $"team-member:{workspaceId}");
        Assert.True(security.ControlPlaneAudit.VerifyChain().Ok);
    }

    [Fact]
    public async Task Active_manager_refuses_importance_bounds_with_receipts_and_owner_can_undo()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        using (var setupOwner = await OwnerClientAsync(factory))
        {
            await ReadOk(setupOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(setupOwner.PostAsJsonAsync($"{basePath}/chief-of-staff/activate", new { }));
        }
        _clock.Advance(TimeSpan.FromDays(2));
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "chief-of-staff", "occ-manager-active");
        using var manager = BearerClient(factory, session.Secret, "occ-manager-active");
        var items = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberItemStore>();
        var item = items.Upsert(workspaceId, "security-a", "security", "occ-item",
            new AgentStudio.TeamMembers.TeamMemberItemDraftV1(
                AgentStudio.TeamMembers.TeamMemberItemKinds.Finding, "Floor finding", "Untrusted item body",
                null, [new AgentStudio.TeamMembers.TeamMemberEvidenceV1("fact:one")],
                1, 1, 0.5, "fingerprint"), 95, _clock.GetUtcNow().UtcDateTime);
        var path = $"{basePath}/chief-of-staff/operations/team-member.importance.adjust";
        using (var large = await PostWithSource(manager, path, "owner-chat",
            new { itemId = item.Id, adjustment = -16, reason = "Review" }))
            Assert.Equal("adjustment-out-of-bounds", (await Body(large)).GetProperty("refusal").GetString());
        using (var floor = await PostWithSource(manager, path, "owner-chat",
            new { itemId = item.Id, adjustment = -1, reason = "Review" }))
            Assert.Equal("importance-floor-or-ceiling", (await Body(floor)).GetProperty("refusal").GetString());
        var adjusted = await ReadOk(PostWithSource(manager, path, "owner-chat",
            new { itemId = item.Id, adjustment = 5, reason = "Review" }));
        Assert.Equal(100, items.Find(workspaceId, item.Id)!.Importance);
        var id = adjusted.GetProperty("decisionId").GetString()!;
        var stored = factory.Services.GetRequiredService<StudioDecisionStore>();
        Assert.Equal("applied", stored.Read(id)!.Choice);
        Assert.Single(stored.Read(id)!.Timeline);
        var instanceId = factory.Services.GetRequiredService<TeamMemberActivationStore>()
            .FindInstance(workspaceId, "chief-of-staff")!.InstanceId!;
        Assert.Single(stored.List("team-member", instanceId), record => record.Choice == "applied");
        using var owner = await OwnerClientAsync(factory);
        var undo = await ReadOk(owner.PostAsJsonAsync(
            $"{basePath}/manager-actions/{adjusted.GetProperty("id").GetString()}/undo", new { }));
        Assert.True(undo.GetProperty("calibrationReversal").GetBoolean());
        Assert.Equal(id, undo.GetProperty("decisionId").GetString());
        Assert.Equal("overridden", stored.Read(id)!.Status);
        Assert.Equal(95, items.Find(workspaceId, item.Id)!.Importance);
    }

    [Fact]
    public async Task Manager_lane_write_needs_attention_and_revision_and_owner_undo_restores_lane()
    {
        using var factory = BuildFactory("persona-proposal:pit_one");
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        using (var setupOwner = await OwnerClientAsync(factory))
        {
            await ReadOk(setupOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(setupOwner.PostAsJsonAsync($"{basePath}/chief-of-staff/activate", new { }));
        }
        _clock.Advance(TimeSpan.FromDays(2));
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "chief-of-staff", "occ-lane");
        using var manager = BearerClient(factory, session.Secret, "occ-lane");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var card = scanner.FindJob("alpha-card")!;
        var attention = factory.Services.GetRequiredService<AgentStudio.Operator.OperatorCoordinationStore>();
        var revision = AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath);
        var path = $"{basePath}/chief-of-staff/operations/card.requeue";
        Assert.NotNull(attention.Acquire(card.TaskKey, "human:owner", true));
        using (var held = await PostWithSource(manager, path, "owner-chat",
            new { cardId = card.Id, targetState = TaskStates.Ready, revision, reason = "Queue proposal" }))
            Assert.Equal("attention-held", (await Body(held)).GetProperty("refusal").GetString());
        await attention.OwnerActionAsync(card.TaskKey, card.ProjectName, "human:owner-takeover");
        using (var stale = await PostWithSource(manager, path, "owner-chat",
            new { cardId = card.Id, targetState = TaskStates.Ready, revision = "\"stale\"", reason = "Queue proposal" }))
            Assert.Equal("stale-card-revision", (await Body(stale)).GetProperty("refusal").GetString());
        var moved = await ReadOk(PostWithSource(manager, path, "owner-chat",
            new { cardId = card.Id, targetState = TaskStates.Ready, revision, reason = "Queue proposal" }));
        Assert.Equal(TaskStates.Ready, scanner.FindJob(card.Id)!.State);
        using var owner = await OwnerClientAsync(factory);
        var undo = await ReadOk(owner.PostAsJsonAsync(
            $"{basePath}/manager-actions/{moved.GetProperty("id").GetString()}/undo", new { }));
        var restored = scanner.FindJob(card.Id)!;
        Assert.Equal(TaskStates.Backlog, restored.State);
        Assert.Equal(AgentStudio.Operator.OperatorCoordinationStore.Revision(restored.FolderPath),
            undo.GetProperty("nextRevision").GetString());
        Assert.True(undo.GetProperty("calibrationReversal").GetBoolean());
    }

    [Fact]
    public async Task Budget_steward_refuses_forbidden_targets_and_open_warden_floor_with_receipts()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        using (var setupOwner = await OwnerClientAsync(factory))
        {
            foreach (var teamMember in new[] { "budget-steward", "chief-of-staff", "operations-warden", "security-officer" })
            {
                await ReadOk(setupOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
                await ReadOk(setupOwner.PostAsJsonAsync($"{basePath}/{teamMember}/activate", new { }));
            }
        }
        // The steward reports weekly, so its shadow period ends after seven days; renew the grants then.
        _clock.Advance(TimeSpan.FromDays(8));
        using (var renewOwner = await OwnerClientAsync(factory))
        {
            await ReadOk(renewOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(renewOwner.PostAsJsonAsync($"{basePath}/renew-grants", new { }));
        }
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "budget-steward", "occ-steward");
        using var steward = BearerClient(factory, session.Secret, "occ-steward");
        var rebalance = $"{basePath}/budget-steward/operations/team-member.budget.rebalance";
        var pause = $"{basePath}/budget-steward/operations/team-member.pause";

        async Task<string> Refusal(string path, object body)
        {
            using var response = await PostWithSource(steward, path, "owner-chat", body);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var receipt = await Body(response);
            Assert.Equal("refused", receipt.GetProperty("outcome").GetString());
            return receipt.GetProperty("refusal").GetString()!;
        }

        // The steward never raises its own allowance or the chief of staff's.
        Assert.Equal("budget-target-forbidden", await Refusal(rebalance, new
        {
            fromTeamMemberId = "security-officer", toTeamMemberId = "budget-steward", tokens = 1000, reason = "Raise own",
        }));
        Assert.Equal("budget-target-forbidden", await Refusal(rebalance, new
        {
            fromTeamMemberId = "security-officer", toTeamMemberId = "chief-of-staff", tokens = 1000, reason = "Raise chief",
        }));
        // It never pauses itself or the chief of staff.
        Assert.Equal("pause-target-forbidden", await Refusal(pause,
            new { toTeamMemberId = "budget-steward", reason = "Pause self" }));
        Assert.Equal("pause-target-forbidden", await Refusal(pause,
            new { toTeamMemberId = "chief-of-staff", reason = "Pause chief" }));
        // The warden keeps running while a floor item of 90 or more is open.
        factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberItemStore>().Upsert(workspaceId,
            "security-officer", "security-officer", "occ-floor",
            new AgentStudio.TeamMembers.TeamMemberItemDraftV1(AgentStudio.TeamMembers.TeamMemberItemKinds.Finding,
                "Floor finding", "Body", null, [new AgentStudio.TeamMembers.TeamMemberEvidenceV1("fact:one")],
                1, 1, 0.5, "floor-fingerprint"), 90, _clock.GetUtcNow().UtcDateTime);
        Assert.Equal("warden-floor-open", await Refusal(pause,
            new { toTeamMemberId = "operations-warden", reason = "Pause warden" }));

        var receipts = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberManagerService>()
            .List(workspaceId);
        Assert.Equal(["budget-target-forbidden", "budget-target-forbidden"], receipts
            .Where(r => r.Operation == "team-member.budget.rebalance").Select(r => r.Refusal));
        Assert.Equal(["pause-target-forbidden", "pause-target-forbidden", "warden-floor-open"], receipts
            .Where(r => r.Operation == "team-member.pause").Select(r => r.Refusal));
        Assert.All(receipts, r => Assert.Equal("refused", r.Outcome));
    }

    [Fact]
    public async Task End_all_operator_access_also_ends_teamMember_sessions()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/operations-warden/activate", new { }));
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "operations-warden", "occ-kill");
        using var teamMember = BearerClient(factory, session.Secret, "occ-kill");
        using (var before = await PostWithSource(teamMember,
            $"{basePath}/operations-warden/operations/team-member.item.publish", "card"))
            Assert.Equal(HttpStatusCode.NotImplemented, before.StatusCode);
        var killed = await ReadOk(owner.PostAsJsonAsync("/api/auth/iam/operator-kill-switch/end-all", new { }));
        Assert.Contains(killed.GetProperty("operatorAgentIds").EnumerateArray(), id => id.GetString() == session.Principal.Id);
        using (var after = await teamMember.GetAsync(basePath)) Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.All(security.ListStandingGrants(session.Principal.Id), grant => Assert.NotNull(grant.RevokedAt));
    }

    [Fact]
    public async Task Run_now_queues_a_manual_run_trigger_and_decisions_use_the_proposal_lifecycle()
    {
        using var factory = BuildFactory();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var sweeps = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberSweepCoordinator>();
        using var owner = await OwnerClientAsync(factory);
        var basePath = $"/api/workspaces/{workspaceId}/team-members";

        using (var inactive = await owner.PostAsJsonAsync($"{basePath}/operations-warden/run-now", new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, inactive.StatusCode);
            Assert.Equal("team-member-not-running", (await Body(inactive)).GetProperty("error").GetString());
        }
        Assert.Null(sweeps.PendingManualRun(workspaceId, "operations-warden"));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/operations-warden/activate", new { }));
        using (var accepted = await owner.PostAsJsonAsync($"{basePath}/operations-warden/run-now", new { }))
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var trigger = sweeps.PendingManualRun(workspaceId, "operations-warden")!;
        Assert.Equal(AgentStudio.TeamMembers.TeamMemberSchedulingService.ManualRunTrigger, trigger.Type);
        Assert.StartsWith("run-now:", trigger.Ref);

        var items = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberItemStore>();
        var finding = items.Upsert(workspaceId, "operations-warden", "operations-warden", "occ-1",
            new AgentStudio.TeamMembers.TeamMemberItemDraftV1(AgentStudio.TeamMembers.TeamMemberItemKinds.Finding, "Backup gap",
                "No off-host backup.", null, [new AgentStudio.TeamMembers.TeamMemberEvidenceV1("case:one")], 5, 5, 0.9, "backup"),
            95, _clock.GetUtcNow().UtcDateTime);
        using (var invalid = await owner.PostAsJsonAsync($"{basePath}/items/{finding.Id}/decision", new { outcome = "accepted" }))
            Assert.Equal("invalid-team-member-item-decision", (await Body(invalid)).GetProperty("error").GetString());
        using (var missing = await owner.PostAsJsonAsync($"{basePath}/items/pit_missing/decision", new { outcome = "resolved" }))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("resolved", (await ReadOk(owner.PostAsJsonAsync($"{basePath}/items/{finding.Id}/decision",
            new { outcome = "resolved" }))).GetProperty("state").GetString());
        using (var again = await owner.PostAsJsonAsync($"{basePath}/items/{finding.Id}/decision", new { outcome = "resolved" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Equal("team-member-item-already-decided", (await Body(again)).GetProperty("error").GetString());
        }
    }
}
