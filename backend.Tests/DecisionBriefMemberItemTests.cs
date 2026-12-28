using AgentStudio.MorningRound;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5548: which request of a team member is listed, and in which morning round it stands.</summary>
public sealed class DecisionBriefMemberItemTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
    private static readonly ProjectRecord Harbor = new() { Id = "PROJ-1", DisplayName = "Harbor", WorkspaceId = "ws-1" };

    [Theory]
    [InlineData(TeamMemberStates.Active, false, true)]
    [InlineData(TeamMemberStates.Paused, false, true)]
    [InlineData(TeamMemberStates.Retired, false, false)]
    [InlineData(TeamMemberStates.Active, true, false)]
    public void A_request_is_listed_while_it_can_be_answered(string state, bool archived, bool listed)
        => Assert.Equal(listed, DecisionBriefList.MemberItem("ws-1", Request("Harbor"), Member(state, "Jordan"), Harbor with { Archived = archived }) is not null);

    [Fact]
    public void A_request_names_its_member_and_project_and_falls_back_to_the_stored_ids()
    {
        var known = DecisionBriefList.MemberItem("ws-1", Request("Harbor"), Member(TeamMemberStates.Active, "Jordan"), Harbor)!;
        Assert.Equal(("PROJ-1", "Harbor", "Jordan", "TMI-4"), (known.Project, known.ProjectName, known.Member!.Name, known.Member.InstanceId));
        Assert.Equal((2, "A"), (known.Choices, known.Recommended));
        // The daily update reads these out; without them it would offer "Approve" and "Reject" (AGT-5594).
        Assert.Equal(["A", "B"], known.ChoiceLabels);
        Assert.Equal((Now.AddDays(1), "The question asks for an answer by then."), (known.DueAt, known.DueReason));

        var unknown = DecisionBriefList.MemberItem("ws-1", Request("Gone") with { Options = null, RecommendedOption = null }, null, null)!;
        Assert.Equal(("Gone", "Gone", "quality-lead", "quality-lead"), (unknown.Project, unknown.ProjectName, unknown.Member!.Name, unknown.Member.Role));
        Assert.Equal((0, null, null), (unknown.Choices, unknown.Recommended, unknown.Options));
    }

    [Theory]
    [InlineData("questions", "PROJ-1", null, true)]
    [InlineData("questions", "PROJ-2", null, false)]
    [InlineData("questions", null, null, true)]
    [InlineData("questions", "", null, true)]
    [InlineData("questions", null, "ws-1", true)]
    [InlineData("questions", null, "ws-2", false)]
    [InlineData("questions", "PROJ-1", "ws-1", true)]
    [InlineData("accept", "PROJ-1", null, false)]
    public void A_round_has_the_questions_of_its_project_and_workspace(string group, string? project, string? asksIn, bool expected)
        => Assert.Equal(expected, RoundTeamSource.IsRoundQuestion(Item("card", asksIn) with { Group = group, Project = project }, "PROJ-1", "ws-1"));

    [Fact]
    public void The_label_of_a_question_is_its_card_its_record_or_the_member_that_asks()
    {
        Assert.Equal("ASK-1", RoundTeamSource.Label(Item("card") with { CardKey = "ASK-1" }));
        Assert.Equal("key", RoundTeamSource.Label(Item("record")));
        Assert.Equal("Jordan", RoundTeamSource.Label(Item(DecisionBriefList.MemberRequest, "ws-1")));
        Assert.Equal("Question", RoundTeamSource.Label(Item("dossier")));
    }

    private static DecisionBriefItem Item(string kind, string? asksIn = null) => new("id", kind, "key", DecisionBriefGroups.Questions, "Title", "Text", Now)
        { Member = asksIn is null ? null : new(asksIn, "TMI-4", "quality-lead", "Jordan", "Quality lead") };

    private static TeamMemberItemV1 Request(string project) => new("pit_1", "quality-lead", "quality-lead", TeamMemberItemKinds.DecisionRequest,
        "Which test first?", "Without an answer nothing changes.", project, [], 3, 3, 0.5, 0, 30, "print", "open", Now, Now, [],
        Now.AddDays(1), Options: ["A", "B"], RecommendedOption: "A") { InstanceId = "TMI-4" };

    private static TeamMemberActivationV1 Member(string state, string name)
    {
        var descriptor = new TeamMemberCatalogue().Find("quality-lead")!.Descriptor;
        return new("quality-lead", TeamMemberSources.Catalogue, state, 1, descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor,
            new(null, null, null), descriptor.Attributes, descriptor.Budget, new(["PROJ-1"], descriptor.Scope.Areas), descriptor.Operations, Now, "owner", Now, null, null, [])
            { InstanceId = "TMI-4", RoleId = "quality-lead", Name = name };
    }
}
