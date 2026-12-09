using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the timeline date is fixture data that is only serialized and hashed.

/// <summary>
/// AGT-4744: every index refresh hashes each changed card's core record. The
/// hash serialized into a new byte array per card, and that
/// <c>JsonSerializer.WriteBytes</c> was the allocation that met the heap limit
/// on 6 December 2026. The validator stays the same bytes; the work buffer is
/// reused per thread.
/// </summary>
public sealed class TaskCoreRecordVersionTests
{
    [Fact]
    public void Version_is_the_hash_of_the_default_json_the_record_had_before()
    {
        var record = Record(0);

        var expected = BitConverter.ToInt64(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record)), 0);

        Assert.Equal(expected, TaskCoreRecord.VersionOf(record));
        Assert.Equal(expected, record.WithDependencies(new TaskInfo { Id = record.Id }, null).Version);
    }

    [Fact]
    public void Hashing_a_refresh_worth_of_records_allocates_no_serialized_copy_per_record()
    {
        var records = Enumerable.Range(0, 200).Select(Record).ToList();
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(records[0]).Length;
        TaskCoreRecord.VersionOf(records[0]);

        var before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var record in records) TaskCoreRecord.VersionOf(record);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // A serialized copy per record would cost at least the JSON size per
        // record; what remains is the serializer's small fixed overhead.
        Assert.True(allocated < records.Count * (jsonBytes / 4),
            $"Hashing {records.Count} records allocated {allocated} bytes; one record serializes to {jsonBytes} bytes.");
    }

    [Fact]
    public void An_oversized_record_does_not_keep_its_buffer_on_the_thread()
    {
        var large = Record(1) with
        {
            Summary = new string('s', 200_000),
        };
        var expected = BitConverter.ToInt64(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(large)), 0);

        Assert.Equal(expected, TaskCoreRecord.VersionOf(large));
        // The next ordinary record still hashes to its own validator.
        var small = Record(2);
        Assert.Equal(BitConverter.ToInt64(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(small)), 0),
            TaskCoreRecord.VersionOf(small));
    }

    private static TaskCoreRecord Record(int index) => new()
    {
        Id = $"card-{index}",
        TaskKey = $"AGT-{4000 + index}",
        Key = $"AGT-{4000 + index}",
        WatchPath = "/data/workspace/projects/agent-studio",
        FolderPath = $"/data/workspace/projects/agent-studio/tasks/004/AGT-{4000 + index}",
        ProjectName = "Agent Studio",
        Title = $"Card {index}: bounded memory of the Studio API",
        State = TaskStates.Completed,
        Prompt = new TaskCoreText("ready", new string('p', 2048), 9000, "abc", "2048"),
        Status = new TaskCoreText("ready", new string('s', 1024), 4000, "def", "1024"),
        Timeline = new TaskCoreTimeline("ready",
            [new TaskCoreEvent(1, new DateTime(2026, 12, 6, 21, 0, 0, DateTimeKind.Utc), "moved", "system", null, "moved to completed")],
            120, "ghi", null),
    };
}
