using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5883: the policies of an operator archive, over plain facts.</summary>
public sealed class OperatorArchiveRuleTests
{
    private const string Free = OperatorConfirmationLevels.Free;
    private const string Click = OperatorConfirmationLevels.Click;
    private const string SecondFactor = OperatorConfirmationLevels.SecondFactor;
    private const string Reason = "Superseded by a newer card";

    [Theory]
    [InlineData(Free, false, false, nameof(OperatorArchiveRoute.Plain))]
    [InlineData(Free, true, false, nameof(OperatorArchiveRoute.FreeOverride))]
    [InlineData(Free, false, true, nameof(OperatorArchiveRoute.FreeOverride))]
    [InlineData(Free, true, true, nameof(OperatorArchiveRoute.FreeOverride))]
    [InlineData(Click, false, false, nameof(OperatorArchiveRoute.Plain))]
    [InlineData(Click, true, false, nameof(OperatorArchiveRoute.NeedsOwner))]
    [InlineData(Click, false, true, nameof(OperatorArchiveRoute.Plain))]
    [InlineData(SecondFactor, true, true, nameof(OperatorArchiveRoute.NeedsOwner))]
    [InlineData("unknown", true, false, nameof(OperatorArchiveRoute.NeedsOwner))]
    public void Only_the_level_free_admits_an_archive_that_discards_delivery(string level, bool discards, bool stale, string expected)
        => Assert.Equal(expected, OperatorArchiveRule.Decide(level, discards, stale).ToString());

    [Theory]
    [InlineData(Free, Click, true, Free)]
    [InlineData(Free, Click, false, Click)]
    [InlineData(Click, Free, false, Click)]
    [InlineData(Free, SecondFactor, false, SecondFactor)]
    [InlineData(Free, Free, false, Free)]
    [InlineData(Free, "unknown", false, SecondFactor)]
    public void A_raised_archive_level_counts_for_a_principal_the_middleware_does_not_gate(
        string overrideLevel, string archiveLevel, bool gated, string expected)
        => Assert.Equal(expected, OperatorArchiveRule.EffectiveLevel(overrideLevel, archiveLevel, gated));

    [Fact]
    public void A_free_admission_covers_only_the_actor_it_names()
    {
        var actor = TimelineActors.ServiceAccount("sa_one");
        var admission = new FreeArchiveAdmission(actor);

        Assert.True(ArchiveOverrideActorPolicy.Admits(actor, admission));
        Assert.False(ArchiveOverrideActorPolicy.Admits(TimelineActors.ServiceAccount("sa_two"), admission));
        Assert.False(ArchiveOverrideActorPolicy.Admits(null, admission));
        Assert.False(ArchiveOverrideActorPolicy.Admits(actor));
        Assert.True(ArchiveOverrideActorPolicy.Admits(TimelineActors.Human("owner@example.test")));
    }

    [Theory]
    [InlineData(TaskStates.Backlog, true, IntegrationStatuses.NoBranch, false)]
    [InlineData(TaskStates.Completed, true, IntegrationStatuses.NoBranch, true)]
    [InlineData(TaskStates.Backlog, true, IntegrationStatuses.Pending, true)]
    [InlineData(TaskStates.Completed, false, IntegrationStatuses.NotApplicable, false)]
    public void A_stale_delivery_is_refused_except_for_a_card_without_delivery(string lane, bool requiresIntegration, string status, bool refused)
        => Assert.Equal(refused, DeliveryLanePolicy.RefusesStaleArchive(
            new TaskInfo { Id = "card", State = lane, RequiresIntegration = requiresIntegration },
            new TaskIntegrationStatus { Status = status }));

    [Theory]
    [InlineData(Reason, true)]
    [InlineData(null, false)]
    [InlineData("short", false)]
    [InlineData("First line of it\nsecond line", false)]
    public void An_archive_reason_is_one_usable_line(string? reason, bool usable)
        => Assert.Equal(usable, OperatorArchivePolicy.IsUsableReason(reason));
}
