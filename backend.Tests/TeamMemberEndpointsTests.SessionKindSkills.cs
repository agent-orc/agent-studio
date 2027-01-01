using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5768: session-kind role skills record one run-versions receipt with every candidate.</summary>
public sealed partial class TeamMemberEndpointsSessionKindSkillTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Session_kind_skill_selection_is_recorded_as_one_run_versions_entry_per_candidate()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        var activation = await CreateNoteTeamMember(owner, $"/api/workspaces/{workspace}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));

        var sidecar = new SkillSidecarV1(2, "studio/session-kind-test", "1.0.0", "task-procedure", "quality-lead",
            ["quality-lead"], new([], [], ["report"]), []);
        var package = new InstalledSkillPackage("studio-session-kind-test", sidecar, "Report skill text", "Report skill text", null);
        activation = activation with { Descriptor = activation.Descriptor with
        {
            Skills = [new RoleSkillDeclaration("task-procedure", "studio/session-kind-test", "^1.0.0", Required: true)],
        } };

        var runId = "run-session-kind-1";
        var selection = TeamMemberSessionKindSkills.Select(activation, TeamMemberSessionKindSkills.Report, runId, [package]);
        Assert.NotNull(selection);
        var candidate = Assert.Single(selection.Receipt.Candidates);
        Assert.Equal(("studio/session-kind-test", RunSkillSelection.Included, true), (candidate.SkillId, candidate.Reason, candidate.Required));

        var capture = services.GetRequiredService<StudioVersionCapture>();
        var at = _clock.GetUtcNow().UtcDateTime;
        var entries = capture.TeamMemberRun(workspace, activation, "codex", "gpt-6-sol", "high",
            "instructions", null, [], at, sessionSkills: selection);
        var entry = Assert.Single(entries, row => row.Kind == StudioVersionKinds.SkillSession);
        Assert.Equal(runId, entry.Id);

        var kept = await ReadOk(owner.GetAsync($"/api/versions/{StudioVersionKinds.SkillSession}/{entry.Id}/{entry.Version}"));
        Assert.True(kept.GetProperty("retained").GetBoolean());
        using var content = JsonDocument.Parse(kept.GetProperty("content").GetString()!);
        Assert.Equal((runId, TeamMemberSessionKindSkills.Report, "quality-lead"),
            (content.RootElement.GetProperty("attemptId").GetString(),
                content.RootElement.GetProperty("mode").GetString(),
                content.RootElement.GetProperty("roleId").GetString()));
        var candidates = content.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
        var keptCandidate = Assert.Single(candidates);
        Assert.Equal("studio/session-kind-test", keptCandidate.GetProperty("skillId").GetString());
        Assert.Equal(RunSkillSelection.Included, keptCandidate.GetProperty("reason").GetString());
        Assert.True(keptCandidate.GetProperty("required").GetBoolean());
    }
}
