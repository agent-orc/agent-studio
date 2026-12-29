using AgentStudio.Deploy;
using AgentStudio.Projects;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5570: when a quick change may go live in Master, and which ones the interface consists of.</summary>
public sealed class QuickMasterPolicyTests
{
    private static readonly DateTime Start = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("beta-and-master", false, false, "BASE", null, false)]
    [InlineData("off", false, false, "base", QuickReleasePolicy.Off, false)]
    [InlineData("beta", false, false, "base", QuickReleasePolicy.NotToMaster, false)]
    [InlineData("beta-and-master", true, false, "base", QuickReleasePolicy.OnHold, false)]
    [InlineData("beta-and-master", false, true, "base", QuickMasterPolicy.DeployRunning, false)]
    [InlineData("beta-and-master", false, false, null, QuickMasterPolicy.VersionUnknown, false)]
    [InlineData("beta-and-master", false, false, "other", QuickMasterPolicy.BaseChanged, true)]
    // A deploy that runs may still go back, so the other commit ends nothing yet.
    [InlineData("beta-and-master", false, true, "other", QuickMasterPolicy.DeployRunning, false)]
    public void Each_condition_has_its_reason_and_only_another_live_commit_is_final(string setting, bool hold, bool deploying,
        string? live, string? reason, bool final)
        => Assert.Equal(reason is null ? null : new QuickMasterPolicy.Refusal(reason, final),
            QuickMasterPolicy.SwitchRefusal(new("K2", hold, setting, "owner"), deploying, live, "base"));

    [Fact]
    public void The_interface_is_the_chain_of_live_changes_from_the_commit_of_the_server()
    {
        var first = Change("QC-1", "server", "one", 1);
        var second = Change("QC-2", "ONE", "two", 2, QuickChangeStates.Tested);
        QuickChangeRecord[] others =
        [
            Change("QC-3", "elsewhere", "three", 3),
            Change("QC-4", "two", "four", 4, QuickChangeStates.TakenBack),
            Change("QC-5", "two", "five", 5) with { Target = QuickMarkTargets.Beta },
            Change("QC-6", "two", "six", 6) with { Live = null },
        ];

        Assert.Equal(["QC-1", "QC-2"], Chain("server", null, [.. others, second, first]));
        Assert.Empty(Chain("next", null, [first, second]));
        Assert.Empty(Chain(null, null, [first, second]));
        // A deploy that replaced the web container removed what was live before it, also with the same commit.
        Assert.Empty(Chain("server", Start.AddMinutes(1), [first]));
        Assert.Equal(["QC-7"], Chain("server", Start.AddMinutes(5), [first, second, Change("QC-7", "server", "seven", 7)]));
        // Records that name each other end the chain instead of repeating it.
        Assert.Equal(["QC-1", "QC-8"], Chain("server", null, [first, Change("QC-8", "one", "server", 8)]));
    }

    private static string[] Chain(string? server, DateTime? switched, QuickChangeRecord[] records)
        => [.. QuickMasterPolicy.LiveChanges(server, switched, records).Select(record => record.CardKey)];

    private static QuickChangeRecord Change(string key, string from, string to, int minute, string state = QuickChangeStates.Live)
        => new("demo", key, QuickMarkTargets.Master, "card-" + key, to, from, state, null, [new(state, Start)])
        { Live = new(null, Start.AddMinutes(minute), null, null) };
}
