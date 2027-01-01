using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5318: the provenance anchor of a lane move is written after the move
/// answers, from a durable follow-up, in the order of the card's moves. The
/// anchor's refs are pinned in the request, so a branch deleted after the
/// answer does not erase the tip the move saw.
/// </summary>
public sealed class TaskMoveFollowUpTests : IDisposable
{
    private const int SettlePolls = 400;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "move-follow-up-" + Guid.NewGuid().ToString("N"));
    private string Watch => Path.Combine(_root, "projects", "board");
    private string Repo => Path.Combine(_root, "repo");
    private string Scope => "?watchPath=" + Uri.EscapeDataString(Watch);

    // The request reads these refs from the ref files; no Git process is needed.
    private const string Tip = "1111111111111111111111111111111111111111";
    private const string Head = "2222222222222222222222222222222222222222";

    public TaskMoveFollowUpTests()
    {
        WriteRef("HEAD", "ref: refs/heads/main");
        WriteRef("refs/heads/main", Head);
        WriteRef("refs/heads/develop", Head);
        WriteRef("refs/heads/task/card-1", Tip);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, state));
        Seed(1);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Slow_provenance_does_not_delay_the_answer_and_is_recorded_afterwards()
    {
        using var gate = new ManualResetEventSlim(false);
        await using var factory = Host(services => services.AddSingleton<TaskMoveFollowUpHandler>(sp =>
            new GatedHandler(gate, sp)));
        using var client = Client(factory);
        // The follow-up handler is blocked until the gate opens, so the answer
        // cannot have waited for it.
        using (var response = await client.PostAsJsonAsync("/api/tasks/card-1/move" + Scope,
                   new { targetState = TaskStates.Ready }))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        Assert.Empty(Transitions());
        Assert.Single(PendingFollowUps());

        // A teardown after the answer cannot erase the tip the move pinned.
        File.Delete(Path.Combine(Repo, ".git", "refs", "heads", "task", "card-1"));
        gate.Set();

        var anchor = Assert.Single(await WaitForTransitionsAsync(1));
        Assert.Equal(TaskStates.Ready, anchor.GetProperty("Lane").GetString());
        // The project names no integration branch, so its head is resolved
        // through Git's default branch later; the ref-file fixture pins only the tip.
        Assert.Equal(Tip, anchor.GetProperty("BranchTip").GetString());
        await WaitForAsync(() => PendingFollowUps().Count == 0);
    }

    [Fact]
    public async Task A_restart_between_the_answer_and_the_follow_up_loses_nothing()
    {
        // The first host stops before its follow-up runs: it has no worker.
        await using (var first = Host(_ => { }, worker: false))
        {
            using var client = Client(first);
            using var response = await client.PostAsJsonAsync("/api/tasks/card-1/move" + Scope,
                new { targetState = TaskStates.Ready });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Single(PendingFollowUps());
        }
        Assert.Empty(Transitions());

        await using var second = Host(_ => { });
        Assert.Contains(second.Services.GetServices<IHostedService>(), service => service is TaskMoveFollowUpWorker);

        var anchor = Assert.Single(await WaitForTransitionsAsync(1));
        Assert.Equal(TaskStates.Ready, anchor.GetProperty("Lane").GetString());
        await WaitForAsync(() => PendingFollowUps().Count == 0);
    }

    [Fact]
    public async Task Two_moves_of_one_card_at_the_same_time_end_in_one_valid_order()
    {
        using var gate = new ManualResetEventSlim(false);
        await using var factory = Host(services => services.AddSingleton<TaskMoveFollowUpHandler>(sp =>
            new GatedHandler(gate, sp)));
        using var client = Client(factory);

        var moves = await Task.WhenAll(
            client.PostAsJsonAsync("/api/tasks/card-1/move" + Scope, new { targetState = TaskStates.Ready }),
            client.PostAsJsonAsync("/api/tasks/card-1/move" + Scope, new { targetState = TaskStates.Preparation }));
        foreach (var move in moves)
        {
            Assert.True(move.IsSuccessStatusCode, await move.Content.ReadAsStringAsync());
            move.Dispose();
        }
        gate.Set();

        var ledger = LaneChanges();
        Assert.Equal(2, ledger.Count);
        Assert.Equal(TaskStates.Backlog, ledger[0].From);
        Assert.Equal(ledger[0].To, ledger[1].From);
        var anchors = await WaitForTransitionsAsync(2);
        Assert.Equal(ledger.Select(change => change.To), anchors.Select(a => a.GetProperty("Lane").GetString()));
        Assert.True(anchors[0].GetProperty("AtUtc").GetDateTime() <= anchors[1].GetProperty("AtUtc").GetDateTime());
        Assert.Equal(ledger[1].To, CardState());
        await WaitForAsync(() => PendingFollowUps().Count == 0);
    }

    private sealed class GatedHandler(ManualResetEventSlim gate, IServiceProvider services) : TaskMoveFollowUpHandler(
        services.GetRequiredService<TaskScannerService>(),
        services.GetRequiredService<TaskProvenanceService>(),
        services.GetRequiredService<ILogger<TaskMoveFollowUpHandler>>())
    {
        public override bool Handle(TaskMoveFollowUp followUp, CancellationToken ct)
        {
            gate.Wait(ct);
            return base.Handle(followUp, ct);
        }
    }

    // Product workers are opt-in under the test host; the follow-up worker is
    // the one this class covers.
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(Action<IServiceCollection> configure,
        bool worker = true)
        => new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = "board",
                ["WatchPaths:0:Path"] = Watch,
                ["WatchPaths:0:RepositoryPath"] = Repo,
                ["TaskIndexCache:ReconciliationSeconds"] = "3600",
                ["GitStateIndex:MaxRetries"] = "0",
                ["DeliveryChain:Guarded"] = "false",
            }));
            builder.ConfigureTestServices(services =>
            {
                configure(services);
                if (worker) services.AddHostedService<TaskMoveFollowUpWorker>();
            });
            builder.ConfigureLogging(logging => logging.AddProvider(_logs));
        });

    private readonly FollowUpLogs _logs = new();

    private sealed class FollowUpLogs : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (level >= LogLevel.Error || line.Contains("follow-up", StringComparison.Ordinal)
                || line.Contains("provenance-", StringComparison.Ordinal))
                Lines.Enqueue(line + " " + exception);
        }
    }

    private static HttpClient Client(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return client;
    }

    private string CardFolder => TaskStorageLayout.JobDir(Watch, 1, "FU-1");

    private IReadOnlyList<string> PendingFollowUps()
    {
        var directory = Path.Combine(_root, ".metadata", "move-follow-ups");
        return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
    }

    private string? CardState()
    {
        using var task = JsonDocument.Parse(File.ReadAllText(Path.Combine(CardFolder, "task.json")));
        return task.RootElement.GetProperty("state").GetString();
    }

    private List<JsonElement> Transitions()
    {
        using var task = JsonDocument.Parse(File.ReadAllText(Path.Combine(CardFolder, "task.json")));
        return task.RootElement.TryGetProperty("provenance", out var provenance)
            ? provenance.GetProperty("Transitions").EnumerateArray().Select(t => t.Clone()).ToList()
            : [];
    }

    private List<(string From, string To)> LaneChanges()
        => File.ReadAllLines(TaskPaths.TimelineLog(CardFolder))
            .Where(line => line.Length > 0)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(row => row.GetProperty("kind").GetString() == TimelineEventKinds.LaneChanged)
            .Select(row => (row.GetProperty("details").GetProperty("from").GetString()!,
                row.GetProperty("details").GetProperty("to").GetString()!))
            .ToList();

    private async Task<List<JsonElement>> WaitForTransitionsAsync(int count)
    {
        List<JsonElement> transitions = [];
        await WaitForAsync(() => (transitions = Transitions()).Count >= count,
            () => File.ReadAllText(Path.Combine(CardFolder, "task.json")) + " pending: "
                + string.Join(", ", Directory.EnumerateFiles(Path.Combine(_root, ".metadata"), "*", SearchOption.AllDirectories))
                + " logs: " + string.Join("\n", _logs.Lines));
        return transitions;
    }

    private static async Task WaitForAsync(Func<bool> condition, Func<string>? state = null)
    {
        for (var poll = 0; poll < SettlePolls && !condition(); poll++)
            await Task.Delay(50);
        Assert.True(condition(), "The follow-up did not settle. " + state?.Invoke());
    }

    private void Seed(int number)
    {
        var key = $"FU-{number}";
        var folder = TaskStorageLayout.JobDir(Watch, number, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = $"card-{number}", key, title = "Follow-up card", state = TaskStates.Backlog, order = number,
            agent = "codex", cliType = "codex", ownerClientId = "local-default",
        }));
        TaskLayoutIndex.Upsert(Watch, key, TaskStorageLayout.Location(number, key), TaskStates.Backlog,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    private void WriteRef(string name, string value)
    {
        var path = Path.Combine(Repo, ".git", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value + "\n");
    }
}
