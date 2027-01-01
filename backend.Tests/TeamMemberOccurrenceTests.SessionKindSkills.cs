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

    private static TeamMemberGroundsV1 SessionGrounds(TeamMemberActivationV1 member) =>
        new(1, "key", member.TeamMemberId, member.RoleId!, "main", member.DescriptorRevision,
            member.DescriptorDigest, [], []);

    private static (TeamMemberActivationV1 Member, string Preface) WithReportSkill(string cause)
    {
        var member = Warden();
        var role = member.RoleId!;
        const string id = "studio/report-test";
        member = member with
        {
            Descriptor = member.Descriptor with
            {
                Skills = [new RoleSkillDeclaration("task-procedure", id, "^1.0.0", Required: true)],
            },
        };
        var sidecar = new SkillSidecarV1(2, id, "1.0.0", "task-procedure", role, [role], new([], [], ["report"]), []);
        var package = new InstalledSkillPackage("studio-report-test", sidecar, "Report instructions", "Report instructions", null);
        var kind = TeamMemberSchedulingService.SessionKind(Receipt(cause));
        Assert.Equal(TeamMemberSessionKindSkills.Report, kind);
        var selection = TeamMemberSessionKindSkills.Select(member, kind, "run-1", [package]);
        Assert.NotNull(selection);
        Assert.Equal(RunSkillSelection.Included, Assert.Single(selection.Receipt.Candidates).Reason);
        var preface = TeamMemberSessionKindSkills.Preface(selection);
        Assert.Equal("## Role skills\n\nReport instructions\n\n", preface);
        return (member, preface);
    }

    [Theory]
    [InlineData(GoalOccurrence.Daily)]
    [InlineData(GoalOccurrence.Event)]
    public void Goal_session_delivers_the_included_report_skill_before_the_goal_prompt(string cause)
    {
        var (member, preface) = WithReportSkill(cause);
        var grounds = SessionGrounds(member) with
        {
            GoalOccurrence = new("alpha", "Alpha", new(), new("goal", null, null, [], null, null, null, null, Now), [], [], []),
        };
        AssertSpecialSession(member, grounds, preface, GoalOccurrence.Prompt);
    }

    private static RoundOccurrenceGround MorningRound() =>
        new("alpha", "Alpha", DateOnly.FromDateTime(Now), [], new("en", new Dictionary<string, string>()))
            { Prompt = "Write the morning round." };

    [Theory]
    [InlineData(RoundOccurrence.Daily)]
    [InlineData(RoundOccurrence.Manual)]
    public void Round_session_delivers_the_included_report_skill_before_the_round_prompt(string cause)
    {
        var (member, preface) = WithReportSkill(cause);
        var grounds = SessionGrounds(member) with { Round = MorningRound() };
        AssertSpecialSession(member, grounds, preface, grounds.Round.Prompt);
    }

    private static void AssertSpecialSession(TeamMemberActivationV1 member, TeamMemberGroundsV1 grounds,
        string preface, string instructions)
    {
        var session = TeamMemberOccurrenceService.PrepareSession(member, grounds, "", "", sessionSkillPreface: preface);
        Assert.NotNull(session);
        var lease = session.CreateLease(member, "claim", "model", "low", false, "session", [], "host", "codex");
        var allowance = TeamMemberLeaseProtocol.EstimateInputTokens(preface);
        var limit = TeamMemberLeaseProtocol.SessionMaxInputTokens + allowance;
        Assert.Equal(preface + instructions, session.Instructions);
        var evidence = TeamMemberOccurrenceService.PromptGrounds(grounds with { MaxInputTokens = limit });
        Assert.Equal(preface + instructions + evidence, lease.Prompt);
        Assert.Equal((limit, allowance), (lease.MaxInputTokens, lease.SessionSkillInputTokens));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Card_planning_and_hiring_shadow_keep_the_skill_after_the_charter(bool planning)
    {
        var (member, preface) = WithReportSkill("base-rhythm");
        var grounds = SessionGrounds(member);
        if (planning)
            grounds = grounds with { CardPlanning = new("Alpha", "Plan the change", [], []) };
        else
            member = member with { Hiring = new("list", "candidate", "review", "read only", "model", "low",
                1, 1, "owner", "low", null, Now) };
        var shadow = planning ? "" : "Shadow instructions";
        var session = TeamMemberOccurrenceService.PrepareSession(member, grounds, "", "", shadow, preface);
        Assert.NotNull(session);
        Assert.Contains(TeamMemberNotesMarkdown.Charter, session.Prompt);
        Assert.Contains(preface + "Current attributes:", session.Prompt);
        Assert.Contains(planning ? TeamMemberCardPlanning.Prompt : shadow, session.Prompt);
        var limit = planning ? TeamMemberLeaseProtocol.CardPlanningMaxInputTokens : TeamMemberLeaseProtocol.SessionMaxInputTokens;
        Assert.Equal(limit + TeamMemberLeaseProtocol.EstimateInputTokens(preface), session.MaxInputTokens);
    }

    [Fact]
    public void A_descriptor_without_skills_preserves_the_complete_session_prompt()
    {
        var member = Warden();
        member = member with { Descriptor = member.Descriptor with { Skills = null } };
        var round = MorningRound();
        var grounds = SessionGrounds(member) with { Round = round };
        var before = round.Prompt + TeamMemberOccurrenceService.PromptGrounds(grounds with
        {
            MaxInputTokens = TeamMemberLeaseProtocol.SessionMaxInputTokens,
        });
        var selection = TeamMemberSessionKindSkills.Select(member, TeamMemberSessionKindSkills.Report, "run-1");
        var session = TeamMemberOccurrenceService.PrepareSession(member, grounds, "", "Card guide",
            sessionSkillPreface: TeamMemberSessionKindSkills.Preface(selection));
        Assert.NotNull(session);
        Assert.Equal(before, session.Prompt);
        Assert.Equal(0, session.SessionSkillInputTokens);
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
