using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Git;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4805: runtime asset publication observes Studio's real reader cohort
/// after a review service restart handed running reviews to a new instance.
/// </summary>
public sealed partial class RuntimeAssetPublicationTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_with_adopted_reviews_publishes_with_the_recorded_worker_release(bool olderWorker)
    {
        if (OperatingSystem.IsWindows()) return; // The release fixture is a portable sh executable.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 57, 0, TimeSpan.Zero));
        var fixture = AdoptedReviewFixture.Create(_work.Directory("authority"), clock,
            olderWorker ? StudioRuntimeReadersAdoptionTests.Older : StudioRuntimeReadersAdoptionTests.Current);
        var (repo, origin, _, candidate) = Seed();

        var publication = AdoptionPublication(fixture);
        var result = await CreateGit(publication).PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);

        Assert.True(result.Success, result.Error);
        Assert.Equal(candidate, Run(origin, "rev-parse", "develop"));
        Assert.NotNull(result.RuntimeCompatibilityReceipt);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_review_lease_of_an_unknown_reader_still_refuses_publication()
    {
        if (OperatingSystem.IsWindows()) return;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 57, 0, TimeSpan.Zero));
        var fixture = AdoptedReviewFixture.Create(_work.Directory("authority"), clock, workerRelease: null, adopt: false);
        var (repo, origin, baseline, candidate) = Seed();

        var result = await CreateGit(AdoptionPublication(fixture))
            .PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);

        Assert.Equal("runtime-compatibility-unavailable", result.Status);
        Assert.Contains(StudioRuntimeReadersAdoptionTests.OldInstance, result.Error);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
    }

    /// <summary>A catalog with the Studio release and both runner releases, each probing compatible.</summary>
    private RuntimeAssetPublication AdoptionPublication(AdoptedReviewFixture fixture)
    {
        var artifacts = _work.Directory("adoption-artifacts");
        var archive = Path.Combine(artifacts, "compatible.zip");
        if (!File.Exists(archive))
        {
            using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
            using var script = new StreamWriter(zip.CreateEntry("probe").Open());
            script.WriteLine("#!/bin/sh");
            script.WriteLine("echo '{\"Compatible\":true,\"Detail\":null}'");
        }
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive)));
        File.WriteAllText(Path.Combine(artifacts, "catalog.json"), JsonSerializer.Serialize(new object[]
        {
            new { role = RuntimeReaderRoles.Studio, release = "studio-test", revision = StudioRuntimeReadersAdoptionTests.Revision,
                integrity = "verified", archive = "compatible.zip", sha256, entryPoint = "probe" },
            new { role = RuntimeReaderRoles.Runner, release = StudioRuntimeReadersAdoptionTests.Current.ReleaseId,
                revision = StudioRuntimeReadersAdoptionTests.Revision, archive = "compatible.zip", sha256, entryPoint = "probe" },
            new { role = RuntimeReaderRoles.Runner, release = StudioRuntimeReadersAdoptionTests.Older.ReleaseId,
                revision = StudioRuntimeReadersAdoptionTests.OlderRevision, archive = "compatible.zip", sha256, entryPoint = "probe" },
        }));
        return new RuntimeAssetPublication(artifacts, _work.Directory("adoption-receipts"),
            fixture.Readers.ReadAsync, typeof(GitService).Assembly);
    }
}
