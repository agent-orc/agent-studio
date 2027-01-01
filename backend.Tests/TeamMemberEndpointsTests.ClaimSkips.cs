using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Cli;
using AgentStudio.Goals;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5416: the claim names the condition that stopped an admitted session.
public sealed partial class TeamMemberEndpointsSteeringTests
{
    private const string SkipRunnerInstance = "skip-runner-instance";

    [Theory]
    [InlineData("member-not-running", true)]
    [InlineData("member-version-changed", true)]
    [InlineData("no-project-in-scope", true)]
    [InlineData("investigation-not-allowed", true)]
    [InlineData("goal-not-open", true)]
    [InlineData("goal-lead-changed", true)]
    [InlineData("member-not-onboarded", false)]
    [Trait("Category", "MachineBound")]
    public async Task Claim_stores_why_it_skipped_a_session_and_offers_the_next_one(string code, bool ends)
    {
        _clock.Advance(TimeSpan.FromDays(14));
        string workspace, skippedKey, nextKey, runnerId, memberId;
        DateTime now;
        using (var factory = BuildFactory())
        using (var owner = await OwnerClientAsync(factory))
        {
            var services = factory.Services;
            var project = SetNotesRepository(services.GetRequiredService<ProjectRegistry>(), RegisterAlpha(factory));
            workspace = project.WorkspaceId;
            var team = $"/api/workspaces/{workspace}/team-members";
            var member = await CreateNoteTeamMember(owner, team + "/instances",
                new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
            memberId = member.InstanceId!;
            var editor = await CreateNoteTeamMember(owner, team + "/instances",
                new("documentation-editor", new(TeamMemberPlaces.Project, project.Id)));
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(owner.PostAsJsonAsync(team + "/operations-warden/activate", new { }));
            var goals = services.GetRequiredService<GoalService>();
            var goal = CreateLedGoal(services, goals, project, member, editor);

            _clock.Advance(TimeSpan.FromMinutes(10));
            now = _clock.GetUtcNow().UtcDateTime;
            var warden = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, "operations-warden")!;
            runnerId = EnrollSkipRunner(factory);
            var trigger = code.StartsWith("goal-", StringComparison.Ordinal)
                ? new TeamMemberTrigger(now.AddMinutes(-5), GoalOccurrence.Event, GoalOccurrence.Reference(project.Id, goal))
                : new TeamMemberTrigger(now.AddMinutes(-5), TeamMemberSchedulingService.ManualRunTrigger,
                    code == "investigation-not-allowed" ? "investigation" : "run-now:skipped");
            var admittedAs = member with { ActivatedAt = now.AddMinutes(-6) };
            if (code == "member-version-changed") admittedAs = admittedAs with { DescriptorRevision = "0.0.1" };

            // Admission gives one session to each host. The second one moves to the same host, as after a host rename.
            var file = Path.Combine(_workspace, ".metadata", "team-member-scheduling", workspace + ".json");
            var admitted = new TeamMemberSchedulingService(Path.GetDirectoryName(file)).Sweep(workspace, now, null,
                [admittedAs, warden with { ActivatedAt = now.AddMinutes(-6) }],
                new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
                {
                    [memberId] = [trigger],
                    [warden.InstanceId ?? warden.TeamMemberId] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "run-now:next")],
                }, _ => new("ok", true, [runnerId, "second-host"], true));
            Assert.All(admitted, row => Assert.Equal(TeamMemberOccurrenceStates.Admitted, row.State));
            skippedKey = Assert.Single(admitted, row => row.InstanceId == memberId).Key;
            nextKey = Assert.Single(admitted, row => row.InstanceId != memberId).Key;
            File.WriteAllText(file, File.ReadAllText(file).Replace("second-host", runnerId, StringComparison.Ordinal));

            if (code == "member-not-running") await ReadOk(owner.PostAsJsonAsync($"{team}/instances/{memberId}/pause", new { }));
            if (code == "no-project-in-scope") services.GetRequiredService<ProjectRegistry>().SetArchived(project.Id, true);
            if (code == "goal-not-open")
                await ReadOk(owner.PostAsJsonAsync($"/api/projects/{project.Id}/goals/{goal}/move", new { to = "paused", reason = "Wait." }));
            if (code == "goal-lead-changed")
                Assert.True(goals.Set(project.Id, goal, new SetGoalFieldsRequest { TeamLeadRole = "documentation-editor" }).Success);
        }
        if (code is "member-not-onboarded" or "investigation-not-allowed")
            EditStoredMember(workspace, memberId, member =>
            {
                if (code == "member-not-onboarded")
                    member["hiring"] = JsonSerializer.SerializeToNode(new TeamMemberHiring("list", "candidate", "Quality", "None",
                        "gpt-6-sol", "low", 7, 1m, "owner", "A1", null, now), JsonSerializerOptions.Web);
                else
                {
                    member["scope"]!["areas"]!.AsArray().Add("repository.root");
                    member["descriptor"]!["scope"]!["areas"]!.AsArray().Add("repository.root");
                    member["scope"]!["excludedPaths"] = null;
                    member["attributes"]!["thoroughness"] = 3;
                    if (member["settings"]?["attributes"] is JsonObject attributes) attributes["thoroughness"] = 3;
                }
            });

        using var restarted = BuildFactory(bootstrapOwner: false);
        AdvertiseSkipRunner(restarted, runnerId, now);
        var occurrences = restarted.Services.GetRequiredService<TeamMemberOccurrenceService>();
        var scheduling = restarted.Services.GetRequiredService<TeamMemberSchedulingService>();
        var lease = Assert.IsType<TeamMemberLeaseV1>(await occurrences.ClaimAsync(
            new(runnerId, SkipRunnerInstance, RoutedProviderSupported: true), now, default));

        Assert.Equal(nextKey, lease.Key);
        var skipped = Assert.Single(scheduling.Receipts(workspace), row => row.Key == skippedKey);
        Assert.Equal(ends ? (TeamMemberOccurrenceStates.Failed, code) : (TeamMemberOccurrenceStates.Admitted, null),
            (skipped.State, skipped.Reason));
        Assert.Equal((code, now, 0), (Assert.Single(skipped.NoCalls).Reason, skipped.LastNoCallAtUtc, skipped.ReservedTokens));
        // An ended session still reports; goal sessions have no report of their own.
        var reports = restarted.Services.GetRequiredService<TeamMemberReportStore>().List(workspace).Where(row => row.OccurrenceKey == skippedKey);
        if (ends && !GoalOccurrence.IsGoal(skipped.WakeCause)) Assert.Equal(("stub", code), Assert.Single(reports.Select(row => (row.State, row.Reason))));
        else Assert.Empty(reports);

        if (code != "member-not-running") return;
        using var reader = await OwnerClientAsync(restarted);
        var path = $"/api/workspaces/{workspace}/team-members";
        var session = Assert.Single((await ReadOk(reader.GetAsync($"{path}/{memberId}/sheet"))).GetProperty("sessions").EnumerateArray());
        Assert.Equal((skippedKey, "failed", code), (session.GetProperty("key").GetString(), session.GetProperty("state").GetString(),
            session.GetProperty("noCalls")[0].GetProperty("reason").GetString()));
        var entry = Assert.Single((await ReadOk(reader.GetAsync($"{path}/instances/{memberId}/log"))).GetProperty("entries").EnumerateArray());
        Assert.Equal(("no-call", code), (entry.GetProperty("event").GetProperty("kind").GetString(),
            entry.GetProperty("event").GetProperty("reason").GetString()));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Sweep_after_a_lead_change_ends_the_former_leads_session_and_starts_the_new_lead()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = SetNotesRepository(services.GetRequiredService<ProjectRegistry>(), RegisterAlpha(factory));
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var former = await CreateNoteTeamMember(owner, team + "/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var lead = await CreateNoteTeamMember(owner, team + "/instances",
            new("documentation-editor", new(TeamMemberPlaces.Project, project.Id)));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var goals = services.GetRequiredService<GoalService>();
        var goal = CreateLedGoal(services, goals, project, former, lead);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var sweeps = services.GetRequiredService<TeamMemberSweepCoordinator>();
        TeamMemberOccurrenceReceipt[] Goal(IEnumerable<TeamMemberOccurrenceReceipt> rows, TeamMemberActivationV1 member) =>
            rows.Where(row => row.WakeCause == GoalOccurrence.Event && row.InstanceId == member.InstanceId).ToArray();

        var waiting = Assert.Single(Goal(await sweeps.SweepAsync(_clock.GetUtcNow().UtcDateTime, [], default), former));
        Assert.Equal(TeamMemberOccurrenceStates.Waiting, waiting.State);
        Assert.True(goals.Set(project.Id, goal, new SetGoalFieldsRequest { TeamLeadRole = "documentation-editor" }).Success);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var changed = await sweeps.SweepAsync(_clock.GetUtcNow().UtcDateTime, [], default);

        var ended = Assert.Single(Goal(changed, former));
        Assert.Equal((waiting.Key, TeamMemberOccurrenceStates.Failed, "goal-lead-changed"), (ended.Key, ended.State, ended.Reason));
        Assert.Equal(GoalOccurrence.Reference(project.Id, goal), GoalOccurrence.Target(Assert.Single(Goal(changed, lead))));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.DoesNotContain(await sweeps.SweepAsync(_clock.GetUtcNow().UtcDateTime, [], default),
            row => row.InstanceId == former.InstanceId && row.WakeCause == GoalOccurrence.Event);
    }

    private static string CreateLedGoal(IServiceProvider services, GoalService goals, ProjectRecord project,
        TeamMemberActivationV1 lead, TeamMemberActivationV1 other)
    {
        services.GetRequiredService<StudioDataRepository>().Write(null, new Dictionary<string, string?>
        {
            [new TeamScope(project.WorkspaceId, project.Id).Path] = JsonSerializer.Serialize(
                new TeamDefinition(1, [lead.InstanceId!, other.InstanceId!], [], []), TeamDefinition.Json),
        }, StudioDataAuthor.Studio, "Define goal team");
        var created = goals.Create(project.Id, new CreateGoalRequest
        {
            Type = "outcome", Title = "Improve review quality", Owner = lead.Handle,
            HumanOwner = "human-1", Team = "project", TeamLeadRole = lead.RoleId,
        });
        Assert.True(created.Success, created.Error);
        Assert.True(goals.Move(project.Id, created.Goal!.Key, new MoveGoalRequest { To = "active", Reason = "Start." }).Success);
        return created.Goal.Key;
    }

    private void EditStoredMember(string workspace, string instanceId, Action<JsonObject> edit)
    {
        var file = Path.Combine(_workspace, ".metadata", "team-members", workspace + ".json");
        var state = JsonNode.Parse(File.ReadAllText(file))!;
        edit(state["activations"]!.AsArray().Select(row => row!.AsObject())
            .Single(row => (string?)row["instanceId"] == instanceId));
        File.WriteAllText(file, state.ToJsonString());
    }

    private static string EnrollSkipRunner(WebApplicationFactory<Program> factory)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        return security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("skip-runner", [RunnerScopes.Claim], null, null)).Code).Runner.Id;
    }

    private static void AdvertiseSkipRunner(WebApplicationFactory<Program> factory, string runnerId, DateTime now)
    {
        var services = factory.Services;
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest("skip-runner", "host-a", SkipRunnerInstance, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        AdvertisedCapabilityDto Accepts(string cli, string model) => new(CapabilityProtocol.ModelAcceptance(cli, model),
            "model-acceptance", "ready", CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1);
        registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(
            runnerId, SkipRunnerInstance, CapabilityProtocol.CurrentSchemaVersion, now, 180, 1,
            [
                new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"),
                new(CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", Version: CodexCliRelease.Gpt62MinimumVersion),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth", "ready"),
                Accepts(CliTypes.Codex, CodexCliRelease.Gpt62Astra), Accepts(CliTypes.Codex, CodexCliRelease.Gpt62Sol),
                new(CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", Version: "2.1.293"),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), "provider-auth", "ready"),
                Accepts(CliTypes.Claude, "claude-sonnet-5-5"), Accepts(CliTypes.Claude, ClaudeCliRelease.Haiku55),
            ]));
        foreach (var (cli, account) in new[] { (CliTypes.Claude, 'a'), (CliTypes.Codex, 'b') })
            services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(
                cli, new string(account, 64), "host-a", now, "2.1.293", "Max",
                [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));
    }
}
