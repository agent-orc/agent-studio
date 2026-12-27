using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Recovery;
using Xunit;
using Xunit.Abstractions;

namespace TaskServer.Tests;

/// <summary>The full drill to an empty target, injected faults, and copy and restore refusals.</summary>
public sealed class RecoveryDrillRestoreTests(ITestOutputHelper output) : RecoveryDrillTests
{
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

    [Fact]
    public async Task Empty_target_rebuilds_from_the_retained_set_and_resumes_behind_the_gate()
    {
        using var temp = new TempDirectory("recovery-drill");
        var drill = await CaptureAsync(temp.Path);

        // A write the old authority accepts after capture: lost on restore, and later replayed by its host.
        await drill.Source.CreateTaskAsync(drill.ProjectId, new CreateTaskRequest("After capture", State: "2-ready"), "test", default);
        var lostClaim = await drill.Source.ClaimAsync(new ClaimRequest("runner-full", "runner-full:1"), "test", default);
        drill.Clock.Advance(TimeSpan.FromSeconds(90));
        var lossAt = drill.Clock.GetUtcNow().UtcDateTime;

        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var workflow = Workflow(target, targetDirectory, drill.Clock);
        var restoreTimer = Stopwatch.StartNew();
        var restored = await workflow.RestoreToEmptyAsync(drill.CopyRoot, null, lossAt, "drill", default);
        restoreTimer.Stop();

        Assert.True(restored.Restored, restored.Message);
        Assert.All(restored.Receipt!.Comparisons, item => Assert.True(item.Matches, $"{item.Subject}: {item.Expected} != {item.Actual}"));
        Assert.Contains(restored.Receipt.Comparisons, item => item.Subject.StartsWith("cold ", StringComparison.Ordinal));
        Assert.DoesNotContain(restored.Report.Findings, item => item.Code.StartsWith("git-", StringComparison.Ordinal));
        Assert.Equal(90, restored.Receipt.MeasuredRecoveryPointSeconds);
        Assert.Equal(TaskServerMode.Maintenance, target.Mode);
        Assert.Equal(drill.Source.ServerId, target.ServerId);

        // A fresh process on the restored store, as the CLI would run it.
        target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        workflow = Workflow(target, targetDirectory, drill.Clock);
        var (blocked, _) = await workflow.ResumeAsync(false, false, true, null, "drill", default);
        Assert.Contains(blocked.Blockers, item => item.Code == "old-writer-open");
        Assert.Contains(blocked.Blockers, item => item.Code == "stale-hosts-unfenced");

        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldRunnerCredential, default));
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await workflow.FenceHostsAsync("drill", default));
        Assert.Null(await target.AuthenticatePrincipalAsync(drill.OldRunnerCredential, default));

        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        var reenrolled = await workflow.ReenrolClientAsync(RunnerPrincipal, "drill", default);
        Assert.NotNull(await target.AuthenticatePrincipalAsync(reenrolled.Credential, default));

        drill.Clock.Advance(TimeSpan.FromSeconds(30));
        var (decision, receipt) = await workflow.ResumeAsync(true, false, false, null, "drill", default);
        Assert.True(decision.Allowed, string.Join("; ", decision.Blockers.Select(item => item.Code)));
        Assert.Equal(TaskServerMode.Normal, target.Mode);
        Assert.Equal(32, receipt!.MeasuredRecoveryTimeSeconds);

        // Obsolete replay: the old host reports the run the lost authority leased after capture.
        var replay = await Assert.ThrowsAnyAsync<Exception>(() => target.CompleteRunAsync(lostClaim.Run!.RunId, new CompleteRunRequest(
            "runner-full", "runner-full:1", lostClaim.Lease!.LeaseId, lostClaim.Lease.Fence,
            ExecutionOutcomeKind.LaunchFailure.ToString(), IdempotencyKey: "lost-completion", Sequence: 1), "runner-full", default));
        output.WriteLine($"obsolete replay rejected: {replay.GetType().Name}: {replay.Message}");
        Assert.True(replay is KeyNotFoundException or TaskServerConflictException or InvalidOperationException, replay.ToString());

        // Reconnect one host with a new instance and finish a canary.
        await target.RegisterRunnerAsync("runner-full",
            new RegisterRunnerRequest("runner-full", "host-full", "runner-full:2", "1.0.0", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor]), "runner-full", default);
        var canaryTask = await target.CreateTaskAsync(drill.ProjectId, new CreateTaskRequest("Recovery canary", State: "2-ready"), "drill", default);
        var canary = await target.ClaimAsync(new ClaimRequest("runner-full", "runner-full:2"), "runner-full", default);
        Assert.Equal(canaryTask.TaskId, canary.Task!.TaskId);
        var canaryBytes = Encoding.UTF8.GetBytes("recovery canary\n");
        await target.IngestArtifactAsync(canary.Run!.RunId, new ArtifactIngestRequest(
            "art-recovery-canary", "logs/canary.log", "text/plain", Convert.ToBase64String(canaryBytes),
            Convert.ToHexStringLower(SHA256.HashData(canaryBytes)), "canary-ingest", canary.Lease!.Fence), "runner-full", default);
        var work = Path.Combine(temp.Path, "work");
        var baseSha = Git(work, "rev-parse", "HEAD").Trim();
        await File.WriteAllTextAsync(Path.Combine(work, "CANARY.md"), "recovered authority completed a canary\n");
        Git(work, "add", "CANARY.md");
        Git(work, "-c", "user.name=drill", "-c", "user.email=drill@example.invalid", "commit", "-m", "recovery canary");
        var resultSha = Git(work, "rev-parse", "HEAD").Trim();
        var resultRef = FencedGitRefs.ImmutableResult(canary.Run.RunId, canary.Lease.Fence, resultSha);
        Git(work, "push", drill.Origin, $"HEAD:{resultRef}");
        var envelope = new ImmutableResultEnvelope("recovery-repo", canary.Run.RunId, baseSha, resultSha,
            resultRef, null, Convert.ToHexStringLower(SHA256.HashData(canaryBytes)));
        var digest = ResultEnvelopeDigest.Compute(envelope);
        await target.AcknowledgeResultHandoffAsync(canary.Run.RunId, new ResultHandoffRequest(
            "runner-full", "runner-full:2", canary.Lease.LeaseId, canary.Lease.Fence, 1,
            $"handoff:{canary.Run.RunId}", digest, envelope), "runner-full", default);
        var completedCanary = await target.CompleteRunAsync(canary.Run.RunId, new CompleteRunRequest(
            "runner-full", "runner-full:2", canary.Lease.LeaseId, canary.Lease.Fence, "success",
            "Recovery canary published.", digest, $"completion:{canary.Run.RunId}", 2), "runner-full", default);
        Assert.Equal("success", completedCanary.Status);
        Assert.NotNull(completedCanary.FinishedAt);
        Assert.Equal(resultSha, completedCanary.ResultSha);
        Assert.Equal(resultSha, (await new OriginRefProbe(Http).ListRemoteAsync(drill.Origin, default))![resultRef]);

        // Production state is untouched by the rehearsal.
        Assert.Equal(TaskServerMode.Normal, drill.Source.Mode);
        Assert.Equal(drill.SourceTaskCount + 1, (await drill.Source.ReadLiveRecoveryFactsAsync(default)).TaskCount);

        var report = new
        {
            schema = "agent-studio.recovery-drill-report/v1",
            manifest = receipt.ManifestId,
            setSha256 = receipt.SetSha256,
            comparisons = receipt.Comparisons.Count,
            measuredRecoveryPointSeconds = receipt.MeasuredRecoveryPointSeconds,
            measuredRecoveryPointBasis = "drill clock: loss instant minus manifest capture time",
            measuredRecoveryTimeSeconds = receipt.MeasuredRecoveryTimeSeconds,
            measuredRecoveryTimeBasis = "drill clock: loss instant to resume gate release, including scripted operator steps",
            wallClockRestoreSeconds = Math.Round(restoreTimer.Elapsed.TotalSeconds, 3),
            lostWritesAfterCapture = 1,
            canaryRun = canary.Run.RunId,
            canaryStatus = completedCanary.Status,
            canaryFinishedAt = completedCanary.FinishedAt,
            canaryResultRef = resultRef,
            canaryResultSha = resultSha,
        };
        var text = JsonSerializer.Serialize(report, RecoveryJson.Options);
        output.WriteLine(text);
        if (Environment.GetEnvironmentVariable("RECOVERY_DRILL_REPORT") is { Length: > 0 } reportPath)
            await File.WriteAllTextAsync(reportPath, text);
    }

    public static TheoryData<string, string> Faults => new()
    {
        { "missing-cold-payload", "restore-refused" },
        { "incomplete-set", "restore-refused" },
        { "corrupted-hash", "restore-refused" },
        { "schema-mismatch", "restore-refused" },
        { "git-origin-unavailable", "resume-blocked" },
        { "client-credentials-lost", "resume-blocked" },
    };

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task Injected_fault_yields_specific_guidance_and_never_touches_production(string fault, string effect)
    {
        using var temp = new TempDirectory("recovery-fault");
        var drill = await CaptureAsync(temp.Path);
        var set = Path.Combine(drill.CopyRoot, RecoveryWorkflow.SetDirectory);
        string? bundleOverride = null;
        switch (fault)
        {
            case "missing-cold-payload":
                File.Delete(Directory.EnumerateFiles(Path.Combine(set, "cold"), "*", SearchOption.AllDirectories).Single());
                break;
            case "incomplete-set":
                File.Delete(Path.Combine(set, "complete.json"));
                break;
            case "corrupted-hash":
                await File.AppendAllTextAsync(Path.Combine(set, "export", "tasks.jsonl"), "{}\n");
                break;
            case "schema-mismatch":
                var manifestPath = Path.Combine(drill.CopyRoot, RecoveryWorkflow.ManifestFile);
                var node = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
                node["store"]!["schemaVersion"] = TaskServerStore.CurrentSchemaVersion + 1;
                await File.WriteAllTextAsync(manifestPath, node.ToJsonString());
                break;
            case "git-origin-unavailable":
                Directory.Move(drill.Origin, drill.Origin + ".offline");
                break;
            case "client-credentials-lost":
                bundleOverride = Path.Combine(temp.Path, "lost-secrets.age");
                break;
        }

        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var result = await Workflow(target, targetDirectory, drill.Clock)
            .RestoreToEmptyAsync(drill.CopyRoot, bundleOverride, null, "drill", default);
        var finding = Assert.Single(result.Report.Findings, item => item.Code == fault);
        output.WriteLine($"{fault}: {finding.Guidance}");
        Assert.False(string.IsNullOrWhiteSpace(finding.Guidance));

        if (effect == "restore-refused")
        {
            Assert.False(result.Restored);
            Assert.Equal(RecoveryFindingSeverity.BlocksRestore, finding.Severity);
            Assert.False(Directory.Exists(targetDirectory) && Directory.EnumerateFileSystemEntries(targetDirectory).Any());
        }
        else
        {
            Assert.True(result.Restored, result.Message);
            Assert.Equal(RecoveryFindingSeverity.BlocksResume, finding.Severity);
            target = Store(targetDirectory, drill.Clock);
            await target.InitializeAsync();
            var workflow = Workflow(target, targetDirectory, drill.Clock);
            drill.Clock.Advance(TimeSpan.FromSeconds(1));
            await workflow.FenceHostsAsync("drill", default);
            var (decision, _) = await workflow.ResumeAsync(true, false, false, bundleOverride, "drill", default);
            Assert.False(decision.Allowed);
            Assert.Equal(TaskServerMode.Maintenance, target.Mode);
            if (fault == "git-origin-unavailable") Assert.Contains(decision.Blockers, item => item.Code == fault);
            else
            {
                Assert.Contains(decision.Blockers, item => item.Code == "secret-bundle-missing");
                Assert.Contains(decision.Blockers, item => item.Code == "client-credentials-lost");
            }
        }

        Assert.Equal(TaskServerMode.Normal, drill.Source.Mode);
        Assert.Equal(drill.SourceTaskCount, (await drill.Source.ReadLiveRecoveryFactsAsync(default)).TaskCount);
    }

    [Fact]
    public async Task Copy_and_restore_refuse_non_empty_targets()
    {
        using var temp = new TempDirectory("recovery-nonempty");
        var drill = await CaptureAsync(temp.Path);
        var source = Workflow(drill.Source, drill.SourceDirectory, drill.Clock);
        await Assert.ThrowsAsync<IOException>(() => source.CopyAsync(drill.BackupId, Path.GetDirectoryName(drill.CopyRoot)!, default));

        var targetDirectory = Path.Combine(temp.Path, "occupied");
        Directory.CreateDirectory(targetDirectory);
        await File.WriteAllTextAsync(Path.Combine(targetDirectory, "keep.txt"), "existing");
        var target = Store(targetDirectory, drill.Clock);
        await Assert.ThrowsAsync<IOException>(() =>
            Workflow(target, targetDirectory, drill.Clock).RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default));
        Assert.Equal("existing", await File.ReadAllTextAsync(Path.Combine(targetDirectory, "keep.txt")));
    }

    [Fact]
    public async Task Copy_refuses_destination_inside_source_set_without_changing_backup()
    {
        using var temp = new TempDirectory("recovery-copy-contained");
        var drill = await CaptureAsync(temp.Path);
        var workflow = Workflow(drill.Source, drill.SourceDirectory, drill.Clock);
        var setRoot = drill.Source.FullBackupSetPath(drill.BackupId);
        var before = Directory.EnumerateFileSystemEntries(setRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(setRoot, path)).Order(StringComparer.Ordinal).ToArray();

        foreach (var destinationRoot in new[] { setRoot, Path.Combine(setRoot, "sub") })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                workflow.CopyAsync(drill.BackupId, destinationRoot, default));
            Assert.Contains(setRoot, error.Message);
            Assert.Contains(Path.Combine(destinationRoot, drill.BackupId), error.Message);
        }

        Assert.False(Directory.Exists(Path.Combine(setRoot, drill.BackupId)));
        var after = Directory.EnumerateFileSystemEntries(setRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(setRoot, path)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(before, after);
        Assert.True((await drill.Source.VerifyFullBackupAsync(drill.BackupId, default)).Verified);
    }

    [Fact]
    public async Task Interrupted_copy_removes_incomplete_destination_and_preserves_source_set()
    {
        using var temp = new TempDirectory("recovery-copy-interrupted");
        var drill = await CaptureAsync(temp.Path);
        var destinationRoot = Path.Combine(temp.Path, "interrupted-offhost");
        var failing = new RecoveryWorkflow(drill.Source, Options(drill.SourceDirectory), new OriginRefProbe(Http), drill.Clock)
        {
            AfterCopiedFile = _ => throw new IOException("simulated interrupted copy"),
        };

        await Assert.ThrowsAsync<IOException>(() => failing.CopyAsync(drill.BackupId, destinationRoot, default));

        Assert.False(Directory.Exists(Path.Combine(destinationRoot, drill.BackupId)));
        Assert.True((await drill.Source.VerifyFullBackupAsync(drill.BackupId, default)).Verified);
    }

    [Fact]
    public async Task Interrupted_restore_copy_leaves_target_empty_for_retry()
    {
        using var temp = new TempDirectory("recovery-restore-copy-interrupted");
        var drill = await CaptureAsync(temp.Path);
        var targetDirectory = Path.Combine(temp.Path, "target");
        var target = Store(targetDirectory, drill.Clock);
        var failing = new RecoveryWorkflow(target, Options(targetDirectory), new OriginRefProbe(Http), drill.Clock)
        {
            AfterCopiedFile = _ => throw new IOException("simulated interrupted restore copy"),
        };

        await Assert.ThrowsAsync<IOException>(() =>
            failing.RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default));

        Assert.False(Directory.Exists(targetDirectory) && Directory.EnumerateFiles(targetDirectory, "*", SearchOption.AllDirectories).Any());
        Assert.True((await drill.Source.VerifyFullBackupAsync(drill.BackupId, default)).Verified);
    }

    [Fact]
    public async Task Copy_refuses_symlink_into_source_set()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory("recovery-copy-link");
        var drill = await CaptureAsync(temp.Path);
        var setRoot = drill.Source.FullBackupSetPath(drill.BackupId);
        var link = Path.Combine(temp.Path, "set-link");
        Directory.CreateSymbolicLink(link, setRoot);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Workflow(drill.Source, drill.SourceDirectory, drill.Clock).CopyAsync(drill.BackupId, link, default));
        Assert.False(Directory.Exists(Path.Combine(setRoot, drill.BackupId)));
        Assert.True((await drill.Source.VerifyFullBackupAsync(drill.BackupId, default)).Verified);
    }
}
