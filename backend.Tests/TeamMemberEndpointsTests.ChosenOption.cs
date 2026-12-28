using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests
{
    private const string BriefList = "/api/operator/attention/brief";

    [Fact]
    public async Task A_member_question_waits_once_in_the_list_until_the_owner_chooses_an_option_the_member_then_reads()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var services = factory.Services;
        var teamMembers = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var member = await CreateNoteTeamMember(owner, teamMembers + "/instances",
            new("release-manager", new(TeamMemberPlaces.Project, project.Id)));
        var now = _clock.GetUtcNow().UtcDateTime;
        var receipt = new TeamMemberOccurrenceReceipt("question-run", project.WorkspaceId, member.TeamMemberId,
            member.RoleId!, member.DescriptorRevision, now, now, TeamMemberOccurrenceStates.Admitted, null, [], null);
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        // A stored recommendation also opens a decision record; the question still waits only once.
        var grounds = occurrences.BuildGrounds(receipt, member, now) with { DecisionReadSources = [] };
        var items = services.GetRequiredService<TeamMemberItemStore>();
        var request = new TeamMemberItemDraftV1(TeamMemberItemKinds.DecisionRequest, "When does version 2.5 go **live**?",
            "The version is ready. Without an answer nothing changes.", project.DisplayName, [], 3, 3, 0.8, "version-25",
            now.AddDays(1), Options: ["Today", "After the weekend"], RecommendedOption: "After the weekend")
        { OptionNotes = ["People get it at once.", "Support is back on Monday."] };
        var item = items.Upsert(project.WorkspaceId, member.TeamMemberId, member.RoleId!, "question-run", request, 0, now, grounds);
        items.Upsert(project.WorkspaceId, member.TeamMemberId, member.RoleId!, "question-run",
            request with { Kind = TeamMemberItemKinds.Finding, FingerprintKey = "finding" }, 0, now);
        Assert.Equal(StudioDecisionStatuses.Open, services.GetRequiredService<StudioDecisionStore>().Read(item.DecisionId!)!.Status);

        var waiting = Assert.Single((await ReadOk(owner.GetAsync(BriefList))).GetProperty("items").EnumerateArray());
        string? Text(string field) => waiting.GetProperty(field).GetString();
        Assert.Equal(("team-member-item", item.Id, "questions", project.Id), (Text("subjectKind"), Text("subjectKey"), Text("group"), Text("project")));
        Assert.Equal(("When does version 2.5 go live?", "After the weekend"), (Text("title"), Text("recommended")));
        Assert.Equal(["Today", "After the weekend"], waiting.GetProperty("options").EnumerateArray().Select(option => option.GetString()));
        var asks = waiting.GetProperty("member");
        Assert.Equal((project.WorkspaceId, member.InstanceId, "release-manager", member.Name, member.Descriptor.Title),
            (asks.GetProperty("workspaceId").GetString(), asks.GetProperty("instanceId").GetString(), asks.GetProperty("roleId").GetString(),
                asks.GetProperty("name").GetString(), asks.GetProperty("role").GetString()));

        // Somebody who cannot answer does not see the question.
        var security = services.GetRequiredService<AccessSecurityStore>();
        var ownerId = security.ListUsers().Single(user => user.Username == "first.owner").Id;
        var invite = security.InviteUser(new InviteUserRequest("project.viewer", "Project Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]), ownerId);
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
        using (var viewerClient = factory.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false }))
        {
            viewerClient.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
            Assert.Empty((await ReadOk(viewerClient.GetAsync(BriefList))).GetProperty("items").EnumerateArray());
        }

        var address = $"{teamMembers}/items/{item.Id}";
        var notes = (await ReadOk(owner.GetAsync(address))).GetProperty("optionNotes");
        Assert.Equal(request.OptionNotes, notes.Deserialize<string[]>()!);
        using (var unknown = await owner.PostAsJsonAsync(address + "/decision", new { chosenOption = "Next year" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
            Assert.Equal("invalid-team-member-item-decision", (await Body(unknown)).GetProperty("error").GetString());
        }
        Assert.Single((await ReadOk(owner.GetAsync(BriefList))).GetProperty("items").EnumerateArray());

        var decided = await ReadOk(owner.PostAsJsonAsync(address + "/decision", new { chosenOption = "Today" }));
        Assert.Equal("Today", decided.GetProperty("decisionOutcome").GetProperty("chosenOption").GetString());
        Assert.Empty((await ReadOk(owner.GetAsync(BriefList))).GetProperty("items").EnumerateArray());
        using (var again = await owner.PostAsJsonAsync(address + "/decision", new { chosenOption = "After the weekend" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Equal("team-member-item-already-decided", (await Body(again)).GetProperty("error").GetString());
        }

        var next = occurrences.BuildGrounds(receipt with { Key = "next-run" }, member, now.AddHours(1));
        var known = Assert.Single(next.Decisions!, decision => decision.Id == item.Id);
        Assert.Equal(("accepted", "Today"), (known.State, known.ChosenOption));
        var prompt = TeamMemberOccurrenceService.PrepareSession(member, next, "", "")!.Prompt;
        Assert.Contains("\"chosenOption\":\"Today\"", prompt);
    }
}
