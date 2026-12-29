using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.Review;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class TaskCoreEndpointTests : IClassFixture<TaskCoreEndpointTests.CoreHost>, IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "task-core-http-" + Guid.NewGuid().ToString("N"));
    private string Jobs => _sharedJobs ?? Path.Combine(_root, "jobs");
    private string? _sharedJobs;
    private readonly CoreHost _host;

    public sealed class CoreHost() : BoardTestHost("task-core-", "Core Project")
    {
        protected override IEnumerable<KeyValuePair<string, string?>> Settings()
            => new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(Root, "workspace"),
                ["ErrorHandling:IncludeExceptionDetails"] = "true",
                ["WatchPaths:0:RootPath"] = Root,
            };
    }

    private void ResetBoard()
    {
        _host.Reset();
        _sharedJobs = _host.WatchPath("Core Project");
    }

    public TaskCoreEndpointTests(ITestOutputHelper output, CoreHost host)
    {
        _output = output;
        _host = host;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"key\":\"AGT-G12\"}")]
    [InlineData("{\"key\":\"AGT-G12\",\"milestone\":\"M2\"}")]
    public async Task GoalLink_RoundTripsAcrossMetadataRewriteAndLaneMove(string? goalJson)
    {
        ResetBoard();
        const string id = "AGT-goal";
        Seed(id, TaskStates.Backlog);
        var originalPath = Path.Combine(Jobs, TaskStates.Backlog, id, "task.json");
        var metadata = JsonNode.Parse(File.ReadAllText(originalPath))!;
        if (goalJson is not null)
        {
            metadata["goal"] = JsonNode.Parse(goalJson);
            File.WriteAllText(originalPath, metadata.ToJsonString());
        }
        Directory.CreateDirectory(Path.Combine(Jobs, TaskStates.Preparation));
        var factory = _host.Factory;
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, id);
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        var expected = goalJson is null ? null : JsonSerializer.Deserialize<TaskGoalLink>(goalJson);
        var url = $"/api/tasks/{id}";
        var scope = $"?project={project.Id}";

        async Task AssertReads()
        {
            Assert.Equal(expected, index.GetCore(id, Jobs).Record!.Goal);
            using var detail = await client.GetAsync(url + scope);
            detail.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            AssertGoal(body.RootElement.GetProperty("info"));

            using var core = await client.GetAsync(url + "/core" + scope);
            core.EnsureSuccessStatusCode();
            using var coreBody = JsonDocument.Parse(await core.Content.ReadAsStringAsync());
            AssertGoal(coreBody.RootElement);

            using var list = await client.GetAsync("/api/tasks" + scope);
            list.EnsureSuccessStatusCode();
            using var listBody = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            AssertGoal(Assert.Single(listBody.RootElement.EnumerateArray(),
                card => card.GetProperty("id").GetString() == id));
        }

        void AssertGoal(JsonElement card)
        {
            if (goalJson is null)
                Assert.False(card.TryGetProperty("goal", out _));
            else
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(goalJson),
                    JsonNode.Parse(card.GetProperty("goal").GetRawText())));
        }

        await AssertReads();
        using (var edit = await client.PutAsJsonAsync(url + "/title" + scope, new { title = "Edited" }))
            edit.EnsureSuccessStatusCode();
        using (var rewritten = JsonDocument.Parse(File.ReadAllText(originalPath)))
            AssertGoal(rewritten.RootElement);

        using (var move = await client.PostAsJsonAsync(url + "/move" + scope,
            new { targetState = TaskStates.Preparation }))
            move.EnsureSuccessStatusCode();
        var movedPath = Path.Combine(Jobs, TaskStates.Preparation, id, "task.json");
        using (var moved = JsonDocument.Parse(File.ReadAllText(movedPath)))
            AssertGoal(moved.RootElement);
        await AssertReads();
    }

    [Fact]
    public async Task LegacyDetail_UsesPublishedCardWhileOtherCardsAreDirty_WithoutTokenFold()
    {
        Seed("AGT-target", TaskStates.Ready);
        Seed("AGT-other", TaskStates.Ready);
        var tokenReader = new FakeTokenAggregator(new Dictionary<string, Dictionary<string, TaskTokenSummary>>());
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ITokenAggregator>();
                services.AddSingleton<ITokenAggregator>(tokenReader);
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        client.DefaultRequestHeaders.Add("X-Task-Switch-Trace", "1");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-target");
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        var other = index.GetDetailFacts("AGT-other", Jobs).Info!;
        index.Invalidate();
        // A real mutation writes task.json before it publishes; a rescan then adopts the same facts.
        Assert.True(TaskJsonFile.UpdateField(other.FolderPath, "title", "Other changed", NullLogger.Instance));
        index.PublishCore(other with { Title = "Other changed" });

        var completedReads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedReads = 0;
        factory.Services.GetRequiredService<TaskDetailLatencyMetrics>().ObservationRecorded += () =>
        {
            if (Interlocked.Increment(ref observedReads) >= 2)
                completedReads.TrySetResult();
        };

        using var detail = await client.GetAsync($"/api/tasks/AGT-target?project={project.Id}");
        detail.EnsureSuccessStatusCode();
        Assert.Equal("ready", detail.Headers.GetValues("X-Task-Detail-Freshness").Single());
        Assert.Equal("0", detail.Headers.GetValues("X-Task-Detail-Workspace-Scans").Single());
        Assert.Empty(tokenReader.Calls);
        using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal("AGT-target", body.RootElement.GetProperty("info").GetProperty("id").GetString());

        var target = index.GetDetailFacts("AGT-target", Jobs).Info!;
        Assert.True(TaskJsonFile.UpdateField(target.FolderPath, "title", "Target changed", NullLogger.Instance));
        index.PublishCore(target with { Title = "Target changed" });
        using var after = await client.GetAsync($"/api/tasks/AGT-target?project={project.Id}");
        after.EnsureSuccessStatusCode();
        using var changed = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
        Assert.Equal("Target changed", changed.RootElement.GetProperty("info").GetProperty("title").GetString());

        await completedReads.Task.WaitAsync(TimeSpan.FromSeconds(30));

        using var latency = await client.GetAsync("/api/runtime/task-detail-latency");
        latency.EnsureSuccessStatusCode();
        using var measurement = JsonDocument.Parse(await latency.Content.ReadAsStringAsync());
        Assert.True(measurement.RootElement.GetProperty("count").GetInt32() >= 2);
    }

    [Fact]
    public async Task LegacyDetail_RetainsWarmedReceiptTokenSummary()
    {
        Seed("AGT-tokens", TaskStates.Ready);
        var taskJson = Path.Combine(Jobs, TaskStates.Ready, "AGT-tokens", "task.json");
        var task = JsonNode.Parse(File.ReadAllText(taskJson))!;
        task["tokenSummary"] = JsonSerializer.SerializeToNode(new
        {
            calls = 1, inputTokens = 5000, outputTokens = 500,
            cacheReadTokens = 0, cacheCreationTokens = 0, totalTokens = 5500,
            allModelsPriced = true, lastModel = "claude-opus-4-8",
            lastUpdate = "2026-10-21T08:00:00Z",
            entries = new[] { new {
                ts = "2026-10-21T08:00:00Z", model = "claude-opus-4-8",
                participantId = "agent:claude", inputTokens = 5000,
                outputTokens = 500, cacheReadTokens = 0,
                cacheCreationTokens = 0, modelPriced = true,
            } },
        });
        File.WriteAllText(taskJson, task.ToJsonString());
        await using var factory = Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-tokens");
        var tokens = factory.Services.GetRequiredService<TaskTokenUsageCache>();
        Assert.True(tokens.Get(project.DisplayName, Jobs, "AGT-tokens")?.TotalTokens > 0);

        using var response = await client.GetAsync($"/api/tasks/AGT-tokens?project={project.Id}");
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("info").GetProperty("tokenSummary")
            .GetProperty("totalTokens").GetInt64() > 0);
    }

    [Fact]
    [Trait("Category", "ReviewBase")]
    public async Task DurableMutations_AreVisibleToTheNextDetailRequest()
    {
        Seed("AGT-edit", TaskStates.Ready);
        Seed("AGT-move", TaskStates.Backlog);
        // A draft has task metadata, a prompt and timeline notes, but no run or result evidence.
        Seed("AGT-delete", TaskStates.Ready, includeStatusEvidence: false);
        // The original delete fixture included status.md, which must be retained.
        Seed("AGT-delete-protected", TaskStates.Ready);
        Seed("AGT-primary", TaskStates.Ready);
        Seed("AGT-secondary", TaskStates.Ready);
        Seed("AGT-archive", TaskStates.Completed, requiresIntegration: false);
        Directory.CreateDirectory(Path.Combine(Jobs, TaskStates.Preparation));
        Directory.CreateDirectory(Path.Combine(Jobs, TaskStates.Archive));
        await using var factory = Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-edit");
        var index = factory.Services.GetRequiredService<TaskIndexCache>();

        using (var put = await client.PutAsJsonAsync(
            $"/api/tasks/AGT-edit/title?project={project.Id}", new { title = "Edited" }))
            put.EnsureSuccessStatusCode();
        using (var detail = await client.GetAsync($"/api/tasks/AGT-edit?project={project.Id}"))
        {
            detail.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal("Edited", body.RootElement.GetProperty("info").GetProperty("title").GetString());
        }

        using (var move = await client.PostAsJsonAsync(
            $"/api/tasks/AGT-move/move?project={project.Id}",
            new { targetState = TaskStates.Preparation }))
            move.EnsureSuccessStatusCode();
        using (var detail = await client.GetAsync($"/api/tasks/AGT-move?project={project.Id}"))
        {
            detail.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(TaskStates.Preparation,
                body.RootElement.GetProperty("info").GetProperty("state").GetString());
        }

        using (var delete = await client.DeleteAsync($"/api/tasks/AGT-delete?project={project.Id}"))
            Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        using (var detail = await client.GetAsync($"/api/tasks/AGT-delete?project={project.Id}"))
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);

        var evidencePath = Path.Combine(Jobs, TaskStates.Ready, "AGT-delete-protected", "status.md");
        var evidence = File.ReadAllText(evidencePath);
        using (var delete = await client.DeleteAsync($"/api/tasks/AGT-delete-protected?project={project.Id}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
            using var body = JsonDocument.Parse(await delete.Content.ReadAsStringAsync());
            Assert.Equal("card-delete-protected", body.RootElement.GetProperty("error").GetString());
            var message = body.RootElement.GetProperty("message").GetString()!;
            Assert.Contains("Evidence: status.md.", message);
            Assert.Contains("POST /api/tasks/AGT-delete-protected/move", message);
            Assert.Contains($"targetState={TaskStates.Archive}", message);
        }
        using (var detail = await client.GetAsync($"/api/tasks/AGT-delete-protected?project={project.Id}"))
            detail.EnsureSuccessStatusCode();
        Assert.Equal(evidence, File.ReadAllText(evidencePath));

        string restoreToken;
        using (var merge = await client.PostAsJsonAsync(
            $"/api/tasks/AGT-primary/merge?project={project.Id}",
            new { secondaryId = "AGT-secondary", mode = MergeModes.Consolidate }))
        {
            merge.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await merge.Content.ReadAsStringAsync());
            restoreToken = body.RootElement.GetProperty("restoreToken").GetString()!;
        }
        using (var detail = await client.GetAsync($"/api/tasks/AGT-secondary?project={project.Id}"))
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        index.Invalidate();
        index.GetSnapshot();
        using (var detail = await client.GetAsync($"/api/tasks/AGT-secondary?project={project.Id}"))
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        using (var undo = await client.PostAsJsonAsync(
            "/api/tasks/AGT-primary/merge/undo", new { restoreToken }))
            undo.EnsureSuccessStatusCode();
        using (var restored = await client.GetAsync($"/api/tasks/AGT-secondary?project={project.Id}"))
            restored.EnsureSuccessStatusCode();

        using (var archive = await client.PostAsJsonAsync(
            $"/api/tasks/AGT-archive/move?project={project.Id}",
            new { targetState = TaskStates.Archive }))
            archive.EnsureSuccessStatusCode();
        using (var detail = await client.GetAsync($"/api/tasks/AGT-archive?project={project.Id}"))
        {
            detail.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(TaskStates.Archive,
                body.RootElement.GetProperty("info").GetProperty("state").GetString());
        }
    }

    [Fact]
    public async Task ChangeProject_PublishesTheDestinationBeforeTheNextDetail()
    {
        Seed("AGT-transfer", TaskStates.Ready);
        var destination = Path.Combine(_root, "destination-jobs");
        Directory.CreateDirectory(destination);
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WatchPaths:1:Name"] = "Destination Project",
                    ["WatchPaths:1:Path"] = destination,
                    ["WatchPaths:1:RootPath"] = _root,
                })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var source = registry.FindByStorageLocation(Jobs)!;
        var target = registry.EnsureProjectForStorage(destination,
            "Destination Project", DefaultWorkspace.Id);
        var occupiedKey = target.ShortCode + "-1";
        var occupied = Path.Combine(destination, TaskStates.Ready, occupiedKey);
        Directory.CreateDirectory(occupied);
        File.WriteAllText(Path.Combine(occupied, "task.json"),
            JsonSerializer.Serialize(new { id = occupiedKey, title = "Legacy key collision",
                state = TaskStates.Ready, order = 1 }));
        await WarmIndexAsync(factory, "AGT-transfer");
        // The collision folder lands after the host started, so the warm index
        // may not hold it yet; only a resident card reserves its key.
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        await WaitForResidentAsync(factory, occupiedKey, destination);

        using (var move = await client.PostAsJsonAsync(
            $"/api/tasks/AGT-transfer/change-project?project={source.Id}",
            new { targetProject = target.Id }))
            Assert.True(move.IsSuccessStatusCode, await move.Content.ReadAsStringAsync());
        using (var old = await client.GetAsync($"/api/tasks/AGT-transfer?project={source.Id}"))
            Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        using (var oldCore = await client.GetAsync($"/api/tasks/AGT-transfer/core?project={source.Id}"))
            Assert.Equal(HttpStatusCode.NotFound, oldCore.StatusCode);
        Assert.Single(index.GetAllResidentTasks(), task => task.Id == "AGT-transfer");
        using (var moved = await client.GetAsync($"/api/tasks/AGT-transfer?project={target.Id}"))
        {
            moved.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await moved.Content.ReadAsStringAsync());
            Assert.Equal(destination, body.RootElement.GetProperty("info")
                .GetProperty("watchPath").GetString());
            Assert.Equal(target.ShortCode + "-2", body.RootElement.GetProperty("info")
                .GetProperty("key").GetString());
        }
    }

    [Fact]
    public async Task DetailReads_MeetFleetMutationP95Budget()
    {
        for (var i = 0; i < 10; i++) Seed($"AGT-load-{i}", TaskStates.Progress);
        for (var i = 0; i < 2790; i++)
        {
            var folder = Path.Combine(Jobs, TaskStates.Ready, $"AGT-fixture-{i}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"),
                JsonSerializer.Serialize(new { id = $"AGT-fixture-{i}", key = $"CP-{10000 + i}", title = "Fixture",
                    state = TaskStates.Ready, order = i, ownerClientId = "local-default",
                    fixture = true }));
        }
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 21, 8, 0, 0, TimeSpan.Zero));
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.RemoveAll<TaskIndexCache>();
                services.AddSingleton(provider =>
                {
                    var scanner = provider.GetRequiredService<TaskScannerService>();
                    return new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance,
                        provider.GetRequiredService<IConfiguration>(), () =>
                        {
                            // A request-path full scan spends a deterministic 500 ms
                            // of the injected latency budget. Background drift scans
                            // have no request trace and do not charge this budget.
                            if (TaskSwitchTrace.Current is not null)
                                clock.Advance(TimeSpan.FromMilliseconds(500));
                            return scanner.ScanAllJobsRaw();
                        }, timeProvider: clock);
                });
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        client.DefaultRequestHeaders.Add("X-Task-Switch-Trace", "1");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        index.GetSnapshot();
        var durations = new List<double>();
        var serverDurations = new List<double>();
        for (var i = 0; i < 60; i++)
        {
            if (i % 10 == 0)
            {
                // Six writes per injected minute, spread over ten active cards.
                var identity = $"AGT-load-{i / 10}";
                using var write = await client.PutAsJsonAsync(
                    $"/api/tasks/{identity}/title?project={project.Id}", new { title = $"Write {i}" });
                write.EnsureSuccessStatusCode();
            }
            clock.Advance(TimeSpan.FromSeconds(1));
            var started = clock.GetTimestamp();
            using var response = await client.GetAsync($"/api/tasks/AGT-load-{i % 10}?project={project.Id}");
            response.EnsureSuccessStatusCode();
            Assert.Equal("0", response.Headers.GetValues("X-Task-Detail-Workspace-Scans").Single());
            durations.Add(clock.GetElapsedTime(started).TotalMilliseconds);
            var timing = response.Headers.GetValues("Server-Timing").SelectMany(value => value.Split(','))
                .Select(value => value.Trim()).First(value => value.StartsWith("task-op;dur=", StringComparison.Ordinal));
            serverDurations.Add(double.Parse(timing["task-op;dur=".Length..], CultureInfo.InvariantCulture));
        }
        durations.Sort();
        var p50 = durations[(int)Math.Ceiling(durations.Count * 0.5) - 1];
        var p95 = durations[(int)Math.Ceiling(durations.Count * 0.95) - 1];
        Assert.True(p50 < 100, $"Card detail p50 {p50:F1} ms exceeds 100 ms.");
        Assert.True(p95 < 300, $"Card detail p95 {p95:F1} ms exceeds 300 ms.");
        Assert.Equal(2800, index.GetAllResidentTasks().Count);
        serverDurations.Sort();
        Assert.True(serverDurations[56] < 300,
            $"Traced task-op p95 {serverDurations[56]:F1} ms exceeds 300 ms.");
        _output.WriteLine("Traced detail Server-Timing task-op: p50={0:F1} ms, p95={1:F1} ms, max={2:F1} ms (60 reads, 2800 cards).",
            serverDurations[29], serverDurations[56], serverDurations[^1]);
    }

    [Theory]
    [InlineData(200, "AGT-2993")]
    [InlineData(252, "AGT-2929")]
    public async Task LongIdentity_ResolvesByFullIdKeyAndLegacyPrefix(int length, string key)
    {
        ResetBoard();
        var id = "long-task-" + new string('a', length - "long-task-".Length);
        Seed(id, TaskStates.Ready, key: key);
        var factory = _host.Factory;
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, id);

        foreach (var reference in new[] { id, key, id[..128] })
        {
            using var response = await client.GetAsync($"/api/tasks/{reference}/core?project={project.Id}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(id, body.RootElement.GetProperty("id").GetString());
            Assert.Equal(key, body.RootElement.GetProperty("key").GetString());
        }
    }

    [Fact]
    public async Task WarmCore_IsBoundedValidatedAndIndependentOfDirtyBoard()
    {
        Seed("AGT-core", TaskStates.Ready);
        Assert.True(TaskJsonFile.UpdateField(Path.Combine(Jobs, TaskStates.Ready, "AGT-core"), "pinMode", "hard", NullLogger.Instance));
        Seed("AGT-archive", TaskStates.Archive);
        await using var factory = Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = registry.FindByStorageLocation(Jobs);
        Assert.NotNull(project);
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        await WarmIndexAsync(factory, "AGT-core");
        var url = $"/api/tasks/AGT-core/core?project={project!.Id}";

        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length <= 16 * 1024);
        using var body = JsonDocument.Parse(bytes);
        Assert.Equal("ready", body.RootElement.GetProperty("state").GetString());
        Assert.Equal("AGT-core", body.RootElement.GetProperty("id").GetString());
        Assert.Equal("hard", body.RootElement.GetProperty("pins").GetProperty("pinMode").GetString());
        Assert.Equal(Jobs, body.RootElement.GetProperty("watchPath").GetString());
        Assert.Equal(Path.Combine(Jobs, TaskStates.Ready, "AGT-core"),
            body.RootElement.GetProperty("folderPath").GetString());
        Assert.Equal("ready", body.RootElement.GetProperty("prompt").GetProperty("state").GetString());
        var timeline = body.RootElement.GetProperty("timeline");
        Assert.Equal(5, timeline.GetProperty("events").GetArrayLength());
        Assert.True(Encoding.UTF8.GetByteCount(timeline.GetRawText()) <= 2048);
        Assert.NotNull(response.Headers.ETag);

        using (var traced = new HttpRequestMessage(HttpMethod.Get, url))
        {
            traced.Headers.Add("X-Task-Switch-Trace", "1");
            traced.Headers.Add("X-Task-Switch-Id", Guid.NewGuid().ToString("N"));
            traced.Headers.Add("X-Task-Request-Id", Guid.NewGuid().ToString("N"));
            using var measured = await client.SendAsync(traced);
            measured.EnsureSuccessStatusCode();
            Assert.Equal("0", measured.Headers.GetValues("X-Task-Core-Git-Spawns").Single());
            Assert.Equal("0", measured.Headers.GetValues("X-Task-Core-Workspace-Scans").Single());
            var timings = string.Join(",", measured.Headers.GetValues("Server-Timing"));
            foreach (var stage in new[] { "task-core", "core-index", "core-runtime", "core-serialize" })
                Assert.Contains(stage + ";dur=", timings, StringComparison.Ordinal);
        }

        using var conditional = new HttpRequestMessage(HttpMethod.Get, url);
        conditional.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        using var notModified = await client.SendAsync(conditional);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Contains("core-serialize;dur=0.000", string.Join(",", notModified.Headers.GetValues("Server-Timing")),
            StringComparison.Ordinal);

        using (var changed = await client.PutAsJsonAsync(
            $"/api/tasks/AGT-core/title?project={project.Id}", new { title = "New title" }))
            changed.EnsureSuccessStatusCode();
        using (var updated = await client.GetAsync(url))
        {
            updated.EnsureSuccessStatusCode();
            using var latest = JsonDocument.Parse(await updated.Content.ReadAsByteArrayAsync());
            Assert.Equal("New title", latest.RootElement.GetProperty("title").GetString());
            Assert.NotEqual(response.Headers.ETag, updated.Headers.ETag);
        }

        index.Invalidate();
        using var dirtyRequest = new HttpRequestMessage(HttpMethod.Get, url);
        dirtyRequest.Headers.Add("X-Task-Switch-Trace", "1");
        using var dirty = await client.SendAsync(dirtyRequest);
        Assert.Equal(HttpStatusCode.OK, dirty.StatusCode);
        Assert.Equal("0", dirty.Headers.GetValues("X-Task-Core-Workspace-Scans").Single());

        using var archive = await client.GetAsync($"/api/tasks/AGT-archive/core?project={project.Id}");
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        using var archived = JsonDocument.Parse(await archive.Content.ReadAsByteArrayAsync());
        Assert.Equal(TaskStates.Archive, archived.RootElement.GetProperty("lane").GetString());

        using var unknown = await client.GetAsync($"/api/tasks/AGT-unknown/core?project={project.Id}");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task DetailResources_AreTypedConditionalAndGenerationBound()
    {
        ResetBoard();
        Seed("AGT-core", TaskStates.Ready);
        var factory = _host.Factory;
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        await WarmIndexAsync(factory, "AGT-core");
        using var coreResponse = await client.GetAsync($"/api/tasks/AGT-core/core?project={project.Id}");
        coreResponse.EnsureSuccessStatusCode();
        using var core = JsonDocument.Parse(await coreResponse.Content.ReadAsStringAsync());
        // The 64-bit generation is a string so JavaScript clients echo it exactly.
        Assert.Equal(JsonValueKind.String, core.RootElement.GetProperty("coreVersion").ValueKind);
        var generation = long.Parse(core.RootElement.GetProperty("coreVersion").GetString()!, CultureInfo.InvariantCulture);
        var scans = index.Misses;

        var url = $"/api/tasks/AGT-core/details/documents?project={project.Id}&generation={generation}&name=prompt";
        using var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("documents", body.RootElement.GetProperty("resource").GetString());
        Assert.Equal("ready", body.RootElement.GetProperty("state").GetString());
        Assert.Equal("AGT-core", body.RootElement.GetProperty("id").GetString());
        Assert.Equal(generation.ToString(CultureInfo.InvariantCulture), body.RootElement.GetProperty("coreVersion").GetString());
        Assert.Equal(900, body.RootElement.GetProperty("data").GetProperty("markdown")
            .GetString()!.EnumerateRunes().Count());
        Assert.False(body.RootElement.TryGetProperty("info", out _));
        Assert.NotNull(response.Headers.ETag);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, url);
        conditional.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        using var notModified = await client.SendAsync(conditional);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);

        using var stale = await client.GetAsync($"/api/tasks/AGT-core/details/usage?project={project.Id}&generation=0");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var history = await client.GetAsync($"/api/tasks/AGT-core/details/history?project={project.Id}&generation={generation}");
        history.EnsureSuccessStatusCode();
        using var git = await client.GetAsync($"/api/tasks/AGT-core/details/git?project={project.Id}&generation={generation}");
        git.EnsureSuccessStatusCode();
        using var gitBody = JsonDocument.Parse(await git.Content.ReadAsStringAsync());
        Assert.Equal("git", gitBody.RootElement.GetProperty("resource").GetString());
        Assert.Equal(JsonValueKind.Object, gitBody.RootElement.GetProperty("data").ValueKind);
        Assert.False(gitBody.RootElement.TryGetProperty("info", out _));
        Assert.NotNull(git.Headers.ETag);
        Assert.Equal(scans, index.Misses);
    }

    [Fact]
    public async Task SkillsResource_ListsReceiptsByAttemptAndRevision()
    {
        ResetBoard();
        // AGT-5262: the card detail lists each attempt's skill receipts, read from results.
        Seed("AGT-core", TaskStates.Ready);
        Seed("AGT-empty", TaskStates.Ready);
        var results = Path.Combine(Jobs, TaskStates.Ready, "AGT-core", "results");
        RunSkillCandidate Candidate(string id, string reason) => new(id, "1.0.0", new string('a', 64), 900, reason);
        RunSkillSelection Selection(string attemptId) => new(new RunSkillReceipt("selection", "AGT-core", attemptId,
            "coding", "developer", "rev", null, null, null, 1,
            [Candidate("studio/angular", "included"), Candidate("studio/dotnet", "excluded-trigger")]), []);
        var later = Selection("attempt-later");
        var earlier = Selection("attempt-earlier");
        earlier.WriteReceipt(results);
        earlier.WriteReceipt(results, earlier.Revise([Candidate("studio/dotnet", "extension")]));
        later.WriteReceipt(results);
        foreach (var file in Directory.GetFiles(results))
            File.SetLastWriteTimeUtc(file, File.ReadAllText(file).Contains("attempt-later")
                ? new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc)
                : new DateTime(2026, 12, 21, 9, file.EndsWith("-r2.json", StringComparison.Ordinal) ? 30 : 0, 0, DateTimeKind.Utc));
        File.WriteAllText(Path.Combine(results, "skill-selection-" + new string('f', 24) + "-r1.json"), "{ not json");
        File.WriteAllText(Path.Combine(results, "skill-selection-notes.json"), "{}");

        var factory = _host.Factory;
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-core");

        using var response = await client.GetAsync($"/api/tasks/AGT-core/details/skills?project={project.Id}");
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("skills", body.RootElement.GetProperty("resource").GetString());
        var data = body.RootElement.GetProperty("data");
        var receipts = data.GetProperty("receipts").EnumerateArray().ToArray();
        Assert.Equal(["attempt-earlier:1:1", "attempt-earlier:1:2", "attempt-later:2:1"], receipts.Select(entry =>
            $"{entry.GetProperty("receipt").GetProperty("attemptId").GetString()}:{entry.GetProperty("attempt").GetInt32()}:"
            + entry.GetProperty("receipt").GetProperty("revision").GetInt32()));
        var extended = receipts[1].GetProperty("receipt").GetProperty("candidates").EnumerateArray()
            .Single(candidate => candidate.GetProperty("skillId").GetString() == "studio/dotnet");
        Assert.Equal("extension", extended.GetProperty("reason").GetString());
        Assert.Equal(900, extended.GetProperty("tokenCount").GetInt32());
        Assert.Equal(["skill-selection-" + new string('f', 24) + "-r1.json"],
            data.GetProperty("unreadable").EnumerateArray().Select(name => name.GetString()));

        using var empty = await client.GetAsync($"/api/tasks/AGT-empty/details/skills?project={project.Id}");
        empty.EnsureSuccessStatusCode();
        using var emptyBody = JsonDocument.Parse(await empty.Content.ReadAsStringAsync());
        Assert.Empty(emptyBody.RootElement.GetProperty("data").GetProperty("receipts").EnumerateArray());
    }

    [Fact]
    public async Task GitResource_ServesTheSignedIntegrationVerdict_AndTheContractVerdictForACodeFreeCard()
    {
        // AGT-3704: the Git resource read the projection with a key-only task,
        // whose signature never matched a signed snapshot. Every Git fact was
        // dropped, so a concept card's Git pane read integration null and the
        // Human Review Accept said "Await integration".
        Seed("AGT-coded", TaskStates.HumanReview);
        Seed("AGT-concept", TaskStates.HumanReview, requiresIntegration: false);
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>()));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        await WarmIndexAsync(factory, "AGT-coded");
        await WarmIndexAsync(factory, "AGT-concept");
        var coded = index.GetDetailFacts("AGT-coded", Jobs).Info!;
        var concept = index.GetDetailFacts("AGT-concept", Jobs).Info!;
        factory.Services.GetRequiredService<TaskListGitProjectionCache>().SetSnapshot(Jobs,
            TaskListGitProjection.Empty with
            {
                Integration = new Dictionary<string, TaskIntegrationStatus>(StringComparer.Ordinal)
                {
                    [coded.TaskKey] = new() { Status = IntegrationStatuses.Integrated, IntegrationBranch = "develop" },
                },
                Signatures = new[] { coded, concept }.ToDictionary(
                    task => task.TaskKey, TaskGitSignature.For, StringComparer.Ordinal),
            }, factory.Services.GetRequiredService<TimeProvider>().GetUtcNow(), "test");

        async Task<JsonElement> GitIntegration(string id)
        {
            using var coreResponse = await client.GetAsync($"/api/tasks/{id}/core?project={project.Id}");
            coreResponse.EnsureSuccessStatusCode();
            using var core = JsonDocument.Parse(await coreResponse.Content.ReadAsStringAsync());
            var generation = core.RootElement.GetProperty("coreVersion").GetString();
            using var git = await client.GetAsync($"/api/tasks/{id}/details/git?project={project.Id}&generation={generation}");
            git.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await git.Content.ReadAsStringAsync());
            Assert.Equal("ready", body.RootElement.GetProperty("state").GetString());
            return body.RootElement.GetProperty("data").GetProperty("integration").Clone();
        }

        Assert.Equal(IntegrationStatuses.Integrated, (await GitIntegration("AGT-coded")).GetProperty("status").GetString());
        var codeFree = await GitIntegration("AGT-concept");
        Assert.Equal(IntegrationStatuses.NotApplicable, codeFree.GetProperty("status").GetString());
        Assert.Equal("The delivery contract expects no repository change.",
            codeFree.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task ReviewResource_ServesTheSignedProjection_ThatTheFullDetailServes()
    {
        // AGT-3845: the review resource read the projection with a key-only
        // task, so a signed snapshot never matched and it served
        // reviewProjection null as ready. The card never showed which build
        // graded it, while GET /api/tasks/{id} carried workerReleaseStable.
        Seed("AGT-graded", TaskStates.HumanReview);
        const string notice = "graded by release 20261105T1059Z-review-b9a3a90d6895 (commit b9a3a90), "
            + "which differs from Stable 0.9.5 (38b28d1)";
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>()));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-graded");
        var card = factory.Services.GetRequiredService<TaskIndexCache>().GetDetailFacts("AGT-graded", Jobs).Info!;
        var report = Path.Combine(card.FolderPath, "remote-review-grade-review_bh3.md");
        File.WriteAllText(report, GradeReport("review_bh3"));
        var cache = factory.Services.GetRequiredService<TaskListGitProjectionCache>();
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        void Publish(ReviewProjectionView? view) => cache.SetSnapshot(Jobs, TaskListGitProjection.Empty with
        {
            ReviewProjection = view is null
                ? new Dictionary<string, ReviewProjectionView>(StringComparer.Ordinal)
                : new Dictionary<string, ReviewProjectionView>(StringComparer.Ordinal) { [card.TaskKey] = view },
            Signatures = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [card.TaskKey] = TaskGitSignature.For(card),
            },
        }, clock.GetUtcNow(), "test");

        async Task<JsonElement> Review()
        {
            using var coreResponse = await client.GetAsync($"/api/tasks/AGT-graded/core?project={project.Id}");
            coreResponse.EnsureSuccessStatusCode();
            using var core = JsonDocument.Parse(await coreResponse.Content.ReadAsStringAsync());
            var generation = core.RootElement.GetProperty("coreVersion").GetString();
            using var response = await client.GetAsync(
                $"/api/tasks/AGT-graded/details/review?project={project.Id}&generation={generation}");
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        // A report the published projection does not carry is pending, not ready.
        Publish(null);
        var pending = await Review();
        Assert.Equal("stale", pending.GetProperty("state").GetString());
        Assert.Equal("review-projection-pending", pending.GetProperty("reason").GetString());

        Publish(ReviewProjectionView.Empty with
        {
            Attempts =
            [
                new ReviewAttempt
                {
                    Plane = ReviewPlane.Remote, AttemptId = "review_bh3", Outcome = "Pass",
                    BuildTestsResult = "passed", ReportRef = Path.GetFileName(report),
                    WorkerReleaseId = "20261105T1059Z-review-b9a3a90d6895", WorkerReleaseStable = notice,
                },
            ],
        });
        var ready = await Review();
        Assert.Equal("ready", ready.GetProperty("state").GetString());
        Assert.Equal(notice, ready.GetProperty("data").GetProperty("reviewProjection")
            .GetProperty("attempts")[0].GetProperty("workerReleaseStable").GetString());
        using var full = await client.GetAsync($"/api/tasks/AGT-graded?project={project.Id}");
        full.EnsureSuccessStatusCode();
        using var fullBody = JsonDocument.Parse(await full.Content.ReadAsStringAsync());
        Assert.Equal(notice, fullBody.RootElement.GetProperty("info").GetProperty("reviewProjection")
            .GetProperty("attempts")[0].GetProperty("workerReleaseStable").GetString());

        // A second report the projection does not carry is pending again,
        // whatever its file time, and the card already reads it from files.
        File.WriteAllText(Path.Combine(card.FolderPath, "remote-review-grade-review_bh3_fresh.md"),
            GradeReport("review_bh3_fresh"));
        var fresh = await Review();
        Assert.Equal("stale", fresh.GetProperty("state").GetString());
        Assert.Contains(fresh.GetProperty("data").GetProperty("reviewProjection").GetProperty("attempts").EnumerateArray(),
            attempt => attempt.GetProperty("reportRef").GetString() == "remote-review-grade-review_bh3_fresh.md");
    }

    [Fact]
    public async Task ReviewFacts_StayOnTheCard_WhileALaneMoveWithholdsItsGitSnapshot()
    {
        // AGT-3845 first-run run: the proof card moved into Human Review, its
        // task signature changed, and both detail reads withheld every Git
        // fact until the next index run, the review projection with them. The
        // browser read the full detail at that moment and never showed the
        // grading notice. Review facts come from files and stay on the card.
        Seed("AGT-moved", TaskStates.HumanReview);
        const string notice = "graded by release 20261105T1059Z-review-b9a3a90d6895 (commit b9a3a90), "
            + "which differs from Stable 0.9.5 (38b28d1)";
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>()));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-moved");
        var card = factory.Services.GetRequiredService<TaskIndexCache>().GetDetailFacts("AGT-moved", Jobs).Info!;
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        File.WriteAllText(Path.Combine(card.FolderPath, "remote-review-grade-review_moved.md"), $"""
            ---
            type: remote-review-grade
            attemptId: "review_moved"
            receivedAt: {clock.GetUtcNow().UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}
            outcome: "Pass"
            expectedResultSha: "abcdef0"
            actualHead: "abcdef0"
            workerReleaseId: "20261105T1059Z-review-b9a3a90d6895"
            workerReleaseStable: "{notice}"
            ---

            ## Aspect verdicts

            | Aspect | Status | Classification | Summary |
            | --- | --- | --- | --- |
            | requirement-fit | pass | RemoteAspectVerdict | Requirements match the implementation. |
            """);
        // The published snapshot was signed for the card before its lane move.
        factory.Services.GetRequiredService<TaskListGitProjectionCache>().SetSnapshot(Jobs,
            TaskListGitProjection.Empty with
            {
                Signatures = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [card.TaskKey] = TaskGitSignature.For(card with { State = TaskStates.AutoReview }),
                },
            }, clock.GetUtcNow(), "test");

        using var full = await client.GetAsync($"/api/tasks/AGT-moved?project={project.Id}");
        full.EnsureSuccessStatusCode();
        using var fullBody = JsonDocument.Parse(await full.Content.ReadAsStringAsync());
        Assert.Equal(notice, fullBody.RootElement.GetProperty("info").GetProperty("reviewProjection")
            .GetProperty("attempts")[0].GetProperty("workerReleaseStable").GetString());

        using var coreResponse = await client.GetAsync($"/api/tasks/AGT-moved/core?project={project.Id}");
        coreResponse.EnsureSuccessStatusCode();
        using var core = JsonDocument.Parse(await coreResponse.Content.ReadAsStringAsync());
        var generation = core.RootElement.GetProperty("coreVersion").GetString();
        using var review = await client.GetAsync(
            $"/api/tasks/AGT-moved/details/review?project={project.Id}&generation={generation}");
        review.EnsureSuccessStatusCode();
        using var reviewBody = JsonDocument.Parse(await review.Content.ReadAsStringAsync());
        // Still pending until the index publishes, but the card already has its facts.
        Assert.Equal("stale", reviewBody.RootElement.GetProperty("state").GetString());
        Assert.Equal(notice, reviewBody.RootElement.GetProperty("data").GetProperty("reviewProjection")
            .GetProperty("attempts")[0].GetProperty("workerReleaseStable").GetString());
    }

    [Fact]
    public void ReviewProjectionPending_CountsOnlyReportsTheReaderCanParse()
    {
        var folder = Path.Combine(_root, "pending-folder");
        Directory.CreateDirectory(folder);
        Assert.False(TaskDetailResources.ReviewProjectionPending(folder, null));
        File.WriteAllText(Path.Combine(folder, "remote-review-grade-broken.md"), "not a grade report");
        Assert.False(TaskDetailResources.ReviewProjectionPending(folder, null));
        File.WriteAllText(Path.Combine(folder, "remote-review-grade-review_1.md"), GradeReport("review_1"));
        Assert.True(TaskDetailResources.ReviewProjectionPending(folder, null));
        Assert.True(TaskDetailResources.ReviewProjectionPending(folder, ReviewProjectionView.Empty));
        Assert.False(TaskDetailResources.ReviewProjectionPending(folder, ReviewProjectionView.Empty with
        {
            Attempts =
            [
                new ReviewAttempt
                {
                    Plane = ReviewPlane.Remote, AttemptId = "review_1", BuildTestsResult = "passed",
                    ReportRef = "remote-review-grade-review_1.md",
                },
            ],
        }));
    }

    private static string GradeReport(string attemptId) =>
        $"---\ntype: remote-review-grade\nattemptId: \"{attemptId}\"\noutcome: \"Pass\"\nactualHead: \"abcdef0\"\n---\n";

    [Fact]
    public async Task DetailResources_VersionHashesTheWireData_AndDirtyMissingIsNotWarming()
    {
        Seed("AGT-core", TaskStates.Ready);
        var refreshEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeRefresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdRefresh = 0;
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TaskIndexCache>();
                services.AddSingleton(provider =>
                {
                    var scanner = provider.GetRequiredService<TaskScannerService>();
                    return new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance,
                        provider.GetRequiredService<IConfiguration>(), scanner.ScanAllJobsRaw,
                        beforeRefreshGenerationCapture: () =>
                        {
                            if (Volatile.Read(ref holdRefresh) == 0) return;
                            refreshEntered.TrySetResult(true);
                            resumeRefresh.Task.GetAwaiter().GetResult();
                        },
                        timeProvider: provider.GetRequiredService<TimeProvider>());
                });
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        await WarmIndexAsync(factory, "AGT-core");

        // `version` is the hash of exactly the `data` bytes on the wire, which
        // are serialized once with the host's HTTP JSON options (string enums).
        using var response = await client.GetAsync(
            $"/api/tasks/AGT-core/details/documents?project={project.Id}&name=status");
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = body.RootElement.GetProperty("data");
        Assert.Equal(JsonValueKind.String, data.GetProperty("summaryState").GetProperty("status").ValueKind);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(data.GetRawText()))).ToLowerInvariant();
        Assert.Equal(hash, body.RootElement.GetProperty("version").GetString());

        // A missing task in an already published snapshot stays missing while
        // an unrelated invalidation refreshes the index.
        Volatile.Write(ref holdRefresh, 1);
        try
        {
            index.Invalidate();
            Assert.False(index.GetCore("AGT-unknown", Jobs).Warming);
            await refreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(30),
                factory.Services.GetRequiredService<TimeProvider>());
            using var warming = await client.GetAsync($"/api/tasks/AGT-unknown/details/usage?project={project.Id}");
            Assert.Equal(HttpStatusCode.NotFound, warming.StatusCode);
            using var detail = await client.GetAsync($"/api/tasks/AGT-unknown?project={project.Id}");
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        }
        finally
        {
            Volatile.Write(ref holdRefresh, 0);
            resumeRefresh.TrySetResult(true);
        }

        await WarmIndexAsync(factory, "AGT-unknown");
        using var missing = await client.GetAsync($"/api/tasks/AGT-unknown/details/usage?project={project.Id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task StatusDocument_ServesTheAssessmentOnlyWhileStatusMdStillMatches()
    {
        ResetBoard();
        Seed("AGT-core", TaskStates.Ready);
        var folder = Path.Combine(Jobs, TaskStates.Ready, "AGT-core");
        const string parkedStatus = "# Status\n\n- Result: Partial\n- Files: 6\n";
        File.WriteAllText(Path.Combine(folder, "status.md"), parkedStatus);
        SummaryAssessmentStore.Write(folder, new SummaryAssessment
        {
            Outcome = SummaryOutcomes.ParkedOnDecision,
            Inconsistencies = [new SummaryInconsistency { Kind = SummaryInconsistencyKinds.SalvageNotIntegrated, WorkMayBeLost = true }],
        }, parkedStatus);
        var factory = _host.Factory;
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-core");
        var url = $"/api/tasks/AGT-core/details/documents?project={project.Id}&name=status";

        using (var bound = await client.GetAsync(url))
        {
            bound.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await bound.Content.ReadAsStringAsync());
            Assert.Equal(SummaryOutcomes.ParkedOnDecision,
                body.RootElement.GetProperty("data").GetProperty("assessment").GetProperty("outcome").GetString());
        }

        // The operator completes the card externally: a different writer replaces
        // status.md and leaves summary-assessment.json behind.
        File.WriteAllText(Path.Combine(folder, "status.md"), "# Result\n\n- Result: Success\n- Completed externally.\n");
        using var replaced = await client.GetAsync(url);
        replaced.EnsureSuccessStatusCode();
        using var replacedBody = JsonDocument.Parse(await replaced.Content.ReadAsStringAsync());
        var data = replacedBody.RootElement.GetProperty("data");
        Assert.Contains("Completed externally.", data.GetProperty("markdown").GetString());
        Assert.True(!data.TryGetProperty("assessment", out var stale) || stale.ValueKind == JsonValueKind.Null);
        Assert.True(File.Exists(SummaryAssessmentStore.PathFor(folder)));
    }

    [Fact]
    public async Task CoreRoute_UsesCacheOnly_WithThrowingGitRegistration()
    {
        Seed("AGT-core", TaskStates.Ready);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["TaskRepository"] = Path.Combine(_root, "workspace") }).Build();
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var project = registry.EnsureProjectForStorage(Jobs, "Core Project", "workspace");
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var task = scanner.ScanJobFolder(Path.Combine(Jobs, TaskStates.Ready, "AGT-core"),
            new WatchPathEntry { Name = project.DisplayName, Path = Jobs }, TaskStates.Ready);
        Assert.NotNull(task);
        var scans = 0;
        var index = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config,
            () => { Interlocked.Increment(ref scans); return [task!]; });
        index.GetSnapshot();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(index);
        builder.Services.AddSingleton<ITaskCoreRuntime>(new StubRuntime());
        builder.Services.AddSingleton<GitService>(_ => throw new InvalidOperationException("Git was resolved by core"));
        await using var app = builder.Build();
        var allowed = true;
        app.Use(async (context, next) =>
        {
            context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = new HumanPrincipal(
                new StudioUser
                {
                    Id = "viewer", Username = "viewer", DisplayName = "Viewer", Role = StudioRoles.Viewer,
                    PasswordHash = "unused", Projects = [allowed ? project.Id : "PROJ-revoked"],
                },
                new StudioSession
                {
                    Id = "session", UserId = "viewer", TokenHash = "unused", CsrfHash = "unused",
                    CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddHours(1), AbsoluteExpiresAt = DateTime.UtcNow.AddHours(1),
                });
            await next();
        });
        app.MapGroup("/api/tasks").MapTaskCoreEndpoint();
        await app.StartAsync();

        using var response = await app.GetTestClient().GetAsync($"/api/tasks/AGT-core/core?project={project.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync()))
            Assert.False(body.RootElement.GetProperty("actions").GetProperty("canEdit").GetBoolean());
        allowed = false;
        using var revoked = await app.GetTestClient().GetAsync($"/api/tasks/AGT-core/core?project={project.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.Equal(1, scans);
    }

    [Fact]
    public async Task ReleaseMutation_UpdatesDependentCoreAndValidatorBeforeResponse()
    {
        ResetBoard();
        Seed("AGT-target", TaskStates.Archive);
        Seed("AGT-dependent", TaskStates.Ready, "AGT-target");
        var factory = _host.Factory;
        using var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-dependent");
        var url = $"/api/tasks/AGT-dependent/core?project={project.Id}";
        using var before = await client.GetAsync(url);
        before.EnsureSuccessStatusCode();
        using (var body = JsonDocument.Parse(await before.Content.ReadAsByteArrayAsync()))
            Assert.True(body.RootElement.GetProperty("blocking").GetProperty("dependencyBlocked").GetBoolean());

        using (var released = await client.PutAsJsonAsync(
            $"/api/tasks/AGT-target/release?project={project.Id}", new { released = true }))
            released.EnsureSuccessStatusCode();
        using var afterRequest = new HttpRequestMessage(HttpMethod.Get, url);
        afterRequest.Headers.Add("X-Task-Switch-Trace", "1");
        using var after = await client.SendAsync(afterRequest);
        after.EnsureSuccessStatusCode();
        using var current = JsonDocument.Parse(await after.Content.ReadAsByteArrayAsync());
        var blocking = current.RootElement.GetProperty("blocking");
        Assert.Equal("ready", blocking.GetProperty("dependencyState").GetString());
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        using var targetJson = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(Jobs, TaskStates.Archive, "AGT-target", "task.json")));
        var diskReleased = targetJson.RootElement.TryGetProperty("released", out var releasedField)
            && releasedField.GetBoolean();
        var targetFact = index.GetDetailFacts("AGT-target", Jobs).Info?.Released;
        var graphReleased = index.GetCoreReferenceIndex().Resolve("AGT-target")?.Released;
        Assert.False(blocking.GetProperty("dependencyBlocked").GetBoolean(),
            $"diskReleased={diskReleased} targetFact={targetFact} graphReleased={graphReleased} "
            + $"coreGeneration={index.CoreDependencyGeneration}");
        Assert.True(blocking.GetProperty("dependencies")[0].GetProperty("fulfilled").GetBoolean());
        Assert.NotEqual(before.Headers.ETag, after.Headers.ETag);
        Assert.Equal("0", after.Headers.GetValues("X-Task-Core-Workspace-Scans").Single());
    }

    private sealed class StubRuntime : ITaskCoreRuntime
    {
        public TaskCoreRuntimeSnapshot Read(TaskCoreRecord core) =>
            new();
    }

    [Fact]
    public async Task InjectedRequestGitEvent_IsVisibleToTheCoreBudgetCounter()
    {
        Seed("AGT-core", TaskStates.Ready);
        await using var factory = Factory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton<ITaskCoreRuntime>(new GitEventRuntime())));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        await WarmIndexAsync(factory, "AGT-core");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/tasks/AGT-core/core?project={project.Id}");
        request.Headers.Add("X-Task-Switch-Trace", "1");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal("1", response.Headers.GetValues("X-Task-Core-Git-Spawns").Single());
    }

    private sealed class GitEventRuntime : ITaskCoreRuntime
    {
        public TaskCoreRuntimeSnapshot Read(TaskCoreRecord core)
        {
            GitProcessTelemetry.Record("injected-core-request", 1, 0);
            return new();
        }
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait("Measurement", "true")]
    public async Task WarmCore_HandlerP95_OnProductionShapedSnapshot()
    {
        var source = Environment.GetEnvironmentVariable("TASK_CORE_BENCH_FIXTURE");
        Skip.IfNot(!string.IsNullOrWhiteSpace(source) && Directory.Exists(source),
            "Missing requirement: TASK_CORE_BENCH_FIXTURE must name a directory of captured task folders.");
        Directory.CreateDirectory(Jobs);
        var sources = Directory.GetFiles(source!, "task.json", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName).Where(path => path is not null).Cast<string>().ToArray();
        Assert.NotEmpty(sources);
        var keys = new List<string>();
        foreach (var folder in sources)
        {
            using var task = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "task.json")));
            var root = task.RootElement;
            var id = root.GetProperty("id").GetString()!;
            var state = root.GetProperty("state").GetString()!;
            var key = root.TryGetProperty("key", out var property) ? property.GetString() : null;
            keys.Add(string.IsNullOrWhiteSpace(key) ? id : key);
            CopyDirectory(folder, Path.Combine(Jobs, state, id));
        }
        await using var factory = Factory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs);
        Assert.NotNull(project);
        await WarmIndexAsync(factory, keys[0]);
        var urls = keys.Select(key =>
            $"/api/tasks/{Uri.EscapeDataString(key)}/core?project={project!.Id}").ToArray();
        foreach (var url in urls)
            using (var warm = await client.GetAsync(url)) warm.EnsureSuccessStatusCode();

        var timings = new List<double>();
        var roundTrips = new List<double>();
        var tracedRoundTrips = new List<double>();
        var maxBytes = 0;
        for (var i = 0; i < 100; i++)
        {
            var url = urls[i % urls.Length];
            var sw = Stopwatch.StartNew();
            using var response = await client.GetAsync(url);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            sw.Stop();
            response.EnsureSuccessStatusCode();
            var timing = Assert.Single(response.Headers.GetValues("Server-Timing")
                .SelectMany(value => value.Split(','))
                .Select(value => value.Trim()),
                value => value.StartsWith("task-core;dur=", StringComparison.Ordinal));
            timings.Add(double.Parse(timing.Split("dur=", 2)[1], System.Globalization.CultureInfo.InvariantCulture));
            roundTrips.Add(sw.Elapsed.TotalMilliseconds);
            maxBytes = Math.Max(maxBytes, bytes.Length);
            using var tracedRequest = new HttpRequestMessage(HttpMethod.Get, url);
            tracedRequest.Headers.Add("X-Task-Switch-Trace", "1");
            tracedRequest.Headers.Add("X-Task-Switch-Id", Guid.NewGuid().ToString("N"));
            tracedRequest.Headers.Add("X-Task-Request-Id", Guid.NewGuid().ToString("N"));
            var tracedStopwatch = Stopwatch.StartNew();
            using var tracedResponse = await client.SendAsync(tracedRequest);
            await tracedResponse.Content.LoadIntoBufferAsync();
            tracedStopwatch.Stop();
            tracedResponse.EnsureSuccessStatusCode();
            tracedRoundTrips.Add(tracedStopwatch.Elapsed.TotalMilliseconds);
        }
        timings.Sort();
        roundTrips.Sort();
        tracedRoundTrips.Sort();
        static double Quantile(List<double> sorted, double p)
        {
            var rank = p * (sorted.Count - 1);
            var low = (int)Math.Floor(rank);
            var high = (int)Math.Ceiling(rank);
            return sorted[low] + (sorted[high] - sorted[low]) * (rank - low);
        }
        var handlerP95 = Quantile(timings, 0.95);
        var traceOverheadP95 = Quantile(tracedRoundTrips, 0.95) - Quantile(roundTrips, 0.95);
        if (Environment.GetEnvironmentVariable("TASK_CORE_BENCH_REPORT") is { Length: > 0 } report)
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                fixtureTaskKeys = keys,
                samples = timings.Count,
                handlerP50Ms = Quantile(timings, 0.5),
                handlerP95Ms = handlerP95,
                httpRoundTripP95Ms = Quantile(roundTrips, 0.95),
                tracedHttpRoundTripP95Ms = Quantile(tracedRoundTrips, 0.95),
                traceOverheadP95Ms = traceOverheadP95,
                maxUtf8Bytes = maxBytes,
            }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(maxBytes <= 16 * 1024, $"Core response was {maxBytes} bytes.");
        Assert.True(handlerP95 <= 30,
            $"Core handler p95 was {handlerP95:F1} ms; HTTP round-trip p95 was {Quantile(roundTrips, 0.95):F1} ms.");
        Assert.True(traceOverheadP95 <= 1,
            $"Opt-in trace added {traceOverheadP95:F3} ms to HTTP round-trip p95 on this host.");
    }

    private async Task WarmIndexAsync(WebApplicationFactory<Program> factory, string identity)
    {
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        var deadline = clock.GetUtcNow().AddSeconds(30);
        while (index.GetCore(identity, Jobs).Warming)
        {
            var remaining = deadline - clock.GetUtcNow();
            Assert.True(remaining > TimeSpan.Zero, $"Task index did not warm for {identity}.");
            if (index.RefreshInFlight is { } refresh)
                await refresh.WaitAsync(remaining, clock);
            else
                await Task.Delay(TimeSpan.FromMilliseconds(10) < remaining
                    ? TimeSpan.FromMilliseconds(10) : remaining, clock);
        }
    }

    private static async Task WaitForResidentAsync(
        WebApplicationFactory<Program> factory, string identity, string watchPath)
    {
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        var deadline = clock.GetUtcNow().AddSeconds(30);
        while (!index.GetAllResidentTasks().Any(task => task.Id == identity))
        {
            var remaining = deadline - clock.GetUtcNow();
            Assert.True(remaining > TimeSpan.Zero, $"Task index did not adopt {identity}.");
            index.Invalidate();
            _ = index.GetCore(identity, watchPath);
            if (index.RefreshInFlight is { } refresh)
                await refresh.WaitAsync(remaining, clock);
            else
                await Task.Delay(TimeSpan.FromMilliseconds(10) < remaining
                    ? TimeSpan.FromMilliseconds(10) : remaining, clock);
        }
    }

    private WebApplicationFactory<Program> Factory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(_root, "workspace"),
                ["ErrorHandling:IncludeExceptionDetails"] = "true",
                ["WatchPaths:0:Name"] = "Core Project",
                ["WatchPaths:0:Path"] = Jobs,
                ["WatchPaths:0:RootPath"] = _root,
            }));
        });

    private void Seed(string id, string state, string? gatedTarget = null, string? key = null,
        bool? requiresIntegration = null, bool includeStatusEvidence = true)
    {
        var folder = Path.Combine(Jobs, state, id);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = key ?? id, title = "Task core contract", state, order = 10,
            requiresIntegration,
            ownerClientId = "local-default",
            enteredLaneAt = DateTime.UtcNow,
            mode = "coding", modelExplicit = true, thinkingLevelExplicit = true,
            references = new
            {
                dependsOn = gatedTarget is null ? Array.Empty<object>() :
                    new object[] { new { key = gatedTarget, releaseGate = true } },
            },
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), string.Concat(Enumerable.Repeat("🧭", 900)));
        if (includeStatusEvidence)
            File.WriteAllText(Path.Combine(folder, "status.md"), string.Concat(Enumerable.Repeat("é", 700)));
        File.WriteAllText(Path.Combine(folder, "logs", "timeline.jsonl"),
            string.Join('\n', Enumerable.Range(1, 9).Select(i => JsonSerializer.Serialize(new
            { ts = DateTime.UtcNow, kind = "note", actor = "system", summary = $"Event {i}" }))) + "\n", Encoding.UTF8);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException ex) { SilentCatch.Note(ex, "Watcher disposal may complete after the test."); }
    }
}
