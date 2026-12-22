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

/// <summary>Resume verification of the restored set and its repositories.</summary>
public sealed class RecoveryDrillResumeTests : RecoveryDrillTests
{
    [Fact]
    public async Task Moved_origin_ref_blocks_resume_until_immutable_ref_proves_recorded_commit()
    {
        using var temp = new TempDirectory("recovery-moved-ref");
        var drill = await CaptureAsync(temp.Path);
        var clone = Path.Combine(temp.Path, "clone");
        Git(temp.Path, "clone", drill.Origin, clone);
        var recordedSha = Git(clone, "rev-parse", "HEAD").Trim();
        await File.WriteAllTextAsync(Path.Combine(clone, "NEXT.md"), "later publication\n");
        Git(clone, "add", "NEXT.md");
        Git(clone, "-c", "user.name=drill", "-c", "user.email=drill@example.invalid", "commit", "-m", "later");
        Git(clone, "push", "origin", "main");

        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        var restore = await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default);
        Assert.True(restore.Restored, restore.Message);
        Assert.Contains(restore.Report.Findings, item => item.Code == "git-ref-moved" && item.Severity == RecoveryFindingSeverity.BlocksResume);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);
        var (blocked, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.Contains(blocked.Blockers, item => item.Code == "git-ref-moved");
        Git(clone, "push", "origin", $"{recordedSha}:refs/heads/agent-studio/results/run_recovery/fence-1/{recordedSha}");
        var (ready, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.True(ready.Allowed, string.Join("; ", ready.Blockers.Select(item => item.Code)));
    }

    [Fact]
    public async Task Resume_requires_the_copied_set_for_fresh_git_verification()
    {
        using var temp = new TempDirectory("recovery-copy-resume");
        var drill = await CaptureAsync(temp.Path);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        Assert.True((await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);

        var unavailableCopy = drill.CopyRoot + ".offline";
        Directory.Move(drill.CopyRoot, unavailableCopy);
        Directory.Move(drill.Origin, drill.Origin + ".offline");
        var (missing, _) = await workflow.ResumeAsync(true, false, false, null, "drill", default);
        Assert.Contains(missing.Blockers, item => item.Code == "recovery-copy-unavailable");
        Assert.Equal(TaskServerMode.Maintenance, target.Mode);

        Directory.Move(unavailableCopy, drill.CopyRoot);
        var (staleOrigin, _) = await workflow.ResumeAsync(true, false, false, null, "drill", default);
        Assert.Contains(staleOrigin.Blockers, item => item.Code == "git-origin-unavailable");
        Assert.Equal(TaskServerMode.Maintenance, target.Mode);

        Directory.Move(drill.Origin + ".offline", drill.Origin);
        var (ready, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.True(ready.Allowed, string.Join("; ", ready.Blockers.Select(item => item.Code)));
    }

    [Theory]
    [InlineData("repository-ref", "manifest-digest-mismatch")]
    [InlineData("client-custody", "manifest-digest-mismatch")]
    [InlineData("receipt-removed", "copy-receipt-missing")]
    public async Task Resume_rejects_a_copy_whose_manifest_is_no_longer_bound_to_its_receipt(
        string change, string expectedFinding)
    {
        using var temp = new TempDirectory("recovery-manifest-binding");
        var drill = await CaptureAsync(temp.Path);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        Assert.True((await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        await workflow.FenceHostsAsync("drill", default);

        if (change == "receipt-removed")
            File.Delete(Path.Combine(drill.CopyRoot, RecoveryWorkflow.CopyReceiptFile));
        else
        {
            var path = Path.Combine(drill.CopyRoot, RecoveryWorkflow.ManifestFile);
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            if (change == "repository-ref")
                manifest["repositories"]![0]!["sampledRefs"]![0]!["sha"] = new string('0', 40);
            else
                manifest["secretCustody"]!["clients"]![0]!["custody"] = RecoveryCredentialCustody.ReEnrol;
            await File.WriteAllTextAsync(path, manifest.ToJsonString());
        }

        var verification = await workflow.VerifyCopyAsync(drill.CopyRoot, null, true, default);
        Assert.Contains(verification.Report.Findings, item =>
            item.Code == expectedFinding && item.Severity == RecoveryFindingSeverity.BlocksRestore);
        var (decision, _) = await workflow.ResumeAsync(true, false, false, null, "drill", default);
        Assert.Contains(decision.Blockers, item => item.Code == expectedFinding);
        Assert.Equal(TaskServerMode.Maintenance, target.Mode);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("inconsistent")]
    public async Task Resume_rejects_failed_or_missing_identity_comparisons(string comparisonFault)
    {
        using var temp = new TempDirectory("recovery-identity-gate");
        var drill = await CaptureAsync(temp.Path);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        var restored = await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default);
        Assert.True(restored.Restored, restored.Message);

        var comparisons = comparisonFault == "missing"
            ? []
            : restored.Receipt!.Comparisons.Select((item, index) => index == 0
                ? comparisonFault == "failed" ? item with { Matches = false } : item with { Actual = "wrong" }
                : item).ToArray();
        var receipt = restored.Receipt! with { Comparisons = comparisons };
        await File.WriteAllTextAsync(Path.Combine(targetDirectory, RecoveryRestoreReceipt.FileName),
            JsonSerializer.Serialize(receipt, RecoveryJson.Options));

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        await workflow.FenceHostsAsync("drill", default);
        var (decision, _) = await workflow.ResumeAsync(true, false, false, null, "drill", default);
        Assert.Contains(decision.Blockers, item => item.Code == "identity-comparison-failed");
        Assert.Equal(TaskServerMode.Maintenance, target.Mode);
    }

    [Theory]
    [InlineData("other-set")]
    [InlineData("rewritten-manifest-and-receipt")]
    public async Task Resume_rejects_a_copy_that_is_not_the_set_the_target_was_restored_from(string change)
    {
        using var temp = new TempDirectory("recovery-copy-binding");
        var drill = await CaptureAsync(temp.Path);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        Assert.True((await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);
        var (before, _) = await workflow.ResumeAsync(true, false, true, null, "drill", default);
        Assert.True(before.Allowed, string.Join("; ", before.Blockers.Select(item => item.Code)));

        if (change == "other-set")
        {
            // Another valid, self-consistent recovery set of the same installation replaces the restored one.
            drill.Clock.Advance(TimeSpan.FromMinutes(1));
            var source = Workflow(drill.Source, drill.SourceDirectory, drill.Clock);
            var other = await source.CaptureAsync(new RecoveryCustodyDeclaration("inst_drill"), "drill", default);
            var otherCopy = await source.CopyAsync(other.DataSet.BackupId, Path.Combine(temp.Path, "offhost-other"), default);
            Directory.Delete(drill.CopyRoot, recursive: true);
            CopyDirectory(otherCopy.Destination, drill.CopyRoot);
        }
        else
        {
            // The manifest drops its Git refs and the copy receipt is rewritten to match, so the copy is
            // self-consistent; only the restore receipt still knows which manifest was restored.
            var manifestPath = Path.Combine(drill.CopyRoot, RecoveryWorkflow.ManifestFile);
            var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
            manifest["repositories"] = new JsonArray();
            await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
            var receiptPath = Path.Combine(drill.CopyRoot, RecoveryWorkflow.CopyReceiptFile);
            var copyReceipt = JsonNode.Parse(await File.ReadAllTextAsync(receiptPath))!;
            copyReceipt["manifestSha256"] = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(manifestPath)));
            await File.WriteAllTextAsync(receiptPath, copyReceipt.ToJsonString());
        }

        var verification = await workflow.VerifyCopyAsync(drill.CopyRoot, null, true, default);
        Assert.True(verification.Report.RestoreAllowed, string.Join("; ", verification.Report.Findings.Select(item => item.Code)));
        var (decision, _) = await workflow.ResumeAsync(true, false, false, null, "drill", default);
        Assert.Contains(decision.Blockers, item => item.Code == "recovery-copy-mismatch");
        Assert.Equal(TaskServerMode.Maintenance, target.Mode);
    }

    [Fact]
    public async Task Resume_rechecks_restored_cold_evidence_instead_of_trusting_the_receipt()
    {
        using var temp = new TempDirectory("recovery-live-recheck");
        var drill = await CaptureAsync(temp.Path);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        var restored = await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default);
        Assert.True(restored.Restored, restored.Message);

        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        await workflow.FenceHostsAsync("drill", default);

        var cold = restored.Receipt!.Comparisons.Single(item => item.Subject.StartsWith("cold ", StringComparison.Ordinal));
        var archived = Path.Combine(Options(targetDirectory).ResolveRetentionArchivePath(),
            cold.Subject["cold cold/".Length..].Replace('/', Path.DirectorySeparatorChar));
        await File.AppendAllTextAsync(archived, "changed after restore\n");

        var (decision, _) = await workflow.ResumeAsync(true, false, false, null, "drill", default);
        var blocker = Assert.Single(decision.Blockers);
        Assert.Equal("identity-comparison-failed", blocker.Code);
        Assert.Equal(cold.Subject, blocker.Subject);
        Assert.Equal(TaskServerMode.Maintenance, target.Mode);
    }

    [Fact]
    public async Task Restore_refuses_a_copy_that_changes_after_verification_and_leaves_the_target_empty()
    {
        using var temp = new TempDirectory("recovery-copy-race");
        var drill = await CaptureAsync(temp.Path);
        var member = Path.Combine(drill.CopyRoot, RecoveryWorkflow.SetDirectory, "export", "tasks.jsonl");
        var original = await File.ReadAllBytesAsync(member);
        var targetDirectory = Path.Combine(temp.Path, "target");

        // The Git probe runs after the inventory was hashed, so it stands in for a writer touching the copy.
        var racing = new RecoveryWorkflow(Store(targetDirectory, drill.Clock), Options(targetDirectory),
            new MutatingProbe(new OriginRefProbe(Http), () => File.AppendAllText(member, "{}\n")), drill.Clock);
        var result = await racing.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default);
        Assert.False(result.Restored);
        Assert.Null(result.Receipt);
        Assert.Contains(result.Report.Findings, item =>
            item.Code == "set-changed-during-restore" && item.Severity == RecoveryFindingSeverity.BlocksRestore);
        Assert.False(Directory.Exists(targetDirectory) && Directory.EnumerateFiles(targetDirectory, "*", SearchOption.AllDirectories).Any());

        await File.WriteAllBytesAsync(member, original);
        var retried = await Workflow(Store(targetDirectory, drill.Clock), targetDirectory, drill.Clock)
            .RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default);
        Assert.True(retried.Restored, retried.Message);
    }

    [Theory]
    [InlineData("manifest-json", "manifest-unreadable")]
    [InlineData("manifest-section", "manifest-unreadable")]
    [InlineData("inventory-json", "corrupted-hash")]
    public async Task Malformed_set_metadata_is_a_finding_not_a_crash(string fault, string expectedFinding)
    {
        using var temp = new TempDirectory("recovery-malformed");
        var drill = await CaptureAsync(temp.Path);
        var manifestPath = Path.Combine(drill.CopyRoot, RecoveryWorkflow.ManifestFile);
        switch (fault)
        {
            case "manifest-json":
                await File.WriteAllTextAsync(manifestPath, "{\"schema\":\"agent-studio.recovery-manifest/v1\",");
                break;
            case "manifest-section":
                var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
                manifest.Remove("dataSet");
                await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
                break;
            case "inventory-json":
                await File.WriteAllTextAsync(Path.Combine(drill.CopyRoot, RecoveryWorkflow.SetDirectory, "inventory.json"), "not json");
                break;
        }

        var targetDirectory = Path.Combine(temp.Path, "target");
        var workflow = Workflow(Store(targetDirectory, drill.Clock), targetDirectory, drill.Clock);
        var verification = await workflow.VerifyCopyAsync(drill.CopyRoot, null, true, default);
        Assert.Contains(verification.Report.Findings, item =>
            item.Code == expectedFinding && item.Severity == RecoveryFindingSeverity.BlocksRestore);
        var result = await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default);
        Assert.False(result.Restored);
        Assert.False(Directory.Exists(targetDirectory) && Directory.EnumerateFiles(targetDirectory, "*", SearchOption.AllDirectories).Any());
    }
}
