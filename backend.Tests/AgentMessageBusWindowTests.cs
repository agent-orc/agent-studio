using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4799: the bus projection held every message ever written and copied
/// the whole list on each append. It now keeps a recent window of day files
/// as an immutable list and reads older day files from disk when a read needs
/// them. These tests pin the window bounds, that every read still answers
/// the whole history, and that an append no longer copies the list.
/// </summary>
public sealed class AgentMessageBusWindowTests : IDisposable
{
    private const string Project = "agent-taskboard";
    private static readonly DateTime FirstDay = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    // clock-independent: a fixed "today" for the window anchor, not a wall-clock comparison.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "bus-window-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); }
        catch { /* best-effort */ }
    }

    [Fact]
    public async Task A_hot_store_keeps_only_the_recent_days_and_every_read_still_answers_the_whole_history()
    {
        var store = NewStore(windowDays: 2, windowMessages: 1_000);
        var written = new List<AgentMessage>();
        for (var day = 0; day < 5; day++)
        {
            for (var index = 0; index < 4; index++)
            {
                var message = Message(day, index);
                written.Add(message);
                await store.AppendAsync(_workspace, message);
            }
            // Loaded before the first append, so later appends update it in place.
            if (day == 0) Assert.Equal(4, store.WarmProject(_workspace, Project));
        }

        var window = Window(store);
        Assert.Equal(8, window.Entries);
        Assert.Equal(1_000, window.LimitEntries);
        AssertWholeHistory(store, written);
    }

    [Fact]
    public async Task Restart_after_a_torn_row_keeps_the_next_acknowledged_message()
    {
        var before = WriteDays(1, 1).Single();
        File.AppendAllText(DayFile(0), "{\"id\":\"unfinished");
        var store = NewStore(2, 100);
        Assert.Equal(1, store.WarmProject(_workspace, Project));

        var next = Message(0, 1);
        await store.AppendAsync(_workspace, next);
        Assert.NotNull(store.GetById(_workspace, Project, next.Id));

        var restarted = NewStore(2, 100);
        Assert.Equal([before.Id, next.Id], restarted.Recent(_workspace, Project, 10).Select(m => m.Id));
    }

    [Fact]
    public async Task Restart_and_redelivery_keep_one_message_and_a_middle_range_crosses_day_boundaries()
    {
        var written = WriteDays(60, 100);
        var middle = written[3_050];
        var store = NewStore(2, 1000);
        await store.AppendAsync(_workspace, middle);

        var restarted = NewStore(2, 1000);
        var range = new AgentMessageQuery(Since: written[2_950].CreatedAt, Until: written[3_150].CreatedAt);
        Assert.Equal(written.Skip(2_950).Take(201).Select(m => m.Id),
            restarted.Query(_workspace, Project, range).Select(m => m.Id));
    }

    [Fact]
    public void A_cold_store_parses_only_the_window_days_and_reads_older_days_on_demand()
    {
        var written = WriteDays(days: 5, perDay: 4);
        var store = NewStore(windowDays: 2, windowMessages: 1_000);

        Assert.Equal(8, store.WarmProject(_workspace, Project));
        Assert.Equal(0, History(store).Entries);
        AssertWholeHistory(store, written);
        Assert.Equal(3, History(store).Entries);
    }

    [Fact]
    public void A_window_over_its_message_limit_drops_whole_oldest_days_but_keeps_the_newest()
    {
        var written = WriteDays(days: 3, perDay: 6);
        var store = NewStore(windowDays: 30, windowMessages: 10);

        Assert.Equal(6, store.WarmProject(_workspace, Project));
        AssertWholeHistory(store, written);

        var crowded = WriteDays(days: 1, perDay: 25, firstDay: 3);
        var single = NewStore(windowDays: 30, windowMessages: 10);
        Assert.Equal(25, single.WarmProject(_workspace, Project));
        AssertWholeHistory(single, [.. written, .. crowded]);
    }

    [Fact]
    public void Reads_inside_the_window_do_not_open_older_day_files()
    {
        var written = WriteDays(days: 4, perDay: 5);
        var store = NewStore(windowDays: 2, windowMessages: 1_000);
        store.WarmProject(_workspace, Project);
        // Remove the older days: a read that needed them would now miss messages.
        File.Delete(DayFile(0));
        File.Delete(DayFile(1));

        var since = FirstDay.AddDays(2);
        Assert.Equal(written.Where(m => m.CreatedAt >= since).Select(m => m.Id),
            store.Query(_workspace, Project, new AgentMessageQuery(Since: since)).Select(m => m.Id));
        Assert.Equal(written.TakeLast(7).Select(m => m.Id),
            store.Query(_workspace, Project, new AgentMessageQuery(Limit: 7)).Select(m => m.Id));
        Assert.Equal(written.TakeLast(10).Select(m => m.Id),
            store.Recent(_workspace, Project, 10).Select(m => m.Id));
        Assert.Equal(0, History(store).Entries);
    }

    [Fact]
    public void Older_day_files_stay_within_the_history_byte_budget()
    {
        // Six days before today: the window holds the newest, five are older.
        var written = WriteDays(days: 6, perDay: 20);
        const long budget = 40 * 1024;
        var store = NewStore(windowDays: 1, windowMessages: 1_000, historyCacheBytes: budget);
        store.WarmProject(_workspace, Project);

        Assert.Equal(written.Select(m => m.Id),
            store.Query(_workspace, Project, new AgentMessageQuery()).Select(m => m.Id));
        var history = History(store);
        Assert.Equal(budget, history.LimitBytes);
        Assert.True(history.EstimatedBytes <= budget, $"{history.EstimatedBytes} bytes over a {budget} byte budget.");
        Assert.InRange(history.Entries, 1, 4);

        // Evicted days are read again with the same content.
        Assert.Equal(written.Select(m => m.Id),
            store.Query(_workspace, Project, new AgentMessageQuery()).Select(m => m.Id));
    }

    [Fact]
    public void A_message_appended_to_a_day_before_the_window_is_read_from_its_day_file()
    {
        var written = WriteDays(days: 4, perDay: 2);
        var store = NewStore(windowDays: 2, windowMessages: 1_000);
        store.WarmProject(_workspace, Project);
        Assert.Equal(written.Count, store.Query(_workspace, Project, new AgentMessageQuery()).Count);

        var late = Message(0, 9);
        store.AppendAsync(_workspace, late).GetAwaiter().GetResult();

        Assert.Equal(4, Window(store).Entries);
        Assert.Equal(late.Summary, store.GetById(_workspace, Project, late.Id)!.Summary);
        Assert.Equal(written.Count + 1, store.Summarize(_workspace, Project).TotalMessages);
    }

    [Fact]
    public void An_append_adds_to_the_window_without_copying_it()
    {
        const int Loaded = 50_000;
        const int Appends = 1_000;
        var day = DateOnly.FromDateTime(FirstDay);
        var window = new AgentMessageWindow(windowDays: 7, windowMessages: 100_000, cutoff: DateOnly.MinValue);
        for (var index = 0; index < Loaded; index++) window.AppendInitial(Message(0, index), day, 256);
        window.Seal(day);
        var before = window.Snapshot().Messages;
        var appended = Enumerable.Range(Loaded, Appends).Select(index => Message(0, index)).ToList();

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        foreach (var message in appended) window.Append(message, day, 256, day);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        // A copy per append is at least 8 bytes per held message: 400 MB here.
        var copyPerAppend = (long)Appends * Loaded * 8;
        Assert.True(allocated < copyPerAppend / 20,
            $"{Appends} appends to {Loaded} messages allocated {allocated:N0} bytes; a list copy per append costs {copyPerAppend:N0}.");
        Assert.Equal(Loaded, before.Count);
        var after = window.Snapshot().Messages;
        Assert.Equal(Loaded + Appends, after.Count);
        Assert.Equal(appended[^1].Id, after[^1].Id);
        Assert.Equal(appended[0].Id, after[Loaded].Id);
    }

    [Fact]
    public void An_out_of_order_append_keeps_id_order()
    {
        var day = DateOnly.FromDateTime(FirstDay);
        var window = new AgentMessageWindow(windowDays: 7, windowMessages: 100, cutoff: DateOnly.MinValue);
        window.AppendInitial(Message(0, 1), day, 1);
        window.AppendInitial(Message(0, 3), day, 1);
        window.Seal(day);

        window.Append(Message(0, 2), day, 1, day);
        window.Append(Message(0, 3), day, 1, day);

        Assert.Equal([Message(0, 1).Id, Message(0, 2).Id, Message(0, 3).Id],
            window.Snapshot().Messages.Select(m => m.Id));
        Assert.Equal(3, window.Usage().Messages);
    }

    [Fact]
    public void The_window_never_anchors_past_today()
    {
        var today = DateOnly.FromDateTime(FirstDay.AddDays(6));
        Assert.Equal(today.AddDays(-6), AgentMessageWindow.Cutoff(today.AddDays(400), today, 7));
        Assert.Equal(today.AddDays(-9), AgentMessageWindow.Cutoff(today.AddDays(-3), today, 7));
        Assert.Equal(DateOnly.MinValue, AgentMessageWindow.Cutoff(DateOnly.MinValue, today, 7));
    }

    private void AssertWholeHistory(AgentMessageBusStore store, IReadOnlyList<AgentMessage> written)
    {
        var ids = written.Select(m => m.Id).ToList();
        Assert.Equal(ids, store.Query(_workspace, Project, new AgentMessageQuery()).Select(m => m.Id));
        Assert.Equal(ids, store.Recent(_workspace, Project, written.Count + 10).Select(m => m.Id));
        Assert.Equal(ids.TakeLast(written.Count - 1), store.Recent(_workspace, Project, written.Count - 1).Select(m => m.Id));
        Assert.Equal(written.Where(m => m.Kind == "decision").Select(m => m.Id),
            store.Query(_workspace, Project, new AgentMessageQuery(Kind: "decision")).Select(m => m.Id));
        Assert.Equal(ids.Take(3), store.Query(_workspace, Project,
            new AgentMessageQuery(Until: written[2].CreatedAt)).Select(m => m.Id));
        var summary = store.Summarize(_workspace, Project);
        Assert.Equal(written.Count, summary.TotalMessages);
        Assert.Equal(written[0].CreatedAt, summary.FirstMessageAt);
        Assert.Equal(written[^1].CreatedAt, summary.LastMessageAt);
        var oldest = store.GetById(_workspace, Project, written[0].Id);
        Assert.Equal(written[0].Summary, oldest!.Summary);
        Assert.Null(store.GetById(_workspace, Project, "01UNKNOWN0000000000000000"));
    }

    private List<AgentMessage> WriteDays(int days, int perDay, int firstDay = 0)
    {
        var written = new List<AgentMessage>();
        for (var day = firstDay; day < firstDay + days; day++)
        {
            var messages = Enumerable.Range(0, perDay).Select(index => Message(day, index)).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(DayFile(day))!);
            File.WriteAllLines(DayFile(day),
                messages.Select(m => JsonSerializer.Serialize(m, AgentMessageBusStore.SerializerOptions)), Encoding.UTF8);
            written.AddRange(messages);
        }
        return written;
    }

    private string DayFile(int day) => AgentMessageBusPaths.DayFile(_workspace, Project, FirstDay.AddDays(day));

    private AgentMessageBusStore NewStore(int windowDays, int windowMessages,
        long historyCacheBytes = AgentMessageBusStore.DefaultHistoryCacheBytes)
        => new(windowDays, windowMessages, historyCacheBytes, _time);

    private static AgentStudio.Diagnostics.BoundedCacheReading Window(AgentMessageBusStore store)
        => Assert.Single(store.BoundedCaches(), reading => reading.Cache == "window:" + Project);

    private static AgentStudio.Diagnostics.BoundedCacheReading History(AgentMessageBusStore store)
        => Assert.Single(store.BoundedCaches(), reading => reading.Cache == "older-days");

    private static AgentMessage Message(int day, int index) => new()
    {
        Id = $"01HXYZ{day:D4}{index:D16}",
        CreatedAt = FirstDay.AddDays(day).AddMinutes(index),
        ParticipantId = "runtime:taskboard",
        Role = "system",
        Kind = index % 3 == 0 ? "decision" : "lifecycle",
        Project = Project,
        Summary = $"day {day} message {index}",
    };
}
