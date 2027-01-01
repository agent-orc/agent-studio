using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5768: the pure session-kind role skill policy, independent of card-run selection.</summary>
public sealed class TeamMemberSkillPolicyTests
{
    private static TeamMemberSkillEntry Entry(string id, int tokenCount, string[]? sessions = null, string[]? roles = null) =>
        new(id, roles ?? ["quality-lead"], sessions ?? ["investigation"], "1.0.0", "digest-" + id, tokenCount);

    [Fact]
    public void A_required_skill_is_included_for_a_matching_session_kind_and_excluded_for_another()
    {
        var declarations = new[] { new TeamMemberSkillDeclaration("studio/warden-skill", Required: true) };
        var catalogue = new[] { Entry("studio/warden-skill", 100, ["investigation"]) };

        var included = Assert.Single(TeamMemberSkillPolicy.Select(declarations, "quality-lead", catalogue, "investigation"));
        Assert.Equal((RunSkillSelection.Included, true), (included.Reason, included.Required));

        var excluded = Assert.Single(TeamMemberSkillPolicy.Select(declarations, "quality-lead", catalogue, "report"));
        Assert.Equal((RunSkillSelection.ExcludedSession, true), (excluded.Reason, excluded.Required));
    }

    [Fact]
    public void An_optional_skill_over_budget_is_omitted_and_never_crowds_out_a_required_one()
    {
        var declarations = new[]
        {
            new TeamMemberSkillDeclaration("studio/optional-big", Required: false),
            new TeamMemberSkillDeclaration("studio/required-small", Required: true),
        };
        var catalogue = new[]
        {
            Entry("studio/optional-big", TeamMemberSkillPolicy.Budget - 10),
            Entry("studio/required-small", 50),
        };

        var candidates = TeamMemberSkillPolicy.Select(declarations, "quality-lead", catalogue, "investigation");
        var required = Assert.Single(candidates, c => c.SkillId == "studio/required-small");
        Assert.Equal(RunSkillSelection.Included, required.Reason);
        var optional = Assert.Single(candidates, c => c.SkillId == "studio/optional-big");
        Assert.Equal(RunSkillSelection.OmittedBudget, optional.Reason);
    }

    [Fact]
    public void A_declared_skill_whose_package_does_not_list_the_role_is_not_in_role()
    {
        var declarations = new[] { new TeamMemberSkillDeclaration("studio/other-role", Required: false) };
        var catalogue = new[] { Entry("studio/other-role", 10, roles: ["developer"]) };

        var candidate = Assert.Single(TeamMemberSkillPolicy.Select(declarations, "quality-lead", catalogue, "investigation"));
        Assert.Equal(RunSkillSelection.NotInRole, candidate.Reason);
    }

    [Fact]
    public void A_declared_skill_outside_the_catalogue_or_without_text_is_source_missing()
    {
        var declarations = new[]
        {
            new TeamMemberSkillDeclaration("studio/missing-package", Required: true),
            new TeamMemberSkillDeclaration("studio/no-text", Required: true),
        };
        var catalogue = new[] { new TeamMemberSkillEntry("studio/no-text", ["quality-lead"], ["investigation"], "1.0.0", null, null) };

        var candidates = TeamMemberSkillPolicy.Select(declarations, "quality-lead", catalogue, "investigation");
        Assert.All(candidates, candidate => Assert.Equal(RunSkillSelection.SourceMissing, candidate.Reason));
        Assert.All(candidates, candidate => Assert.True(candidate.Required));
    }

    [Fact]
    public void No_declarations_select_nothing()
    {
        Assert.Empty(TeamMemberSkillPolicy.Select([], "quality-lead", [Entry("studio/x", 10)], "report"));
    }
}
