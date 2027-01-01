
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Locks the IJsonlAppender contract: parent directories are created on
/// demand, concurrent appenders serialise correctly, embedded newlines
/// in serialised records are flattened so each on-disk line stays
/// parseable on its own.
/// </summary>
public class JsonlAppenderTests : IDisposable
{
    private readonly string _root;

    public JsonlAppenderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "jsonl-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }

    [Fact]
    public async Task AppendAsync_CreatesParentDirectoryAndWritesLine()
    {
        var path = Path.Combine(_root, "nested", "subdir", "log.jsonl");
        var appender = new JsonlAppender();
        await appender.AppendAsync(path, new { hello = "world", n = 42 });

        Assert.True(File.Exists(path));
        var lines = await File.ReadAllLinesAsync(path);
        Assert.Single(lines);
        Assert.Contains("\"hello\"", lines[0]);
        Assert.Contains("\"n\":42", lines[0]);
    }

    [Fact]
    public async Task AppendLineAsync_FlattensEmbeddedNewlines()
    {
        var path = Path.Combine(_root, "flatten.jsonl");
        var appender = new JsonlAppender();
        await appender.AppendLineAsync(path, "first\nsecond\r\nthird");

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Single(lines);
        Assert.DoesNotContain("\n", lines[0]);
        Assert.Contains("first", lines[0]);
        Assert.Contains("second", lines[0]);
        Assert.Contains("third", lines[0]);
    }

    [Theory]
    [InlineData("{\"id\":1}")]
    [InlineData("{\"id\":")]
    public async Task AppendAsync_IsolatesUnterminatedTail(string tail)
    {
        var path = Path.Combine(_root, "restart.jsonl");
        await File.WriteAllTextAsync(path, tail);

        await new JsonlAppender().AppendAsync(path, new { id = 2 });

        Assert.Equal([tail, "{\"id\":2}"], await File.ReadAllLinesAsync(path));
    }

    [Theory]
    [InlineData("first\rsecond", "first second")]
    [InlineData("first\r\nsecond\r\n", "first second")]
    [InlineData("first\n", "first")]
    public async Task AppendLineAsync_PreservesOneRecordAndOneTerminator(string input, string expected)
    {
        var path = Path.Combine(_root, "line.jsonl");
        await new JsonlAppender().AppendLineAsync(path, input);

        Assert.Equal(expected + "\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task AppendAsync_IndependentWritersPreserveEveryRecord()
    {
        var path = Path.Combine(_root, "writers.jsonl");
        var payload = new string('x', 64 * 1024);
        var ids = Enumerable.Range(0, 32).ToArray();

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = ids.Select(async id =>
        {
            var appender = new JsonlAppender();
            await start.Task;
            await appender.AppendAsync(path, new { id, payload });
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(writes);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(ids.Length, lines.Length);
        Assert.Equal(ids, lines.Select(line =>
        {
            using var document = System.Text.Json.JsonDocument.Parse(line);
            Assert.Equal(payload, document.RootElement.GetProperty("payload").GetString());
            return document.RootElement.GetProperty("id").GetInt32();
        }).Order());
    }

    [Fact]
    public async Task AppendAsync_ExistingWriteOnlyLogPreservesPreviousRows()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var path = Path.Combine(_root, "write-only.jsonl");
        await File.WriteAllTextAsync(path, "{\"id\":1}\n");
        var mode = File.GetUnixFileMode(path);
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserWrite);
            await new JsonlAppender().AppendAsync(path, new { id = 2 });
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }

        Assert.Equal("{\"id\":1}\n{\"id\":2}\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task AppendAsync_DeniedDirectoryLeavesPreviousRowsReadableAndAllowsRetry()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var path = Path.Combine(_root, "denied.jsonl");
        var appender = new JsonlAppender();
        await appender.AppendAsync(path, new { id = 1 });
        var target = Path.Combine(_root, "new.jsonl");
        var mode = File.GetUnixFileMode(_root);
        try
        {
            File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                appender.AppendAsync(target, new { id = 2 }));
            Assert.False(File.Exists(target));
            Assert.Equal(["{\"id\":1}"], await File.ReadAllLinesAsync(path));
        }
        finally
        {
            File.SetUnixFileMode(_root, mode);
        }

        await appender.AppendAsync(target, new { id = 2 });
        Assert.Equal(["{\"id\":2}"], await File.ReadAllLinesAsync(target));
    }

    [Fact]
    public async Task AppendAsync_ConcurrentAppenders_DoNotInterleave()
    {
        var path = Path.Combine(_root, "concurrent.jsonl");
        var appender = new JsonlAppender();
        const int N = 100;

        await Task.WhenAll(Enumerable.Range(0, N).Select(i =>
            appender.AppendAsync(path, new { id = i, payload = new string('x', 200) })));

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(N, lines.Length);
        // Every line must be parseable JSON on its own.
        foreach (var line in lines)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            Assert.Equal(System.Text.Json.JsonValueKind.Object, doc.RootElement.ValueKind);
        }
    }
}
