using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Clients;
using AgentStudio.DecisionRecords;
using AgentStudio.Quota;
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

/// <summary>AGT-4975: version sets of team member runs and the decisions they make.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Team_member_run_stores_its_version_set_and_its_decision_keeps_the_team_version_it_started_with()
    {
        _clock.Advance(TimeSpan.FromDays(14));
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var team = $"/api/workspaces/{workspace}/team-members";
        using var owner = await OwnerClientAsync(factory);
        var activation = await CreateNoteTeamMember(owner, team + "/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(activation.ShadowUntil.AddDays(1));
        using var current = await OwnerClientAsync(factory);
        await ReadOk(current.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(current.PostAsJsonAsync(team + "/renew-grants", new { }));
        activation = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, activation.InstanceId!)!;
        var instance = activation.InstanceId!;

        // The team the run starts with.
        var data = services.GetRequiredService<StudioDataRepository>();
        var scope = new TeamScope(workspace, project.Id);
        data.Read(scope.Path);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(new TeamDefinition(1, [instance], [], []), TeamDefinition.Json));
        var startedTeam = GitNotes(data.Root, "rev-parse HEAD");

        // Evidence the quality department reads: one open bug.
        var now = _clock.GetUtcNow().UtcDateTime;
        await File.WriteAllTextAsync(Path.Combine(project.StorageLocation, TaskStates.Backlog, "alpha-card", "task.json"),
            JsonSerializer.Serialize(new
            {
                id = "alpha-card", title = "Alpha bug", state = TaskStates.Backlog,
                taskType = PipelineTypes.Bug, createdAt = now.AddDays(-2),
            }));
        services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        // One runner host that accepts the team member model route.
        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("version-runner", [RunnerScopes.Claim], null, null)).Code);
        var runnerId = runner.Runner.Id;
        const string runnerInstance = "version-runner-instance";
        var clients = services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(runnerId, "version-runner");
        clients.RecordRunnerActivity(runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest("version-runner", "host-a", runnerInstance, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(
            runnerId, runnerInstance, CapabilityProtocol.CurrentSchemaVersion, now, 180, 1,
            [
                new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"),
                new(CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", Version: CodexCliRelease.Gpt62MinimumVersion),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth", "ready"),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, CodexCliRelease.Gpt62Astra), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, CodexCliRelease.Gpt62Sol), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
                new(CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", Version: "2.1.293"),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), "provider-auth", "ready"),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Claude, "claude-sonnet-5-5"), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
            ]));
        foreach (var (cli, account) in new[] { (CliTypes.Claude, 'a'), (CliTypes.Codex, 'b') })
            services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(
                cli, new string(account, 64), "host-a", now, "2.1.293", "Max",
                [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));

        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var admitted = Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [instance] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "version-test")],
            }, _ => new("ok", true, [runnerId], true)), row => row.State == TeamMemberOccurrenceStates.Admitted);
        var lease = await occurrences.ClaimAsync(new TeamMemberLeaseClaimRequest(runnerId, runnerInstance,
            RoutedProviderSupported: true), now, default);
        Assert.NotNull(lease);
        Assert.Equal(admitted.Key, lease.Key);
        // AGT-5256: a role without skill declarations keeps its prompt, receipt files and version set.
        Assert.StartsWith("You are team member ", lease.Prompt, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_workspace, ".metadata", "team-member-grounds",
            lease.ClaimToken + TeamMemberSessionSkills.ReceiptSuffix)));

        // A team version published while the run works never enters its decision (E33).
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(
            new TeamDefinition(1, [instance], [], [], WeeklyBudgetUsd: 25), TeamDefinition.Json));
        var laterTeam = GitNotes(data.Root, "rev-parse HEAD");
        Assert.NotEqual(startedTeam, laterTeam);

        var store = services.GetRequiredService<StudioDecisionStore>();
        var run = StudioRunIds.TeamMember(workspace, lease.Key);
        var started = store.RunVersions(run);
        Assert.DoesNotContain(started, entry => entry.Kind == StudioVersionKinds.Skill);
        Assert.Contains(new StudioDecisionVersion(StudioVersionKinds.Team, workspace + ":" + project.Id, startedTeam), started);
        Assert.DoesNotContain(startedTeam, lease.Prompt, StringComparison.Ordinal);

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var grounds = occurrences.BuildGrounds(admitted, activation, now);
        var source = grounds.Sources.First(row => row.Project is null || row.Project == project.DisplayName);
        var recommendation = new TeamMemberItemDraftV1(TeamMemberItemKinds.DecisionRequest,
            "Track reopenings", "Without a choice nothing changes.", project.DisplayName, [new(source.Ref)],
            3, 3, 0.8, "track-reopenings", now.AddDays(1), Options: ["track", "defer"], RecommendedOption: "track")
        {
            GoalKeys = [],
            Citations = [new(source.Ref, "decisive", "Open bugs")],
        };
        var answer = new TeamMemberOccurrenceResponseV1([recommendation])
        {
            Status = "good",
            StatusReason = "The project is on track.",
        };
        var completion = new TeamMemberLeaseCompletion(runnerId, workspace, lease.Key, lease.ClaimToken, true,
            JsonSerializer.Serialize(answer, json), 100, 20, lease.Model);
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now.AddSeconds(1), default));

        var record = Assert.Single(store.List("team-member", instance),
            row => row.Deciders.Any(decider => decider.Verdict == "track"));
        Assert.Equal(run, Assert.Single(record.Deciders).RunId);
        // Handoff to AGT-4965: the team version of a decision is its entry with kind "team".
        var teamEntry = Assert.Single(record.Versions, entry => entry.Kind == StudioVersionKinds.Team);
        Assert.Equal((workspace + ":" + project.Id, startedTeam), (teamEntry.Id, teamEntry.Version));
        Assert.DoesNotContain(record.Versions, entry => entry.Version == laterTeam);
        Assert.Contains(record.Versions, entry => entry.Kind == StudioVersionKinds.TeamMember && entry.Id == instance);
        Assert.Contains(record.Versions, entry => entry.Kind == StudioVersionKinds.AgentRole && entry.Id == "quality-lead");
        Assert.Contains(record.Versions, entry => entry.Kind == StudioVersionKinds.Prompt
            && entry.Id == StudioVersionCapture.TeamMemberPrompt + ":" + instance && entry.Version.StartsWith("sha256:", StringComparison.Ordinal));
        Assert.Contains(record.Versions, entry => entry.Kind == StudioVersionKinds.Model && entry.Id == lease.Model);
        var read = Assert.Single(record.Deciders).ReadSources!.Single(row => row.Ref == source.Ref);
        Assert.Contains(record.Versions, entry => entry.Kind == StudioVersionKinds.Document
            && entry.Version == read.Revision && entry.Version.StartsWith("sha256:", StringComparison.Ordinal));

        // The detail page compares each entry with today: the team changed once since. The fact
        // producer keeps the new team version, as its timer does after the data snapshot moved.
        services.GetRequiredService<StudioVersionCapture>().KeepDataSnapshot();
        var compared = await current.GetFromJsonAsync<StudioVersionComparison[]>(
            $"/api/decision-records/{record.Id}/versions", json);
        var teamToday = Assert.Single(compared!, entry => entry.Kind == StudioVersionKinds.Team);
        Assert.True(teamToday.Changed);
        Assert.Equal((1, 2, 1), (teamToday.Then.Number, teamToday.Today!.Number, teamToday.Between));
        Assert.True(teamToday.Retained);
        var model = Assert.Single(compared!, entry => entry.Kind == StudioVersionKinds.Model);
        Assert.False(model.Retained);

        // The team member settings revision opens as kept content.
        var member = Assert.Single(record.Versions, entry => entry.Kind == StudioVersionKinds.TeamMember);
        var settings = await ReadOk(current.GetAsync($"/api/versions/team-member/{instance}/{member.Version}"));
        Assert.True(settings.GetProperty("retained").GetBoolean());
        Assert.Contains("quality-lead", settings.GetProperty("content").GetString());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Version_api_opens_old_team_files_and_goal_revisions_and_reports_model_as_not_retained()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        var data = services.GetRequiredService<StudioDataRepository>();
        var scope = new TeamScope(workspace, project.Id);
        data.Read(scope.Path);
        var first = JsonSerializer.Serialize(new TeamDefinition(1, [], [], []), TeamDefinition.Json);
        var capture = services.GetRequiredService<StudioVersionCapture>();
        WriteDataByHand(data.Root, scope.Path, first);
        var firstVersion = GitNotes(data.Root, "rev-parse HEAD");
        capture.KeepDataSnapshot();
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(
            new TeamDefinition(1, [], [], [], WeeklyBudgetUsd: 40), TeamDefinition.Json));
        var secondVersion = GitNotes(data.Root, "rev-parse HEAD");
        capture.KeepDataSnapshot();

        var old = await ReadOk(owner.GetAsync($"/api/versions/team/{workspace}:{project.Id}/{firstVersion}"));
        Assert.True(old.GetProperty("retained").GetBoolean());
        Assert.Equal(first, old.GetProperty("content").GetString());
        Assert.Equal(1, old.GetProperty("number").GetInt32());
        var newer = await ReadOk(owner.GetAsync($"/api/versions/team/{workspace}:{project.Id}/{secondVersion}"));
        Assert.Equal(2, newer.GetProperty("number").GetInt32());
        Assert.Contains("40", newer.GetProperty("content").GetString());

        // A goal revision a run read stays readable after the goal changed.
        var activation = await CreateNoteTeamMember(owner, $"/api/workspaces/{workspace}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        TeamMemberGoalGround Goal(string revision, string title) => new(project.Id, project.DisplayName, "G-1", title,
            "outcome", "active", "quality-lead", null, false, null, null, null, null, null, [], 0, null)
        {
            Revision = revision,
            Content = JsonSerializer.Serialize(new { key = "G-1", title }),
        };
        var at = _clock.GetUtcNow().UtcDateTime;
        foreach (var (revision, title) in new[] { ("rev-a", "Fewer reopenings"), ("rev-b", "No reopenings") })
            Assert.Contains(new StudioDecisionVersion(StudioVersionKinds.Goal, project.Id + ":G-1", revision),
                capture.TeamMemberRun(workspace, activation, "codex", "gpt-6-sol", "high",
                    "instructions", [Goal(revision, title)], [], at));
        var goal = await ReadOk(owner.GetAsync($"/api/versions/goal/{project.Id}:G-1/rev-a"));
        Assert.True(goal.GetProperty("retained").GetBoolean());
        Assert.Contains("Fewer reopenings", goal.GetProperty("content").GetString());
        Assert.Equal(1, goal.GetProperty("number").GetInt32());

        var selection = AgentStudio.Runner.RunSkillSelector.Select("T-1", "coding", null, ["frontend/src/app/x.scss"]);
        var skill = capture.DeliveredSkills(selection, at).Single(entry => entry.Id == "studio/design");
        var keptSkill = await ReadOk(owner.GetAsync($"/api/versions/skill/{skill.Id}/{skill.Version}"));
        Assert.True(keptSkill.GetProperty("retained").GetBoolean());
        Assert.Equal(selection.Packages.Single(package => package.SkillId == skill.Id).Text,
            keptSkill.GetProperty("content").GetString());

        var model = await ReadOk(owner.GetAsync("/api/versions/model/gpt-6-sol/codex:gpt-6-sol:high"));
        Assert.False(model.GetProperty("retained").GetBoolean());
        Assert.Equal(StudioVersionReader.NotRetained, model.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, model.GetProperty("content").ValueKind);

        using var unknown = await owner.GetAsync("/api/versions/unknown-kind/x/1");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }
}
