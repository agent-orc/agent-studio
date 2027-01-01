using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TeamDefinitionValidatorTests
{
    private static readonly TeamScope Scope = new("ws-default", "PROJ-001");
    private static readonly TeamDefinition Team = new(1, ["cost", "lead", "reviewer"], [], []);

    [Fact]
    public void Owner_templates_and_team_data_reject_required_skill_declarations()
    {
        const string skills = """[{"kind":"role-knowledge","id":"studio/example","version":"^1.0.0","required":true}]""";
        var template = ShippedTeamTemplates.Find(new("shipped-software-product", 1))!;
        var json = JsonSerializer.SerializeToNode(template, TeamDefinition.Json)!;
        json["shape"]!["members"]![0]!["settings"]!["skills"] = System.Text.Json.Nodes.JsonNode.Parse(skills);
        var error = new TeamTemplateValidator().Error(TeamTemplate.PathFor(template.Reference), json.ToJsonString());
        Assert.Contains("skills", error);

        using var services = new ServiceCollection().BuildServiceProvider();
        var team = JsonSerializer.SerializeToNode(Team, TeamDefinition.Json)!;
        team["skills"] = System.Text.Json.Nodes.JsonNode.Parse(skills);
        Assert.Contains("skills", new TeamDefinitionValidator(services).Error(Scope.Path, team.ToJsonString()));
    }

    [Theory]
    [InlineData(TeamRelation.ReportsTo)]
    [InlineData(TeamRelation.EscalatesTo)]
    public void Cycles_name_every_member_on_the_cycle(string kind)
    {
        var team = Team with { Relations = [new(kind, "cost", "lead"), new(kind, "lead", "cost")] };
        var issue = Assert.Single(TeamDefinitionValidator.CheckStructure(Scope, team));
        Assert.Equal(("error", "hierarchy-cycle"), (issue.Severity, issue.Code));
        Assert.Contains(kind, issue.Message);
        Assert.Contains("cost -> lead -> cost", issue.Message);
    }

    [Fact]
    public void Cycle_check_includes_alternate_escalations()
    {
        var team = Team with
        {
            Relations =
            [
                new(TeamRelation.EscalatesTo, "cost", "lead"),
                new(TeamRelation.EscalatesTo, "cost", "reviewer"),
                new(TeamRelation.EscalatesTo, "reviewer", "cost"),
            ],
        };
        var issue = Assert.Single(TeamDefinitionValidator.CheckStructure(Scope, team));
        Assert.Equal(("error", "hierarchy-cycle"), (issue.Severity, issue.Code));
        Assert.Contains("cost -> reviewer -> cost", issue.Message);
    }

    [Fact]
    public void Multiple_reports_to_names_the_member_and_both_managers()
    {
        var team = Team with
        {
            Relations = [new(TeamRelation.ReportsTo, "cost", "lead"), new(TeamRelation.ReportsTo, "cost", "reviewer")],
        };
        var issue = Assert.Single(TeamDefinitionValidator.CheckStructure(Scope, team));
        Assert.Equal(("error", "multiple-reports-to"), (issue.Severity, issue.Code));
        Assert.Contains("'cost'", issue.Message);
        Assert.Contains("lead, reviewer", issue.Message);
    }

    [Theory]
    [InlineData("cost", "self-dispute")]
    [InlineData("reviewer", "second-opinion-dispute")]
    public void Dispute_conflicts_name_the_members(string decider, string code)
    {
        var team = Team with
        {
            Relations = [new(TeamRelation.SecondOpinionFor, "reviewer", "cost"), new(TeamRelation.DecidesDisputesOf, decider, "cost")],
        };
        var issue = Assert.Single(TeamDefinitionValidator.CheckStructure(Scope, team));
        Assert.Equal(("error", code), (issue.Severity, issue.Code));
        Assert.Contains($"'{decider}'", issue.Message);
        if (decider != "cost") Assert.Contains("'cost'", issue.Message);
    }

    [Theory]
    [InlineData(TeamDecisionRight.Alone)]
    [InlineData(TeamDecisionRight.WithSecondOpinion)]
    public void Manager_operation_requires_the_members_effective_role_limit(string right)
    {
        var team = WithRight(OperatorOperationIds.CardRequeue, right, "@lead");
        var members = Members(leadAutonomy: TeamMemberAutonomy.Propose);
        var issue = Assert.Single(TeamDefinitionValidator.CheckMembers(team, members, null).Issues);
        Assert.Equal(("error", "role-limit"), (issue.Severity, issue.Code));
        Assert.Contains("'@lead' (lead)", issue.Message);
        Assert.Contains(OperatorOperationIds.CardRequeue, issue.Message);
        Assert.Empty(TeamDefinitionValidator.CheckMembers(team, Members(), null).Issues);
    }

    [Theory]
    [InlineData("release-manager", TeamMemberAutonomy.Propose, true)]
    [InlineData("release-manager", TeamMemberAutonomy.Observe, false)]
    [InlineData("design-lead", TeamMemberAutonomy.Propose, false)]
    [InlineData("chief-of-staff", TeamMemberAutonomy.Propose, false)]
    public void Only_the_release_manager_may_hold_the_Beta_release(string role, string autonomy, bool allowed)
    {
        var team = WithRight("deploy.release-beta", TeamDecisionRight.Alone, "@lead");
        var issues = TeamDefinitionValidator.CheckMembers(team, Members(autonomy, role), null).Issues;
        if (allowed) Assert.Empty(issues);
        else Assert.Equal(("error", "role-limit"), (Assert.Single(issues).Severity, issues[0].Code));
    }

    [Theory]
    [InlineData("design-lead", TeamMemberAutonomy.Propose, true)]
    [InlineData("design-lead", TeamMemberAutonomy.Observe, false)]
    [InlineData("chief-of-staff", TeamMemberAutonomy.Propose, false)]
    public void Design_rights_require_both_the_role_operations_and_A1(string role, string autonomy, bool allowed)
    {
        var kinds = new[] { OperatorOperationIds.DesignRuleChange, OperatorOperationIds.DesignReviewUi };
        var team = Team with { Rights = kinds.Select(kind => new TeamDecisionRight(kind, TeamDecisionRight.Alone, "@lead", Scope)).ToArray() };
        var issues = TeamDefinitionValidator.CheckMembers(team, Members(autonomy, role), null).Issues;

        if (allowed)
            Assert.Empty(issues);
        else
            Assert.Collection(issues,
                issue => CheckRoleLimit(issue, OperatorOperationIds.DesignRuleChange),
                issue => CheckRoleLimit(issue, OperatorOperationIds.DesignReviewUi));

        static void CheckRoleLimit(TeamDefinitionIssue issue, string kind)
        {
            Assert.Equal(("error", "role-limit"), (issue.Severity, issue.Code));
            Assert.Contains(kind, issue.Message);
        }
    }

    [Theory]
    [InlineData("team-member.activate", TeamDecisionRight.Alone)]
    [InlineData("team-member.change-request", TeamDecisionRight.WithSecondOpinion)]
    [InlineData("uncatalogued", TeamDecisionRight.Alone)]
    public void Owner_only_operations_stay_with_the_owner(string kind, string right)
    {
        var team = WithRight(kind, right, "@lead");
        var issue = Assert.Single(TeamDefinitionValidator.CheckMembers(team, Members(), null).Issues);
        Assert.Equal(("error", "owner-only-operation"), (issue.Severity, issue.Code));
        Assert.Contains("'@lead'", issue.Message);
        Assert.Contains(kind, issue.Message);
        Assert.Empty(TeamDefinitionValidator.CheckMembers(WithRight(kind, TeamDecisionRight.OwnerOnly, "owner"), Members(), null).Issues);
    }

    [Theory]
    [InlineData(TeamAuthority.Hire)]
    [InlineData(TeamAuthority.Edit)]
    public void Team_grants_require_the_unique_top_and_alone_mode(string kind)
    {
        var relations = new TeamRelation[] { new(TeamRelation.ReportsTo, "cost", "lead"), new(TeamRelation.ReportsTo, "reviewer", "lead") };
        var allowed = WithRight(kind, TeamDecisionRight.Alone, "@lead") with { Relations = relations };
        Assert.Empty(TeamDefinitionValidator.CheckMembers(allowed, Members(), null).Issues);
        var refused = WithRight(kind, TeamDecisionRight.Alone, "@cost") with { Relations = relations };
        Assert.Equal("team-top-required", Assert.Single(TeamDefinitionValidator.CheckMembers(refused, Members(), null).Issues).Code);
        var invalidMode = WithRight(kind, TeamDecisionRight.UpwardOnly, "@lead") with { Relations = relations };
        Assert.Equal("team-top-required", Assert.Single(TeamDefinitionValidator.CheckMembers(invalidMode, Members(), null).Issues).Code);
    }

    [Fact]
    public void Missing_second_opinion_is_a_warning()
    {
        var team = WithRight(OperatorOperationIds.TeamMemberReportPublish, TeamDecisionRight.WithSecondOpinion, "@cost")
            with { Relations = [] };
        var issue = Assert.Single(TeamDefinitionValidator.CheckMembers(team, Members(), null).Issues);
        Assert.Equal(("warning", "missing-second-opinion"), (issue.Severity, issue.Code));
        Assert.Contains("'@cost' (cost)", issue.Message);
    }

    [Fact]
    public void Upward_only_can_refer_an_operation_outside_the_members_role_limit()
    {
        var team = WithRight(OperatorOperationIds.CardRequeue, TeamDecisionRight.UpwardOnly, "@cost");
        Assert.Empty(TeamDefinitionValidator.CheckMembers(team, Members(), null).Issues);
    }

    [Fact]
    public void Workspace_escalation_names_both_members_when_the_destination_is_missing()
    {
        var team = Team with { Relations = [new(TeamRelation.EscalatesTo, "cost", "lead", "workspace")] };
        Assert.Empty(TeamDefinitionValidator.CheckStructure(Scope, team));
        var issue = Assert.Single(TeamDefinitionValidator.CheckMembers(team, Members(), null).Issues);
        Assert.Equal(("error", "workspace-escalation-member"), (issue.Severity, issue.Code));
        Assert.Contains("'cost'", issue.Message);
        Assert.Contains("'lead'", issue.Message);
        Assert.Equal("relation-target-team", Assert.Single(TeamDefinitionValidator.CheckStructure(Scope.Workspace, team)).Code);
    }

    [Fact]
    public void A_team_file_without_member_settings_still_parses_and_a_member_chat_model_round_trips()
    {
        const string existing = """{"schemaVersion":1,"members":["cost"],"relations":[],"rights":[]}""";
        Assert.Null(TeamDefinition.Parse(existing).MemberSettings);
        Assert.DoesNotContain("memberSettings", JsonSerializer.Serialize(TeamDefinition.Parse(existing), TeamDefinition.Json));

        var team = WithChat("cost", new("claude", ModelIds.ClaudeSonnet55, "medium"));
        var parsed = TeamDefinition.Parse(JsonSerializer.Serialize(team, TeamDefinition.Json));
        Assert.Equal(new TeamMemberChatSetting("claude", ModelIds.ClaudeSonnet55, "medium"), parsed.MemberSettings!["cost"].Chat);
        Assert.Empty(TeamDefinitionValidator.CheckStructure(Scope, parsed));
    }

    [Fact]
    public void A_member_chat_model_needs_a_cli_and_a_model_and_no_unknown_fields()
    {
        var issue = Assert.Single(TeamDefinitionValidator.CheckStructure(Scope, WithChat("cost", new(" ", ModelIds.ClaudeSonnet55))));
        Assert.Equal(("error", "member-chat-model"), (issue.Severity, issue.Code));
        Assert.Contains("'cost' needs a CLI and a model", issue.Message);

        Assert.Throws<JsonException>(() => TeamDefinition.Parse(
            """{"schemaVersion":1,"members":["cost"],"relations":[],"rights":[],"memberSettings":{"cost":{"chat":{"model":"x"}}}}"""));
        Assert.Throws<JsonException>(() => TeamDefinition.Parse(
            """{"schemaVersion":1,"members":["cost"],"relations":[],"rights":[],"memberSettings":{"cost":{"chat":{"cli":"claude","model":"x","speed":1}}}}"""));
    }

    [Theory]
    [InlineData("claude", "claude-opus-5-5", "low", null)]
    [InlineData("claude", "claude-fable-5-2", null, null)]
    [InlineData("codex", "gpt-6-luna", "high", null)]
    [InlineData("agy", "gemini-4-neon-low", null, null)]
    [InlineData("claude", "claude-opus-4-8", "low", "does not include 'claude-opus-4-8' for the claude CLI")]
    [InlineData("codex", "gpt-6.2-sol", "xhigh", "does not include effort 'xhigh' for the codex CLI")]
    [InlineData("copilot", "gpt-6.2-sol", null, "does not include the copilot CLI")]
    public void A_member_chat_model_is_checked_against_the_chat_model_allow_list(
        string cli, string model, string? effort, string? refusal)
    {
        var issues = TeamDefinitionValidator.CheckChatModels(WithChat("cost", new(cli, model, effort)), null,
            ChatModelAllowList.Builtin);

        if (refusal is null)
        {
            Assert.Empty(issues);
            return;
        }
        var issue = Assert.Single(issues);
        Assert.Equal(("error", "member-chat-model"), (issue.Severity, issue.Code));
        Assert.Contains("'cost' is not allowed", issue.Message);
        Assert.Contains(refusal, issue.Message);
    }

    [Fact]
    public void A_commit_that_sets_a_refused_chat_model_is_rejected_but_an_unchanged_one_stays()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{ChatModelAllowList.SectionKey}:codex:Models:0"] = "gpt-*",
        }).Build();
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider();
        var validator = new TeamDefinitionValidator(services);
        var claude = Serialize(WithChat("cost", new("claude", ModelIds.ClaudeOpus55, "low")));

        var error = validator.CandidateError(new Dictionary<string, string>(),
            new Dictionary<string, string> { [Scope.Path] = claude });
        Assert.Equal(Scope.Path, error!.Path);
        Assert.Contains("does not include the claude CLI", error.Message);

        // The list shrank after the file was published: the file still loads, and the stale entry
        // does not block other edits of the team.
        Assert.Null(validator.Error(Scope.Path, claude));
        var before = TeamDefinition.Parse(claude);
        Assert.Empty(TeamDefinitionValidator.CheckChatModels(before with { WeeklyBudgetUsd = 10 }, before,
            ChatModelAllowList.FromConfiguration(config)));
    }

    private static TeamDefinition WithChat(string member, TeamMemberChatSetting chat) =>
        Team with { MemberSettings = new Dictionary<string, TeamMemberSettings> { [member] = new(chat) } };

    private static string Serialize(TeamDefinition team) => JsonSerializer.Serialize(team, TeamDefinition.Json);

    private static TeamDefinition WithRight(string kind, string right, string holder) => Team with
    {
        Relations = [new(TeamRelation.SecondOpinionFor, "reviewer", "lead")],
        Rights = [new(kind, right, holder, Scope)],
    };

    private static Dictionary<string, TeamMemberActivationV1> Members(
        string leadAutonomy = TeamMemberAutonomy.Decide, string leadRole = "chief-of-staff")
    {
        var catalogue = new TeamMemberCatalogue();
        return new()
        {
            ["cost"] = Activation("cost", "cost-controller", TeamMemberAutonomy.Observe),
            ["lead"] = Activation("lead", leadRole, leadAutonomy),
            ["reviewer"] = Activation("reviewer", "cost-controller", TeamMemberAutonomy.Observe),
        };

        TeamMemberActivationV1 Activation(string id, string role, string autonomy)
        {
            var descriptor = catalogue.Find(role)!.Descriptor;
            var attributes = descriptor.Attributes with { Autonomy = autonomy };
            return new(id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1, descriptor.Revision,
                TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null), attributes, descriptor.Budget,
                descriptor.Scope, TeamMemberAutonomy.Grantable(descriptor, autonomy), DateTime.UnixEpoch, "owner",
                DateTime.UnixEpoch, null, null, []) { InstanceId = id, Handle = "@" + id };
        }
    }
}
