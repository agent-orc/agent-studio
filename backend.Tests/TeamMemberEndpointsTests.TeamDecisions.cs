using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Owner_override_of_a_team_decision_writes_one_lesson_per_member_involved_across_retries()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var first = await CreateNoteTeamMember(owner, collection, new("quality-lead", place));
        var giver = await CreateNoteTeamMember(owner, collection, new("documentation-editor", place));
        var decider = await CreateNoteTeamMember(owner, collection, new("cost-controller", place));
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var at = _clock.GetUtcNow().UtcDateTime;
        var id = store.Create("team-decision-override", project.Id, "Publish the weekly report?",
            [new("publish", "Publish"), new("hold", "Hold")], new(),
            new("requested", at, StudioDecisionStatuses.Open, null, "A team member asks to publish.", []))!;
        var request = new TeamDecisionRequest(id, new(project.WorkspaceId, project.Id), first.InstanceId!,
            "team-member.report.publish", "report-1", "rev-1", ["publish", "hold"], null, Shadow: false);
        var plan = new StudioTeamDecisionPlan(first.InstanceId!, TeamDecisionRight.WithSecondOpinion, giver.InstanceId,
            decider.InstanceId, null, [TeamDecisionRight.Owner], request.Outcomes);
        var runner = new AnsweringRunner(new()
        {
            [first.InstanceId!] = "publish",
            [giver.InstanceId!] = "hold",
            [decider.InstanceId!] = "publish",
        });

        var result = await factory.Services.GetRequiredService<TeamDecisionCoordinator>().DecideAsync(request,
            () => (plan, "team-v1"), runner, () => "rev-1", null, CancellationToken.None);
        Assert.Equal(("publish", decider.InstanceId), (result.Outcome, result.DecidedBy));
        var decided = store.Read(id)!;
        Assert.Equal(StudioDecisionStatuses.Decided, decided.Status);

        var path = $"/api/decision-records/{id}/override";
        var overrideRequest = new DecisionOverrideRequest(decided.Timeline.Count, "hold", "Hold reports until the budget review.");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var saved = await owner.PostAsJsonAsync(path, overrideRequest);
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        }

        Assert.Equal(StudioDecisionStatuses.Overridden, store.Read(id)!.Status);
        foreach (var member in new[] { first, giver, decider })
        {
            var lessons = await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{collection}/{member.InstanceId}/decision-lessons");
            var lesson = Assert.Single(lessons!).Note;
            Assert.Equal((id, overrideRequest.Reason), (lesson.Source, lesson.Text));
        }
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected sealed class AnsweringRunner(Dictionary<string, string> answers) : ITeamVerdictRunner
    {
        public TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct)
        {
            var verdict = Task.FromResult(new TeamMemberVerdict(input.MemberId, answers[input.MemberId],
                $"{input.Role} reasoning.", "not-sensitive"));
            return new(Task.FromResult("not-sensitive"), verdict);
        }
    }
}
