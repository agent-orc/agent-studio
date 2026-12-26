using Xunit;

namespace TaskServer.Tests;

/// <summary>Re-enrolment over a prior credential file that fails at each I/O step.</summary>
public sealed class RecoveryDrillCredentialFileReplaceTests : RecoveryDrillTests
{
    [Theory]
    [InlineData(true, "before-backup-copy")]
    [InlineData(true, "during-backup-copy")]
    [InlineData(true, "before-staging-write")]
    [InlineData(true, "after-staging-write")]
    [InlineData(true, "before-placement")]
    [InlineData(true, "partial-placement")]
    [InlineData(true, "after-placement")]
    public Task Reenrol_file_failure_at_each_io_step_preserves_the_valid_credential(
        bool priorFile, string failedStep)
        => ReenrolFileFailureKeepsTheValidCredentialAsync(priorFile, failedStep);
}
