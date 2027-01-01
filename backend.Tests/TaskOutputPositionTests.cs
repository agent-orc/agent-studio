using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every line carries a recorded timestamp.

/// <summary>
/// AGT-5642: the page of a running card asks only for the output lines after
/// the last one it has.
/// </summary>
public sealed class TaskOutputPositionTests : IDisposable
{
    private const string Start = "start";
    private static readonly DateTime At = new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "atp-output-position-" + Guid.NewGuid().ToString("N"));
    private readonly string _log;

    public TaskOutputPositionTests()
    {
        Directory.CreateDirectory(_root);
        _log = Path.Combine(_root, "cli-output.log");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException exception) { Console.Error.WriteLine($"Output position test cleanup left {_root}: {exception.Message}"); }
    }

    [Fact]
    public void Stored_log_answers_hold_only_later_lines_and_add_up_to_the_whole_output()
    {
        Append("one", "two");
        var first = ReadLog(Start);
        Append("three");
        Append("four", "five");
        var second = ReadLog(first.Position);
        var atEnd = ReadLog(second.Position);

        Assert.True(first.StartOver);
        Assert.False(second.StartOver);
        Assert.Equal(["three", "four", "five"], Texts(second));
        Assert.False(atEnd.StartOver);
        Assert.Empty(atEnd.Lines);
        Assert.Equal(second.Position, atEnd.Position);
        Assert.Equal(CliOutputLogParser.ParseFile(_log), first.Lines.Concat(second.Lines));
    }

    [Fact]
    public void Position_of_an_earlier_run_starts_over()
    {
        Append("one");
        var earlier = ReadLog(Start, attempt: "attempt-1");
        Append("two");

        AssertStartsOver(ReadLog(earlier.Position, attempt: "attempt-2"), "one", "two");

        var run = Buffer("live one");
        var live = TaskOutputReader.Read(Start, null, run.Snapshot(), null);
        AssertStartsOver(TaskOutputReader.Read(live.Position, null, Buffer("live one", "next").Snapshot(), null), "live one", "next");
    }

    [Fact]
    public void Rotated_log_starts_over_even_when_it_grew_past_the_old_offset()
    {
        Append("one", "two", "three");
        var before = ReadLog(Start);
        File.Delete(_log);
        AssertStartsOver(ReadLog(before.Position));
        Append("rotated");
        AssertStartsOver(ReadLog(before.Position), "rotated");
        Append(new string('x', 500));
        Assert.True(ReadLog(before.Position).StartOver);
    }

    [Theory]
    [InlineData("")]
    [InlineData("start")]
    [InlineData("a.b.c.d")]
    [InlineData("a.-1.c.0")]
    [InlineData("a.99999999.c.0")]
    [InlineData("a.0.0.99")]
    public void Unknown_position_starts_over(string position)
    {
        Append("one");
        AssertStartsOver(ReadLog(position), "one");
    }

    [Fact]
    public void Live_lines_keep_their_number_while_the_full_buffer_drops_old_ones()
    {
        Append("history");
        var buffer = new CliOutputBuffer();
        AddLines(buffer, 0, CliOutputBuffer.Capacity);
        var early = TaskOutputReader.Read(Start, _log, buffer.Snapshot(), null);
        AddLines(buffer, CliOutputBuffer.Capacity, 3);

        var next = TaskOutputReader.Read(early.Position, _log, buffer.Snapshot(), null);

        Assert.Equal(CliOutputBuffer.Capacity + 1, early.Lines.Count);
        Assert.False(next.StartOver);
        Assert.Equal(["live 5000", "live 5001", "live 5002"], Texts(next));

        // The buffer was cut beyond the position: lines are missing in between.
        AddLines(buffer, CliOutputBuffer.Capacity + 3, CliOutputBuffer.Capacity + 1);
        var cut = TaskOutputReader.Read(next.Position, _log, buffer.Snapshot(), null);
        Assert.True(cut.StartOver);
        Assert.Equal(CliOutputBuffer.Capacity + 1, cut.Lines.Count);
    }

    [Fact]
    public void Line_added_to_the_stored_log_before_live_lines_starts_over()
    {
        Append("history");
        var live = Buffer("live").Snapshot();
        var first = TaskOutputReader.Read(Start, _log, live, null);
        Append("note");

        AssertStartsOver(TaskOutputReader.Read(first.Position, _log, live, null), "history", "note", "live");
    }

    [Fact]
    public void Line_without_a_line_break_is_neither_lost_nor_repeated()
    {
        File.WriteAllText(_log, Row("one") + "\n" + Row("tw"));
        var open = ReadLog(Start);
        Assert.Equal(["one", "tw"], Texts(open));

        File.AppendAllText(_log, "\r\n" + Row("three") + "\n");
        var next = ReadLog(open.Position);
        Assert.False(next.StartOver);
        Assert.Equal(["three"], Texts(next));

        File.WriteAllText(_log, Row("one") + "\n" + Row("tw"));
        open = ReadLog(Start);
        File.AppendAllText(_log, "o\n");
        AssertStartsOver(ReadLog(open.Position), "one", "two");
    }

    [Fact]
    public async Task Route_keeps_the_list_without_a_position_and_stays_below_1_KB_without_new_lines()
    {
        var watchPath = Path.Combine(_root, "projects", "output-test");
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(watchPath, state));
        var folder = Path.Combine(watchPath, TaskStates.Ready, "long-log");
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "long-log", title = "Long log", state = TaskStates.Ready, order = 1, agent = "codex", kind = "task",
        }));
        var log = TaskPaths.CliOutputLog(folder);
        CliOutputLogFile.Append(log, string.Join('\n', Enumerable.Range(0, 5_000).Select(i => Row($"{i} {new string('x', 1_100)}"))));
        Assert.True(new FileInfo(log).Length > 5 * 1024 * 1024);

        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", _root);
            builder.UseSetting("WatchPaths:0:Name", "output-test");
            builder.UseSetting("WatchPaths:0:Path", watchPath);
            builder.UseSetting("WatchPaths:0:RootPath", watchPath);
            builder.UseSetting("WatchPaths:0:RepositoryPath", watchPath);
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
        using var http = factory.CreateClient();
        var route = $"/api/tasks/long-log/output?watchPath={Uri.EscapeDataString(watchPath)}";

        var list = await http.GetFromJsonAsync<List<CliOutputLine>>(route);
        var whole = await http.GetFromJsonAsync<TaskOutputResponse>($"{route}&position=");
        var unchanged = await http.GetByteArrayAsync($"{route}&position={whole!.Position}");
        CliOutputLogFile.Append(log, Row("new"));
        var next = await http.GetFromJsonAsync<TaskOutputResponse>($"{route}&position={whole.Position}");

        Assert.Equal(5_000, list!.Count);
        Assert.True(whole.StartOver);
        Assert.Equal(list, whole.Lines);
        Assert.True(unchanged.Length < 1024, $"The answer without new lines had {unchanged.Length} bytes.");
        Assert.Contains("\"startOver\":false", Encoding.UTF8.GetString(unchanged), StringComparison.Ordinal);
        Assert.False(next!.StartOver);
        Assert.Equal(["new"], Texts(next));
    }

    private TaskOutputResponse ReadLog(string position, string? attempt = null)
        => TaskOutputReader.Read(position, _log, null, attempt);

    private void Append(params string[] texts)
        => CliOutputLogFile.Append(_log, string.Join('\n', texts.Select(Row)));

    private static string Row(string text) => $"[2026-12-28T09:00:00.000Z] [stdout] {text}";

    private static CliOutputBuffer Buffer(params string[] texts)
    {
        var buffer = new CliOutputBuffer();
        foreach (var text in texts) buffer.Add(new CliOutputLine { Timestamp = At, Stream = "stdout", Text = text });
        return buffer;
    }

    private static void AddLines(CliOutputBuffer buffer, int first, int count)
    {
        for (var i = first; i < first + count; i++)
            buffer.Add(new CliOutputLine { Timestamp = At, Stream = "stdout", Text = $"live {i}" });
    }

    private static void AssertStartsOver(TaskOutputResponse response, params string[] texts)
    {
        Assert.True(response.StartOver);
        Assert.Equal(texts, Texts(response));
    }

    private static IEnumerable<string> Texts(TaskOutputResponse response) => response.Lines.Select(line => line.Text);
}
