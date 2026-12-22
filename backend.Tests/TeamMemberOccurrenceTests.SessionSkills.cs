using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberOccurrenceTests
{
    [Theory]
    [InlineData(TeamMemberSessionSkills.Report, TaskModes.Concept)]
    [InlineData(TeamMemberSessionSkills.DesignWalk, TaskModes.Concept)]
    [InlineData(TeamMemberSessionSkills.CardPlanning, TaskModes.Planning)]
    [InlineData(TeamMemberSessionSkills.Investigation, TaskModes.Research)]
    [InlineData(TeamMemberSessionSkills.FleetDiagnosis, TaskModes.Research)]
    public void Each_team_member_session_kind_maps_to_one_run_mode(string kind, string mode)
    {
        Assert.Equal(mode, TeamMemberSessionSkills.Mode(kind));
        Assert.Throws<ArgumentOutOfRangeException>(() => TeamMemberSessionSkills.Mode("chat"));
        Assert.Equal(TeamMemberSessionSkills.FleetDiagnosis, TeamMemberSessionSkills.Kind(true, true, true, true));
        Assert.Equal(TeamMemberSessionSkills.DesignWalk, TeamMemberSessionSkills.Kind(false, true, true, true));
        Assert.Equal(TeamMemberSessionSkills.CardPlanning, TeamMemberSessionSkills.Kind(false, false, true, true));
        Assert.Equal(TeamMemberSessionSkills.Investigation, TeamMemberSessionSkills.Kind(false, false, false, true));
        Assert.Equal(TeamMemberSessionSkills.Report, TeamMemberSessionSkills.Kind(false, false, false, false));
    }

    [Theory]
    [InlineData(TeamMemberSessionSkills.DesignWalk, null, RunSkillSelection.Included)]
    [InlineData(TeamMemberSessionSkills.Report, null, RunSkillSelection.Included)]
    [InlineData(TeamMemberSessionSkills.Report, "frontend/src/app/x.scss", RunSkillSelection.Included)]
    [InlineData(TeamMemberSessionSkills.Report, "backend/Features/Tasks/Y.cs", "excluded-trigger")]
    [InlineData(TeamMemberSessionSkills.CardPlanning, null, "excluded-mode")]
    [InlineData(TeamMemberSessionSkills.Investigation, null, "excluded-mode")]
    public void Design_lead_sessions_select_their_declared_skill_by_role_mode_and_named_paths(
        string kind, string? path, string reason)
    {
        var descriptor = new TeamMemberCatalogue().Find(DesignWalkCapture.Role)!.Descriptor;
        var activation = Warden() with
        {
            TeamMemberId = descriptor.Id, RoleId = descriptor.Id, Descriptor = descriptor,
            DescriptorRevision = descriptor.Revision, Scope = descriptor.Scope,
        };
        var selection = Assert.IsType<RunSkillSelection>(TeamMemberSessionSkills.Select(activation, kind, "run-1",
            path is null ? null : [path]));

        // Only declared packages that list the role are candidates; design/editorial lists the role but is undeclared.
        var candidate = Assert.Single(selection.Receipt.Candidates);
        Assert.Equal(("studio/design", reason), (candidate.SkillId, candidate.Reason));
        Assert.Equal((TeamMemberSessionSkills.Mode(kind), descriptor.Id, descriptor.Revision, "run-1", "run-1"),
            (selection.Receipt.Mode, selection.Receipt.RoleId, selection.Receipt.RoleRevision,
                selection.Receipt.TaskKey, selection.Receipt.AttemptId));
        Assert.Equal(JsonSerializer.Serialize(descriptor, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            selection.RoleContent);
        var preface = TeamMemberSessionSkills.Preface(selection);
        if (reason == RunSkillSelection.Included)
            Assert.Equal("## Role skills\n\n" + selection.Packages.Single().Text + "\n\n", preface);
        else
            Assert.Empty(preface);
        Assert.Equal(reason == RunSkillSelection.Included, TeamMemberSessionSkills.Delivers(selection, "studio/design"));
    }

    [Theory]
    [InlineData("product-manager", TeamMemberSessionSkills.Report, null, RunSkillSelection.Included)]
    [InlineData("chief-of-staff", TeamMemberSessionSkills.Report, null, RunSkillSelection.Included)]
    [InlineData("product-manager", TeamMemberSessionSkills.Report, "artifacts/deploy/v2/index.html", RunSkillSelection.Included)]
    [InlineData("product-manager", TeamMemberSessionSkills.Report, "backend/Features/Tasks/Y.cs", "excluded-trigger")]
    [InlineData("product-manager", TeamMemberSessionSkills.CardPlanning, null, "excluded-mode")]
    public void Report_writing_roles_receive_the_work_app_skill(string role, string kind, string? path, string reason)
    {
        // AGT-5177: the work-app format reaches the team members that write reports for the owner.
        var descriptor = new TeamMemberCatalogue().Find(role)!.Descriptor;
        var activation = Warden() with
        {
            TeamMemberId = descriptor.Id, RoleId = descriptor.Id, Descriptor = descriptor,
            DescriptorRevision = descriptor.Revision, Scope = descriptor.Scope,
        };
        var selection = Assert.IsType<RunSkillSelection>(TeamMemberSessionSkills.Select(activation, kind, "run-1",
            path is null ? null : [path]));

        var candidate = Assert.Single(selection.Receipt.Candidates);
        Assert.Equal(("studio/work-app", reason), (candidate.SkillId, candidate.Reason));
        Assert.Equal(reason == RunSkillSelection.Included, TeamMemberSessionSkills.Delivers(selection, "studio/work-app"));
        if (reason == RunSkillSelection.Included)
            Assert.Contains("--work-app validate", TeamMemberSessionSkills.Preface(selection));
    }

    [Fact]
    public void Roles_without_skill_declarations_keep_their_session_prompt_unchanged()
    {
        var undeclared = new TeamMemberCatalogue().Entries.Select(entry => entry.Descriptor)
            .Where(descriptor => descriptor.Skills is not { Count: > 0 }).ToArray();
        Assert.NotEmpty(undeclared);
        foreach (var descriptor in undeclared)
        foreach (var kind in new[] { TeamMemberSessionSkills.Report, TeamMemberSessionSkills.DesignWalk,
                     TeamMemberSessionSkills.CardPlanning, TeamMemberSessionSkills.Investigation, TeamMemberSessionSkills.FleetDiagnosis })
        {
            var activation = Warden() with { RoleId = descriptor.Id, Descriptor = descriptor, DescriptorRevision = descriptor.Revision };
            Assert.Null(TeamMemberSessionSkills.Select(activation, kind, "run-1"));
        }
        Assert.Equal("", TeamMemberSessionSkills.Preface(null));
        var declaredEmpty = Warden() with { Descriptor = Warden().Descriptor with { Skills = [] } };
        Assert.Null(TeamMemberSessionSkills.Select(declaredEmpty, TeamMemberSessionSkills.Report, "run-1"));
    }
}
