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

/// <summary>Lost and re-enrolled client credentials after a restore.</summary>
public sealed class RecoveryDrillCredentialTests : RecoveryDrillTests
{
    [Fact]
    public async Task Lost_runner_credential_blocks_resume_until_fenced_and_reenrolled()
    {
        using var temp = new TempDirectory("recovery-lost-client");
        var drill = await CaptureAsync(temp.Path, RecoveryCredentialCustody.Undeclared);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        Assert.True((await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);
        var (blocked, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.Contains(blocked.Blockers, item => item.Code == "client-credentials-lost" && item.Subject == RunnerPrincipal);

        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.ReenrolClientAsync(RunnerPrincipal, "drill", default);
        var (ready, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.True(ready.Allowed, string.Join("; ", ready.Blockers.Select(item => item.Code)));
    }

    [Fact]
    public async Task Lost_studio_credential_requires_rotation_in_maintenance()
    {
        using var temp = new TempDirectory("recovery-lost-studio");
        var drill = await CaptureAsync(temp.Path, includeLostStudio: true);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        Assert.True((await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);
        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        var (blocked, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.Contains(blocked.Blockers, item => item.Code == "client-credentials-lost" && item.Subject == "studio:recovery");

        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        var reenrolled = await workflow.ReenrolClientAsync("studio:recovery", "drill", default);
        Assert.Null(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(reenrolled.Credential, default));
        var (ready, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.True(ready.Allowed, string.Join("; ", ready.Blockers.Select(item => item.Code)));
    }

    [Fact]
    public async Task Service_client_reenrolled_before_fencing_counts_as_reconciled()
    {
        using var temp = new TempDirectory("recovery-reenrol-order");
        var drill = await CaptureAsync(temp.Path, includeLostStudio: true);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        Assert.True((await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        var reenrolled = await workflow.ReenrolClientAsync("studio:recovery", "drill", default);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);

        Assert.NotNull(await target.AuthenticatePrincipalAsync(reenrolled.Credential, default));
        var (ready, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.True(ready.Allowed, string.Join("; ", ready.Blockers.Select(item => $"{item.Code}:{item.Subject}")));
    }

    [Fact]
    public async Task Reenrol_to_file_writes_owner_only_before_commit_and_keeps_old_credential_on_failed_delivery()
    {
        using var temp = new TempDirectory("recovery-reenrol-file");
        var drill = await CaptureAsync(temp.Path, includeLostStudio: true);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        Assert.True((await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));

        // Undeliverable output: the rotation rolls back, so the old credential still authenticates.
        var unreachable = Path.Combine(temp.Path, "missing-directory", "studio.credential");
        await Assert.ThrowsAnyAsync<IOException>(
            () => workflow.ReenrolClientToFileAsync("studio:recovery", unreachable, "drill", default));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));

        // A pre-existing world-readable file is replaced by an owner-only file holding the active credential.
        var credentialPath = Path.Combine(temp.Path, "studio.credential");
        await File.WriteAllTextAsync(credentialPath, "stale");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(credentialPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        var issued = await workflow.ReenrolClientToFileAsync("studio:recovery", credentialPath, "drill", default);

        Assert.Equal(issued.Credential, await File.ReadAllTextAsync(credentialPath));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(credentialPath));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".studio.credential.*"));
        Assert.Null(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(issued.Credential, default));
    }

    [Fact]
    public async Task Reenrol_to_file_rolls_back_when_the_credential_cannot_be_placed_at_the_requested_path()
    {
        using var temp = new TempDirectory("recovery-reenrol-place");
        var (target, workflow, drill) = await RestoredWithLostStudioAsync(temp.Path);

        // Staging succeeds but the final path is occupied by a directory: nothing may commit.
        var occupied = Path.Combine(temp.Path, "studio.credential");
        Directory.CreateDirectory(Path.Combine(occupied, "child"));
        await Assert.ThrowsAnyAsync<IOException>(
            () => workflow.ReenrolClientToFileAsync("studio:recovery", occupied, "drill", default));

        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".studio.credential.*"));
    }

    [Fact]
    public async Task Reenrol_to_file_restores_the_prior_credential_file_when_the_rotation_does_not_commit()
    {
        using var temp = new TempDirectory("recovery-reenrol-commit");
        var (target, workflow, drill) = await RestoredWithLostStudioAsync(temp.Path);
        var credentialPath = Path.Combine(temp.Path, "studio.credential");
        await File.WriteAllTextAsync(credentialPath, drill.OldStudioCredential!);
        var failing = new RecoveryWorkflow(target, Options(Path.Combine(temp.Path, "target")), new OriginRefProbe(Http), drill.Clock)
        {
            AfterCredentialPlaced = _ => throw new IOException("simulated failure after placement, before commit"),
        };

        await Assert.ThrowsAsync<IOException>(
            () => failing.ReenrolClientToFileAsync("studio:recovery", credentialPath, "drill", default));

        Assert.Equal(drill.OldStudioCredential, await File.ReadAllTextAsync(credentialPath));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".studio.credential.*"));

        // A fresh credential file at a new path is removed again on the same failure.
        var freshPath = Path.Combine(temp.Path, "fresh.credential");
        await Assert.ThrowsAsync<IOException>(
            () => failing.ReenrolClientToFileAsync("studio:recovery", freshPath, "drill", default));
        Assert.False(File.Exists(freshPath));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
    }

    [Fact]
    public async Task Reenrol_to_file_restores_old_credential_after_partial_placement_failure()
    {
        using var temp = new TempDirectory("recovery-reenrol-partial-place");
        var (target, _, drill) = await RestoredWithLostStudioAsync(temp.Path);
        var credentialPath = Path.Combine(temp.Path, "studio.credential");
        await File.WriteAllTextAsync(credentialPath, drill.OldStudioCredential!);
        var failing = new RecoveryWorkflow(target, Options(Path.Combine(temp.Path, "target")), new OriginRefProbe(Http), drill.Clock)
        {
            PlaceCredentialFile = (_, destination, backup) =>
            {
                File.Move(destination, backup, overwrite: true);
                throw new IOException("simulated partial replacement failure");
            },
        };

        await Assert.ThrowsAsync<IOException>(
            () => failing.ReenrolClientToFileAsync("studio:recovery", credentialPath, "drill", default));

        Assert.Equal(drill.OldStudioCredential, await File.ReadAllTextAsync(credentialPath));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".studio.credential.*"));
    }

    [Fact]
    public async Task Resume_stays_in_maintenance_when_the_resume_receipt_cannot_be_recorded()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory("recovery-resume-record");
        var drill = await CaptureAsync(temp.Path);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        Assert.True((await Workflow(target, targetDirectory, drill.Clock)
            .RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);
        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);
        var (ready, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.True(ready.Allowed, string.Join("; ", ready.Blockers.Select(item => item.Code)));

        var receiptPath = Path.Combine(targetDirectory, RecoveryRestoreReceipt.FileName);
        File.SetUnixFileMode(receiptPath, UnixFileMode.UserRead);
        try
        {
            await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(
                () => workflow.ResumeAsync(true, false, false, null, "drill", default));
        }
        finally
        {
            File.SetUnixFileMode(receiptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal(TaskServerMode.Maintenance, target.Mode);
        Assert.Null((await workflow.ReadReceiptAsync(default))!.ResumedAt);
    }
}
