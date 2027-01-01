using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberOccurrenceTests
{
    private static TeamMemberOccurrenceReceipt Receipt(string? wakeCause, string[]? triggerRefs = null,
        string[]? triggerKinds = null, TeamMemberTrigger[]? unreadEvents = null) =>
        new("key", "main", "warden", "operations-warden", "1", Now.AddMinutes(30), Now, TeamMemberOccurrenceStates.Admitted,
            null, triggerRefs ?? [], null)
        {
            WakeCause = wakeCause,
            TriggerKinds = triggerKinds ?? [],
            UnreadEvents = unreadEvents ?? [],
        };

    [Theory]
    [InlineData(TeamMemberSchedulingService.ManualRunTrigger, null, null, TeamMemberSessionKindSkills.Manual)]
    [InlineData("alarm", null, null, TeamMemberSessionKindSkills.Alarm)]
    [InlineData("base-rhythm", new[] { "investigation" }, null, TeamMemberSessionKindSkills.Investigation)]
    [InlineData("base-rhythm", new[] { "cadence" }, null, TeamMemberSessionKindSkills.Report)]
    [InlineData("self-set", null, null, TeamMemberSessionKindSkills.Report)]
    public void Wake_causes_map_to_a_session_kind_skill_selection_kind(string wakeCause, string[]? refs,
        string[]? kinds, string expected)
    {
        Assert.Equal(expected, TeamMemberSchedulingService.SessionKind(Receipt(wakeCause, refs, kinds)));
    }

    [Fact]
    public void An_unread_event_with_no_alarm_manual_or_investigation_cause_wakes_as_trigger()
    {
        var receipt = Receipt("base-rhythm", unreadEvents: [new TeamMemberTrigger(Now, "watcher.material-case", "ref-1")]);
        Assert.Equal(TeamMemberSessionKindSkills.Trigger, TeamMemberSchedulingService.SessionKind(receipt));
    }

    [Fact]
    public void Roles_without_skill_declarations_keep_their_session_kind_selection_empty()
    {
        var undeclared = new TeamMemberCatalogue().Entries.Select(entry => entry.Descriptor)
            .Where(descriptor => descriptor.Skills is not { Count: > 0 }).ToArray();
        Assert.NotEmpty(undeclared);
        foreach (var descriptor in undeclared)
        foreach (var kind in new[]
        {
            TeamMemberSessionKindSkills.Report, TeamMemberSessionKindSkills.Investigation,
            TeamMemberSessionKindSkills.Alarm, TeamMemberSessionKindSkills.Trigger, TeamMemberSessionKindSkills.Manual,
        })
        {
            var activation = Warden() with { RoleId = descriptor.Id, Descriptor = descriptor, DescriptorRevision = descriptor.Revision };
            Assert.Null(TeamMemberSessionKindSkills.Select(activation, kind, "run-1"));
        }
        Assert.Equal("", TeamMemberSessionKindSkills.Preface(null));
        Assert.Empty(TeamMemberSessionKindSkills.RequiredMissingDrafts(null));
    }

    [Fact]
    public void A_missing_required_session_kind_skill_is_reported_as_a_floor_item_and_never_blocks()
    {
        var activation = Warden() with
        {
            Descriptor = Warden().Descriptor with
            {
                Skills = [new RoleSkillDeclaration("task-procedure", "studio/missing-required", "^1.0.0", Required: true)],
            },
        };
        var selection = TeamMemberSessionKindSkills.Select(activation, TeamMemberSessionKindSkills.Report, "run-1", []);
        Assert.NotNull(selection);
        var candidate = Assert.Single(selection.Receipt.Candidates);
        Assert.Equal((RunSkillSelection.SourceMissing, true), (candidate.Reason, candidate.Required));
        Assert.Equal("", TeamMemberSessionKindSkills.Preface(selection));

        var draft = Assert.Single(TeamMemberSessionKindSkills.RequiredMissingDrafts(selection));
        Assert.Equal(TeamMemberItemKinds.Finding, draft.Kind);
        Assert.Contains("studio/missing-required", draft.Title);
        Assert.Equal(TeamMemberSessionKindSkills.RequiredMissingCode + ":studio/missing-required", draft.FingerprintKey);
        Assert.Equal(80, TeamMemberSessionKindSkills.RequiredMissingFloor);
    }
}
