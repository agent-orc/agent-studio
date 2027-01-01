using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BranchRetentionArchiveAuthorityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "archive-retention-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-19T13:13:00Z"));
    private readonly IConfiguration _configuration;
    private readonly TaskScannerService _scanner;
    private readonly AttemptAuthorityService _authority;
    private readonly BranchRetentionBoundary _boundary;
    private readonly BranchRetentionBoundary.SweepScope _scope;
    private string Repo => Path.Combine(_root, "repo");
    private string Metadata => Path.Combine(_root, ".metadata");

    public BranchRetentionArchiveAuthorityTests()
    {
        var cards = Path.Combine(_root, "projects", "Demo");
        Directory.CreateDirectory(cards);
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Metadata);
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Demo",
            ["WatchPaths:0:Path"] = cards,
            ["WatchPaths:0:RootPath"] = Repo,
            ["WatchPaths:0:RepositoryPath"] = Repo,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _configuration);
        _scanner = new TaskScannerService(_configuration, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        _authority = new AttemptAuthorityService(_configuration, NullLogger<AttemptAuthorityService>.Instance,
            utcNow: () => _clock.GetUtcNow().UtcDateTime);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _configuration);
        var integration = new TaskIntegrationStatusService(git, settings,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<TaskIntegrationStatusService>.Instance, attemptAuthority: _authority);
        _boundary = new BranchRetentionBoundary(git, _scanner, _authority, _configuration,
            NullLogger<GitBranchRetentionService>.Instance);
        _scope = new BranchRetentionBoundary.SweepScope(integration, _ => false);
    }

    [Fact]
    public void Log_rotation_skips_completed_inventory_and_rechecks_a_new_project()
    {
        var folder = Path.Combine(_root, "projects", "Demo", "tasks", "000", "DEM-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "DEM-1", key = "DEM-1", title = "Old card", state = TaskStates.Archive
        }));
        var log = TaskPaths.CliOutputLog(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, "bounded");
        var maintenance = new CliOutputLogMaintenanceService(_scanner, _configuration,
            NullLogger<CliOutputLogMaintenanceService>.Instance, _authority, _clock);
        Assert.Equal(1, maintenance.Run().Scanned);
        Assert.Equal(0, maintenance.Run().Scanned);

        _configuration["WatchPaths:1:Name"] = "Imported";
        _configuration["WatchPaths:1:Path"] = Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;
        Assert.Equal(1, maintenance.Run().Scanned);
    }

    [Fact]
    public void BootMaintenanceRemovesExpiredShardFromSweepAuthorityAndReadCaches()
    {
        var expired = Shard("expired");
        var created = _clock.GetUtcNow().UtcDateTime.AddDays(-100);
        File.WriteAllText(expired, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            archivedAt = created,
            runAttempts = new[]
            {
                new
                {
                    attemptId = "run-expired",
                    taskKey = "DEM-3",
                    repositoryId = "Demo",
                    state = AttemptLifecycleState.Completed,
                    createdAt = created,
                    terminalAt = created,
                },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.SetLastWriteTimeUtc(expired, _clock.GetUtcNow().UtcDateTime.AddDays(-91));
        Assert.Equal(1, _authority.WarmArchiveIndex());
        Assert.Equal("DEM-3", Collect().RunTaskKeys["run-expired"]);
        Assert.Single(_authority.GetTaskProjection("DEM-3", includeArchived: true).RunAttempts);
        Assert.Equal(1, _authority.ArchiveReadCaches().Cards.Entries);
        Assert.Equal(1, _authority.ArchiveReadCaches().Shards.Entries);

        var maintenance = new CliOutputLogMaintenanceService(_scanner, _configuration,
            NullLogger<CliOutputLogMaintenanceService>.Instance, _authority, _clock);
        Assert.Equal(1, maintenance.Run().RuntimeDeleted);
        Assert.False(File.Exists(expired));

        var snapshot = Collect();
        Assert.True(snapshot.Available, snapshot.AuthorityUnavailableReason);
        Assert.Null(snapshot.ProtectionFor("task/DEM-1", new string('a', 40)));
        Assert.DoesNotContain("run-expired", snapshot.RunTaskKeys.Keys);
        Assert.DoesNotContain("run-expired", _authority.GetIndexedRunTaskKeys().Keys);
        Assert.Equal(0, _authority.ArchiveReadCaches().Cards.Entries);
        Assert.Equal(0, _authority.ArchiveReadCaches().Shards.Entries);
        Assert.Empty(_authority.GetTaskProjection("DEM-3", includeArchived: true).RunAttempts);
        Assert.Equal(0, maintenance.Run().RuntimeDeleted);
    }

    [Fact]
    public void AuthorityRefusesDifferentShardPathsEvenWhenCountsMatch()
    {
        var indexed = Shard("indexed");
        var replacement = Shard("replacement");
        File.WriteAllText(indexed, "{}");
        Assert.Equal(1, _authority.WarmArchiveIndex());
        File.Move(indexed, replacement);

        AssertUnavailable($"Archive index incomplete: indexed shard {indexed} is not on disk.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AuthorityRefusesUnindexedOrUnreadableShard(bool readable)
    {
        var path = Shard("unknown");
        if (readable) Assert.Equal(0, _authority.WarmArchiveIndex());
        File.WriteAllText(path, readable ? "{}" : "{");

        AssertUnavailable($"Archive index incomplete: shard {path} is not indexed.");
    }

    [Fact]
    public void AuthorityRefusesQuarantinedShardEvenWhenAllJsonShardsAreIndexed()
    {
        var path = Shard("current");
        File.WriteAllText(path, "{}");
        Assert.Equal(1, _authority.WarmArchiveIndex());
        var quarantined = path + ".corrupt-20260914-120000";
        File.WriteAllText(quarantined, "{");

        AssertUnavailable($"Archive index incomplete: quarantined shard {quarantined}.");
    }

    private string Shard(string name) => Path.Combine(Metadata, $"attempt-authority.archive-{name}.json");

    private BranchRetentionBoundary.Snapshot Collect() => _boundary.Collect("Demo", Repo, _scope);

    private void AssertUnavailable(string reason)
    {
        var snapshot = Collect();
        Assert.False(snapshot.Available);
        Assert.Equal(reason, snapshot.AuthorityUnavailableReason);
        Assert.Equal(BranchRetentionDecision.AuthorityUnavailable,
            snapshot.ProtectionFor("task/DEM-1", new string('a', 40)));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
