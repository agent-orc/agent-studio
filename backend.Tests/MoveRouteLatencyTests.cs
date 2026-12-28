using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

// clock-independent: the createdAt fixture date is payload data; no age or date verdict is asserted.

/// <summary>
/// AGT-5318: the move route answers within one second at the 95th percentile
/// on a workspace with 2,000 cards and a real Git repository, and its timing
/// line carries the stage breakdown. Set <c>MOVE_ROUTE_LATENCY_OUT</c> to a
/// file path to keep the measured breakdown as JSON. Latency depends on the
/// machine, so the class stays out of the gate runs.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class MoveRouteLatencyTests(ITestOutputHelper output)
{
    private const int CardCount = 2_000;
    private const int Moves = 50;

    [Fact]
    [Trait("Measurement", "true")]
    public async Task Move_route_answers_under_one_second_at_p95_on_2000_cards()
    {
        var root = Path.Combine(Path.GetTempPath(), "move-route-latency-" + Guid.NewGuid().ToString("N"));
        var watch = Path.Combine(root, "projects", "board");
        var repo = Path.Combine(root, "repo");
        var logger = new TimingLogger();
        try
        {
            SeedRepository(repo, Moves);
            Seed(watch, CardCount);
            using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = root,
                    ["WatchPaths:0:Name"] = "board",
                    ["WatchPaths:0:Path"] = watch,
                    ["WatchPaths:0:RepositoryPath"] = repo,
                    ["TaskIndexCache:ReconciliationSeconds"] = "3600",
                    ["GitStateIndex:MaxRetries"] = "0",
                    ["DeliveryChain:Guarded"] = "false",
                }));
                builder.ConfigureLogging(logging =>
                {
                    logging.AddProvider(logger);
                    logging.AddFilter("AgentStudio.Tasks.TaskOperationTimingFilter", LogLevel.Debug);
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
            factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
            var scope = "?watchPath=" + Uri.EscapeDataString(watch);

            // One warm-up move outside the sample (JIT, first index publication).
            using (var warm = await client.PostAsJsonAsync($"/api/tasks/card-{CardCount:D5}/move{scope}",
                       new { targetState = TaskStates.Ready }))
                Assert.True(warm.IsSuccessStatusCode, await warm.Content.ReadAsStringAsync());
            logger.Lines.Clear();

            var samples = new List<double>();
            for (var i = 1; i <= Moves; i++)
            {
                var started = Stopwatch.GetTimestamp();
                using var response = await client.PostAsJsonAsync($"/api/tasks/card-{i:D5}/move{scope}",
                    new { targetState = TaskStates.Ready });
                samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            }

            samples.Sort();
            var p95 = samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
            var breakdowns = logger.Lines
                .Where(line => line.Contains("POST /api/tasks/{jobId}/move", StringComparison.Ordinal))
                .Select(Breakdown).Where(b => b is not null).Select(b => b!.Value).ToArray();
            Assert.True(breakdowns.Length == Moves,
                $"{breakdowns.Length} breakdowns of {logger.Lines.Count} timing lines: " + string.Join("\n", logger.Lines.Take(3)));
            var stages = breakdowns.SelectMany(b => b.GetProperty("stages").EnumerateObject())
                .GroupBy(p => p.Name)
                .ToDictionary(g => g.Key, g =>
                {
                    var values = g.Select(p => p.Value.GetProperty("ms").GetDouble()).OrderBy(v => v).ToArray();
                    return new { meanMs = Math.Round(values.Average(), 2), p95Ms = Math.Round(values[(int)Math.Ceiling(values.Length * 0.95) - 1], 2) };
                });
            var report = new
            {
                cards = CardCount,
                moves = Moves,
                p50Ms = Math.Round(samples[samples.Count / 2], 2),
                p95Ms = Math.Round(p95, 2),
                maxMs = Math.Round(samples[^1], 2),
                gitSpawnsMean = breakdowns.Average(b => b.GetProperty("gitSpawns").GetInt32()),
                gitMsMean = breakdowns.Average(b => b.GetProperty("gitMs").GetInt64()),
                stages,
            };
            var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            output.WriteLine(json);
            if (Environment.GetEnvironmentVariable("MOVE_ROUTE_LATENCY_OUT") is { Length: > 0 } outPath)
                File.WriteAllText(outPath, json);

            Assert.True(p95 < 1_000, $"p95 of {Moves} moves was {p95:0} ms: {json}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static JsonElement? Breakdown(string line)
    {
        var at = line.IndexOf("breakdown=", StringComparison.Ordinal);
        if (at < 0) return null;
        var text = line[(at + "breakdown=".Length)..];
        // The structured logger quotes the JSON value.
        if (text.StartsWith('"')) text = JsonSerializer.Deserialize<string>(text)!;
        if (!text.StartsWith('{')) return null;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static void SeedRepository(string repo, int taskBranches)
    {
        Directory.CreateDirectory(repo);
        Git(repo, "init -q -b main");
        Git(repo, "config user.email latency@example.invalid");
        Git(repo, "config user.name latency");
        File.WriteAllText(Path.Combine(repo, "README.md"), "latency\n");
        Git(repo, "add README.md");
        Git(repo, "commit -q -m init");
        Git(repo, "branch develop");
        for (var i = 1; i <= taskBranches; i++)
            Git(repo, $"branch task/card-{i:D5}");
    }

    private static void Git(string cwd, string args)
    {
        using var process = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {args}: {process.StandardError.ReadToEnd()}");
    }

    private static void Seed(string watch, int count)
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(watch, state));
        for (var i = 1; i <= count; i++)
        {
            var key = $"LAT-{i}";
            var folder = TaskStorageLayout.JobDir(watch, i, key);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id = $"card-{i:D5}", key, title = $"Latency card {i}", state = TaskStates.Backlog,
                order = i, agent = "codex", cliType = "codex", ownerClientId = "local-default",
                createdAt = "2026-12-01T12:00:00Z",
            }));
            File.WriteAllText(Path.Combine(folder, "prompt.md"), "Measure the move route.\n");
            TaskLayoutIndex.Upsert(watch, key, TaskStorageLayout.Location(i, key), TaskStates.Backlog,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        }
    }

    private sealed class TimingLogger : ILoggerProvider, ILogger
    {
        public ConcurrentBag<string> Lines { get; private set; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (line.StartsWith("task-operation-timing ", StringComparison.Ordinal)) Lines.Add(line);
        }
    }
}
