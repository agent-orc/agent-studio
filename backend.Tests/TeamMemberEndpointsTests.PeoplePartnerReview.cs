using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4984 (owner decisions X8, X9, E59): People partner monthly review and retirement with handover.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_member_costing_half_above_the_team_average_gets_a_trim_proposal_and_accepting_it_writes_one_change_record()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var join = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var costly = await CreateNoteTeamMember(owner, join, new("quality-lead", place));
        var steady = await CreateNoteTeamMember(owner, join, new("cost-controller", place));
        var team = new TeamDefinition(1, [costly.InstanceId!, steady.InstanceId!], [], []);
        var data = services.GetRequiredService<StudioDataRepository>();
        data.Read(scope.Path);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(team, TeamDefinition.Json));

        var now = _clock.GetUtcNow().UtcDateTime;
        var largest = new StudioDecisionSource[]
        {
            new("dossier", "dossier:alpha", "r1", 9_000), new("watcher-case", "case:7", "r2", 6_000),
            new("decision", "DEC-1", "r3", 3_000), new("note", "note:alpha:N-1", "r4", 200),
        };
        TeamMemberProfile Fixture(double averageUsd, params StudioDecisionSource[] sources) => new(now.AddDays(-60), 12, 10, 3, 1,
            new(2, 2, 0, 100), [.. Enumerable.Range(0, 4).Select(week => new ProfileWeek(now.AddDays(7 * (week - 3)), 1, 100, averageUsd * 3, 0))],
            [], new(now.AddDays(-1), sources, null), new(averageUsd, averageUsd, averageUsd * 3, 0, 1_000, 100_000), []);
        var reviews = services.GetRequiredService<PeoplePartnerReviews>();
        var held = reviews.Hold(scope, team, [(costly, Fixture(4.0, largest)), (steady, Fixture(1.0, largest))],
            new HashSet<string> { costly.InstanceId!, steady.InstanceId! }, now);

        // The team averages USD 2.50 per session; only the member above USD 3.75 gets a proposal.
        Assert.Equal(2, held.Count);
        Assert.Empty(Assert.Single(held, review => review.MemberId == steady.InstanceId).ProposalIds);
        var decisionId = Assert.Single(Assert.Single(held, review => review.MemberId == costly.InstanceId).ProposalIds);
        var records = services.GetRequiredService<StudioDecisionStore>();
        var proposal = records.Read(decisionId)!.Timeline[0].MemberProposal!;
        Assert.Equal(("trim-sources", "owner"), (proposal.Kind, proposal.AddressedTo));
        Assert.Equal(["dossier", "watcher-case"], proposal.ExcludedSources);
        Assert.Equal(["dossier:alpha", "case:7", "DEC-1"], proposal.LargestSources!.Select(source => source.Ref));
        Assert.Equal(StudioDecisionStatuses.Open, records.Read(decisionId)!.Status);
        Assert.Empty(reviews.Hold(scope, team, [(costly, Fixture(4.0, largest))], new HashSet<string> { costly.InstanceId! }, now));
        var log = services.GetRequiredService<TeamMemberSchedulingService>().ReadLog(project.WorkspaceId, costly.InstanceId!, null, 50);
        var logged = Assert.Single(log.Entries, entry => entry.Event.Kind == PeoplePartnerReviews.LogKind).Event;
        Assert.Equal([decisionId], logged.OutputIds);

        var lines = await owner.GetFromJsonAsync<PeoplePartnerReviewLine[]>($"/api/workspaces/{project.WorkspaceId}/team-members/reviews");
        var line = Assert.Single(lines!, row => row.MemberId == costly.InstanceId);
        Assert.Equal((decisionId, StudioDecisionStatuses.Open), (Assert.Single(line.Proposals).DecisionId, line.Proposals[0].Status));

        // No member changes before the decision; accepting saves exactly one change record.
        var activations = services.GetRequiredService<TeamMemberActivationStore>();
        Assert.Null(activations.FindInstance(project.WorkspaceId, costly.InstanceId!)!.Settings.Scope?.ExcludedSources);
        int Changes() => records.ChangeHistory(StudioVersionKinds.TeamMember, costly.InstanceId!).Count(row => row.Kind == StudioChanges.Kind);
        var before = Changes();
        var accept = $"/api/projects/{project.Id}/team/proposals/{decisionId}/accept";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(accept, new { }));
        await ReadOk(owner.PostAsJsonAsync(accept, new { }));
        Assert.Equal(before + 1, Changes());
        var accepted = records.Read(decisionId)!;
        Assert.Equal((StudioDecisionStatuses.Decided, "accept"), (accepted.Status, accepted.Choice));
        var trimmed = activations.FindInstance(project.WorkspaceId, costly.InstanceId!)!;
        Assert.Equal(["dossier", "watcher-case"], trimmed.Settings.Scope!.ExcludedSources);
        var area = trimmed.Scope.Areas[0];
        var kept = TeamMemberGroundsPolicy.Filter(trimmed,
        [
            new("dossier:alpha", "dossier", project.DisplayName, 0, "Dossier", false) { Area = area },
            new("case:7", "watcher-case", project.DisplayName, 0, "Case", false) { Area = area },
            new("card:1", "card", project.DisplayName, 0, "Card", false) { Area = area },
            new("fact", "typed-fact", null, 100, "Verified trigger", true),
        ]);
        Assert.Equal(["card:1", "fact"], kept.Select(source => source.Ref));
        using (var wrongTeam = await owner.PostAsJsonAsync($"/api/workspaces/{project.WorkspaceId}/team/proposals/{decisionId}/accept", new { }))
            Assert.Equal(HttpStatusCode.NotFound, wrongTeam.StatusCode);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Retiring_hands_over_notes_goals_and_relations_and_a_required_relation_blocks_until_reassigned()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var projects = services.GetRequiredService<ProjectRegistry>();
        var alpha = SetNotesRepository(projects, RegisterAlpha(factory));
        Directory.CreateDirectory(Path.Combine(_workspace, "projects", "beta"));
        var beta = SetNotesRepository(projects,
            projects.EnsureProjectForStorage(Path.Combine(_workspace, "projects", "beta"), "beta", DefaultWorkspace.Id, _clock));
        var workspace = alpha.WorkspaceId;
        var join = $"/api/workspaces/{workspace}/team-members/instances";
        var atAlpha = new TeamMemberPlace(TeamMemberPlaces.Project, alpha.Id);
        var atBeta = new TeamMemberPlace(TeamMemberPlaces.Project, beta.Id);
        var atWorkspace = new TeamMemberPlace(TeamMemberPlaces.Workspace, workspace);
        var leaving = await CreateNoteTeamMember(owner, join, new("quality-lead", atAlpha));
        var successor = await CreateNoteTeamMember(owner, join, new("quality-lead", atBeta));
        var general = await CreateNoteTeamMember(owner, join, new("quality-lead", atWorkspace));
        var analyst = await CreateNoteTeamMember(owner, join, new("cost-controller", atAlpha));
        var lead = await CreateNoteTeamMember(owner, join, new("chief-of-staff", atWorkspace));
        var steward = await CreateNoteTeamMember(owner, join, new("budget-steward", atWorkspace));
        string Id(TeamMemberActivationV1 member) => member.InstanceId!;
        var workspaceScope = new TeamScope(workspace);
        var alphaScope = new TeamScope(workspace, alpha.Id);
        var data = services.GetRequiredService<StudioDataRepository>();
        data.Read(workspaceScope.Path);
        WriteDataByHand(data.Root, workspaceScope.Path, JsonSerializer.Serialize(new TeamDefinition(1,
            [Id(leaving), Id(successor), Id(general), Id(analyst), Id(lead), Id(steward)],
            [new(TeamRelation.ReportsTo, Id(analyst), Id(leaving)), new(TeamRelation.DecidesDisputesOf, Id(leaving), Id(analyst))], []),
            TeamDefinition.Json));
        WriteDataByHand(data.Root, alphaScope.Path, JsonSerializer.Serialize(new TeamDefinition(1, [Id(analyst)],
            [new(TeamRelation.EscalatesTo, Id(analyst), Id(lead), "workspace")], []), TeamDefinition.Json));

        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        TeamMemberNote Note(int number, string text, int age = 0, bool expired = false) => new($"N-{number}", "observation", "owner",
            today.AddDays(-age), expired ? today.AddDays(-1) : null, [leaving.Scope.Areas[0]], text);
        WriteGitNotes(alpha, leaving, [Note(1, "Newest lesson to keep."), Note(2, "Older lesson.", 3), Note(3, "Oldest lesson.", 5),
            Note(4, "Expired lesson.", 9, expired: true)]);
        WriteGitNotes(beta, successor, [.. Enumerable.Range(1, 39).Select(number => Note(number, $"Successor note {number}.", 2)),
            Note(40, "Successor expired note.", 9, expired: true)]);
        WriteGitNotes(alpha, analyst, [Note(1, "Analyst note.")]);
        var goals = services.GetRequiredService<GoalService>();
        string Goal(ProjectRecord project, string title, TeamMemberActivationV1 holder)
        {
            var created = goals.Create(project.Id, new CreateGoalRequest { Type = "outcome", Title = title, Owner = holder.Handle });
            Assert.True(created.Success, created.Error);
            return created.Goal!.Key;
        }
        var alphaGoal = Goal(alpha, "Alpha quality holds", leaving);
        var betaGoal = Goal(beta, "Beta quality holds", general);
        var analystGoal = Goal(alpha, "Alpha cost stays flat", analyst);

        // The preview lists the relations and offers the same-role team mates as successors.
        var preview = await Preview(owner, new(StudioVersionKinds.TeamMember, Id(leaving), workspace, new("retire")));
        Assert.Equal([Id(general), Id(successor)], preview.Successors!.Select(row => row.Id).Order());
        Assert.Contains(preview.UnheldRelations, relation => relation.Kind == TeamRelation.DecidesDisputesOf);
        Assert.Contains(preview.UnheldRelations, relation => relation.Kind == TeamRelation.ReportsTo);
        var retire = $"{join}/{Id(leaving)}/retire";
        using (var stranger = await owner.PostAsJsonAsync(retire, new TeamMemberRetireRequest("Wrong successor.", Id(analyst))))
            Assert.Equal(HttpStatusCode.BadRequest, stranger.StatusCode);

        // With a successor: notes within the limit, dispute decisions reassigned, the reporting line left empty.
        var teamId = StudioVersionIdentity.TeamId(workspaceScope);
        await ReadOk(owner.PostAsJsonAsync(retire, new TeamMemberRetireRequest("Coverage moves to beta.", Id(successor),
            [new(teamId, TeamRelation.ReportsTo, Id(analyst), null)])));
        var activations = services.GetRequiredService<TeamMemberActivationStore>();
        Assert.Equal(TeamMemberStates.Retired, activations.FindInstance(workspace, Id(leaving))!.State);
        var successorNotes = await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{join}/{Id(successor)}/notes");
        Assert.Equal(TeamMemberNotesMarkdown.MaxNotes, successorNotes!.Length);
        Assert.Contains(successorNotes, row => row.Note.Text == "Newest lesson to keep.");
        Assert.DoesNotContain(successorNotes, row => row.Note.Text is "Older lesson." or "Successor expired note." or "Expired lesson.");
        Assert.Equal(4, (await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{join}/{Id(leaving)}/notes"))!.Length);
        var workspaceTeam = TeamDefinition.Parse(data.ReadSnapshot(refreshRemote: true).Files[workspaceScope.Path]);
        Assert.DoesNotContain(Id(leaving), workspaceTeam.Members);
        Assert.Equal([new TeamRelation(TeamRelation.DecidesDisputesOf, Id(successor), Id(analyst))], workspaceTeam.Relations);
        // The successor at beta cannot own an alpha goal, so the alpha goal goes to the Owner.
        Assert.Equal(GoalService.OwnerReference, goals.Get(alpha.Id, alphaGoal)!.Owner);

        // A workspace member's goal in beta goes to its successor at beta.
        await ReadOk(owner.PostAsJsonAsync($"{join}/{Id(general)}/retire", new TeamMemberRetireRequest("Beta has its own lead.", Id(successor))));
        Assert.Equal(successor.Handle, goals.Get(beta.Id, betaGoal)!.Owner);

        // The alpha team escalates to the workspace lead: that fixed limit needs a holder before the lead can retire.
        var alphaId = StudioVersionIdentity.TeamId(alphaScope);
        var reassigned = new TeamMemberRelationChoice(alphaId, TeamRelation.EscalatesTo, Id(analyst), Id(steward));
        Assert.True((await Preview(owner, new(StudioVersionKinds.TeamMember, Id(lead), workspace, new("retire")))).Blocked);
        Assert.False((await Preview(owner, new(StudioVersionKinds.TeamMember, Id(lead), workspace,
            new("retire", Relations: [reassigned])))).Blocked);
        var leadRetire = $"{join}/{Id(lead)}/retire";
        using (var blocked = await owner.PostAsJsonAsync(leadRetire, new TeamMemberRetireRequest("Lead leaves.")))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
            Assert.Equal("change-fixed-limit", (await Body(blocked)).GetProperty("error").GetString());
        }
        Assert.NotEqual(TeamMemberStates.Retired, activations.FindInstance(workspace, Id(lead))!.State);
        await ReadOk(owner.PostAsJsonAsync(leadRetire, new TeamMemberRetireRequest("Lead leaves.", Relations: [reassigned])));
        Assert.Equal([new TeamRelation(TeamRelation.EscalatesTo, Id(analyst), Id(steward), "workspace")],
            TeamDefinition.Parse(data.ReadSnapshot(refreshRemote: true).Files[alphaScope.Path]).Relations);

        // Without a successor: notes stay archived and readable, goals go to the Owner.
        await ReadOk(owner.PostAsJsonAsync($"{join}/{Id(analyst)}/retire", new TeamMemberRetireRequest("No cost work left.")));
        Assert.Equal("Analyst note.", Assert.Single((await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{join}/{Id(analyst)}/notes"))!).Note.Text);
        Assert.Equal(GoalService.OwnerReference, goals.Get(alpha.Id, analystGoal)!.Owner);

        // A retired name is never given again (E43); the retired member's history stays readable.
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using (var reused = await owner.PostAsJsonAsync(join, new TeamMemberCreateRequest("quality-lead", atAlpha, leaving.Name)))
        {
            Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
            Assert.Equal("team-member-name-taken", (await Body(reused)).GetProperty("error").GetString());
        }
        Assert.Equal(leaving.Name, (await owner.GetFromJsonAsync<TeamMemberActivationV1>($"{join}/{Id(leaving)}"))!.Name);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_retirement_interrupted_after_its_handover_is_finished_by_a_retry_through_the_team_editor()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var join = $"/api/workspaces/{workspace}/team-members/instances";
        var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var leaving = (await CreateNoteTeamMember(owner, join, new("quality-lead", place))).InstanceId!;
        var successor = (await CreateNoteTeamMember(owner, join,
            new("quality-lead", new TeamMemberPlace(TeamMemberPlaces.Workspace, workspace)))).InstanceId!;
        var analyst = (await CreateNoteTeamMember(owner, join, new("cost-controller", place))).InstanceId!;
        var scope = new TeamScope(workspace);
        var data = services.GetRequiredService<StudioDataRepository>();
        data.Read(scope.Path);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(new TeamDefinition(1, [leaving, successor, analyst],
            [new(TeamRelation.DecidesDisputesOf, leaving, analyst)], []), TeamDefinition.Json));

        // The handover rewrites the team file, then the process stops before the member is retired.
        var activations = services.GetRequiredService<TeamMemberActivationStore>();
        var retirements = services.GetRequiredService<TeamRetirements>();
        var changes = services.GetRequiredService<TeamChangeLog>();
        lock (changes.Gate)
            Assert.Throws<IOException>(() => retirements.Record(scope, activations.FindInstance(workspace, leaving)!,
                new TeamActor("owner", "Team top", analyst), "Coverage moves.", () => throw new IOException("Stopped."),
                handover: new TeamMemberHandover(successor)));
        Assert.DoesNotContain(leaving, TeamDefinition.Parse(data.ReadSnapshot(refreshRemote: true).Files[scope.Path]).Members);
        Assert.NotEqual(TeamMemberStates.Retired, activations.FindInstance(workspace, leaving)!.State);

        // The retry finds the member and finishes the planned handover and the one change record.
        await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team/members/{leaving}/retire",
            new TeamMemberRetireRequest("Coverage moves.")));
        Assert.Equal(TeamMemberStates.Retired, activations.FindInstance(workspace, leaving)!.State);
        Assert.Equal([new TeamRelation(TeamRelation.DecidesDisputesOf, successor, analyst)],
            TeamDefinition.Parse(data.ReadSnapshot(refreshRemote: true).Files[scope.Path]).Relations);
        var record = Assert.Single(services.GetRequiredService<StudioDecisionStore>().TeamDecisions(),
            row => row.Timeline[0].TeamChange?.Action == "retire");
        Assert.Equal("team-member:" + analyst, Assert.Single(record.Timeline[0].Deciders).Identity);
        await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team/members/{leaving}/retire",
            new TeamMemberRetireRequest("Coverage moves.")));
    }
}
