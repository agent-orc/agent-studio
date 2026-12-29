using System.Text.Json;
using AgentStudio.Diagnostics;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5681: the token readers and the receipt check of the team members ask
/// the whole history of the bus. A repeated question does not parse an older
/// day file that has not changed, although all of them together do not fit in
/// the cache of parsed days, and every answer equals the one of a fresh store.
/// </summary>
public sealed class AgentMessageBusDerivedDayTests : IDisposable
{
    private const string Project = "agent-taskboard";
    private const int OlderDays = 8;
    private const long HistoryBudget = 64 * 1024;
    private static readonly DateTime FirstDay = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    // clock-independent: a fixed "today" for the window anchor, not a wall-clock comparison.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(FirstDay.AddDays(OlderDays).AddHours(12)));
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "bus-derived-" + Guid.NewGuid().ToString("N"));
    private readonly AgentMessageBusStore _store;

    public AgentMessageBusDerivedDayTests()
    {
        for (var day = 0; day <= OlderDays; day++) WriteDay(day, Rows(day));
        _store = NewStore();
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    public static TheoryData<string> Readers => ["token-usage", "receipts"];

    public static TheoryData<string, string> ReadersAndChanges()
    {
        var data = new TheoryData<string, string>();
        foreach (var reader in (string[])["token-usage", "receipts"])
            foreach (var change in (string[])["truncated", "replaced", "rewritten"]) data.Add(reader, change);
        return data;
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public void A_second_pass_over_unchanged_days_parses_no_day_file(string reader)
    {
        var older = Enumerable.Range(0, OlderDays).Sum(DayLength);
        // A parsed message is estimated at more than its line, so the days do not fit.
        Assert.True(older > HistoryBudget);

        var first = Pass(reader, _store);
        var read = _store.HistoryBytesRead;
        Assert.Equal(older, read);
        var second = Pass(reader, _store);

        Assert.Equal(read, _store.HistoryBytesRead);
        Assert.Equal(first, second);
        Assert.Equal(Pass(reader, NewStore()), second);
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task After_one_late_append_the_next_pass_parses_only_that_day(string reader)
    {
        var before = Pass(reader, _store);
        await _store.AppendAsync(_workspace, Usage(day: 2, index: 90));
        await _store.AppendAsync(_workspace, Receipt(day: 2, index: 91, occurrence: "late", state: "completed"));
        var read = _store.HistoryBytesRead;

        var after = Pass(reader, _store);

        Assert.Equal(DayLength(2), _store.HistoryBytesRead - read);
        Assert.NotEqual(before, after);
        Assert.Equal(Pass(reader, NewStore()), after);
    }

    [Theory]
    [MemberData(nameof(ReadersAndChanges))]
    public void A_day_file_that_is_not_only_appended_to_gives_the_answer_of_a_fresh_store(string reader, string change)
    {
        var before = Pass(reader, _store);
        var path = DayFile(4);
        var length = DayLength(4);
        switch (change)
        {
            case "truncated":
                using (var stream = new FileStream(path, FileMode.Open)) stream.SetLength(length / 2);
                break;
            case "replaced":
                var replacement = Path.Combine(_workspace, "replacement.jsonl");
                File.WriteAllLines(replacement, Rows(4).Append(Usage(4, 95))
                    .Append(Receipt(4, 96, "late", "completed")).Select(Line));
                File.Move(replacement, path, overwrite: true);
                break;
            case "rewritten":
                // The same length with other values, as a repair of the file leaves it.
                File.WriteAllText(path, File.ReadAllText(path)
                    .Replace("\"token-usage\"", "\"other-usage\"").Replace("occurrence-4", "occurrence-X"));
                Assert.Equal(length, DayLength(4));
                break;
        }
        File.SetLastWriteTimeUtc(path, FirstDay.AddDays(30));

        var after = Pass(reader, _store);

        Assert.NotEqual(before, after);
        Assert.Equal(Pass(reader, NewStore()), after);
    }

    [Fact]
    public void A_receipt_needs_the_occurrence_the_id_and_the_state()
    {
        Assert.True(Published("occurrence-0", id: "item-0"));
        Assert.True(Published("occurrence-0", state: "completed"));
        Assert.True(Published("occurrence-0", id: "item-0", state: "completed"));
        Assert.False(Published("occurrence-0", id: "item-1"));
        Assert.False(Published("occurrence-0", id: "item-0", state: "refused"));
        Assert.False(Published("occurrence-1", id: "item-0"));
        // The newest day is in the window and not in an older day file.
        Assert.True(Published($"occurrence-{OlderDays}", id: $"item-{OlderDays}"));
        Assert.False(Published($"occurrence-{OlderDays}", id: "item-0"));
    }

    [Theory]
    [InlineData(null, """{"id":"item","state":"completed"}""")]
    [InlineData("", """{"id":"item","state":"completed"}""")]
    [InlineData("key", null)]
    [InlineData("key", "[1]")]
    [InlineData("key", "\"item\"")]
    [InlineData("key", "{}")]
    [InlineData("key", """{"id":7,"state":null}""")]
    public void A_message_without_a_key_or_a_text_id_or_state_is_no_receipt(string? key, string? payload)
        => Assert.Null(TeamMemberOccurrenceService.PublishedReceipt.Of(WithPayload(key, payload)));

    [Fact]
    public void A_receipt_keeps_the_one_field_that_is_text()
    {
        Assert.Equal(new("key", "item", null),
            TeamMemberOccurrenceService.PublishedReceipt.Of(WithPayload("key", """{"id":"item","state":3}""")));
        Assert.Equal(new("key", null, "completed"),
            TeamMemberOccurrenceService.PublishedReceipt.Of(WithPayload("key", """{"state":"completed"}""")));
    }

    [Fact]
    public void A_token_read_with_a_start_opens_only_the_days_from_it_on()
    {
        var since = FirstDay.AddDays(5).AddMinutes(3);

        var read = _store.Query(_workspace, Project, new AgentMessageQuery(Kind: "token-usage", Since: since));

        Assert.Equal(Enumerable.Range(5, OlderDays - 5).Sum(DayLength), _store.HistoryBytesRead);
        Assert.Equal(Enumerable.Range(5, OlderDays - 4).SelectMany(Rows)
            .Where(m => m.Kind == "token-usage" && m.CreatedAt >= since).Select(m => m.Id), read.Select(m => m.Id));
    }

    [Fact]
    public void The_readings_name_the_callers_and_bound_the_derived_days()
    {
        Pass("token-usage", _store);
        Pass("token-usage", _store);

        var older = Reading(_store, "older-days");
        var caller = Assert.Single(older.Callers!);
        Assert.Equal(new CacheCallerReading($"{nameof(AgentMessageBusDerivedDayTests)}.{nameof(Pass)}", OlderDays, OlderDays), caller);
        var derived = Reading(_store, "older-days-derived");
        Assert.Equal((OlderDays, AgentMessageBusStore.DefaultDerivedCacheEntries, AgentMessageBusStore.DefaultDerivedCacheBytes),
            (derived.Entries, derived.LimitEntries, derived.LimitBytes));
        Assert.Equal(((long)OlderDays, (long)OlderDays), (derived.Hits, derived.Misses));

        var small = new AgentMessageBusStore(1, 10_000, HistoryBudget, _time, derivedCacheEntries: 3);
        Assert.Equal(Pass("token-usage", _store), Pass("token-usage", small));
        Assert.Equal(3, Reading(small, "older-days-derived").Entries);
        // An evicted day is derived again with the same content.
        Assert.Equal(Pass("token-usage", _store), Pass("token-usage", small));
    }

    [Fact]
    public void An_invalidated_projection_drops_its_derived_days()
    {
        Pass("token-usage", _store);
        _store.InvalidateProjection(_workspace, Project);
        Assert.Equal(0, Reading(_store, "older-days-derived").Entries);
        Assert.Equal(Pass("token-usage", NewStore()), Pass("token-usage", _store));
    }

    private string Pass(string reader, AgentMessageBusStore store) => reader switch
    {
        "token-usage" => string.Join("\n", store.Query(_workspace, Project, new AgentMessageQuery(Kind: "token-usage")).Select(Line)),
        "receipts" => string.Join(",", Enumerable.Range(0, OlderDays + 1).Select(day => "occurrence-" + day).Append("late")
            .Select(key => TeamMemberOccurrenceService.HasBusMessage(store, _workspace, Project, key, default, state: "completed"))),
        _ => throw new ArgumentOutOfRangeException(nameof(reader), reader, null),
    };

    private bool Published(string occurrence, string? id = null, string? state = null)
        => TeamMemberOccurrenceService.HasBusMessage(_store, _workspace, Project, occurrence, default, id, state);

    private AgentMessageBusStore NewStore() => new(windowDays: 1, windowMessages: 10_000, HistoryBudget, _time);

    private static BoundedCacheReading Reading(AgentMessageBusStore store, string cache)
        => Assert.Single(store.BoundedCaches(), reading => reading.Cache == cache);

    private static IEnumerable<AgentMessage> Rows(int day) =>
    [
        .. Enumerable.Range(0, 40).Select(index => index % 8 == 5
            ? Usage(day, index)
            : Message(day, index, "lifecycle") with { Summary = new string('x', 200) }),
        Receipt(day, 40, "occurrence-" + day, "completed"),
    ];

    private static AgentMessage Usage(int day, int index) => Message(day, index, "token-usage")
        with { Payload = JsonSerializer.SerializeToElement(new { inputTokens = 100 * day + index }) };

    private static AgentMessage Receipt(int day, int index, string occurrence, string state) => Message(day, index, "artifact")
        with { CorrelationId = occurrence, Payload = JsonSerializer.SerializeToElement(new { id = "item-" + day, state }) };

    private static AgentMessage WithPayload(string? key, string? payload) => Message(0, 0, "artifact")
        with { CorrelationId = key, Payload = payload is null ? null : JsonSerializer.Deserialize<JsonElement>(payload) };

    private static AgentMessage Message(int day, int index, string kind) => new()
    {
        Id = $"01HXYZ{day:D4}{index:D16}",
        CreatedAt = FirstDay.AddDays(day).AddMinutes(index),
        ParticipantId = "runtime:taskboard",
        Role = "system",
        Kind = kind,
        Project = Project,
        Summary = $"day {day} message {index}",
    };

    private static string Line(AgentMessage message) => JsonSerializer.Serialize(message, AgentMessageBusStore.SerializerOptions);
    private void WriteDay(int day, IEnumerable<AgentMessage> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DayFile(day))!);
        File.WriteAllLines(DayFile(day), rows.Select(Line));
    }

    private string DayFile(int day) => AgentMessageBusPaths.DayFile(_workspace, Project, FirstDay.AddDays(day));
    private long DayLength(int day) => new FileInfo(DayFile(day)).Length;
}
