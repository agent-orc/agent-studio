using System.Text;
using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.ChatSessions;
using AgentStudio.Integration;
using AgentStudio.Orchestrator;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

// clock-independent: artifact createdAt values are stored and read back, never compared with now.
namespace AgentStudio.Tests;

/// <summary>
/// AGT-5165: a chat turn writes artifacts into its scratch folder; Studio validates them and
/// commits each as the next immutable version under
/// <c>workspaces/&lt;ws&gt;/projects/&lt;project&gt;/artifacts/&lt;name&gt;/v&lt;N&gt;/</c> of the Studio data repository.
/// </summary>
public sealed class ChatArtifactTurnTests : IDisposable
{
    private const string ProjectName = "artifact-chat";
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chat-artifacts-" + Guid.NewGuid().ToString("N"));
    private readonly IConfiguration _config;
    private readonly ProjectRegistry _projects;
    private readonly ProjectRecord _project;
    private readonly TaskScannerService _scanner;
    private readonly StudioDataRepository _data;
    private readonly ChatArtifactStore _store;
    private readonly ProjectSettingsService _settings;

    public ChatArtifactTurnTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(WatchPath);
        Directory.CreateDirectory(RepositoryPath);
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Security:Profile"] = "local",
            ["WatchPaths:0:Name"] = ProjectName,
            ["WatchPaths:0:Path"] = WatchPath,
            ["WatchPaths:0:RootPath"] = RepositoryPath,
            ["WatchPaths:0:RepositoryPath"] = RepositoryPath,
            ["WorkspaceArtifacts:PushOutboxPath"] = Path.Combine(_root, "outbox"),
        }).AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();
        _settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _config);
        _projects = new ProjectRegistry(_config, NullLogger<ProjectRegistry>.Instance);
        _project = _projects.EnsureProjectForStorage(WatchPath, ProjectName, "default");
        _projects.AddUrl(_project.Id, "repo", "https://example.invalid/artifact-chat.git", actor: new StudioUser
        {
            Id = "usr_test_owner", Username = "test.owner", DisplayName = "Test Owner",
            Role = StudioRoles.Owner, PasswordHash = "unused",
        });
        _scanner = new TaskScannerService(_config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config));
        _data = new StudioDataRepository(_config, [new ChatArtifactMetaValidator()], new WorkspaceArtifactPushQueue(_config),
            new AgentMessageBusBridge(new AgentMessageBusStore(), _config, NullLogger<AgentMessageBusBridge>.Instance),
            _projects, _scanner, NullLogger<StudioDataRepository>.Instance);
        _store = new ChatArtifactStore(_data, _projects, NullLogger<ChatArtifactStore>.Instance);
    }

    private string WatchPath => Path.Combine(_root, "projects", ProjectName);
    private string RepositoryPath => Path.Combine(_root, "repository");
    private string Folder => ChatArtifactPaths.Folder(_project.WorkspaceId, _project.Id);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Two_local_turns_store_pomodoro_v1_and_v2_and_announce_each_version()
    {
        var runner = new ArtifactWritingRunner();
        var service = Service(runner);

        runner.Writes["pomodoro"] = ChatArtifactRulesTests.Html("<p>v1</p>");
        var (first, firstEvents) = await SendAsync(service, "Build a pomodoro timer.");
        runner.Writes["pomodoro"] = ChatArtifactRulesTests.Html("<p>v2</p>", """<meta name="studio-artifact-kind" content="app">""");
        var (second, secondEvents) = await SendAsync(service, "Make it count down from 50.");

        Assert.Equal("wrote pomodoro/v1", Assert.Single(first.Artifacts!).Label);
        Assert.Equal("wrote pomodoro/v2", Assert.Single(second.Artifacts!).Label);
        Assert.Equal("wrote pomodoro/v1", Assert.Single(firstEvents, item => item.Type == OrchestratorChatTurnEventTypes.ArtifactVersion).Label);
        var announced = Assert.Single(secondEvents, item => item.Type == OrchestratorChatTurnEventTypes.ArtifactVersion);
        Assert.Equal(("wrote pomodoro/v2", "artifact", OrchestratorChatTurnStatus.Completed), (announced.Label, announced.Kind, announced.Status));
        Assert.Equal("local reply\n\nWrote pomodoro/v2.", second.Text);

        // The model was told about its scratch folder, which is outside the checkout and gone after the turn.
        Assert.All(runner.Scratches, scratch =>
        {
            Assert.StartsWith(OrchestratorChatService.LocalArtifactScratchRoot, scratch);
            Assert.False(StudioDataRepository.IsWithin(scratch, RepositoryPath));
            Assert.False(Directory.Exists(scratch));
        });
        Assert.Contains("=== ARTIFACTS ===", runner.Prompts[0]);
        Assert.Contains(runner.Scratches[0], runner.Prompts[0]);

        var versions = _store.Versions(_project, "pomodoro")!.Items;
        Assert.Equal([2, 1], versions.Select(item => item.Version));
        Assert.Equal([ChatArtifactKinds.App, ChatArtifactKinds.Prototype], versions.Select(item => item.Kind));
        Assert.Equal(ChatArtifactRulesTests.Html("<p>v1</p>"), _store.Read(_project, "pomodoro", 1)!.Value.Html);
        Assert.Contains("<p>v2</p>", _store.Read(_project, "pomodoro", 2)!.Value.Html);
        var summary = Assert.Single(_store.List(_project).Items);
        Assert.Equal(("pomodoro", 2, 2, ChatArtifactKinds.App), (summary.Name, summary.LatestVersion, summary.VersionCount, summary.Kind));

        var tree = Tree();
        Assert.Equal(
        [
            $"{Folder}/pomodoro/v1/index.html", $"{Folder}/pomodoro/v1/meta.json",
            $"{Folder}/pomodoro/v2/index.html", $"{Folder}/pomodoro/v2/meta.json",
        ], tree);
        var metaJson = _data.Observe().Files[$"{Folder}/pomodoro/v2/meta.json"];
        var meta = JsonDocument.Parse(metaJson).RootElement;
        Assert.Equal("pomodoro", meta.GetProperty("name").GetString());
        Assert.Equal(2, meta.GetProperty("version").GetInt32());
        Assert.Equal("app", meta.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, meta.GetProperty("ownerMember").ValueKind);
        Assert.Equal(runner.TurnIds[1], meta.GetProperty("turnId").GetString());
        Assert.NotEqual(default, meta.GetProperty("createdAt").GetDateTime());
        _output.WriteLine("Studio data repository tree after two versions:\n" + string.Join('\n', tree));
        _output.WriteLine(metaJson);
        _output.WriteLine(StudioDataGit.Run(_data.Root, ["log", "--format=%s"]));
    }

    [Fact]
    public async Task A_workstation_turn_runs_one_shot_with_its_scratch_folder_while_the_session_runtime_is_on()
    {
        var config = new ConfigurationBuilder().AddConfiguration(_config).AddInMemoryCollection(
            new Dictionary<string, string?> { ["Orchestrator:ChatSessionRuntime"] = ChatSessionPolicy.SessionRuntime }).Build();
        var factory = new RefusingSessionFactory();
        using var sessions = new ChatSessionRuntime(config, NullLogger.Instance, null, factory, new FakeTimeProvider(),
            ChatSessionRuntime.IdleLimit, TimeSpan.FromSeconds(30));
        var runner = new ArtifactWritingRunner();
        runner.Writes["pomodoro"] = ChatArtifactRulesTests.Html("<p>v1</p>");

        var (reply, events) = await SendAsync(Service(runner, sessions: sessions), "Build a pomodoro timer.",
            new ChatSessionSender("local-default", null));

        Assert.Equal(0, factory.Opened);
        Assert.Equal("wrote pomodoro/v1", Assert.Single(reply.Artifacts!).Label);
        Assert.Contains(events, item => item.Type == OrchestratorChatTurnEventTypes.ArtifactVersion);
        Assert.Contains("=== ARTIFACTS ===", Assert.Single(runner.Prompts));
    }

    [Fact]
    public async Task An_oversized_or_externally_linked_artifact_is_not_stored_and_the_person_is_told()
    {
        var runner = new ArtifactWritingRunner();
        var service = Service(runner);
        runner.Writes["big"] = ChatArtifactRulesTests.Html(new string('x', ChatArtifactRules.MaxHtmlBytes + 1024));
        runner.Writes["cdn"] = ChatArtifactRulesTests.Html("""<script src="https://cdn.example.com/react.js"></script>""");
        runner.Writes["ok"] = ChatArtifactRulesTests.Html();

        var (reply, events) = await SendAsync(service, "Build three things.");

        Assert.Contains("big was not saved: index.html is 5.0 MB and the limit is 5 MB.", reply.Text);
        Assert.Contains("cdn was not saved: index.html loads https://cdn.example.com/react.js from the network.", reply.Text);
        Assert.Equal(["wrote ok/v1"], events.Where(item => item.Type == OrchestratorChatTurnEventTypes.ArtifactVersion).Select(item => item.Label));
        Assert.Equal(["ok"], _store.List(_project).Items.Select(item => item.Name));
        Assert.DoesNotContain(Tree(), path => path.Contains("/big/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_turn_stores_nothing_and_removes_its_scratch_folder()
    {
        var runner = new ArtifactWritingRunner { Fail = true };
        runner.Writes["pomodoro"] = ChatArtifactRulesTests.Html();

        var (reply, events) = await SendAsync(Service(runner), "Build a pomodoro timer.");

        Assert.NotNull(reply.ErrorMessage);
        Assert.Null(reply.Artifacts);
        Assert.DoesNotContain(events, item => item.Type == OrchestratorChatTurnEventTypes.ArtifactVersion);
        Assert.False(_data.Exists && _data.Observe().CommitSha is not null);
        Assert.False(Directory.Exists(Assert.Single(runner.Scratches)));
    }

    [Fact]
    public async Task An_unreachable_runner_leaves_the_artifact_turn_to_the_workstation()
    {
        _settings.SetExecutionRunner(ProjectName, "runner-1", remoteExecutionEnabled: true);
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance,
            TimeSpan.FromMilliseconds(50));
        var runner = new ArtifactWritingRunner();
        runner.Writes["pomodoro"] = ChatArtifactRulesTests.Html();

        var (reply, _) = await SendAsync(Service(runner, broker), "Build a pomodoro timer.");

        Assert.Equal("wrote pomodoro/v1", Assert.Single(reply.Artifacts!).Label);
        Assert.True(reply.ArtifactTurn);
        Assert.Contains("=== ARTIFACTS ===", Assert.Single(runner.Prompts));
        Assert.False(Directory.Exists(Assert.Single(runner.Scratches)));
    }

    [Theory]
    [InlineData("{\"text\":\"What changed?\",\"attachments\":null}", false)]
    [InlineData("{\"text\":\"Build a timer\",\"attachments\":null,\"artifact\":true}", true)]
    public async Task Only_a_request_with_the_artifact_field_creates_artifact_work(string body, bool artifact)
    {
        _settings.SetExecutionRunner(ProjectName, "runner-1", remoteExecutionEnabled: true);
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance,
            TimeSpan.FromSeconds(30));
        var request = JsonSerializer.Deserialize<SendOrchestratorChatRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var sent = Service(new ArtifactWritingRunner(), broker).SendAsync(ProjectName, WatchPath, request, CancellationToken.None);
        RemoteChatWorkItem? work = null;
        for (var attempt = 0; work is null && attempt < 1000; attempt++)
        {
            work = broker.TryClaim(new RemoteChatWorkClaimRequest("runner-1", "runner-1", "runner-host")).Work;
            if (work is null) await Task.Delay(10);
        }
        broker.Complete(new RemoteChatWorkCompletionRequest(work!.WorkId, work.ClaimToken, "runner-1", true, "ok",
            work.Model, null, null, null));
        var reply = await sent;

        Assert.Equal(artifact, work.Artifacts);
        Assert.Equal(artifact, reply.ArtifactTurn);
        // The Runner adds the artifact section, because only it knows the scratch folder.
        Assert.DoesNotContain("=== ARTIFACTS ===", work.Prompt);
        Assert.Equal(!artifact, work.Prompt!.Contains(ChatArtifactRules.SwitchHint, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_remote_turn_offers_a_scratch_folder_and_stores_what_the_runner_hands_in()
    {
        _settings.SetExecutionRunner(ProjectName, "runner-1", remoteExecutionEnabled: true);
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance,
            TimeSpan.FromSeconds(30));
        var service = Service(new ArtifactWritingRunner(), broker);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        RemoteChatWorkItem? claimed = null;
        var host = Task.Run(async () =>
        {
            while (true)
            {
                var claim = broker.TryClaim(new RemoteChatWorkClaimRequest("runner-1", "runner-1", "runner-host"));
                if (claim.Work is { } work)
                {
                    claimed = work;
                    Assert.True(broker.Complete(new RemoteChatWorkCompletionRequest(work.WorkId, work.ClaimToken, "runner-1",
                        true, "remote reply", work.Model, null, null, null,
                        Artifacts:
                        [
                            new("pomodoro", Convert.ToBase64String(Encoding.UTF8.GetBytes(ChatArtifactRulesTests.Html()))),
                            new("huge", Rejection: ChatArtifactRules.SizeError("huge", 6 * 1024 * 1024)),
                        ])));
                    return;
                }
                await Task.Delay(10, stop.Token);
            }
        }, stop.Token);

        var (reply, events) = await SendAsync(service, "Build a pomodoro timer.");
        await host;

        Assert.True(claimed!.Artifacts);
        Assert.StartsWith("remote reply\n\nWrote pomodoro/v1.\n", reply.Text);
        Assert.Contains("huge was not saved: index.html is 6.0 MB and the limit is 5 MB.", reply.Text);
        Assert.Equal(["wrote pomodoro/v1"], events.Where(item => item.Type == OrchestratorChatTurnEventTypes.ArtifactVersion).Select(item => item.Label));
        Assert.Equal(1, _store.Versions(_project, "pomodoro")!.Items.Single().Version);
    }

    [Fact]
    public void The_broker_drops_uploads_of_a_turn_that_was_not_offered_a_scratch_folder()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        var route = new RemoteChatWorkRoute("runner-1", _project.Id, ProjectName, "https://example.invalid/a.git", "main");
        var pending = broker.EnqueueTurnAsync(route, "prompt", "gpt-5.5", null, CancellationToken.None);
        var work = broker.TryClaim(new RemoteChatWorkClaimRequest("runner-1", "runner-1", "host")).Work!;

        Assert.False(work.Artifacts);
        broker.Complete(new RemoteChatWorkCompletionRequest(work.WorkId, work.ClaimToken, "runner-1", true, "ok", "gpt-5.5",
            null, null, null, Artifacts: [new("pomodoro", Convert.ToBase64String(Encoding.UTF8.GetBytes(ChatArtifactRulesTests.Html())))]));

        Assert.Null(pending.Result.Artifacts);
    }

    [Fact]
    public void A_stored_version_is_immutable_and_its_html_is_served_only_when_it_matches_meta_json()
    {
        var outcome = Assert.Single(_store.Commit(_project, [Upload("pomodoro", ChatArtifactRulesTests.Html())], "@designer", "turn-1",
            new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(1, outcome.Version);
        var metaPath = ChatArtifactPaths.Meta(_project.WorkspaceId, _project.Id, "pomodoro", 1);
        var snapshot = _data.Observe();
        var changed = snapshot.Files[metaPath].Replace("\"kind\": \"prototype\"", "\"kind\": \"report\"");

        var error = Assert.ThrowsAny<IOException>(() => _data.Write(snapshot.CommitSha,
            new Dictionary<string, string?> { [metaPath] = changed }, StudioDataAuthor.Studio, "Rewrite history"));
        Assert.Contains("immutable", error.Message);
        Assert.Equal("@designer", _store.Versions(_project, "pomodoro")!.Items.Single().OwnerMember);

        // A version whose HTML was changed by hand is reported and never served.
        var htmlPath = ChatArtifactPaths.Html(_project.WorkspaceId, _project.Id, "pomodoro", 1);
        _data.Write(_data.Observe().CommitSha, new Dictionary<string, string?> { [htmlPath] = ChatArtifactRulesTests.Html("<p>edited</p>") },
            StudioDataAuthor.Studio, "Edit by hand");
        Directory.Delete(_store.CacheRoot, recursive: true);
        Assert.Equal(0, _store.Materialize());
        Assert.Throws<ChatArtifactNotReadyException>(() => _store.Read(_project, "pomodoro", 1));
        Assert.Null(_store.Read(_project, "pomodoro", 2));
        Assert.Null(_store.Versions(_project, "missing"));
    }

    [Fact]
    public void Versions_committed_elsewhere_are_prepared_for_reading_by_the_data_worker()
    {
        Assert.Equal(1, _store.Commit(_project, [Upload("report", ChatArtifactRulesTests.Html())], null, "turn-1",
            new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc))
            .Single().Version);
        Directory.Delete(_store.CacheRoot, recursive: true);
        Assert.Throws<ChatArtifactNotReadyException>(() => _store.Read(_project, "report", 1));

        Assert.Equal(1, _store.Materialize());

        Assert.Equal(ChatArtifactRulesTests.Html(), _store.Read(_project, "report", 1)!.Value.Html);
        Assert.Equal(0, _store.Materialize());
    }

    private static ChatArtifactUpload Upload(string name, string html) =>
        new(name, Convert.ToBase64String(Encoding.UTF8.GetBytes(html)));

    private OrchestratorChatService Service(OrchestratorRunner runner, RemoteChatWorkBroker? broker = null,
        ChatSessionRuntime? sessions = null)
    {
        var sessionStore = new GlobalOrchestratorSessionStore(_config, NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var bootstrap = new GlobalOrchestratorBootstrap(NullLogger<GlobalOrchestratorBootstrap>.Instance,
            sessionStore, runner, _scanner, _config);
        return new OrchestratorChatService(TokenTestServices.Pricing(), new OrchestratorChat(NullLogger<OrchestratorChat>.Instance),
            runner, sessionStore, bootstrap, _scanner, _config, NullLogger<OrchestratorChatService>.Instance,
            projectSettings: _settings, projects: _projects, remoteWork: broker, artifacts: _store,
            chatSessions: sessions);
    }

    private async Task<(OrchestratorChatTurn Reply, IReadOnlyList<OrchestratorChatTurnEvent> Events)> SendAsync(
        OrchestratorChatService service, string text, ChatSessionSender? sender = null, bool artifact = true)
    {
        var stream = new OrchestratorChatTurnStream(ProjectName, Guid.NewGuid().ToString("N")[..12], ProjectName);
        var reply = await service.SendAsync(ProjectName, WatchPath,
            new SendOrchestratorChatRequest(text, Attachments: null, Model: ModelIds.Gpt56Sol, ThinkingLevel: "medium",
                Artifact: artifact),
            clientId: sender?.ClientId, context: null, stream, CancellationToken.None, sender);
        return (reply, stream.Page(0).Events);
    }

    /// <summary>The files of the data repository's validated tip.</summary>
    private string[] Tree() =>
        StudioDataGit.List(_data.Root, _data.Observe().CommitSha!).Where(entry => entry.IsRegularFile)
            .Select(entry => entry.Path).Order(StringComparer.Ordinal).ToArray();

    private sealed class RefusingSessionFactory : IChatCliSessionFactory
    {
        public int Opened { get; private set; }

        public Task<ChatCliSession> OpenAsync(ChatCliSessionRequest request, CancellationToken ct)
        {
            Opened++;
            throw new InvalidOperationException("An artifact turn must not open a session.");
        }
    }

    /// <summary>Stands in for the Codex one-shot: writes the scripted artifacts into the turn's scratch folder.</summary>
    private sealed class ArtifactWritingRunner() : OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance)
    {
        public Dictionary<string, string> Writes { get; } = [];
        public List<string> Scratches { get; } = [];
        public List<string> Prompts { get; } = [];
        public List<string> TurnIds { get; } = [];
        public bool Fail { get; init; }

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(string prompt, string model, string? thinkingLevel,
            string workingDirectory, CancellationToken ct = default, string? projectName = null, string? watchPath = null)
        {
            var scratch = ChatArtifactScope.Current ?? throw new InvalidOperationException("No artifact scratch folder.");
            Scratches.Add(scratch);
            Prompts.Add(prompt);
            TurnIds.Add(OrchestratorChatTurnStream.Current?.TurnId ?? Path.GetFileName(scratch));
            foreach (var (name, html) in Writes)
            {
                Directory.CreateDirectory(Path.Combine(scratch, name));
                File.WriteAllText(Path.Combine(scratch, name, ChatArtifactRules.EntryFile), html);
            }
            return Task.FromResult(new OrchestratorDecisionResult(!Fail, Fail ? "" : "local reply", model,
                new OrchestratorTokenUsage { Model = model, InputTokens = 4, OutputTokens = 2 }, null,
                Fail ? "codex exited with 1" : null) { CliType = CliTypes.Codex });
        }
    }
}
