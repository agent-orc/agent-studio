using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4735: the evidence directory written by deploy tooling, and a held publication that
/// becomes a visible card blocker with a bounded retry.
/// </summary>
public sealed partial class RuntimeAssetPublicationTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Catalog_written_by_deploy_tooling_publishes_a_runtime_relevant_delivery_with_a_receipt()
    {
        if (OperatingSystem.IsWindows()) return; // The release fixture is a portable sh executable.
        var (repo, origin, _, candidate) = Seed();
        var release = WriteRelease("studio-release", "studio-test", "verified");
        var artifacts = Path.Combine(_work.Path, "evidence");

        var entry = await RuntimeAssetCatalog.AddReleaseAsync(artifacts, RuntimeReaderRoles.Studio, release,
            entryPoint: "probe");

        // The identity comes from the release's own manifest, exactly as the running reader reports it.
        Assert.Equal(("studio-test", Revision, "verified"), (entry.Release, entry.Revision, entry.Integrity));
        Assert.Equal(entry.Sha256, Convert.ToHexString(SHA256.HashData(
            File.ReadAllBytes(Path.Combine(artifacts, entry.Archive)))), StringComparer.OrdinalIgnoreCase);
        var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(artifacts, RuntimeAssetCatalog.FileName)));
        var row = Assert.Single(catalog.RootElement.EnumerateArray());
        Assert.Equal(new[] { "role", "release", "revision", "integrity", "archive", "sha256", "entryPoint" },
            row.EnumerateObject().Select(property => property.Name));

        var publication = new RuntimeAssetPublication(artifacts, _work.Directory("catalog-receipts"),
            _ => Task.FromResult(new RuntimeReaderCohort([new(RuntimeReaderRoles.Studio, "live", "studio-test",
                Revision[..12], "verified", ["studio"])])), typeof(GitService).Assembly);
        var published = await CreateGit(publication).PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);

        Assert.True(published.Success, published.Error);
        Assert.NotNull(published.RuntimeCompatibilityReceipt);
        Assert.Equal(candidate, Run(origin, "rev-parse", "develop"));
    }

    [Fact]
    public async Task Catalog_rewrite_replaces_the_release_row_and_its_archive()
    {
        var artifacts = Path.Combine(_work.Path, "rewrite-evidence");
        var release = WriteRelease("rewrite-release", "studio-test", "verified");
        var first = await RuntimeAssetCatalog.AddReleaseAsync(artifacts, RuntimeReaderRoles.Studio, release, "probe");
        File.WriteAllText(Path.Combine(release, "extra.json"), "{}");
        var gate = await RuntimeAssetCatalog.RecordSshReleaseAsync(artifacts, "gate-host", "gate-1", Revision);

        var second = await RuntimeAssetCatalog.AddReleaseAsync(artifacts, RuntimeReaderRoles.Studio, release, "probe");

        Assert.NotEqual(first.Archive, second.Archive);
        Assert.Equal(second, Assert.Single(RuntimeAssetCatalog.Read(artifacts)));
        Assert.Equal(new[] { second.Archive }, Directory.GetFiles(artifacts, "*.zip").Select(Path.GetFileName));
        Assert.Equal(gate, RuntimeAssetCatalog.ReadSshReleases(artifacts)["gate-host"]);
        await Assert.ThrowsAsync<ArgumentException>(() => RuntimeAssetCatalog.AddReleaseAsync(
            "relative/evidence", RuntimeReaderRoles.Studio, release, "probe"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Publication_without_an_artifact_root_becomes_a_card_blocker_with_a_bounded_retry()
    {
        var (repo, origin, baseline, candidate) = Seed();
        var publication = new RuntimeAssetPublication(null, _work.Directory("held-receipts"),
            _ => Task.FromResult(new RuntimeReaderCohort([new(RuntimeReaderRoles.Studio, "live", "studio-test",
                Revision, "verified", ["studio"])])), typeof(GitService).Assembly);
        var git = CreateGit(publication);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 20, 32, 22, TimeSpan.Zero));
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance, timeProvider: time);
        var job = _work.Directory("held-job");

        var held = await runner.PushIntegrationBranchAsync("Fixture", "AGT-HELD", job, repo, "develop",
            approvedSha: candidate);

        Assert.Equal("runtime-compatibility-unavailable", held.Status);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
        var hold = Assert.IsType<RuntimeCompatibilityHoldRecord>(RuntimeCompatibilityHold.TryRead(job));
        var now = time.GetUtcNow().UtcDateTime;
        Assert.Equal((1, now + TimeSpan.FromSeconds(30)), (hold.Attempts, hold.NextAttemptAt));
        var blocker = Assert.IsType<AgentStudio.Shared.ParkedBlockerStatus>(
            RuntimeCompatibilityHold.ToParkedBlocker(hold, "6-completed", now));
        Assert.Equal(RuntimeCompatibilityHold.BlockerType, blocker.BlockerType);
        Assert.Equal("6-completed", blocker.Lane);
        Assert.Equal("runtime-compatibility-unavailable: Set an absolute runtime compatibility artifact directory.",
            blocker.Reason);

        // The replay waits for the backoff unless the evidence changes.
        var evidence = git.RuntimeCompatibilityEvidence();
        Assert.False(RuntimeCompatibilityHold.IsDue(hold, evidence, now + TimeSpan.FromSeconds(15)));
        Assert.True(RuntimeCompatibilityHold.IsDue(hold, evidence + ";catalog=written", now));
        Assert.True(RuntimeCompatibilityHold.IsDue(hold, evidence, hold.NextAttemptAt));

        time.Advance(TimeSpan.FromSeconds(30));
        await runner.PushIntegrationBranchAsync("Fixture", "AGT-HELD", job, repo, "develop", approvedSha: candidate);
        var again = RuntimeCompatibilityHold.TryRead(job)!;
        Assert.Equal((2, time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(1)), (again.Attempts, again.NextAttemptAt));
        Assert.Equal(hold.HeldSince, again.HeldSince);

        // A publication by another path (a batch, an operator push) ends the hold.
        Assert.Equal(candidate, again.Sha);
        Assert.False(RuntimeCompatibilityHold.IsPublished(again, git.IsAncestor));
        Run(repo, "push", "origin", $"{candidate}:refs/heads/develop");
        Run(repo, "fetch", "origin");
        Assert.True(RuntimeCompatibilityHold.IsPublished(again, git.IsAncestor));
    }

    [Fact]
    public void Held_publication_backoff_doubles_up_to_ten_minutes()
    {
        Assert.Equal(
            new double[] { 30, 60, 120, 240, 480, 600, 600 },
            new[] { 1, 2, 3, 4, 5, 6, 40 }.Select(attempt => RuntimeCompatibilityHold.Backoff(attempt).TotalSeconds));
        var now = new DateTime(2026, 12, 6, 20, 32, 22, DateTimeKind.Utc);
        Assert.True(RuntimeCompatibilityHold.IsDue(null, "any", now));
        Assert.Null(RuntimeCompatibilityHold.ToParkedBlocker(
            new RuntimeCompatibilityHoldRecord { Status = "pushed" }, "6-completed", now));
    }

    private string WriteRelease(string name, string tag, string integrity)
    {
        var release = _work.Directory(name);
        File.WriteAllText(Path.Combine(release, "probe"), "#!/bin/sh\necho '{\"Compatible\":true,\"Detail\":null}'\n");
        File.WriteAllText(Path.Combine(release, "build-manifest.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, application = "Agent Studio", tag, version = "0.0.1", commit = Revision,
            dirty = false, integrity,
        }));
        return release;
    }
}
