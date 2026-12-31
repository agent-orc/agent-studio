using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Runner;
using AgentStudio.RunnerProtocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;
using Contract = AgentStudio.TaskServer.Contracts;
using Wire = AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5691: a write to one card reads that card's own files. It does not wait
/// for a refresh of the whole index, it sees the last completed write to the
/// card, and it keeps its order with a runner claim.
/// </summary>
public sealed class CardWriteIndexWaitTests(ITestOutputHelper output) : IDisposable
{
    private const string Project = "write-project";
    private const string Runner = "write-runner";
    private const string RepositoryUrl = "https://example.invalid/write-project.git";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "card-write-index-" + Guid.NewGuid().ToString("N"));
    private string Watch => Path.Combine(_root, "projects", Project);
    private Action? _beforeRefresh;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("move")]
    [InlineData("attention")]
    [InlineData("continue")]
    public async Task A_write_to_one_card_answers_while_a_refresh_of_the_whole_index_is_held(string operation)
    {
        Seed(1, TaskStates.HumanReview);
        Seed(2, TaskStates.Ready);
        using var factory = Factory();
        using var client = Client(factory);
        using var held = Hold(factory);

        using var response = await client.PostAsJsonAsync($"/api/tasks/card-1/{operation}{Scope}", operation switch
        {
            "move" => new { targetState = TaskStates.Ready },
            "continue" => new { prompt = "Check the summary.", mode = "extend" },
            _ => (object)new { },
        }).WaitAsync(Limit);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.False(held.Refresh.IsCompleted, "The refresh was not held during the write.");
        var lane = operation == "attention" ? TaskStates.HumanReview : TaskStates.Ready;
        Assert.Equal(lane, StateOnDisk(1));
        Assert.Equal(lane, Assert.Single(Index(factory).TryGetPublished()!.Live, card => card.Id == "card-1").State);
    }

    [Fact]
    public void A_move_to_another_folder_is_on_the_published_board_before_the_refresh()
    {
        SeedLegacy(TaskStates.Backlog);
        using var factory = Factory();
        using var client = Client(factory);
        using var held = Hold(factory);

        var moved = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob("legacy-card", TaskStates.Preparation, Watch);

        Assert.True(moved.Status == MoveJobStatus.Success, moved.Message);
        var board = Index(factory).TryGetPublished()!;
        var card = Assert.Single(board.Live, card => card.Key == "WRT-90");
        Assert.Equal((TaskStates.Preparation, moved.NewFolderPath), (card.State, card.FolderPath));
        Assert.Equal(TaskStates.Preparation, board.References.Resolve("WRT-90")!.State);
        Assert.False(held.Refresh.IsCompleted);
    }

    [Fact]
    public async Task A_move_sees_the_write_to_the_same_card_that_completed_just_before_it()
    {
        Seed(1, TaskStates.Backlog);
        using var factory = Factory();
        using var client = Client(factory);
        // The write is on disk; the index still publishes the card in Backlog.
        using var held = Hold(factory, () => WriteCard(1, TaskStates.Preparation));
        Assert.Equal(TaskStates.Backlog, Index(factory).LocateCard("card-1", Watch, out var current)!.State);
        Assert.False(current);

        using var stale = await client.PostAsJsonAsync($"/api/tasks/card-1/move{Scope}",
            new { targetState = TaskStates.Ready, expectedSourceState = TaskStates.Backlog }).WaitAsync(Limit);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("lane-changed", await stale.Content.ReadAsStringAsync());
        Assert.Equal(TaskStates.Preparation, StateOnDisk(1));

        using var moved = await client.PostAsJsonAsync($"/api/tasks/card-1/move{Scope}",
            new { targetState = TaskStates.Ready, expectedSourceState = TaskStates.Preparation }).WaitAsync(Limit);
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
        Assert.Equal(TaskStates.Ready, StateOnDisk(1));
        Assert.False(held.Refresh.IsCompleted);
    }

    [Fact]
    public async Task A_move_and_a_claim_of_the_same_card_never_both_succeed()
    {
        const int rounds = 12;
        for (var number = 1; number <= rounds; number++) Seed(number, TaskStates.Backlog);
        Seed(99, TaskStates.Ready);
        using var factory = Factory();
        using var client = Client(factory);
        var preflight = await PrepareRunnerAsync(factory, client);
        await MoveAsync(client, 99, TaskStates.Ready, TaskStates.Backlog);
        var (claims, moves) = (0, 0);

        for (var number = 1; number <= rounds; number++)
        {
            // One Ready card per round: the claim and the move want the same card.
            await MoveAsync(client, number, TaskStates.Backlog, TaskStates.Ready);
            var claim = () => ClaimAsync(client, preflight);
            var move = () => PostMoveAsync(client, number, TaskStates.Ready, TaskStates.Preparation);

            // Each side is first once; after that they race.
            var claimed = number == 1 ? await claim() : null;
            var moveTask = Task.Run(move);
            if (number == 2) await moveTask;
            claimed ??= await Task.Run(claim).WaitAsync(Limit);
            using var moved = await moveTask.WaitAsync(Limit);

            var cardIsClaimed = claimed.Status == Wire.RunnerClaimStatus.Claimed;
            Assert.True(cardIsClaimed != moved.IsSuccessStatusCode,
                $"{Key(number)}: claim {claimed.Status} {claimed.TaskKey} {claimed.Message}; move {moved.StatusCode} "
                + await moved.Content.ReadAsStringAsync());
            if (cardIsClaimed) Assert.Equal(Key(number), claimed.TaskKey);
            else Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
            Assert.Equal(cardIsClaimed ? TaskStates.Progress : TaskStates.Preparation, StateOnDisk(number));
            if (cardIsClaimed) claims++; else moves++;
        }
        output.WriteLine($"claimed {claims}, moved {moves}");
        Assert.True(claims > 0 && moves > 0);
    }

    [Fact]
    public async Task A_free_attention_lease_does_not_wait_for_the_claim_gate()
    {
        Seed(1, TaskStates.HumanReview);
        using var factory = Factory();
        using var client = Client(factory);
        await LeaseEndpoints.ClaimGate.WaitAsync();
        try
        {
            using var response = await client.PostAsJsonAsync($"/api/tasks/card-1/attention{Scope}", new { }).WaitAsync(Limit);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(AgentStudio.Operator.OperatorCoordinationStore.Revision(Folder(1)),
                body.RootElement.GetProperty("revision").GetString());
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }
    }

    [Fact]
    public async Task A_claim_waits_for_the_index_before_it_takes_the_gate()
    {
        Seed(1, TaskStates.Ready);
        using var factory = Factory();
        using var client = Client(factory);
        var held = Hold(factory);
        using var gate = new SemaphoreSlim(1, 1);

        var entry = Task.Run(() => Scanner(factory).EnterWithCurrentIndexAsync(gate, CancellationToken.None));
        await Task.WhenAny(entry, Task.Delay(300));
        Assert.False(entry.IsCompleted);
        Assert.Equal(1, gate.CurrentCount);

        held.Dispose();
        await entry.WaitAsync(Limit);
        Assert.Equal(0, gate.CurrentCount);
        Assert.True(Index(factory).AnswersWithoutWaiting());
    }

    [Fact]
    public void A_new_place_in_the_lane_is_published_without_a_refresh_and_writes_only_cards_that_change_place()
    {
        for (var number = 1; number <= 4; number++) Seed(number, TaskStates.Ready, order: number * 10);
        using var factory = Factory();
        using var client = Client(factory);
        var states = factory.Services.GetRequiredService<TaskStateMachine>();
        var refreshes = Index(factory).GetStats().Misses;
        var untouched = File.GetLastWriteTimeUtc(Path.Combine(Folder(4), "task.json"));

        Assert.Equal(1, states.PromoteToReadyTop("card-3", Watch));

        Assert.Equal(["card-3", "card-1", "card-2", "card-4"], Scanner(factory).ScanAllJobs()
            .Where(card => card.State == TaskStates.Ready).OrderBy(card => card.Order).Select(card => card.Id));
        Assert.Equal(refreshes, Index(factory).GetStats().Misses);
        Assert.Equal(untouched, File.GetLastWriteTimeUtc(Path.Combine(Folder(4), "task.json")));

        Assert.True(states.SetOrderInLane("card-4", Watch, 0));
        Assert.Equal(["card-4", "card-3", "card-1", "card-2"], Scanner(factory).ScanAllJobs()
            .Where(card => card.State == TaskStates.Ready).OrderBy(card => card.Order).Select(card => card.Id));
        Assert.Equal(refreshes, Index(factory).GetStats().Misses);
    }

    [Fact]
    public void A_card_whose_folder_moved_is_found_through_the_index()
    {
        var source = SeedLegacy(TaskStates.Backlog);
        using var factory = Factory();
        using var client = Client(factory);
        var target = Path.Combine(Watch, TaskStates.Preparation, "legacy-card");
        Directory.Move(source, target);
        Index(factory).Invalidate(TaskIndexCache.InvalidationSource.Mutation);

        Assert.Equal(target, Scanner(factory).FindCurrentJob("WRT-90", Watch)?.FolderPath);
        Assert.Null(Scanner(factory).FindCurrentJob("WRT-91", Watch));
    }

    private Task<HttpResponseMessage> PostMoveAsync(HttpClient client, int number, string from, string to)
        => client.PostAsJsonAsync($"/api/tasks/card-{number}/move{Scope}", new { targetState = to, expectedSourceState = from });

    private async Task MoveAsync(HttpClient client, int number, string from, string to)
    {
        using var response = await PostMoveAsync(client, number, from, to);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private string Scope => "?watchPath=" + Uri.EscapeDataString(Watch);
    private static string Key(int number) => $"WRT-{number}";
    private string Folder(int number) => TaskStorageLayout.JobDir(Watch, number, Key(number));
    private static TaskIndexCache Index(WebApplicationFactory<Program> factory) => factory.Services.GetRequiredService<TaskIndexCache>();
    private static TaskScannerService Scanner(WebApplicationFactory<Program> factory) => factory.Services.GetRequiredService<TaskScannerService>();

    private string StateOnDisk(int number)
    {
        using var card = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder(number), "task.json")));
        return card.RootElement.GetProperty("state").GetString()!;
    }

    private void Seed(int number, string state, int? order = null)
    {
        Directory.CreateDirectory(Folder(number));
        WriteCard(number, state, order);
        File.WriteAllText(Path.Combine(Folder(number), "prompt.md"), "Prompt.\n");
        File.WriteAllText(Path.Combine(Folder(number), "status.md"), "Result: pending.\n");
        TaskLayoutIndex.Upsert(Watch, Key(number), TaskStorageLayout.Location(number, Key(number)), state,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    /// <summary>A card of the older layout, whose folder is its lane.</summary>
    private string SeedLegacy(string state)
    {
        var folder = Path.Combine(Watch, state, "legacy-card");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), """{"id":"legacy-card","key":"WRT-90","title":"Legacy","agent":"codex"}""");
        return folder;
    }

    private void WriteCard(int number, string state, int? order = null)
        => File.WriteAllText(Path.Combine(Folder(number), "task.json"), JsonSerializer.Serialize(new
        {
            id = $"card-{number}", key = Key(number), title = $"Card {number}", state, order = order ?? number,
            agent = "claude", cliType = "claude", kind = TaskKinds.Task, ownerClientId = "local-default",
            enteredLaneAt = DateTime.UnixEpoch.AddDays(20_000),
        }));

    /// <summary>
    /// Makes the published index out of date and holds the refresh that would
    /// repair it until the result is disposed.
    /// </summary>
    private HeldRefresh Hold(WebApplicationFactory<Program> factory, Action? write = null)
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        Volatile.Write(ref _beforeRefresh, () =>
        {
            entered.Set();
            release.Wait(Limit);
        });
        write?.Invoke();
        Index(factory).Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        var refresh = Task.Run(() => Index(factory).GetSnapshot());
        Assert.True(entered.Wait(Limit));
        return new HeldRefresh(refresh, () =>
        {
            Volatile.Write(ref _beforeRefresh, null);
            release.Set();
            refresh.Wait(Limit);
        });
    }

    private sealed class HeldRefresh(Task refresh, Action release) : IDisposable
    {
        private Action? _release = release;
        public Task Refresh { get; } = refresh;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private static async Task<Wire.RunnerClaimResponse> ClaimAsync(HttpClient client, Wire.RunnerProjectPreflightReport? preflight)
    {
        using var response = await client.PostAsJsonAsync("/api/runner/claim",
            new Wire.RunnerClaimRequest(Runner, Runner, Runner, 1, "remote-runner", RequestedTtlSeconds: 600)
            {
                CapabilityInstanceId = Runner + ":1",
                ProjectPreflight = preflight,
            }, Json);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<Wire.RunnerClaimResponse>(Json))!;
    }

    private static async Task<Wire.RunnerProjectPreflightReport> PrepareRunnerAsync(
        WebApplicationFactory<Program> factory, HttpClient client)
    {
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        string[] capabilities =
        [
            Contract.CapabilityProtocol.CodingExecutor,
            Contract.CapabilityProtocol.CliExecution(CliTypes.Claude),
            Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude),
        ];
        (await client.PutAsJsonAsync($"/api/v1/runners/{Runner}",
            new Contract.RegisterRunnerRequest(Runner, Runner, Runner + ":1", "1.0.0", Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor], BootstrapMaxParallelism: 64))).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/v1/runners/{Runner}/capabilities", new Contract.CapabilityAdvertisementRequest(
            Runner, Runner + ":1", Contract.CapabilityProtocol.CurrentSchemaVersion, now, 300, 1,
            capabilities.Select(key => new Contract.AdvertisedCapabilityDto(key, "executor", "ready",
                    Version: key == Contract.CapabilityProtocol.CliExecution(CliTypes.Claude)
                        ? Contract.ClaudeCliRelease.Release56MinimumVersion : null))
                .Append(new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, Contract.ClaudeCliRelease.Opus56),
                    "model-acceptance", "ready")).ToArray())))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/clients/register", new { displayName = Runner, kind = "service" })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/projects/{Project}/execution-runner",
            new { executionRunner = Runner, remoteExecutionEnabled = true })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/projects/{Project}/max-parallelism", new { maxParallelism = 32 })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/projects/PROJ-001/urls",
            new { label = "repo", url = RepositoryUrl })).EnsureSuccessStatusCode();
        var offer = await ClaimAsync(client, null);
        Assert.True(offer.Status == Wire.RunnerClaimStatus.PreflightRequired, $"{offer.Status}: {offer.Message}");
        return new(offer.ProjectId!, offer.RegistrationFingerprint!, true, "ready", now, offer.RepositoryUrl!, offer.RepositoryUrl!);
    }

    private HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        Assert.True(factory.Services.GetRequiredService<TaskRunnerService>()
            .EnsureRunner(Assert.Single(Scanner(factory).GetWatchPaths())));
        Index(factory).ForceRefresh();
        return client;
    }

    private WebApplicationFactory<Program> Factory() => new TestHostFactory().WithWebHostBuilder(builder =>
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, state));
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            [AgentStudio.Cli.DemoQuotaSnapshots.ModeKey] = AgentStudio.Cli.DemoQuotaSnapshots.EmptyFixtureMode,
            ["Security:Profile"] = "local",
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = Watch,
            ["WatchPaths:0:RootPath"] = Watch,
            ["WatchPaths:0:RepositoryPath"] = Watch,
            ["TaskIndexCache:ReconciliationSeconds"] = "3600",
            ["GitStateIndex:MaxRetries"] = "0",
        }));
        builder.ConfigureTestServices(services => services.AddSingleton(provider =>
        {
            var scanner = provider.GetRequiredService<TaskScannerService>();
            return new TaskIndexCache(scanner, provider.GetRequiredService<ILogger<TaskIndexCache>>(),
                provider.GetRequiredService<IConfiguration>(), scanner.ScanAllJobsRaw,
                beforeRefreshGenerationCapture: () => Volatile.Read(ref _beforeRefresh)?.Invoke(), incremental: true);
        }));
    });
}
