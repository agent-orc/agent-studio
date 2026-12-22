using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Clients;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTests
{
    /// <summary>
    /// AGT-5291: the daily run and an event run of a led Outcome each write one team-lead
    /// report to the goal journal through the occurrence path and change no goal file, card,
    /// decision or team member item; a goal without a resolved team lead gets no run.
    /// </summary>
    [Fact]
    public async Task Team_lead_runs_write_one_shadow_report_each_and_change_nothing_else()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var goalsUrl = $"/api/projects/{project.Id}/goals";
        var teamUrl = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var lead = await CreateNoteTeamMember(owner, teamUrl + "/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var data = services.GetRequiredService<StudioDataRepository>();
        data.Write(data.ReadSnapshot(refreshRemote: false).CommitSha, new Dictionary<string, string?>
        {
            [new TeamScope(project.WorkspaceId, project.Id).Path] =
                JsonSerializer.Serialize(new TeamDefinition(1, [lead.InstanceId!], [], []), TeamDefinition.Json),
        }, StudioDataAuthor.Studio, "Project team");
        _clock.SetUtcNow(lead.ShadowUntil.AddMinutes(1));
        using var currentOwner = await OwnerClientAsync(factory);
        await ReadOk(currentOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(currentOwner.PostAsJsonAsync(teamUrl + "/renew-grants", new { }));
        lead = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(project.WorkspaceId, lead.InstanceId!)!;

        async Task<string> ActiveOutcome(object request)
        {
            var created = await ReadOk(currentOwner.PostAsJsonAsync(goalsUrl, request));
            var key = created.GetProperty("goal").GetProperty("key").GetString()!;
            await ReadOk(currentOwner.PostAsJsonAsync($"{goalsUrl}/{key}/move", new { to = "active", reason = "Work starts." }));
            return key;
        }
        var led = await ActiveOutcome(new
        {
            type = "outcome", title = "Quality improves", owner = "product-manager",
            humanOwner = "human-1", team = "project", teamLeadRole = "quality-lead",
        });
        var unled = await ActiveOutcome(new { type = "outcome", title = "Nobody leads this", owner = "product-manager" });
        var goal = (await currentOwner.GetFromJsonAsync<GoalView>($"{goalsUrl}/{led}"))!;
        Assert.Equal((lead.Handle, GoalModes.Shadow, (DateTime?)null), (goal.TeamLeadInstance, goal.Mode, goal.ShadowSince));

        var goalRuns = services.GetRequiredService<TeamMemberGoalRuns>();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var store = services.GetRequiredService<GoalJournalStore>();
        var cards = services.GetRequiredService<TaskScannerService>();
        var items = services.GetRequiredService<TeamMemberItemStore>();
        var decisions = services.GetRequiredService<StudioDecisionStore>();
        var cardCount = cards.ScanAutomationJobsWithArchive(project.StorageLocation).Count();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var now = _clock.GetUtcNow().UtcDateTime;

        TeamMemberOccurrenceReceipt Sweep()
        {
            var triggers = goalRuns.Triggers([lead], [project], scheduling.Receipts(project.WorkspaceId), now, TimeZoneInfo.Utc);
            // Only the led goal runs.
            Assert.All(triggers[lead.InstanceId!], trigger => Assert.Equal($"{project.Id}/{led}", TeamMemberGoalRunPolicy.Goal(trigger.Ref)));
            scheduling.Sweep(project.WorkspaceId, now, null, [lead], triggers, _ => new("ok", true, ["runner"], true));
            return Assert.Single(scheduling.Receipts(project.WorkspaceId), receipt => TeamMemberGoalRunPolicy.IsGoalRun(receipt.TriggerRefs)
                && receipt.State is TeamMemberOccurrenceStates.Admitted or TeamMemberOccurrenceStates.Waiting);
        }

        TeamMemberOccurrenceReceipt Admit()
        {
            var admitted = Sweep();
            Assert.Equal((TeamMemberOccurrenceStates.Admitted, (string?)null), (admitted.State, admitted.Reason));
            return admitted;
        }

        TeamMemberLeaseCompletion Complete(TeamMemberOccurrenceReceipt admitted, TeamMemberGoalRunReport report,
            out TeamMemberGroundsV1 grounds)
        {
            grounds = occurrences.BuildGrounds(admitted, lead, now);
            var body = JsonSerializer.Serialize(grounds, json);
            var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
            var claim = scheduling.Claim(project.WorkspaceId, admitted.Key, "runner", now, digest, "model")!;
            var groundDir = Path.Combine(_workspace, ".metadata", "team-member-grounds");
            Directory.CreateDirectory(groundDir);
            File.WriteAllText(Path.Combine(groundDir, claim.ClaimToken + ".json"), body);
            return new("runner", project.WorkspaceId, claim.Key, claim.ClaimToken!, true,
                JsonSerializer.Serialize(new TeamMemberOccurrenceResponseV1([]) { GoalRun = report }, json), 100, 20, "model");
        }

        // The member's own cadence run is due as well: the daily goal run waits for it, and the
        // sweep after it ends admits the same receipt.
        var waiting = Sweep();
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "team-member-occurrence-open"), (waiting.State, waiting.Reason));
        var cadence = Assert.Single(scheduling.Receipts(project.WorkspaceId), receipt => receipt.State == TeamMemberOccurrenceStates.Admitted);
        Assert.False(TeamMemberGoalRunPolicy.IsGoalRun(cadence.TriggerRefs));
        // A waiting goal run is asked for again by the schedule; it publishes no refusal stub of the member.
        await occurrences.PublishRefusalsAsync(scheduling.Receipts(project.WorkspaceId), now, default);
        var memberReports = services.GetRequiredService<TeamMemberReportStore>();
        Assert.DoesNotContain(memberReports.List(project.WorkspaceId), row => row.OccurrenceKey == waiting.Key);
        var cadenceClaim = scheduling.Claim(project.WorkspaceId, cadence.Key, "runner", now, "digest", "model")!;
        scheduling.Finish(project.WorkspaceId, cadence.Key, "runner", cadenceClaim.ClaimToken!, false, "model-call-failed", 0, 0, null,
            finishedAt: now);

        // The daily run reads the goal and nothing else, and its answer becomes one journal entry.
        var daily = Admit();
        Assert.Equal(waiting.Key, daily.Key);
        Assert.EndsWith("@" + TeamMemberGoalRunPolicy.Daily, Assert.Single(daily.TriggerRefs));
        var first = new TeamMemberGoalRunReport(led, "No card serves the goal yet.",
            [new("create-card", "Write the first quality card", "The goal has no cards."), new("none", null, "Nothing else is due.")]);
        var completion = Complete(daily, first, out var grounds);
        Assert.Empty(grounds.Sources);
        Assert.Null(grounds.Goals);
        Assert.Null(grounds.UnreadEvents);
        var ground = grounds.GoalRun!;
        Assert.Equal((project.Id, led, GoalModes.Shadow, "stalled"), (ground.ProjectId, ground.Key, ground.Mode, ground.Status.State));
        Assert.Equal(["state", "state"], ground.Journal.Select(entry => entry.Kind));
        Assert.Equal((true, (string?)null), await occurrences.CompleteAsync(completion, now, default));
        Assert.Equal((true, (string?)null), await occurrences.CompleteAsync(completion, now.AddSeconds(1), default));

        var memberReport = Assert.Single(memberReports.List(project.WorkspaceId), row => row.OccurrenceKey == daily.Key);
        Assert.Equal((TeamMemberGoalRunPolicy.ReportTemplate, 0), (memberReport.Template, memberReport.OpenItems.Count));
        var report = Assert.Single(store.List(project.Id, led));
        Assert.Equal((now, lead.Handle!, "team-member", GoalJournalKinds.TeamLeadReport, TeamMemberGoalRunPolicy.JournalText(first)),
            (report.At, report.Author, report.AuthorKind, report.Kind, report.Text));
        Assert.Equal("No card serves the goal yet.\ncreate-card Write the first quality card: The goal has no cards.\nnone: Nothing else is due.",
            report.Text);
        var status = await currentOwner.GetFromJsonAsync<JsonElement>($"{goalsUrl}/{led}/status");
        Assert.Equal(now, status.GetProperty("lastTeamLeadRunAtUtc").GetDateTime());
        Assert.Equal("running", status.GetProperty("state").GetString());

        // A goal event an hour later asks for an event run, which the next sweep admits.
        now = now.AddHours(2);
        _clock.SetUtcNow(now);
        await ReadOk(currentOwner.PostAsJsonAsync($"{goalsUrl}/{led}/move", new { to = "paused", reason = "Hold for review." }));
        await ReadOk(currentOwner.PostAsJsonAsync($"{goalsUrl}/{led}/move", new { to = "active", reason = "Review done." }));
        var revision = (await currentOwner.GetFromJsonAsync<GoalView>($"{goalsUrl}/{led}"))!.Revision;
        var evented = Admit();
        Assert.EndsWith("@" + TeamMemberGoalRunPolicy.Event, Assert.Single(evented.TriggerRefs));
        var second = new TeamMemberGoalRunReport(led, "The review pause ended; the goal still has no cards.",
            [new("request-owner-decision", "DEC-AGT-4", "The owner should confirm the scope.")]);
        Assert.Equal((true, (string?)null), await occurrences.CompleteAsync(Complete(evented, second, out _), now, default));

        var reports = store.List(project.Id, led);
        Assert.Equal([TeamMemberGoalRunPolicy.JournalText(second), TeamMemberGoalRunPolicy.JournalText(first)],
            reports.Select(entry => entry.Text));
        Assert.Equal(["DEC-AGT-4"], reports[0].Refs);
        // The runs changed no goal file, card, decision or team member item.
        Assert.Equal(revision, (await currentOwner.GetFromJsonAsync<GoalView>($"{goalsUrl}/{led}"))!.Revision);
        Assert.Equal(cardCount, cards.ScanAutomationJobsWithArchive(project.StorageLocation).Count());
        Assert.Empty(decisions.ListGoal(project.Id, led));
        Assert.DoesNotContain(items.List(project.WorkspaceId), item => lead.OwnsRecord(item.TeamMemberId, item.InstanceId));
        Assert.Empty(store.List(project.Id, unled));

        // The lease path: a run of a goal without a resolved team lead closes without a model call,
        // and a run of the led goal leaves with the team-lead prompt and the goal grounds.
        now = now.AddHours(1);
        _clock.SetUtcNow(now);
        var security = services.GetRequiredService<AccessSecurityStore>();
        var runnerId = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("lead-runner", [RunnerScopes.Claim], null, null)).Code).Runner.Id;
        const string instance = "lead-instance";
        var clients = services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(runnerId, "lead-runner");
        clients.RecordRunnerActivity(runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
        services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(CliTypes.Codex,
            new string('b', 64), "lead-host", now, CodexCliRelease.Gpt63MinimumVersion, "Max",
            [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));
        var selected = TeamMemberSweepCoordinator.SelectOccurrenceRoute(services.GetRequiredService<IModelSelectionService>(), lead,
            project.DisplayName, (_, _) => true).Result;
        Assert.True(selected.ShouldLaunch, selected.Reason + " " + selected.Route);
        var route = selected.Route;
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest("lead-runner", "lead-host", instance, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(runnerId, instance,
            CapabilityProtocol.CurrentSchemaVersion, now, 180, 1,
            [new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"),
                new(CapabilityProtocol.CliExecution(route.CliType), "cli-execution", Version: CodexCliRelease.Gpt63MinimumVersion),
                new(CapabilityProtocol.ModelAcceptance(route.CliType, route.Model!), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1)]));

        TeamMemberOccurrenceReceipt Run(string goalKey)
        {
            var trigger = new TeamMemberTrigger(now, TeamMemberSchedulingService.GoalRunTrigger,
                TeamMemberGoalRunPolicy.Ref(project.Id, goalKey, TeamMemberGoalRunPolicy.Event));
            var admitted = Assert.Single(scheduling.Sweep(project.WorkspaceId, now, null, [lead],
                new Dictionary<string, IReadOnlyList<TeamMemberTrigger>> { [lead.InstanceId!] = [trigger] },
                _ => new("ok", true, [runnerId], true)));
            Assert.Equal(TeamMemberOccurrenceStates.Admitted, admitted.State);
            return admitted;
        }

        var orphan = Run(unled);
        Assert.Null(await occurrences.ClaimAsync(new(runnerId, instance, RoutedProviderSupported: true), now, default));
        var closed = Assert.Single(scheduling.Receipts(project.WorkspaceId), receipt => receipt.Key == orphan.Key);
        Assert.Equal((TeamMemberOccurrenceStates.Failed, "goal-run-unavailable", 0L), (closed.State, closed.Reason, closed.Tokens));

        now = now.AddMinutes(1);
        _clock.SetUtcNow(now);
        var next = Run(led);
        var lease = Assert.IsType<TeamMemberLeaseV1>(await occurrences.ClaimAsync(new(runnerId, instance, RoutedProviderSupported: true), now, default));
        Assert.Equal((next.Key, project.DisplayName, 12_000, false), (lease.Key, lease.Project, lease.MaxInputTokens, lease.Investigation));
        Assert.Contains("team lead of the Outcome in goalRun", lease.Prompt);
        Assert.Contains($"\"goalRun\":{{\"projectId\":\"{project.Id}\",\"project\":\"{project.DisplayName}\",\"key\":\"{led}\"", lease.Prompt);
        Assert.DoesNotContain("card-writing", lease.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.True(Encoding.UTF8.GetByteCount(lease.Prompt) < 20_000, "The prompt must stay inside the runner's 12,000-token estimate.");
    }
}
