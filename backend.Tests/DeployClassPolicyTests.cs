using AgentStudio.Deploy;
using Xunit;

namespace AgentStudio.Tests;

public sealed class DeployClassPolicyTests
{
    [Theory]
    [InlineData("K1", false, false, false, false, DeployClassOutcome.Refuse, "green check")]
    [InlineData("K1", false, true, true, true, DeployClassOutcome.Refuse, "green check")]
    [InlineData("K2", false, true, true, false, DeployClassOutcome.Refuse, "green check")]
    [InlineData("K2", false, false, false, true, DeployClassOutcome.Refuse, "green check")]
    [InlineData("K3", false, true, true, false, DeployClassOutcome.Refuse, "green check")]
    [InlineData("K3", false, false, false, true, DeployClassOutcome.Refuse, "green check")]
    [InlineData("K1", true, false, false, false, DeployClassOutcome.Start, null)]
    [InlineData("K1", true, true, true, false, DeployClassOutcome.Start, null)]
    [InlineData("K1", true, false, false, true, DeployClassOutcome.Hold, "hold")]
    [InlineData("K1", true, true, true, true, DeployClassOutcome.Hold, "hold")]
    [InlineData("K2", true, false, false, false, DeployClassOutcome.Refuse, "Stage")]
    [InlineData("K2", true, false, true, false, DeployClassOutcome.Refuse, "Stage")]
    [InlineData("K2", true, true, false, false, DeployClassOutcome.Refuse, "backup")]
    [InlineData("K2", true, true, true, false, DeployClassOutcome.RequestApproval, null)]
    [InlineData("K2", true, true, true, true, DeployClassOutcome.RequestApproval, null)]
    [InlineData("K3", true, false, false, false, DeployClassOutcome.RequestApproval, null)]
    [InlineData("K3", true, true, true, true, DeployClassOutcome.RequestApproval, null)]
    [InlineData(null, true, true, false, false, DeployClassOutcome.Refuse, "backup")]
    public void Class_decides_deployment(string? deployClass, bool green, bool stage, bool backup, bool held,
        DeployClassOutcome expected, string? reason)
    {
        var result = DeployClassPolicy.Decide(deployClass, green, stage, backup, held);
        Assert.Equal(expected, result.Outcome);
        if (reason is null) Assert.Null(result.Reason);
        else Assert.Contains(reason, result.Reason);
    }
}
