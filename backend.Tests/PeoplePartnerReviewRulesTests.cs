using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4984: the People partner proposal rules and the retirement handover plan, on fixture profiles and teams.</summary>
// clock-independent: every rule receives the fixed fixture time.
public sealed class PeoplePartnerReviewRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TeamScope Scope = new("main", "alpha");
    private static readonly StudioDecisionSource[] Sources =
    [
        new("dossier", "dossier:alpha", "r1", 9_000), new("decision", "DEC-1", "r2", 7_000),
        new("watcher-case", "case:7", "r3", 6_000), new("note", "note:alpha:N-1", "r4", 5_000),
    ];

    [Fact]
    public void Sessions_costing_more_than_half_above_the_team_average_get_a_trim_proposal_naming_the_largest_sources()
    {
        var expensive = Profile(averageUsd: 4.0);
        var average = PeoplePartnerReviews.TeamAverage([expensive, Profile(averageUsd: 1.0), Profile(averageUsd: 1.0)]);
        Assert.Equal(2.0, average);
        var proposal = Assert.Single(Propose(Member(), expensive, average));
        Assert.Equal(("trim-sources", "owner"), (proposal.Kind, proposal.AddressedTo));
        Assert.Equal(["dossier", "watcher-case"], proposal.ExcludedSources);
        Assert.Equal(["dossier:alpha", "DEC-1", "case:7"], proposal.LargestSources!.Select(source => source.Ref));
        Assert.Contains("USD 4.00", proposal.Summary);
        Assert.Contains("dossier:alpha (9,000 tokens)", proposal.Summary);

        // Exactly half above the average, a team of one, or kinds already trimmed propose nothing.
        Assert.Empty(Propose(Member(), Profile(averageUsd: 3.0), average));
        Assert.Null(PeoplePartnerReviews.TeamAverage([expensive]));
        var trimmed = Member() with { Settings = new(null, null, new() { ExcludedSources = ["dossier", "watcher-case"] }) };
        Assert.Empty(Propose(trimmed, expensive, average));
    }

    [Fact]
    public void Overridden_decisions_cadence_and_idle_cost_propose_a_model_fewer_sessions_or_retirement_at_most_three()
    {
        var overridden = Profile(averageUsd: 4.0) with { Decisions = new(6, 2, 4, 33.3) };
        var categories = AgentStudio.Cli.TeamMemberModelCategory.Categories;
        decimal? Price(string category) => (categories.ToList().IndexOf(category) + 1) * 10m;
        var member = Member() with { Settings = new(new(ModelCategory: categories[0]), null, null) };
        var proposals = PeoplePartnerReviews.Propose(Scope, member, overridden with
        {
            Costs = overridden.Costs with { ThisWeekTokens = 200_000, WeeklyBudgetTokens = 100_000 },
        }, 2.0, "prs_top", "2026-12", Now, Price);
        Assert.Equal(["trim-sources", "model", "cadence"], proposals.Select(proposal => proposal.Kind));
        Assert.All(proposals, proposal => Assert.Equal("prs_top", proposal.AddressedTo));
        Assert.Equal(categories[1], proposals[1].ModelCategory);
        Assert.Equal(Math.Max(1, member.Allowance.SessionsPerWeek / 2), proposals[2].SessionsPerWeek);

        // A hired member keeps its pinned model; four quiet weeks at a cost propose retirement instead of fewer sessions.
        var hired = member with { Hiring = new("list", "balanced", "Focus", "Limits", "gpt", "medium", 7, 10, "owner", "A1", null, Now) };
        var idle = Profile(averageUsd: 1.0) with
        {
            Decisions = new(0, 0, 0, null),
            Weeks = [.. Profile(1.0).Weeks.Select(week => week with { Notes = 0 })],
            Costs = Profile(1.0).Costs with { ThisWeekTokens = 200_000, WeeklyBudgetTokens = 100_000 },
        };
        Assert.Equal(["retire"], PeoplePartnerReviews.Propose(Scope, hired, idle, 2.0, "owner", "2026-12", Now, _ => 10)
            .Select(proposal => proposal.Kind));
    }

    [Fact]
    public void A_team_top_holding_team_edit_receives_proposals_about_the_others_and_the_owner_those_about_itself()
    {
        var top = Member("prs_top", "@top");
        var other = Member("prs_other", "@other");
        var members = new Dictionary<string, TeamMemberActivationV1> { [top.InstanceId!] = top, [other.InstanceId!] = other };
        var team = new TeamDefinition(1, [top.InstanceId!, other.InstanceId!], [new(TeamRelation.ReportsTo, other.InstanceId!, top.InstanceId!)],
            [new(TeamAuthority.Edit, TeamDecisionRight.Alone, "@top", Scope)]);
        Assert.Equal("prs_top", PeoplePartnerReviews.AddressedTo(team, members, other.InstanceId!));
        Assert.Equal("owner", PeoplePartnerReviews.AddressedTo(team, members, top.InstanceId!));
        Assert.Equal("owner", PeoplePartnerReviews.AddressedTo(team with { Rights = [] }, members, other.InstanceId!));
    }

    [Fact]
    public void The_handover_plan_reassigns_or_leaves_relations_and_keeps_a_relation_another_team_still_needs()
    {
        var leaving = Member("prs_leaving", "@leaving");
        var successor = Member("prs_successor", "@successor");
        var subject = Member("prs_subject", "@subject");
        var members = new[] { leaving, successor, subject }.ToDictionary(member => member.InstanceId!, StringComparer.Ordinal);
        var workspace = new TeamScope("main");
        var team = new TeamDefinition(1, ["prs_leaving", "prs_successor", "prs_subject"],
        [
            new(TeamRelation.ReportsTo, "prs_subject", "prs_leaving"),
            new(TeamRelation.DecidesDisputesOf, "prs_leaving", "prs_subject"),
            new(TeamRelation.ReportsTo, "prs_leaving", "prs_successor"),
        ], [new("team-member.report.publish", TeamDecisionRight.Alone, "@leaving", workspace)]);
        var project = new TeamDefinition(1, ["prs_subject"], [new(TeamRelation.EscalatesTo, "prs_subject", "prs_leaving", "workspace")], []);
        var snapshot = new StudioDataSnapshot("sha", new Dictionary<string, string>
        {
            [workspace.Path] = JsonSerializer.Serialize(team, TeamDefinition.Json),
            [Scope.Path] = JsonSerializer.Serialize(project, TeamDefinition.Json),
        });
        var choice = new TeamMemberRelationChoice(StudioVersionIdentity.TeamId(workspace), TeamRelation.ReportsTo, "prs_subject", null);
        var plan = ChangeImpactTeams.Handover(snapshot, leaving, "main", new("prs_successor", [choice]), members);

        var left = plan[workspace];
        Assert.Equal(["prs_successor", "prs_subject"], left.Members);
        Assert.Equal([new TeamRelation(TeamRelation.DecidesDisputesOf, "prs_successor", "prs_subject")], left.Relations);
        Assert.Equal("@successor", Assert.Single(left.Rights).Holder);
        // The project team does not list the member: without a chosen holder its escalation goes to the successor.
        Assert.Equal("prs_successor", Assert.Single(plan[Scope].Relations).To);

        var unchosen = ChangeImpactTeams.Handover(snapshot, leaving, "main", new(), members);
        Assert.Empty(unchosen[workspace].Relations);
        Assert.Empty(unchosen[workspace].Rights);
        Assert.False(unchosen.ContainsKey(Scope), "A relation in a team that does not list the member stays for the fixed-limit check.");
    }

    private static IReadOnlyList<StudioMemberProposal> Propose(TeamMemberActivationV1 member, TeamMemberProfile profile, double? average) =>
        PeoplePartnerReviews.Propose(Scope, member, profile, average, "owner", "2026-12", Now, _ => 10);

    private static TeamMemberProfile Profile(double averageUsd) => new(Now.AddDays(-60), 12, 10, 3, 1, new(2, 2, 0, 100),
        [.. Enumerable.Range(0, 4).Select(week => new ProfileWeek(Now.AddDays(7 * (week - 3)), 1, 100, averageUsd * 3, 0))],
        [], new(Now.AddDays(-1), Sources, null), new(averageUsd, averageUsd, averageUsd * 3, 0, 1_000, 100_000), []);

    private static TeamMemberActivationV1 Member(string id = "prs_member", string handle = "@member")
    {
        var descriptor = new TeamMemberCatalogue().Find("quality-lead")!.Descriptor;
        var since = Now.AddDays(-60);
        return new(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1, descriptor.Revision,
            TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null), descriptor.Attributes,
            descriptor.Budget, descriptor.Scope, descriptor.Operations, since, "owner", since, null, null, [])
        {
            InstanceId = id, RoleId = descriptor.Id, Name = handle[1..], Handle = handle,
        };
    }
}
