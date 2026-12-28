using AgentStudio.Security;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5464: every branch of the decision whether a confirmation admits a request.</summary>
public sealed class StepUpPolicyTests
{
    private const string Digest = "sha256:confirmed";
    private static readonly DateTime Now = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);
    private static readonly StepUpPurpose Purpose = new(StepUpActions.TeamGrantsRenew, Digest);

    [Theory]
    [InlineData(0, true)]
    [InlineData(300, true)]
    [InlineData(301, false)]
    // A mark from the future means the clock moved back; it does not extend the five minutes.
    [InlineData(-1, false)]
    public void A_confirmation_is_held_for_five_minutes(int ageSeconds, bool held)
    {
        var verifiedAt = Now.AddSeconds(-ageSeconds);
        Assert.Equal(held, StepUpPolicy.IsHeld(verifiedAt, Purpose, Now));
        Assert.Equal(held ? StepUpAdmission.Admitted : StepUpAdmission.Required,
            StepUpPolicy.Decide(verifiedAt, Purpose, Purpose.Action, Digest, Now));
    }

    [Fact]
    public void No_mark_or_a_mark_from_before_purposes_asks_for_a_confirmation()
    {
        Assert.Equal(StepUpAdmission.Required, StepUpPolicy.Decide(null, null, Purpose.Action, Digest, Now));
        Assert.Equal(StepUpAdmission.Required, StepUpPolicy.Decide(Now, null, Purpose.Action, Digest, Now));
    }

    [Theory]
    [InlineData(StepUpActions.ConfirmationLevelChange, Digest)]
    [InlineData(StepUpActions.TeamGrantsRenew, "sha256:other")]
    // A request too large to digest in full has no digest and is never the confirmed one.
    [InlineData(StepUpActions.TeamGrantsRenew, null)]
    public void Another_action_or_other_content_is_refused_as_such(string action, string? digest)
        => Assert.Equal(StepUpAdmission.OtherAction, StepUpPolicy.Decide(Now, Purpose, action, digest, Now));

    [Fact]
    public void An_expired_confirmation_for_another_action_asks_for_a_new_one()
        => Assert.Equal(StepUpAdmission.Required,
            StepUpPolicy.Decide(Now.AddMinutes(-6), Purpose, StepUpActions.ConfirmationLevelChange, Digest, Now));
}
