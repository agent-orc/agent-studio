using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Recovery;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace TaskServer.Tests;

/// <summary>Re-enrolment to a file that fails at each I/O step.</summary>
public sealed class RecoveryDrillCredentialFileTests : RecoveryDrillTests
{
    [Theory]
    [InlineData(true, "before-backup-copy")]
    [InlineData(true, "during-backup-copy")]
    [InlineData(true, "before-staging-write")]
    [InlineData(true, "after-staging-write")]
    [InlineData(true, "before-placement")]
    [InlineData(true, "partial-placement")]
    [InlineData(true, "after-placement")]
    [InlineData(false, "before-staging-write")]
    [InlineData(false, "after-staging-write")]
    [InlineData(false, "before-placement")]
    [InlineData(false, "partial-placement")]
    [InlineData(false, "after-placement")]
    public async Task Reenrol_file_failure_at_each_io_step_preserves_the_valid_credential(
        bool priorFile, string failedStep)
    {
        using var temp = new TempDirectory("recovery-reenrol-io-steps");
        var (target, _, drill) = await RestoredWithLostStudioAsync(temp.Path);
        var credentialPath = Path.Combine(temp.Path, "studio.credential");
        if (priorFile) await File.WriteAllTextAsync(credentialPath, drill.OldStudioCredential!);
        var failing = new RecoveryWorkflow(target, Options(Path.Combine(temp.Path, "target")), new OriginRefProbe(Http), drill.Clock)
        {
            CredentialFileStep = step =>
            {
                if (step == "during-backup-copy" && !OperatingSystem.IsWindows())
                {
                    var backup = Assert.Single(Directory.EnumerateFiles(temp.Path, ".studio.credential.*.previous"));
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup));
                }
                if (step == failedStep) throw new IOException($"simulated {step} failure");
            },
            PlaceCredentialFile = failedStep == "partial-placement"
                ? (staging, destination, _) =>
                {
                    File.Move(staging, destination, overwrite: true);
                    throw new IOException("simulated partial placement failure");
                }
                : null,
        };

        await Assert.ThrowsAsync<IOException>(
            () => failing.ReenrolClientToFileAsync("studio:recovery", credentialPath, "drill", default));

        Assert.Equal(priorFile, File.Exists(credentialPath));
        if (priorFile) Assert.Equal(drill.OldStudioCredential, await File.ReadAllTextAsync(credentialPath));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".studio.credential.*"));
    }
}
