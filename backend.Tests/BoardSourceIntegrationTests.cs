extern alias TaskServerAssembly;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using TaskServerProgram = TaskServerAssembly::Program;
using TaskServerStore = TaskServerAssembly::AgentStudio.TaskServer.TaskServerStore;

namespace AgentStudio.Tests;

/// <summary>
/// Acceptance test of the board read model card (pipeline delivery target,
/// M1 and M2, decision D7 A-B): a lane move through the monolith API appears
/// in the workspace index and in the Task Server read model within one
/// workspace generation, the shadow comparison records no difference, a
/// Task Server-only change is recorded with card id and field, and
/// <c>Board:Source = task-server</c> answers the board from the Task Server.
/// Both hosts run in this process; the backend reaches the Task Server
/// through its test handler.
/// </summary>
public sealed class BoardSourceIntegrationTests : IDisposable
{
    private const string ProjectName = "board-source-test";
    private const string Slug = "bst-1-move-me";
    private const string Key = "BST-1";

    private readonly string _workspace;
    private readonly string _watchPath;
    private readonly string _taskServerData;

    public BoardSourceIntegrationTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "board-source-tests-" + Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(root, "workspace");
        _taskServerData = Path.Combine(root, "task-server");
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        var folder = Path.Combine(_watchPath, TaskStates.Backlog, Slug);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = Slug, key = Key, title = "Move me", state = TaskStates.Backlog, order = 1, agent = "claude",
        }));
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_workspace)!, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup; a retained temp folder must not fail a run.
            Console.Error.WriteLine($"Board source test cleanup left {_workspace}: {exception.Message}");
        }
    }

    [Fact]
    public async Task Lane_move_through_the_api_appears_in_both_sources_within_one_generation()
    {
        await using var taskServer = new TaskServerFactory(_taskServerData);
        var store = taskServer.Services.GetRequiredService<TaskServerStore>();
        var workspace = await store.CreateWorkspaceAsync(new AgentStudio.TaskServer.Contracts.CreateWorkspaceRequest("Board source"), "test", default);
        await store.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, ProjectName, "BST"), "test", default);

        await using var backend = BuildBackend(taskServer, BoardSourceSetting.TaskServerShadow);
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var worker = backend.Services.GetRequiredService<BoardShadowWorker>();
        var index = backend.Services.GetRequiredService<TaskIndexCache>();
        var ledger = backend.Services.GetRequiredService<BoardShadowLedger>();
        var shadow = BoardSourceSetting.Resolve(BoardSourceSetting.TaskServerShadow);

        var initial = await client.GetAsync("/api/tasks/grouped");
        initial.EnsureSuccessStatusCode();
        Assert.Equal(BoardSourceSetting.TaskServerShadow, initial.Headers.GetValues("X-Board-Source").Single());
        await worker.RunCycleAsync(default);
        var baseline = await WaitForShadowAsync(client, worker,
            () => ledger.Snapshot(shadow),
            status => status.Sync.SyncedGeneration is not null
                && status.Sync.MissingProjects.Count == 0
                && status.Comparisons >= 1);
        var sync = baseline.Sync;
        Assert.True(sync.SyncedGeneration is not null && sync.MissingProjects.Count == 0, sync.LastError);
        Assert.Equal(TaskStates.Backlog, (await TaskServerCardAsync(store)).State);
        Assert.Equal(0, baseline.UnexplainedDifferences);
        var baselineGeneration = index.TryGetPublished()!.Generation;

        var move = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Ready });
        move.EnsureSuccessStatusCode();

        // Board reads may return the previous snapshot while the move's
        // mutation generation is being published. Wait for that generation.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var publication = await index.WaitForCurrentMutationPublicationAsync(deadline.Token);
        Assert.True(publication.Generation > baselineGeneration);
        Assert.Contains(publication.Live, task => task.Key == Key && task.State == TaskStates.Ready);
        var read = await client.GetAsync("/api/tasks/grouped");
        read.EnsureSuccessStatusCode();
        await worker.RunCycleAsync(default);
        // Mirror and comparison are asynchronous. A busy test host can make
        // the first board read time out, so wait for the requested generation.
        var afterMove = await WaitForShadowAsync(client, worker,
            () => ledger.Snapshot(shadow),
            status => worker.SyncedGeneration >= publication.Generation
                && status.LastComparedGeneration >= publication.Generation
                && status.Comparisons > baseline.Comparisons
                && status.UnexplainedDifferences == 0);
        var model = await store.GetBoardReadModelAsync(ProjectName, default);
        Assert.Contains(model.Lanes.Single(lane => lane.State == TaskStates.Ready).Cards, card => card.TaskKey == Key);
        Assert.True(model.WorkspaceSourceGeneration >= publication.Generation);
        Assert.True(model.WorkspaceSourceGeneration <= worker.SyncedGeneration);
        Assert.Equal(0, afterMove.UnexplainedDifferences);
        Assert.True(afterMove.Comparisons >= 2);
        // A later watcher publication can advance the mirror without another
        // grouped read requesting a comparison.
        Assert.True(afterMove.LastComparedGeneration >= publication.Generation);

        // A change the workspace never made is recorded by card id and field.
        var card = await TaskServerCardAsync(store);
        await store.UpdateTaskAsync(card.ProjectId, card.TaskId,
            new UpdateTaskRequest("Renamed on the Task Server", null, null, card.Version), "test", default);
        (await client.GetAsync("/api/tasks/grouped")).EnsureSuccessStatusCode();
        await worker.RunCycleAsync(default);
        await WaitForShadowAsync(client, worker,
            () => ledger.Snapshot(shadow),
            status => status.UnexplainedDifferences == 1
                && status.Differences.Any(difference => difference.TaskKey == Key
                    && difference.Field == BoardShadowComparison.TitleField
                    && difference.TaskServerValue == "Renamed on the Task Server"));
        var status = await client.GetFromJsonAsync<BoardSourceStatusResponse>("/api/admin/board-source");
        var difference = Assert.Single(status!.Differences);
        Assert.Equal((Key, BoardShadowComparison.TitleField, "Move me", "Renamed on the Task Server"),
            (difference.TaskKey, difference.Field, difference.WorkspaceValue, difference.TaskServerValue));
        Assert.Equal(1, status.UnexplainedDifferences);

        var explain = await client.PostAsJsonAsync("/api/admin/board-source/differences/explain",
            new BoardSourceEndpoints.ExplainBoardDifferenceBody(difference.Fingerprint, "Seeded by the test"));
        explain.EnsureSuccessStatusCode();
        Assert.Equal(0, (await explain.Content.ReadFromJsonAsync<BoardSourceStatusResponse>())!.UnexplainedDifferences);
    }

    private static async Task<BoardSourceStatusResponse> WaitForShadowAsync(
        HttpClient client,
        BoardShadowWorker worker,
        Func<BoardSourceStatusResponse> snapshot,
        Func<BoardSourceStatusResponse, bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var last = snapshot();
        try
        {
            while (true)
            {
                if (ready(last)) return last;
                using var read = await client.GetAsync("/api/tasks/grouped", deadline.Token);
                read.EnsureSuccessStatusCode();
                await worker.RunCycleAsync(deadline.Token);
                last = snapshot();
                if (ready(last)) return last;
                await Task.Delay(10, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Assert.Fail($"Board shadow did not settle: {JsonSerializer.Serialize(last)}");
            throw;
        }
    }

    [Fact]
    public async Task One_project_write_imports_only_that_project_and_other_boards_answer_304()
    {
        const string second = "board-source-second";
        const string third = "board-source-third";
        foreach (var (name, key) in new[] { (second, "BSS-1"), (third, "BSTH-1") })
        {
            var folder = Path.Combine(_workspace, "projects", name, TaskStates.Backlog, key.ToLowerInvariant());
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id = key.ToLowerInvariant(), key, title = key, state = TaskStates.Backlog, order = 1, agent = "claude",
            }));
        }

        await using var taskServer = new TaskServerFactory(_taskServerData);
        var store = taskServer.Services.GetRequiredService<TaskServerStore>();
        var workspace = await store.CreateWorkspaceAsync(new AgentStudio.TaskServer.Contracts.CreateWorkspaceRequest("Board source"), "test", default);
        foreach (var (name, prefix) in new[] { (ProjectName, "BST"), (second, "BSS"), (third, "BTH") })
            await store.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, name, prefix), "test", default);

        await using var backend = BuildBackend(taskServer, BoardSourceSetting.TaskServer, second, third);
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var worker = backend.Services.GetRequiredService<BoardShadowWorker>();
        var boardClient = backend.Services.GetRequiredService<TaskServerBoardClient>();
        var index = backend.Services.GetRequiredService<TaskIndexCache>();
        await worker.RunCycleAsync(default);
        var unchanged = new List<(string Name, BoardReadModelResponse Model)>();
        foreach (var name in new[] { second, third })
            unchanged.Add((name, await store.GetBoardReadModelAsync(name, default)));

        var move = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Ready });
        move.EnsureSuccessStatusCode();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var publication = await index.WaitForCurrentMutationPublicationAsync(deadline.Token);
        Assert.True(await worker.EnsureSyncedAsync(publication.Generation, TimeSpan.FromSeconds(30), deadline.Token));
        Assert.Equal(worker.SyncedGeneration, await store.GetBoardWorkspaceGenerationAsync(default));
        Assert.Equal(worker.SyncedGeneration, (await store.GetBoardReadModelAsync(ProjectName, default)).WorkspaceSourceGeneration);
        foreach (var (name, before) in unchanged)
        {
            var after = await store.GetBoardReadModelAsync(name, default);
            Assert.Equal(before.WorkspaceSourceGeneration, after.WorkspaceSourceGeneration);
            Assert.Equal(before.ETag, after.ETag);
            Assert.Equal(TaskServerBoardReadStatus.NotModified,
                (await boardClient.GetBoardAsync(name, before.ETag, default)).Status);
        }
    }

    [Fact]
    public async Task Task_server_source_answers_the_board_from_the_task_server_and_sees_its_own_write()
    {
        await using var taskServer = new TaskServerFactory(_taskServerData);
        var store = taskServer.Services.GetRequiredService<TaskServerStore>();
        var workspace = await store.CreateWorkspaceAsync(new AgentStudio.TaskServer.Contracts.CreateWorkspaceRequest("Board source"), "test", default);
        await store.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, ProjectName, "BST"), "test", default);

        await using var backend = BuildBackend(taskServer, BoardSourceSetting.TaskServer);
        using var client = backend.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        var worker = backend.Services.GetRequiredService<BoardShadowWorker>();
        var index = backend.Services.GetRequiredService<TaskIndexCache>();
        await worker.RunCycleAsync(default);

        using (var initialSync = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var initialPublication = await index.WaitForCurrentMutationPublicationAsync(initialSync.Token);
            Assert.Contains(initialPublication.Live, task => task.Key == Key && task.State == TaskStates.Backlog);
            Assert.True(await worker.EnsureSyncedAsync(initialPublication.Generation, TimeSpan.FromSeconds(30), initialSync.Token));
        }
        var first = await ReadBoardAsync(client);
        Assert.Equal(BoardSourceSetting.TaskServer, first.Source);
        Assert.Contains(first.Lanes.GetProperty("backlog").EnumerateArray(), item => item.GetProperty("key").GetString() == Key);

        var move = await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Ready });
        move.EnsureSuccessStatusCode();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var publication = await index.WaitForCurrentMutationPublicationAsync(deadline.Token);
        Assert.Contains(publication.Live, task => task.Key == Key && task.State == TaskStates.Ready);
        Assert.True(await worker.EnsureSyncedAsync(publication.Generation, TimeSpan.FromSeconds(30), deadline.Token));
        var moved = await ReadBoardAsync(client);
        Assert.Contains(moved.Lanes.GetProperty("ready").EnumerateArray(), item => item.GetProperty("key").GetString() == Key);
        Assert.Equal(TaskStates.Ready, (await TaskServerCardAsync(store)).State);

        // A Task Server-only change reaches the board: the Task Server answers.
        var card = await TaskServerCardAsync(store);
        await store.UpdateTaskAsync(card.ProjectId, card.TaskId,
            new UpdateTaskRequest("Task Server title", null, null, card.Version), "test", default);
        var renamed = await ReadBoardAsync(client);
        Assert.Contains(renamed.Lanes.GetProperty("ready").EnumerateArray(),
            item => item.GetProperty("title").GetString() == "Task Server title");
        Assert.NotEqual(moved.ETag, renamed.ETag);

        // Rollback is the setting: the workspace answers again.
        backend.Services.GetRequiredService<IConfiguration>()[BoardSourceSetting.SectionKey] = BoardSourceSetting.Workspace;
        var rolledBack = await ReadBoardAsync(client);
        Assert.Equal(BoardSourceSetting.Workspace, rolledBack.Source);
        Assert.Contains(rolledBack.Lanes.GetProperty("ready").EnumerateArray(),
            item => item.GetProperty("title").GetString() == "Move me");
    }

    private static async Task<(string Source, string? ETag, JsonElement Lanes)> ReadBoardAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/tasks/grouped");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("0", response.Headers.GetValues("X-Board-Git-Spawns").Single());
        var lanes = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.Headers.GetValues("X-Board-Source").Single(), response.Headers.ETag?.ToString(), lanes);
    }

    private static async Task<TaskDto> TaskServerCardAsync(TaskServerStore store)
        => (await store.GetTaskAsync(ProjectName, Key, default))!;

    private WebApplicationFactory<Program> BuildBackend(TaskServerFactory taskServer, string source, params string[] additionalProjects)
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = ProjectName,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _watchPath,
                    ["TaskIndexCache:SafetyTtlSeconds"] = "3600",
                    ["TaskIndexCache:RefreshCoalesceMilliseconds"] = "0",
                    ["GitStateIndex:SweepIntervalSeconds"] = "3600",
                    ["GitStateIndex:MaxRetries"] = "0",
                    [BoardSourceSetting.SectionKey] = source,
                    ["Board:TaskServer:BaseUrl"] = "http://localhost/",
                    ["Board:Shadow:SyncIntervalSeconds"] = "3600",
                };
                for (var i = 0; i < additionalProjects.Length; i++)
                {
                    var path = Path.Combine(_workspace, "projects", additionalProjects[i]);
                    settings[$"WatchPaths:{i + 1}:Name"] = additionalProjects[i];
                    settings[$"WatchPaths:{i + 1}:Path"] = path;
                    settings[$"WatchPaths:{i + 1}:RootPath"] = path;
                }
                configuration.AddInMemoryCollection(settings);
            });
            builder.ConfigureTestServices(services =>
            {
                // Each test owns mirror cycles and awaits index publications explicitly.
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.AddHttpClient(TaskServerBoardClient.ClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => taskServer.Server.CreateHandler());
            });
        });

    private sealed class TaskServerFactory(string dataDirectory) : WebApplicationFactory<TaskServerProgram>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            // Build routing before the board client's bounded import/read requests,
            // as TestHostFactory does for the backend. Cold routing is fixture setup.
            using var client = host.GetTestClient();
            using var response = client.GetAsync(TestHostFactory.EndpointWarmUpPath).GetAwaiter().GetResult();
            return host;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = dataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                    ["TaskServer:RetentionSchedulerEnabled"] = "false",
                }));
        }
    }
}
