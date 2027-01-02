using System.Net;
using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Team_top_changes_require_current_grants_and_leave_individual_owner_decisions()
    {
        _clock.Advance(TimeSpan.FromDays(24));
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = SetNotesRepository(services.GetRequiredService<ProjectRegistry>(), RegisterAlpha(factory));
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var route = $"/api/projects/{project.Id}/team";
        var collection = $"/api/workspaces/{scope.WorkspaceId}/team-members/instances";
        var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var lead = await CreateNoteTeamMember(owner, collection, new("cost-controller", place));
        var peer = await CreateNoteTeamMember(owner, collection, new("quality-lead", place));
        _clock.Advance(TimeSpan.FromDays(2));
        using var currentOwner = await OwnerClientAsync(factory);
        var security = services.GetRequiredService<AccessSecurityStore>();
        var session = security.MintTeamMemberOccurrenceSession(scope.WorkspaceId, lead.InstanceId!, "team-changes");
        using var top = BearerClient(factory, session.Secret, "team-changes");
        var team = new TeamDefinition(1, [lead.InstanceId!, peer.InstanceId!],
            [new(TeamRelation.ReportsTo, peer.InstanceId!, lead.InstanceId!)], [], WeeklyBudgetUsd: 90);
        var initial = await Publish(currentOwner, team, null);
        var shortlist = await Shortlist("documentation-editor");
        var selection = new HiringSelection(shortlist.Id, "balanced");
        var draft = team with { NamingStrategy = System.Text.Json.JsonSerializer.SerializeToElement("V1") };
        await Refused(top.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(draft, initial)), "team-right-required");
        await Refused(top.PostAsJsonAsync(route + "/hiring/hire", selection), "team-right-required");
        var invalid = team with { Rights = [new(TeamAuthority.Hire, TeamDecisionRight.Alone, peer.Handle!, scope)] };
        using (var response = await currentOwner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(invalid, initial)))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Contains((await response.Content.ReadFromJsonAsync<TeamEditorPublication>())!.Issues, issue => issue.Code == "team-top-required");
        }

        var grants = new TeamDecisionRight[]
        {
            new(TeamAuthority.Hire, TeamDecisionRight.Alone, lead.Handle!, scope),
            new(TeamAuthority.Edit, TeamDecisionRight.Alone, lead.Handle!, scope),
        };
        team = team with { Rights = grants };
        var granted = await Publish(currentOwner, team, initial);
        await Refused(top.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(team with { WeeklyBudgetUsd = 100 }, granted)), "team-edit-limits");
        await Refused(top.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(team with { Rights = [grants[1]] }, granted)), "team-edit-limits");
        await Refused(top.PostAsJsonAsync(route + "/hiring/hire", selection with { Rights = [TeamAuthority.Edit] }), "hiring-right-denied");
        await Refused(top.PostAsJsonAsync(route + "/hiring/hire", selection with { Rights = ["team-member.report.publish"] }), "hiring-right-denied");

        var changed = team with { NamingStrategy = draft.NamingStrategy };
        await Publish(top, changed, granted);
        await Publish(top, changed, granted);
        var records = services.GetRequiredService<StudioDecisionStore>();
        var topEdit = Assert.Single(records.TeamDecisions(), record =>
            record.Timeline[0].TeamChange!.Action == "edit" && StudioDecisionEndpoints.IsTopChange(record));
        Assert.Equal(0, topEdit.Timeline[0].TeamChange!.WeeklyCostChangeUsd);
        Assert.NotEqual(topEdit.Timeline[0].TeamChange!.Before?.GetRawText(), topEdit.Timeline[0].TeamChange!.After?.GetRawText());
        Assert.True(Assert.Single(await Entries(), row => row.Id == topEdit.Id).Pinned);
        await ReadOk(currentOwner.PostAsync($"/api/decision-records/{topEdit.Id}/seen", null));
        Assert.False(Assert.Single(await Entries(), row => row.Id == topEdit.Id).Pinned);
        await Undo(topEdit);
        var restoredTeam = await Load();
        Assert.Null(restoredTeam.Definition.NamingStrategy);
        Assert.Equal(grants, restoredTeam.Definition.Rights);

        var hire = await Read<HiringResult>(top.PostAsJsonAsync(route + "/hiring/hire", selection));
        Assert.Equal(hire.Member.Id, (await Read<HiringResult>(top.PostAsJsonAsync(route + "/hiring/hire", selection))).Member.Id);
        Assert.DoesNotContain(hire.Team.Definition.Rights, right => right.Holder == hire.Member.Handle);
        var hireRecord = Assert.Single(records.TeamDecisions(), record => record.Timeline[0].TeamChange?.Action == "hire");
        Assert.Equal(shortlist.Candidates[1].WeeklyUsd, hireRecord.Timeline[0].TeamChange!.WeeklyCostChangeUsd);
        Assert.True(Assert.Single(await Entries(), row => row.Id == hireRecord.Id).Pinned);
        await Undo(hireRecord);
        var activations = services.GetRequiredService<TeamMemberActivationStore>();
        Assert.Equal(TeamMemberStates.Retired, activations.FindInstance(scope.WorkspaceId, hire.Member.Id)!.State);

        WriteGitNotes(project, peer, [new("N-1", "observation", "owner", DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime),
            null, [peer.Scope.Areas[0]], "Keep this note when restoring the member.")]);
        var notesPath = $"{collection}/{peer.InstanceId}/notes";
        var originalNotes = await currentOwner.GetFromJsonAsync<TeamMemberNoteView[]>(notesPath);
        Assert.Single(originalNotes!);
        await ReadOk(top.PostAsJsonAsync($"{route}/members/{peer.InstanceId}/retire", new TeamMemberChangeRequest("Coverage has changed.")));
        var retirement = Assert.Single(records.TeamDecisions(), record => record.Timeline[0].TeamChange?.Action == "retire");
        Assert.True(StudioDecisionEndpoints.IsTopChange(retirement));
        Assert.Equal("Coverage has changed.", retirement.Reasons);
        await Undo(retirement);
        var restored = activations.FindInstance(scope.WorkspaceId, peer.InstanceId!)!;
        Assert.NotEqual(TeamMemberStates.Retired, restored.State);
        Assert.Equal(originalNotes!.Select(row => row.Note.Text),
            (await currentOwner.GetFromJsonAsync<TeamMemberNoteView[]>(notesPath))!.Select(row => row.Note.Text));

        var active = await Load();
        var lowered = active.Definition with { WeeklyBudgetUsd = 0 };
        await Publish(currentOwner, lowered, active.Version);
        var next = await Shortlist("documentation-editor");
        using var pendingResponse = await top.PostAsJsonAsync(route + "/hiring/hire", new HiringSelection(next.Id, "balanced"));
        Assert.Equal(HttpStatusCode.Accepted, pendingResponse.StatusCode);
        var pending = (await pendingResponse.Content.ReadFromJsonAsync<HiringPendingApproval>())!;
        Assert.DoesNotContain(activations.Instances(scope.WorkspaceId), member => member.Hiring?.ShortlistId == next.Id);
        var approval = Assert.Single(await Entries(), row => row.Id == pending.DecisionId);
        Assert.True(approval.Pinned);
        Assert.Equal(next.Candidates[1].WeeklyUsd, approval.Approval!.EstimatedWeeklyUsd);
        await ReadOk(currentOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var approvePath = $"/api/decision-records/{pending.DecisionId}/approve-team-hire";
        using (var tooLong = await currentOwner.PostAsJsonAsync(approvePath, new { reason = new string('x', 4001) }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
            Assert.Equal("reason-too-long", (await Body(tooLong)).GetProperty("error").GetString());
        }
        Assert.DoesNotContain(activations.Instances(scope.WorkspaceId), member => member.Hiring?.ShortlistId == next.Id);
        await ReadOk(currentOwner.PostAsJsonAsync(approvePath, new { reason = "Start with the open documents." }));
        await ReadOk(currentOwner.PostAsync(approvePath, null));
        Assert.Contains(records.Read(pending.DecisionId)!.Timeline, entry => entry.Reasons?.EndsWith("Start with the open documents.", StringComparison.Ordinal) == true);
        Assert.Single(activations.Instances(scope.WorkspaceId), member => member.Hiring?.ShortlistId == next.Id);
        Assert.DoesNotContain(await Entries(), row => row.Id == pending.DecisionId);

        active = await Load();
        var rightsVersion = await Publish(currentOwner, active.Definition with { Rights = [] }, active.Version);
        await Refused(top.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(active.Definition, active.Version)), "team-right-required");
        // AGT-4976: a team edit writes exactly one record, also once the fact producer reads the new team version.
        factory.Services.GetRequiredService<StudioVersionCapture>().KeepDataSnapshot();
        records.DrainChanges();
        var teamEdit = Assert.Single(records.ChangeHistory(StudioVersionKinds.Team, StudioVersionIdentity.TeamId(scope)),
            entry => entry.Change?.AfterVersion == rightsVersion);
        Assert.Equal(StudioChanges.TeamChangeKind, teamEdit.Kind);
        Assert.Equal(StudioChangeActorKinds.Owner, teamEdit.ActorKind);
        Assert.Contains("rights", teamEdit.Change!.Diff.Fields);
        var all = records.TeamDecisions();
        var now = _clock.GetUtcNow().UtcDateTime;
        var workspaceStories = records.TeamChangeStories(scope.WorkspaceId, now.AddDays(-3), now.AddDays(1));
        Assert.Equal(all.Select(record => record.Id).Order(), workspaceStories.Select(story => story.Id).Order());
        var edition = InstallationEdition.LatestDue(now.AddDays(1), false);
        var article = (InstallationIssue.Compose(edition, [], [], true, [], null) with { TeamChanges = workspaceStories })
            .Render(1, now, "chief-of-staff", null);
        Assert.StartsWith("## Changes and effects", article.Body.Split("\n\n")[1], StringComparison.Ordinal);
        Assert.Equal(all.Select(record => record.Id).Order(),
            article.Sources!.Where(source => source.Kind == "decision").Select(source => source.Ref).Order());
        var feed = await currentOwner.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/runner/orchestrator-feed");
        Assert.Contains(feed.GetProperty("teamEntries").EnumerateArray(),
            entry => entry.GetProperty("decisionId").GetString() == topEdit.Id);

        Task<TeamEditorState> Load() => Read<TeamEditorState>(currentOwner.PostAsync(route + "/load", null));
        async Task<string?> Publish(HttpClient caller, TeamDefinition definition, string? version) =>
            (await Read<TeamEditorPublication>(caller.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(definition, version)))).Version;

        async Task<HiringShortlist> Shortlist(string role)
        {
            var brief = await Read<HiringBrief>(currentOwner.PostAsync(route + "/hiring/brief", null));
            return await Read<HiringShortlist>(currentOwner.PostAsJsonAsync(route + "/hiring/shortlist", brief.Suggested! with
            {
                RoleId = role, ReportsTo = lead.InstanceId!, WeeklyBudgetUsd = 2,
            }));
        }

        async Task<TeamDecisionEntry[]> Entries() =>
            (await currentOwner.GetFromJsonAsync<TeamDecisionEntry[]>("/api/decision-records/team-changes"))!;

        async Task Undo(StudioDecisionRecord record)
        {
            var request = new DecisionOverrideRequest(record.Timeline.Count, "undo", "Reverse this test change.");
            var path = $"/api/decision-records/{record.Id}/override";
            Assert.Equal("overridden", (await Read<StudioDecisionRecord>(currentOwner.PostAsJsonAsync(path, request))).Status);
            Assert.Equal(2, (await Read<StudioDecisionRecord>(currentOwner.PostAsJsonAsync(path, request))).Timeline.Count);
        }

        static async Task<T> Read<T>(Task<HttpResponseMessage> request)
        {
            using var response = await request;
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }

        static async Task Refused(Task<HttpResponseMessage> request, string code)
        {
            using var response = await request;
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(code, (await Body(response)).GetProperty("error").GetString());
        }
    }
}
