using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the fixed instants are anchor payload; no age or date verdict is asserted.

/// <summary>
/// AGT-5318: the pure provenance decisions of the deferred anchor: which
/// integration head the ref files settle, the time-ordered insert, and the
/// replay check.
/// </summary>
public sealed class TaskProvenanceAnchorPolicyTests
{
    private const string Local = "1111111111111111111111111111111111111111";
    private const string Remote = "2222222222222222222222222222222222222222";
    private static readonly DateTime At = new(2026, 12, 22, 8, 8, 8, DateTimeKind.Utc);

    [Fact]
    public void A_local_integration_ref_wins()
        => Assert.Equal((Local, true), TaskProvenanceService.PinnedIntegrationHead((Local, true), (Remote, true)));

    [Fact]
    public void An_absent_local_ref_falls_back_to_origin()
        => Assert.Equal((Remote, true), TaskProvenanceService.PinnedIntegrationHead((null, true), (Remote, true)));

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_head_the_files_cannot_settle_stays_unread(bool localUnknown, bool remoteUnknown)
    {
        // Unknown local, or absent local with an unknown or absent origin ref
        // (Git then picks a fallback branch).
        (string? Sha, bool Read) local = localUnknown ? (null, false) : (null, true);
        (string? Sha, bool Read) remote = remoteUnknown ? (null, false) : (null, true);
        Assert.Equal(((string?)null, false), TaskProvenanceService.PinnedIntegrationHead(local, remote));
    }

    [Fact]
    public void An_anchor_written_late_is_inserted_in_time_order()
    {
        var first = Transition(TaskStates.Ready, At);
        var third = Transition(TaskStates.Progress, At.AddSeconds(2));
        var existing = TaskProvenanceService.AppendTransition(
            TaskProvenanceService.AppendTransition(null, "task/1", null, first), "task/1", null, third);

        var result = TaskProvenanceService.AppendTransition(existing, "task/1", null,
            Transition(TaskStates.Preparation, At.AddSeconds(1)));

        Assert.Equal([TaskStates.Ready, TaskStates.Preparation, TaskStates.Progress],
            result.Transitions.Select(t => t.Lane));
    }

    [Fact]
    public void An_anchor_at_the_same_instant_goes_after_the_existing_one()
    {
        var existing = TaskProvenanceService.AppendTransition(null, "task/1", null, Transition(TaskStates.Ready, At));

        var result = TaskProvenanceService.AppendTransition(existing, "task/1", null, Transition(TaskStates.Backlog, At));

        Assert.Equal([TaskStates.Ready, TaskStates.Backlog], result.Transitions.Select(t => t.Lane));
    }

    [Fact]
    public void A_replayed_anchor_is_recognised_by_lane_and_instant()
    {
        var existing = TaskProvenanceService.AppendTransition(null, "task/1", null, Transition(TaskStates.Ready, At));

        Assert.True(TaskProvenanceService.HasAnchor(existing, TaskStates.Ready, At));
        Assert.False(TaskProvenanceService.HasAnchor(existing, TaskStates.Ready, At.AddTicks(1)));
        Assert.False(TaskProvenanceService.HasAnchor(existing, TaskStates.Backlog, At));
        Assert.False(TaskProvenanceService.HasAnchor(null, TaskStates.Ready, At));
    }

    private static TaskProvenanceTransition Transition(string lane, DateTime at) => new() { Lane = lane, AtUtc = at };
}
