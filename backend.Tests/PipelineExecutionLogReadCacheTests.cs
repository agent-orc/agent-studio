using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The board polls call <see cref="PipelineExecutionLog.Read"/> per active card
/// on every request. Read memoizes the normalized record keyed on the file's
/// (mtime, length) so an unchanged file is not re-parsed each poll, while any
/// write (which advances the file's mtime) is observed on the very next Read.
/// </summary>
public sealed class PipelineExecutionLogReadCacheTests : IDisposable
{
    private readonly string _jobFolder;
    private readonly PipelineExecutionLog _log;

    public PipelineExecutionLogReadCacheTests()
    {
        _jobFolder = Path.Combine(Path.GetTempPath(), "pipeline-read-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_jobFolder);
        _log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_jobFolder, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void Read_UnchangedFile_ReturnsMemoizedInstanceWithoutReparsing()
    {
        _log.Begin(_jobFolder, PipelineCatalogue.Standard, project: "demo", jobId: "job-1");

        var first = _log.Read(_jobFolder);
        var second = _log.Read(_jobFolder);

        Assert.NotNull(first);
        // A re-parse would allocate a fresh record every call; the same reference
        // proves the second read was served from the mtime/length cache.
        Assert.Same(first, second);
    }

    [Fact]
    public void Read_AfterWrite_ObservesNewRecordBecauseMtimeAdvanced()
    {
        _log.Begin(_jobFolder, PipelineCatalogue.Standard, project: "demo", jobId: "job-1");
        var attemptOne = _log.Read(_jobFolder);
        Assert.Equal(1, attemptOne?.Attempt);

        // A restart rewrites pipeline-execution.json (new attempt, archived prior
        // steps): its length and mtime change, so the next Read must not serve
        // the cached attempt-one record.
        _log.Complete(_jobFolder);
        _log.EnsureRun(_jobFolder, PipelineCatalogue.Standard, project: "demo", jobId: "job-1");

        var attemptTwo = _log.Read(_jobFolder);

        Assert.NotSame(attemptOne, attemptTwo);
        Assert.Equal(2, attemptTwo?.Attempt);
    }

    [Fact]
    public void Read_MissingFile_ReturnsNull()
    {
        Assert.Null(_log.Read(_jobFolder));
    }

    /// <summary>
    /// AGT-4799: the cache held one record per job folder ever read. It now
    /// keeps the least recently used records within a byte budget; an evicted
    /// record is read from its file again with the same content.
    /// </summary>
    [Fact]
    public void Read_ManyJobFolders_StaysWithinTheByteBudget_AndRereadsAnEvictedRecord()
    {
        var folders = Enumerable.Range(0, 20)
            .Select(index => Path.Combine(_jobFolder, $"job-{index:D2}"))
            .ToList();
        var writer = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        foreach (var folder in folders)
            writer.Begin(folder, PipelineCatalogue.Standard, project: "demo", jobId: Path.GetFileName(folder));
        var oneRecord = 2 * new FileInfo(Path.Combine(folders[0], PipelineExecutionLog.FileName)).Length + 512;
        var budget = 4 * oneRecord;
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance,
            readCacheBytes: budget);

        foreach (var folder in folders) Assert.NotNull(log.Read(folder));

        var cache = log.ReadCacheStatistics();
        Assert.True(cache.UsedBytes <= budget, $"{cache.UsedBytes} bytes cached over a {budget} byte budget.");
        Assert.InRange(cache.Entries, 1, 4);
        Assert.Equal(folders.Count - cache.Entries, cache.Evictions);
        Assert.DoesNotContain(folders[0], cache.KeysOldestFirst, StringComparer.OrdinalIgnoreCase);

        var reread = log.Read(folders[0]);
        var fresh = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance)
            .Read(folders[0]);
        Assert.Equal(JsonSerializer.Serialize(fresh), JsonSerializer.Serialize(reread));
        Assert.Equal("job-00", reread!.JobId);
        Assert.Equal(cache.Misses + 1, log.ReadCacheStatistics().Misses);
        Assert.Same(reread, log.Read(folders[0]));
        Assert.True(log.ReadCacheStatistics().UsedBytes <= budget);
    }

    [Fact]
    public void BoundedCaches_ReportsTheReadCacheForTheMemoryMonitor()
    {
        _log.Begin(_jobFolder, PipelineCatalogue.Standard, project: "demo", jobId: "job-1");
        Assert.NotNull(_log.Read(_jobFolder));

        var reading = Assert.Single(_log.BoundedCaches());
        Assert.Equal(nameof(PipelineExecutionLog), reading.Owner);
        Assert.Equal(1, reading.Entries);
        Assert.True(reading.EstimatedBytes > 0);
        Assert.Equal(PipelineExecutionLog.DefaultReadCacheBytes, reading.LimitBytes);
        var counters = _log.ReadCacheStatistics();
        Assert.Equal((counters.Hits, counters.Misses, counters.Evictions),
            (reading.Hits, reading.Misses, reading.Evictions));
    }
}
