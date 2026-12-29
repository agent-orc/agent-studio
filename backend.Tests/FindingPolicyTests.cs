using AgentStudio.TestRuns;
using Xunit;

namespace AgentStudio.Tests;

public sealed class FindingPolicyTests
{
    [Fact]
    public void Validation_rejects_unknown_actions_and_empty_or_oversized_causes()
    {
        Assert.False(FindingPolicy.Valid(new("delete")));
        Assert.False(FindingPolicy.Valid(new("cause")));
        Assert.False(FindingPolicy.Valid(new("cause", "   ")));
        Assert.False(FindingPolicy.Valid(new("cause", new string('x', 2001))));
        Assert.True(FindingPolicy.Valid(new("cause", new string('x', 2000))));
        Assert.True(FindingPolicy.Valid(new("take")));
        Assert.True(FindingPolicy.Valid(new("card")));
    }

    [Fact]
    public void Changes_keep_other_notes_and_only_plan_one_publication()
    {
        var claimed = FindingPolicy.Decide(new(), new("take"), "Ada")!;
        Assert.Equal("Ada", claimed.Notes.TakenBy);
        Assert.Equal(claimed, FindingPolicy.Decide(claimed.Notes, new("take"), "Ada"));
        Assert.Null(FindingPolicy.Decide(claimed.Notes, new("take"), "Pat"));
        var explained = FindingPolicy.Decide(claimed.Notes, new("cause", " delayed index "), "Ada")!;
        Assert.Equal(new FindingNotes("Ada", "delayed index"), explained.Notes);
        Assert.False(explained.CreateCard);
        Assert.True(FindingPolicy.Decide(explained.Notes, new("card"), "Ada")!.CreateCard);
        var published = explained.Notes with { Card = "repair" };
        Assert.Equal(new FindingChange(published), FindingPolicy.Decide(published, new("card"), "Ada"));
        Assert.Throws<ArgumentOutOfRangeException>(() => FindingPolicy.Decide(published, new("delete"), "Ada"));
    }

    [Fact]
    public void Repair_requires_delivery_after_failure_through_the_later_pass()
    {
        var red = DateTimeOffset.UnixEpoch;
        var pass = red.AddMinutes(2);
        var facts = new FailureFacts(1, "tests", "Demo", "case", "run", red, null, 1, false, pass, [], new());
        TaskInfo Repair(DateTimeOffset at) => new()
        {
            State = TaskStates.Completed, Commits = [new() { At = at.UtcDateTime }],
        };
        var closed = ("Real fault", false);
        var open = ("Not decided", true);
        Assert.Equal(open, FindingPolicy.Judge(null, facts));
        Assert.Equal(open, FindingPolicy.Judge(Repair(red), facts));
        Assert.Equal(open, FindingPolicy.Judge(Repair(pass.AddSeconds(1)), facts));
        Assert.Equal(open, FindingPolicy.Judge(Repair(pass) with { State = TaskStates.Backlog }, facts));
        Assert.Equal(open, FindingPolicy.Judge(Repair(pass), facts with { LastPass = null }));
        Assert.Equal(open, FindingPolicy.Judge(Repair(pass), facts with { LastPass = red }));
        Assert.Equal(closed, FindingPolicy.Judge(Repair(pass), facts));
        var retry = facts with { SameCommitPass = true };
        Assert.Equal(("Flaky", true), FindingPolicy.Judge(null, retry));
        Assert.Equal(closed, FindingPolicy.Judge(Repair(pass), retry));
        var receipt = new TaskIntegrationRecord { AcceptedAtUtc = pass.UtcDateTime };
        var archived = new TaskInfo { State = TaskStates.Archive, IntegrationRecords = [receipt] };
        Assert.Equal(open, FindingPolicy.Judge(archived, facts));
        var accepted = receipt with { Classification = IntegrationRecordClasses.IntegratedVerified };
        Assert.Equal(closed, FindingPolicy.Judge(archived with { IntegrationRecords = [accepted] }, facts));
    }
}
