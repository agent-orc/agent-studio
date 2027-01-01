using System.Net;
using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Shared;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Owner_override_preserves_the_old_choice_and_writes_one_lesson_per_deciding_member()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var quality = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var editor = await CreateNoteTeamMember(owner, collection, new("documentation-editor", new(TeamMemberPlaces.Project, project.Id)));
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var at = _clock.GetUtcNow().UtcDateTime;
        var id = store.Create("override-test", project.Id, "Which checklist should the release use?",
            [new("current", "Current checklist"), new("new", "New checklist")], new(),
            new("decided", at, StudioDecisionStatuses.Decided, "current", "The current checklist was accepted.",
                [
                    new("team-member", quality.InstanceId!, "current", at),
                    new("team-member", TimelineActors.TeamMember(quality.InstanceId!, "run"), "current", at),
                    new("team-member", editor.InstanceId!, "new", at),
                    new("engine", "Review engine", "current", at),
                ]));
        var path = $"/api/decision-records/{id}";
        var request = new DecisionOverrideRequest(1, "new", "Use the checklist that covers keyboard navigation.");
        using var noChange = await owner.PostAsJsonAsync(path + "/override", request with { Choice = "current" });
        Assert.Equal(HttpStatusCode.Conflict, noChange.StatusCode);
        Assert.Empty(store.ReadLessons(quality.InstanceId!, _ => true));

        using var saved = await owner.PostAsJsonAsync(path + "/override", request);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var record = (await saved.Content.ReadFromJsonAsync<StudioDecisionRecord>())!;
        Assert.Equal("overridden", record.Status);
        Assert.Equal("new", record.Choice);
        Assert.Equal(["current", "new"], record.Timeline.Select(step => step.Choice));
        Assert.Equal(request.Reason, record.Timeline[^1].Reasons);

        using var replayed = await owner.PostAsJsonAsync(path + "/override", request);
        replayed.EnsureSuccessStatusCode();
        using var stale = await owner.PostAsJsonAsync(path + "/override", request with { Reason = "A stale reason." });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(2, store.Read(id!)!.Timeline.Count);

        foreach (var member in new[] { quality, editor })
        {
            var lessons = await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{collection}/{member.InstanceId}/decision-lessons");
            var lesson = Assert.Single(lessons!).Note;
            Assert.Equal("lesson", lesson.Kind);
            Assert.Equal(id, lesson.Source);
            Assert.Equal(request.Reason, lesson.Text);
            var records = await owner.GetFromJsonAsync<StudioDecisionRecord[]>($"/api/decision-records?place=team-member&key={member.InstanceId}");
            Assert.Equal(id, Assert.Single(records!).Id);
        }

        Assert.Empty(store.ReadLessons("Review engine", _ => true));
        var notes = factory.Services.GetRequiredService<TeamMemberNotesService>();
        Assert.Equal(request.Reason, Assert.Single(notes.DecisionLessons(quality, [project])).Note.Text);
        Assert.Empty(notes.DecisionLessons(quality, []));
    }
}
