using System.Text.Json;
using AgentStudio.Integration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5411: every index pass asks each accepted card for its publication
/// blocker. The pipeline logs of all accepted cards exceed the read cache, so
/// each pass parsed all of them again. A pass now parses only changed logs.
/// </summary>
public sealed class TaskIndexPublicationBlockerTests : IDisposable
{
    private const long LogCacheBytes = 1024 * 1024;
    private const string Unavailable = RuntimeAssetPublicationPolicy.EvidenceUnavailable;
    private const string Changed = RuntimeAssetPublicationPolicy.EvidenceChanged;
    private static readonly string ShaA = new('a', 40);
    private static readonly string ShaB = new('b', 40);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "publication-blocker-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-27T08:00:00Z"));
    private readonly DateTime _settled;
    private readonly PipelineExecutionLog _writer = NewLog(PipelineExecutionLog.DefaultReadCacheBytes);
    private readonly PipelineExecutionLog _log = NewLog(LogCacheBytes);
    private readonly TaskScannerService _scanner;
    private readonly TaskIndexCache _index;

    public TaskIndexPublicationBlockerTests()
    {
        _settled = _time.GetUtcNow().UtcDateTime.AddHours(-1);
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "fixture",
            ["WatchPaths:0:Path"] = _root,
        }).Build();
        _scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config),
            pipelineLog: _log, timeProvider: _time);
        _index = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, config, _time);
        _scanner.SetIndexCache(_index);
    }

    public void Dispose()
    {
        _index.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task SecondPassOverMoreLogsThanTheReadCacheHolds_ParsesNone_AndOneChangedLogIsParsedAlone()
    {
        const int cards = 2500;
        var first = WriteCard("card-0000");
        _writer.Begin(first, PipelineCatalogue.Standard, "fixture", "card-0000");
        var log = await File.ReadAllBytesAsync(LogPath(first));
        for (var i = 0; i < cards; i++)
        {
            var folder = i == 0 ? first : WriteCard($"card-{i:D4}");
            await File.WriteAllBytesAsync(LogPath(folder), log);
            File.SetLastWriteTimeUtc(LogPath(folder), _settled);
        }
        Assert.True((long)log.Length * cards > LogCacheBytes);

        await PassAsync();
        Assert.Equal(cards, _log.ReadCacheStatistics().Misses);
        Assert.Equal(cards, Reading().Entries);

        var reads = LogReads();
        await PassAsync();
        Assert.Equal(reads, LogReads());

        var changed = Path.Combine(_root, TaskStates.Completed, "card-1234");
        RecordPush(changed, Failed(Unavailable, "No catalog."), _settled.AddMinutes(1));
        var parsed = _log.ReadCacheStatistics().Misses;
        await PassAsync();

        Assert.Equal(parsed + 1, _log.ReadCacheStatistics().Misses);
        var blocker = Assert.IsType<ParkedBlockerStatus>(Blocker("card-1234"));
        Assert.Equal($"{Unavailable}: No catalog.", blocker.Reason);
        Assert.Equal(TaskStates.Completed, blocker.Lane);
        Assert.Null(Blocker("card-1235"));
    }

    [Fact]
    public async Task ShownBlocker_AgesWithoutALogRead_AndFollowsTheNextLogChange()
    {
        var folder = WriteCard("held");
        _writer.Begin(folder, PipelineCatalogue.Standard, "fixture", "held");
        RecordPush(folder, Failed(Unavailable, "No catalog."), _settled);
        await PassAsync();
        var before = Assert.IsType<ParkedBlockerStatus>(Blocker("held"));
        var reads = LogReads();

        _time.Advance(TimeSpan.FromSeconds(30));
        await PassAsync();

        var after = Assert.IsType<ParkedBlockerStatus>(Blocker("held"));
        Assert.Equal(reads, LogReads());
        Assert.Equal(before with { ParkedForSeconds = before.ParkedForSeconds + 30 }, after);

        RecordPush(folder, Failed(Changed, "Readers changed."), _settled.AddMinutes(1));
        await PassAsync();
        Assert.Equal($"{Changed}: Readers changed.", Blocker("held")?.Reason);

        RecordPush(folder, Failed(Changed, null) with { Status = PipelineStepStatus.Passed, Verdict = null },
            _settled.AddMinutes(2));
        await PassAsync();
        Assert.Null(Blocker("held"));
    }

    [Fact]
    public async Task CatalogWait_IsComputedAgain_WhenTheReviewSubjectChanged()
    {
        var folder = WriteCard("waiting");
        _writer.Begin(folder, PipelineCatalogue.Standard, "fixture", "waiting");
        RecordPush(folder, Failed(RuntimeAssetPublicationPolicy.CatalogWaiting, "No catalog.") with
        {
            Status = PipelineStepStatus.Pending, RuntimeCompatibilityStatus = Unavailable, ReviewedResultSha = ShaA,
        }, _settled);
        WriteSubject(folder, ShaA, _settled);
        await PassAsync();
        Assert.Equal($"{Unavailable}: No catalog.", Blocker("waiting")?.Reason);

        WriteSubject(folder, ShaB, _settled.AddMinutes(1));
        await PassAsync();
        Assert.Null(Blocker("waiting"));

        WriteSubject(folder, ShaA, _settled.AddMinutes(2));
        await PassAsync();
        Assert.NotNull(Blocker("waiting"));

        ReviewSubjectStore.InvalidateForNewAttempt(folder);
        await PassAsync();
        Assert.Null(Blocker("waiting"));
    }

    [Fact]
    public async Task Entry_LeavesWithTheCardFolderOrLane_AndIsReportedToTheMemoryMonitor()
    {
        foreach (var id in new[] { "stays", "deleted", "reopened" })
        {
            var folder = WriteCard(id);
            _writer.Begin(folder, PipelineCatalogue.Standard, "fixture", id);
            File.SetLastWriteTimeUtc(LogPath(folder), _settled);
        }
        await PassAsync();
        var reading = Reading();
        Assert.Equal(nameof(TaskScannerService), reading.Owner);
        Assert.Equal(3, reading.Entries);
        Assert.True(reading.EstimatedBytes > 0);

        Directory.Delete(Path.Combine(_root, TaskStates.Completed, "deleted"), recursive: true);
        await PassAsync();
        Assert.Equal(2, Reading().Entries);

        // The folder keeps its place while task.json names another lane.
        WriteCard("reopened", TaskStates.Progress);
        await PassAsync();
        Assert.Equal(1, Reading().Entries);
    }

    [Fact]
    public async Task UnreadableOrJustWrittenLog_IsNotKept()
    {
        var unreadable = WriteCard("unreadable");
        await File.WriteAllTextAsync(LogPath(unreadable), "{");
        File.SetLastWriteTimeUtc(LogPath(unreadable), _settled);
        await PassAsync();
        Assert.Equal(0, Reading().Entries);

        // Inside the timestamp granule a later write can leave the same stamp.
        var recent = WriteCard("recent");
        _writer.Begin(recent, PipelineCatalogue.Standard, "fixture", "recent");
        File.SetLastWriteTimeUtc(LogPath(recent), _time.GetUtcNow().UtcDateTime.AddMilliseconds(-500));
        _scanner.ScanJobFolder(recent, Assert.Single(_scanner.GetWatchPaths()), TaskStates.Completed);
        Assert.Equal(0, Reading().Entries);

        _time.Advance(TimeSpan.FromSeconds(1));
        _scanner.ScanJobFolder(recent, Assert.Single(_scanner.GetWatchPaths()), TaskStates.Completed);
        Assert.Equal(1, Reading().Entries);
    }

    [Fact]
    public async Task UnreadableReviewSubject_OfAWaitingCard_IsNotKept()
    {
        var folder = WriteCard("waiting");
        _writer.Begin(folder, PipelineCatalogue.Standard, "fixture", "waiting");
        RecordPush(folder, Failed(RuntimeAssetPublicationPolicy.CatalogWaiting, "No catalog.") with
        {
            Status = PipelineStepStatus.Pending, RuntimeCompatibilityStatus = Unavailable, ReviewedResultSha = ShaA,
        }, _settled);
        var subject = ReviewSubjectStore.PathFor(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(subject)!);
        await File.WriteAllTextAsync(subject, "{");
        File.SetLastWriteTimeUtc(subject, _settled);

        await PassAsync();
        Assert.Null(Blocker("waiting"));
        Assert.Equal(0, Reading().Entries);

        WriteSubject(folder, ShaA, _settled.AddMinutes(1));
        await PassAsync();
        Assert.NotNull(Blocker("waiting"));
        Assert.Equal(1, Reading().Entries);
    }

    private static PipelineExecutionLog NewLog(long cacheBytes) => new(TokenTestServices.Pricing(),
        NullLogger<PipelineExecutionLog>.Instance, readCacheBytes: cacheBytes);

    private static string LogPath(string folder) => Path.Combine(folder, PipelineExecutionLog.FileName);

    /// <summary>One index pass over every card folder.</summary>
    private async Task PassAsync()
    {
        _index.GetSnapshot();
        await _index.QueueReconciliation();
    }

    private long LogReads()
    {
        var statistics = _log.ReadCacheStatistics();
        return statistics.Hits + statistics.Misses;
    }

    private AgentStudio.Diagnostics.BoundedCacheReading Reading() => Assert.Single(_scanner.BoundedCaches());

    private ParkedBlockerStatus? Blocker(string id)
        => Assert.Single(_index.GetSnapshot(), task => task.Id == id).ParkedBlocker;

    private string WriteCard(string id, string state = TaskStates.Completed)
    {
        var folder = Path.Combine(_root, TaskStates.Completed, id);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "task.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            id, key = id.ToUpperInvariant(), title = id, state, order = 1,
            agent = "claude", ownerClientId = DefaultClientIdentity.Id,
        }));
        File.SetLastWriteTimeUtc(path, _settled);
        return folder;
    }

    private PipelineStepExecution Failed(string verdict, string? detail) => new()
    {
        StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
        Kind = StepKind.Tool,
        Status = PipelineStepStatus.Failed,
        Verdict = verdict,
        VerdictSummary = detail,
        StartedAt = _settled,
        CompletedAt = _settled,
        Attempt = 1,
    };

    private void RecordPush(string folder, PipelineStepExecution step, DateTime writtenAt)
    {
        _writer.RecordStep(folder, step);
        File.SetLastWriteTimeUtc(LogPath(folder), writtenAt);
    }

    private static void WriteSubject(string folder, string sha, DateTime writtenAt)
    {
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = "WAITING", RunAttemptId = "run-1", AttemptChainId = "chain-1", ResultSha = sha,
        });
        File.SetLastWriteTimeUtc(ReviewSubjectStore.PathFor(folder), writtenAt);
    }
}
