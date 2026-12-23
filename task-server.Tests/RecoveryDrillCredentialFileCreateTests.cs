using Xunit;

namespace TaskServer.Tests;

/// <summary>Re-enrolment to a new credential file that fails at each I/O step.</summary>
public sealed class RecoveryDrillCredentialFileCreateTests : RecoveryDrillTests
{
    [Theory]
    [InlineData(false, "before-staging-write")]
    [InlineData(false, "after-staging-write")]
    [InlineData(false, "before-placement")]
    [InlineData(false, "partial-placement")]
    [InlineData(false, "after-placement")]
    public Task Reenrol_file_failure_at_each_io_step_preserves_the_valid_credential(
        bool priorFile, string failedStep)
        => ReenrolFileFailureKeepsTheValidCredentialAsync(priorFile, failedStep);
}
