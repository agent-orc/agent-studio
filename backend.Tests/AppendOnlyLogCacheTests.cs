using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4796: repeated reads of the timeline ledger and the orchestrator
/// journal read only bytes appended since the previous read, unless the file
/// shrank or was replaced, and return what a fresh read returns.
/// </summary>
public sealed class AppendOnlyLogCacheTests : IDisposable
{
    private static readonly JsonSerializerOptions WriteOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly CacheCaller Caller = new("Tests", "Read");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "append-only-log-cache-" + Guid.NewGuid().ToString("N"));
    private readonly string _job;
    private readonly ITestOutputHelper _output;

    public AppendOnlyLogCacheTests(ITestOutputHelper output)
    {
        _output = output;
        _job = Path.Combine(_root, "job");
        Directory.CreateDirectory(_job);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void UnchangedTimeline_IsNotReadAgain()
    {
        var cache = new AppendOnlyLogCache();
        var timeline = Timeline(cache);
        for (var i = 0; i < 3; i++) timeline.Append(_job, "kind", "system", $"event {i}");

        var first = timeline.ReadAll(_job);
        var read = cache.BytesRead;
        Assert.Equal(new FileInfo(TimelinePath).Length, read);

        var second = timeline.ReadAll(_job);
        Assert.Equal(read, cache.BytesRead);
        Assert.Equal(first.Select(e => e.Summary), second.Select(e => e.Summary));
        Assert.NotSame(first, second);
    }

    [Fact]
    public void AppendedTimeline_ReadsOnlyTheNewBytes()
    {
        var cache = new AppendOnlyLogCache();
        var timeline = Timeline(cache);
        for (var i = 0; i < 50; i++) timeline.Append(_job, "kind", "system", $"event {i} {new string('x', 100)}");
        timeline.ReadAll(_job);
        var before = new FileInfo(TimelinePath).Length;
        var read = cache.BytesRead;

        timeline.Append(_job, "kind", "system", "appended");
        var events = timeline.ReadAll(_job);

        var appended = new FileInfo(TimelinePath).Length - before;
        // The appended bytes plus the last bytes before them, compared to detect a replacement.
        Assert.InRange(cache.BytesRead - read, appended, appended + 64);
        Assert.Equal(51, events.Count);
        Assert.Equal("appended", events[^1].Summary);
        Assert.Equal(FreshTimeline().Select(e => e.Summary), events.Select(e => e.Summary));
    }

    [Fact]
    public void TruncatedTimeline_IsReadAgainFromTheStart()
    {
        var cache = new AppendOnlyLogCache();
        var timeline = Timeline(cache);
        for (var i = 0; i < 4; i++) timeline.Append(_job, "kind", "system", $"event {i}");
        timeline.ReadAll(_job);
        var firstLine = File.ReadLines(TimelinePath).First();
        using (var stream = new FileStream(TimelinePath, FileMode.Open))
            stream.SetLength(Encoding.UTF8.GetByteCount(firstLine) + Environment.NewLine.Length + 3);
        var read = cache.BytesRead;

        var events = timeline.ReadAll(_job);

        Assert.Equal(new FileInfo(TimelinePath).Length, cache.BytesRead - read);
        Assert.Equal(["event 0"], events.Select(e => e.Summary));
    }

    [Fact]
    public void TimelineRewrittenWithTheSameLength_IsReadAgain()
    {
        var cache = new AppendOnlyLogCache();
        var timeline = Timeline(cache);
        File.WriteAllText(TimelinePath, Line("aaaa") + Line("bbbb"));
        Assert.Equal(["aaaa", "bbbb"], timeline.ReadAll(_job).Select(e => e.Summary));

        File.WriteAllText(TimelinePath, Line("cccc") + Line("dddd"));
        File.SetLastWriteTimeUtc(TimelinePath, File.GetLastWriteTimeUtc(TimelinePath).AddMinutes(5));

        Assert.Equal(["cccc", "dddd"], timeline.ReadAll(_job).Select(e => e.Summary));
    }

    [Fact]
    public void ReplacedLongerTimeline_IsReadAgainFromTheStart()
    {
        var cache = new AppendOnlyLogCache();
        var timeline = Timeline(cache);
        File.WriteAllText(TimelinePath, Line("old one") + Line("old two"));
        timeline.ReadAll(_job);
        var replacement = Path.Combine(_root, "replacement.jsonl");
        File.WriteAllText(replacement, Line("new one") + Line("new two") + Line("new three"));
        File.Move(replacement, TimelinePath, overwrite: true);
        var read = cache.BytesRead;

        var events = timeline.ReadAll(_job);

        Assert.Equal(["new one", "new two", "new three"], events.Select(e => e.Summary));
        // The comparison of the bytes before the old position failed, so the whole file was read.
        Assert.True(cache.BytesRead - read >= new FileInfo(TimelinePath).Length);
    }

    [Fact]
    public void WindowedReads_MatchTheBoundedTailReadAfterEveryAppend()
    {
        const int window = 300;
        var path = Path.Combine(_root, "window.jsonl");
        var cache = new AppendOnlyLogCache();
        var key = "test:" + path;
        // A byte-order mark, CRLF rows, a blank row, a torn row completed
        // later, and a row longer than the window.
        var writes = new List<string> { "﻿" + "{\"n\":0}\n", "{\"n\":1}\r\n\n", "{\"n\":2", "}\n" };
        for (var i = 3; i < 40; i++)
            writes.Add(i == 20 ? "{\"long\":\"" + new string('y', 400) + "\"}\n" : $"{{\"n\":{i},\"pad\":\"{new string('z', i % 7 * 9)}\"}}\n");
        writes.Add("{\"n\":40,\"torn\"");

        File.WriteAllText(path, "");
        foreach (var write in writes)
        {
            File.AppendAllText(path, write, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var expected = BoundedFileRead.ReadTailLines(path, window, out var truncated)
                .Where(line => !string.IsNullOrWhiteSpace(line)).ToList();

            var actual = cache.Read(key, [new LogPart(path)], window, line => line, Caller);
            var again = cache.Read(key, [new LogPart(path)], window, line => line, Caller);

            Assert.Equal(expected, actual.Rows);
            Assert.Equal(truncated, actual.Truncated);
            Assert.Equal(expected, again.Rows);
            // A smaller window is served from the same cached rows.
            Assert.Equal(BoundedFileRead.ReadTailLines(path, window / 2).Where(line => !string.IsNullOrWhiteSpace(line)),
                cache.Read(key, [new LogPart(path)], window / 2, line => line, Caller).Rows);
        }
        Assert.True(cache.BytesRead < writes.Sum(w => Encoding.UTF8.GetByteCount(w)) * 3);
    }

    [Fact]
    public void ByteBudget_EvictsTheLeastRecentlyUsedLogAndSkipsAnOversizedOne()
    {
        var paths = Enumerable.Range(0, 3).Select(i => Path.Combine(_root, $"log-{i}.jsonl")).ToArray();
        foreach (var path in paths)
            File.WriteAllText(path, string.Concat(Enumerable.Range(0, 10).Select(i => $"{{\"n\":{i}}}\n")));
        var probe = new AppendOnlyLogCache(long.MaxValue);
        Read(probe, paths[0]);
        var estimate = probe.Statistics().UsedBytes;

        var cache = new AppendOnlyLogCache(2 * estimate + estimate / 2);
        Read(cache, paths[0]);
        Read(cache, paths[1]);
        Read(cache, paths[2]);
        var statistics = cache.Statistics();
        Assert.InRange(statistics.UsedBytes, 0, cache.Statistics().BudgetBytes);
        Assert.Equal(["test:" + paths[1], "test:" + paths[2]], statistics.KeysOldestFirst);

        var read = cache.BytesRead;
        Read(cache, paths[2]);
        Assert.Equal(read, cache.BytesRead);
        Read(cache, paths[0]);
        Assert.Equal(read + new FileInfo(paths[0]).Length, cache.BytesRead);

        var small = new AppendOnlyLogCache(estimate - 1);
        Read(small, paths[0]);
        Read(small, paths[0]);
        Assert.Equal(2 * new FileInfo(paths[0]).Length, small.BytesRead);
        Assert.Equal(0, small.Statistics().Entries);
    }

    [Fact]
    public void BudgetIsConfigurable()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AppendOnlyLogCache.BudgetBytesKey] = "1234",
        }).Build();
        Assert.Equal(1234, new AppendOnlyLogCache(configuration).Statistics().BudgetBytes);
        Assert.Equal(AppendOnlyLogCache.DefaultBudgetBytes, new AppendOnlyLogCache().Statistics().BudgetBytes);
    }

    [Fact]
    public void OrchestratorJournal_RepeatedReadsReadOnlyAppendedBytes()
    {
        const int limit = 256;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WorkspaceArtifacts:MaximumFileBytes"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build();
        var project = Path.Combine(_root, "project");
        var cache = new AppendOnlyLogCache();
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, configuration, cache);
        for (var i = 0; i < 6; i++)
            Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = $"entry {i} {new string('x', 60)}" }));
        var directory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        Assert.True(Directory.GetFiles(directory, "*.jsonl").Length > 1);

        var first = journal.Read(project);
        var read = cache.BytesRead;
        Assert.Equal(JournalBytes(directory), read);
        Assert.Equal(first.Select(e => e.Summary), journal.Read(project).Select(e => e.Summary));
        Assert.Equal(read, cache.BytesRead);

        var before = JournalBytes(directory);
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "appended " + new string('y', 300) }));
        var after = journal.Read(project);

        var appended = JournalBytes(directory) - before;
        Assert.InRange(cache.BytesRead - read, appended, appended + 64);
        var fresh = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, configuration, new AppendOnlyLogCache());
        Assert.Equal(fresh.Read(project).Select(e => e.Summary), after.Select(e => e.Summary));
        Assert.Equal(7, after.Count);
    }

    [Fact]
    public void OrchestratorJournal_MissingSegmentOfAnArtifactCheckoutBreaksTheSpanningRecord()
    {
        var project = Path.Combine(_root, "checkout");
        var directory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, OrchestratorLog.IndexName), "3");
        File.WriteAllText(Path.Combine(directory, OrchestratorLog.SegmentName(1)), Entry("one") + "{\"summary\":\"spa");
        File.WriteAllText(Path.Combine(directory, OrchestratorLog.SegmentName(3)), "nned\"}\n" + Entry("three"));
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, logCache: new AppendOnlyLogCache());

        Assert.Equal(["one", "three"], journal.Read(project).Select(e => e.Summary));

        File.WriteAllText(Path.Combine(directory, OrchestratorLog.SegmentName(2)), "");
        Assert.Equal(["one", "spanned", "three"], journal.Read(project).Select(e => e.Summary));
    }

    /// <summary>
    /// AGT-4821: the live Agent Studio journal (18.8 MB in four segments) is
    /// estimated above the old 32 MiB budget and was parsed whole on every
    /// read. With the default budget a second read reads no segment bytes and
    /// an append reads only the new bytes. Also the status.md measurement.
    /// </summary>
    [Fact]
    public void OrchestratorJournalAboveTheOldBudget_IsServedFromTheCache()
    {
        const long OldBudgetBytes = 32L * 1024 * 1024;
        var project = Path.Combine(_root, "large");
        var directory = WriteJournal(project, segments: 4, segmentBytes: 4_700_000);
        var length = JournalBytes(directory);
        Assert.True(length > 18_000_000);

        // The read before AGT-4821: the journal does not fit the old budget.
        var old = new AppendOnlyLogCache(OldBudgetBytes);
        var oldJournal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, logCache: old);
        oldJournal.Read(project);
        var oldAllocated = GC.GetAllocatedBytesForCurrentThread();
        var oldCount = oldJournal.Read(project).Count;
        oldAllocated = GC.GetAllocatedBytesForCurrentThread() - oldAllocated;
        Assert.Equal(2 * length, old.BytesRead);
        Assert.Equal(0, old.Statistics().Entries);

        var cache = new AppendOnlyLogCache();
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, logCache: cache);
        var first = journal.Read(project);
        Assert.Equal(length, cache.BytesRead);
        Assert.InRange(cache.Statistics().UsedBytes, OldBudgetBytes + 1, cache.Statistics().BudgetBytes);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var second = journal.Read(project);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(length, cache.BytesRead);
        Assert.Equal(oldCount, second.Count);
        Assert.Equal(first.Select(e => e.Summary), second.Select(e => e.Summary));
        _output.WriteLine($"journal bytes: {length}; entries: {second.Count}; estimate: {cache.Statistics().UsedBytes}");
        _output.WriteLine($"second read, old 32 MiB budget: bytes read {length}, allocated {oldAllocated}");
        _output.WriteLine($"second read, default budget: bytes read 0, allocated {allocated}");
        Assert.True(allocated < oldAllocated / 10);

        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "appended" }));
        var appended = JournalBytes(directory) - length;
        var after = journal.Read(project);
        Assert.InRange(cache.BytesRead - length, appended, appended + 64);
        Assert.Equal(second.Count + 1, after.Count);
        Assert.Equal("appended", after[^1].Summary);
    }

    [Fact]
    public void OrchestratorJournal_ReadLatestReadsABoundedTail()
    {
        var project = Path.Combine(_root, "tail");
        var directory = WriteJournal(project, segments: 2, segmentBytes: 3_000_000);
        var all = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, logCache: new AppendOnlyLogCache()).Read(project);

        var cache = new AppendOnlyLogCache();
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, logCache: cache);
        var latest = journal.ReadLatest(project, 10);
        Assert.Equal(all.TakeLast(10).Select(e => e.Summary), latest.Select(e => e.Summary));
        Assert.InRange(cache.BytesRead, 1, OrchestratorLog.RecentWindowBytes);
        var read = cache.BytesRead;
        Assert.Equal(latest.Select(e => e.Summary), journal.ReadLatest(project, 10).Select(e => e.Summary));
        Assert.Equal(read, cache.BytesRead);

        // More entries than the window holds: the whole journal is read.
        var many = journal.ReadLatest(project, all.Count);
        Assert.Equal(all.Select(e => e.Summary), many.Select(e => e.Summary));
        Assert.Equal(read + JournalBytes(directory), cache.BytesRead);
        // A cached whole read serves the tail without reading.
        Assert.Equal(latest.Select(e => e.Summary), journal.ReadLatest(project, 10).Select(e => e.Summary));
        Assert.Equal(read + JournalBytes(directory), cache.BytesRead);
    }

    /// <summary>Segments of about 800-byte entries, the live journal's average.</summary>
    private static string WriteJournal(string project, int segments, int segmentBytes)
    {
        var directory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        Directory.CreateDirectory(directory);
        var n = 0;
        for (var number = 1; number <= segments; number++)
        {
            using var writer = new StreamWriter(Path.Combine(directory, OrchestratorLog.SegmentName(number)), append: false,
                new UTF8Encoding(false));
            while (writer.BaseStream.Length < segmentBytes)
            {
                writer.Write(JsonSerializer.Serialize(new OrchestratorLogEntry
                {
                    Kind = OrchestratorLogKinds.Decision,
                    Topic = OrchestratorLogTopics.TaskPicked,
                    Summary = $"entry {n}",
                    Reasoning = new string('r', 600 + n % 7 * 20),
                    JobId = $"AGT-{n++}",
                }, WriteOpts) + "\n");
                writer.Flush();
            }
        }
        File.WriteAllText(Path.Combine(directory, OrchestratorLog.IndexName), segments.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return directory;
    }

    /// <summary>The status.md measurement: 100 reads of an unchanged 5 MB ledger.</summary>
    [Fact]
    public void HundredReadsOfAnUnchangedFiveMegabyteTimeline_ReadItOnce()
    {
        using (var writer = new StreamWriter(TimelinePath, append: false, new UTF8Encoding(false)))
            for (var i = 0; writer.BaseStream.Length < 5 * 1024 * 1024; i++)
                writer.Write(Line($"event {i} {new string('x', 160)}"));
        var length = new FileInfo(TimelinePath).Length;

        // The read before AGT-4796: the bounded tail read parsed on every call.
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var previousCount = 0;
        for (var i = 0; i < 100; i++)
            previousCount = BoundedFileRead.ReadTailLines(TimelinePath, BoundedFileRead.LedgerBytes)
                .Select(line => JsonSerializer.Deserialize<TimelineEvent>(line)).Count();
        var previousAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var (uncachedBytes, uncachedAllocated, uncachedCount) = HundredReads(new AppendOnlyLogCache(0));
        var (cachedBytes, cachedAllocated, cachedCount) = HundredReads(new AppendOnlyLogCache());

        _output.WriteLine($"file bytes: {length}; events: {cachedCount}");
        _output.WriteLine($"previous bounded tail read: bytes read {100 * length}, allocated {previousAllocated}");
        _output.WriteLine($"without cache: bytes read {uncachedBytes}, allocated {uncachedAllocated}");
        _output.WriteLine($"with cache: bytes read {cachedBytes}, allocated {cachedAllocated}");
        Assert.Equal(100 * length, uncachedBytes);
        Assert.Equal(length, cachedBytes);
        Assert.Equal(uncachedCount, cachedCount);
        Assert.Equal(previousCount, cachedCount);
        Assert.True(cachedAllocated < uncachedAllocated / 10);
    }

    private (long BytesRead, long Allocated, int Events) HundredReads(AppendOnlyLogCache cache)
    {
        var timeline = Timeline(cache);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var events = 0;
        for (var i = 0; i < 100; i++) events = timeline.ReadAll(_job).Count;
        return (cache.BytesRead, GC.GetAllocatedBytesForCurrentThread() - allocated, events);
    }

    private string TimelinePath
    {
        get
        {
            Directory.CreateDirectory(TaskPaths.LogsDir(_job));
            return TaskPaths.TimelineLog(_job);
        }
    }

    private static TimelineLog Timeline(AppendOnlyLogCache cache) =>
        new(NullLogger<TimelineLog>.Instance, logCache: cache);

    private List<TimelineEvent> FreshTimeline() => Timeline(new AppendOnlyLogCache()).ReadAll(_job);

    private static void Read(AppendOnlyLogCache cache, string path) =>
        cache.Read("test:" + path, [new LogPart(path)], long.MaxValue, line => line, Caller);

    private static long JournalBytes(string directory) =>
        Directory.GetFiles(directory, "*.jsonl").Sum(file => new FileInfo(file).Length);

    private static string Line(string summary) =>
        JsonSerializer.Serialize(new TimelineEvent { Kind = "kind", Summary = summary }, WriteOpts) + "\n";

    private static string Entry(string summary) =>
        JsonSerializer.Serialize(new OrchestratorLogEntry { Summary = summary }, WriteOpts) + "\n";
}
