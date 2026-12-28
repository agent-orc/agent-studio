using AgentStudio.Integration;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests
{
    [Fact]
    public async Task The_improvement_scout_reads_the_four_numbers_of_the_missed_faults()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new("improvement-scout", new(TeamMemberPlaces.Project, project.Id)));
        var now = _clock.GetUtcNow();
        var admitted = Assert.Single(services.GetRequiredService<TeamMemberSchedulingService>().Sweep(project.WorkspaceId,
            now.UtcDateTime, null, [member], new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [member.InstanceId!] = [new(now.UtcDateTime, TeamMemberSchedulingService.ManualRunTrigger, "manual:faults")],
            }, _ => new("ok", true, ["runner"], true)));
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        // Without a fault the scout reads no empty figure.
        Assert.DoesNotContain(occurrences.BuildGrounds(admitted, member, now.UtcDateTime).Sources, row => row.Kind == "missed-fault-reasons");

        string[] reasons = ["not-selected-rule-test", "not-selected-rule-test", "not-selected", "unknown"];
        services.GetRequiredService<PostMergeRunStore>().UpdateIncidents(project.Id, _ => reasons.Select((reason, index) =>
            new PostMergeIncident("fp" + index, "repair", "FixForward", now.AddDays(-1), null, "merge", [], [])
            {
                TestId = "Demo.Tests.Fails",
                MissedFault = new(reason, "Demo.Tests.Fails", "AGT-1", null, null, "run", "merge", now),
            }).ToArray());

        var figures = Assert.Single(occurrences.BuildGrounds(admitted, member, now.UtcDateTime).Sources,
            row => row.Kind == "missed-fault-reasons");
        Assert.Equal("Faults that the tests of the causing card did not find, last 30 days: not-selected-rule-test 2, "
            + "not-selected 1, selected-and-green 0, unknown 1.", figures.Summary);
        Assert.True(figures.Measured);
    }
}
