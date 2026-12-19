using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json;

using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TestSupport;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed partial class TaskIntegrationStatusServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_ManyCards_ReadsOriginOncePerRepository(bool hasOrigin)
    {
        var repo = SeedDevelopMainRepo();
        if (hasOrigin)
            Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/shared.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var jobs = Enumerable.Range(0, 180)
            .Select(index => Job("origin-batch-" + index, "AGT-" + index, project, repo, log,
                commits: [Commit(anchor)]))
            .ToArray();

        // Prime ancestry/root caches and the origin store. Another unchanged
        // projection then needs no spawn at all (AGT-3083): the stored origin
        // stays valid while Git's contributing config files are unchanged.
        service.BuildLookup([jobs[0]]);
        using var telemetry = GitProcessTelemetry.BeginRequest(
            "origin-batch-regression", NullLogger.Instance, includeNested: true);
        var lookup = service.BuildLookup(jobs);

        Assert.Equal(jobs.Length, lookup.Count);
        Assert.All(lookup.Values, status => Assert.Equal(IntegrationStatuses.Integrated, status.Status));
        Assert.Equal(0, GitProcessTelemetry.CurrentTally()!.Value.Spawns);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_NextProjectionObservesOriginAddChangeAndRemoval()
    {
        var repo = SeedDevelopMainRepo();
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var job = Job("origin-change", "AGT-ORIGIN", project, repo, log, commits: [Commit(anchor)]);
        string ProjectedRepository() => Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository;

        Assert.Equal("repository", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/first.git").Code);
        Assert.Equal("first", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote set-url origin https://example.invalid/other.git").Code);
        Assert.Equal("other", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote remove origin").Code);
        Assert.Equal("repository", ProjectedRepository());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_NextProjectionObservesIncludedOriginConfiguration()
    {
        var repo = SeedDevelopMainRepo();
        var included = Path.Combine(_tempDir, "included-origin.config");
        File.WriteAllText(included, "[remote \"origin\"]\n\turl = https://example.invalid/first.git\n");
        Assert.Equal(0, RunGit(repo, $"config include.path \"{included}\"").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var job = Job("included-origin", "AGT-INCLUDE", project, repo, log, commits: [Commit(anchor)]);
        string ProjectedRepository() => Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository;

        Assert.Equal("first", ProjectedRepository());
        // The repository config and refs do not change. A cache based only on
        // their timestamps would miss this external Git configuration update.
        File.WriteAllText(included, "[remote \"origin\"]\n\turl = https://example.invalid/other.git\n");
        Assert.Equal("other", ProjectedRepository());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_TwoLookups_CaptureTheConfigOnce()
    {
        var repo = SeedDevelopMainRepo();
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/first.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var (store, captures) = CountingOriginStore();
        var service = BuildService(repo, out var project, out var log, originStore: store);
        var job = Job("origin-store", "AGT-STORE", project, repo, log, commits: [Commit(anchor)]);

        Assert.Equal("first", Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository);
        Assert.Equal("first", Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository);

        Assert.Equal(1, captures());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_ChangedOrigin_CapturesExactlyOnceMoreAndReadsTheNewOrigin()
    {
        var repo = SeedDevelopMainRepo();
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/first.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var (store, captures) = CountingOriginStore();
        var service = BuildService(repo, out var project, out var log, originStore: store);
        var job = Job("origin-store-change", "AGT-STORE-CHANGE", project, repo, log, commits: [Commit(anchor)]);
        string ProjectedRepository() => Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository;

        Assert.Equal("first", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote set-url origin https://example.invalid/other.git").Code);
        Assert.Equal("other", ProjectedRepository());
        Assert.Equal("other", ProjectedRepository());

        Assert.Equal(2, captures());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_SeededFromAnIndexCapture_NeedsNoCaptureInsideTheLookup()
    {
        var repo = SeedDevelopMainRepo();
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/indexed.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var (store, captures) = CountingOriginStore();
        var service = BuildService(repo, out var project, out var log, originStore: store);
        // What GitStateIndexService publishes from its own index run or sweep.
        store.Publish(repo, GitConfigSignature.Capture(repo));
        var job = Job("origin-store-indexed", "AGT-STORE-INDEXED", project, repo, log, commits: [Commit(anchor)]);

        Assert.Equal("indexed", Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository);
        Assert.Equal(0, captures());
    }

    [Fact]
    public void OriginStore_FailedCapture_ReadsNullAndIsNotStored()
    {
        var calls = 0;
        var store = new GitOriginStore(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new IOException("repository-config-unavailable");
        });
        var root = Path.Combine(_tempDir, "missing-repository");

        Assert.Null(store.ReadOrigin(root));
        Assert.Null(store.ReadOrigin(root));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_MissingOrigin_IsStoredLikeAnyOtherCapture()
    {
        var repo = SeedDevelopMainRepo();
        var (store, captures) = CountingOriginStore();

        Assert.Null(store.ReadOrigin(repo));
        Assert.Null(store.ReadOrigin(repo));
        Assert.Equal(1, captures());
    }
}
