using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// CH-6 (decision CH-D6 option A): a message sent while a chat turn runs is
/// queued server-side per context and goes out as the next turn when the
/// running turn ends; Send now stops the running turn and continues with the
/// new message. The service tests drive the real path down to
/// <see cref="CodexOneShot"/> with a fake <c>codex</c> executable that holds
/// its first turn open until the test releases it.
/// </summary>
public sealed class OrchestratorChatFollowUpQueueTests : IDisposable
{
    private const string Project = "project-a";

    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _prompts;
    private readonly string _release;

    public OrchestratorChatFollowUpQueueTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "atp-chat-follow-ups-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "projects", Project);
        _prompts = Path.Combine(_root, "prompts");
        _release = Path.Combine(_root, "release");
        Directory.CreateDirectory(_watchPath);
        Directory.CreateDirectory(_prompts);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) { SilentCatch.Note(exception, "test cleanup"); }
    }

    [SkippableFact]
    public async Task Messages_queued_during_a_turn_survive_a_reload_and_go_out_as_one_next_turn()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, chat, _) = CreateService();
        var running = service.Start(Project, _watchPath, new SendOrchestratorChatRequest("First question", null),
            null, ProjectContext());
        await WaitForAsync(() => File.Exists(PromptFile(0)));

        var first = service.QueueFollowUp(Project, _watchPath,
            new SendOrchestratorChatRequest("Also check the docs.", null, Model: "gpt-6.2-sol"), null, ProjectContext());
        var second = service.QueueFollowUp(Project, _watchPath,
            new SendOrchestratorChatRequest("And name the owner.", null), null, ProjectContext());
        Assert.Null(first.StartedTurnId);
        Assert.Null(second.StartedTurnId);

        // A reload reads the stored queue; so does a new store after a restart.
        var reloaded = new OrchestratorChatFollowUpStore(NullLogger<OrchestratorChatFollowUpStore>.Instance)
            .List(_watchPath, ProjectContext());
        Assert.Equal([first.Item.Id, second.Item.Id], reloaded.Select(item => item.Id));
        Assert.Equal("gpt-6.2-sol", reloaded[0].Request.Model);

        File.WriteAllText(_release, "");
        await WaitForAsync(() => chat.Read(_watchPath, ProjectContext()).Count == 4);
        var turns = chat.Read(_watchPath, ProjectContext());
        Assert.Equal(OrchestratorChatTurnStatus.Completed,
            service.Events(running.ContextKey, running.TurnId, 0)!.Status);
        Assert.Equal("Also check the docs.\n\nAnd name the owner.", turns[2].Text);
        Assert.Equal(OrchestratorChatRoles.User, turns[2].Role);
        Assert.Equal("Answer 1", turns[3].Text);
        Assert.Empty(service.FollowUps(_watchPath, ProjectContext()));
        Assert.Contains("And name the owner.", File.ReadAllText(PromptFile(1)));
        await AssertNoFurtherTurnAsync(chat, 4);
    }

    [SkippableFact]
    public async Task Enter_on_a_one_shot_turn_queues_the_message_for_the_next_turn()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, chat, _) = CreateService();
        service.Start(Project, _watchPath, new SendOrchestratorChatRequest("First question", null), null, ProjectContext());
        await WaitForAsync(() => File.Exists(PromptFile(0)));
        Assert.False(service.CanSteer(ProjectContext()));

        var sender = new ChatSessionSender("local-default", null);
        var steered = await service.SteerFollowUpAsync(Project, _watchPath,
            new SendOrchestratorChatRequest("Steer if you can.", null), null, ProjectContext(), CancellationToken.None, sender);
        Assert.Null(steered.StartedTurnId);
        Assert.True(steered.Item.IsQueued);
        Assert.Equal(sender, Assert.Single(service.FollowUps(_watchPath, ProjectContext())).Sender);

        File.WriteAllText(_release, "");
        await WaitForAsync(() => chat.Read(_watchPath, ProjectContext()).Count == 4);
        Assert.Equal("Steer if you can.", chat.Read(_watchPath, ProjectContext())[2].Text);
        await AssertNoFurtherTurnAsync(chat, 4);
    }

    [Fact]
    public void Restart_releases_follow_ups_handed_to_the_lost_turn_without_resending_them()
    {
        var context = ProjectContext();
        var before = new OrchestratorChatFollowUpStore(NullLogger<OrchestratorChatFollowUpStore>.Instance);
        var handed = before.Add(_watchPath, context, new SendOrchestratorChatRequest("Was this read?", null),
            ChatFollowUpDeliveryStates.InTurn);
        var queued = before.Add(_watchPath, context, new SendOrchestratorChatRequest("Next", null));

        var (service, _, store) = CreateService();
        using var restarted = service;
        var recovered = restarted.FollowUps(_watchPath, context);
        Assert.Equal(ChatFollowUpDeliveryStates.NotDelivered, recovered[0].Delivery);
        Assert.Equal(queued.Id, Assert.Single(store.TakeTurn(_watchPath, context)).Id);
        Assert.True(restarted.RemoveFollowUp(_watchPath, context, handed.Id));
        Assert.Empty(restarted.FollowUps(_watchPath, context));
    }

    [Fact]
    public void Messages_handed_to_a_turn_stay_out_of_the_next_turn_until_they_are_settled()
    {
        var store = new OrchestratorChatFollowUpStore(NullLogger<OrchestratorChatFollowUpStore>.Instance);
        var context = ProjectContext();
        // A record written before steering has no delivery state and counts as queued.
        // clock-independent: the stored queuedAt is a fixture value and is never compared with now.
        var legacy = OrchestratorChatFollowUpStore.PathFor(_watchPath, context);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "[{\"id\":\"legacy\",\"queuedAt\":\"2026-12-01T10:00:00Z\",\"request\":{\"text\":\"Old\"}}]");
        var handed = store.Add(_watchPath, context, new SendOrchestratorChatRequest("In the turn", null),
            ChatFollowUpDeliveryStates.InTurn);
        var lost = store.Add(_watchPath, context, new SendOrchestratorChatRequest("Lost", null),
            ChatFollowUpDeliveryStates.InTurn);
        Assert.Null(store.Edit(_watchPath, context, handed.Id, "Changed"));
        Assert.False(store.Remove(_watchPath, context, handed.Id));

        Assert.Equal(["legacy"], store.TakeTurn(_watchPath, context).Select(item => item.Id));
        Assert.Equal([handed.Id, lost.Id], store.List(_watchPath, context).Select(item => item.Id));

        var delivered = store.SetDelivery(_watchPath, context, handed.Id, ChatFollowUpDeliveryStates.Delivered, null);
        Assert.Equal("In the turn", delivered!.Request.Text);
        Assert.Null(store.SetDelivery(_watchPath, context, handed.Id, ChatFollowUpDeliveryStates.InTurn, null));
        store.SettleInTurn(_watchPath, context, "turn ended");
        var undelivered = Assert.Single(store.List(_watchPath, context));
        Assert.Equal((lost.Id, ChatFollowUpDeliveryStates.NotDelivered, "turn ended"),
            (undelivered.Id, undelivered.Delivery, undelivered.DeliveryReason));
        Assert.Empty(store.TakeTurn(_watchPath, context));
        Assert.True(store.Remove(_watchPath, context, lost.Id));
    }

    [Fact]
    public void Messages_to_different_members_and_questions_from_the_round_never_share_a_turn()
    {
        var store = new OrchestratorChatFollowUpStore(NullLogger<OrchestratorChatFollowUpStore>.Instance);
        var context = ProjectContext();
        var page = new ChatNavigationContext(PageRef: "apps/morning-round/project-a/quality-lead");
        string Add(string? member, ChatNavigationContext? from = null) => store.Add(_watchPath, context,
            new SendOrchestratorChatRequest("Text", null, NavigationContext: from, Recipient: member is null ? null : new(member))).Id;
        string[] Take(string? chosen = null) => [.. store.TakeTurn(_watchPath, context, chosen).Select(item => item.Id)];
        string[] ids = [Add(null), Add(null), Add("TMI-1"), Add("TMI-2", page), Add("TMI-2"), Add("TMI-1"), Add("TMI-2")];

        // Send now takes the chosen message with those that go to the same member, wherever they wait.
        Assert.Equal([ids[2], ids[5]], Take(ids[5]));
        Assert.Empty(Take(ids[5]));
        Assert.Equal([ids[0], ids[1]], Take());
        Assert.Equal([ids[3]], Take());
        Assert.Equal([ids[4], ids[6]], Take());
        Assert.Empty(Take());
        Assert.Empty(store.List(_watchPath, context));
    }

    [SkippableFact]
    public async Task A_question_from_the_round_goes_out_alone_after_the_messages_before_it()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, chat, _) = CreateService();
        service.Start(Project, _watchPath, new SendOrchestratorChatRequest("First question", null), null, ProjectContext());
        await WaitForAsync(() => File.Exists(PromptFile(0)));
        service.QueueFollowUp(Project, _watchPath, new SendOrchestratorChatRequest("From the chat", null), null, ProjectContext());
        service.QueueFollowUp(Project, _watchPath, new SendOrchestratorChatRequest("From the round", null,
            NavigationContext: new(PageRef: "apps/morning-round/project-a/quality-lead")), null, ProjectContext());

        File.WriteAllText(_release, "");
        await WaitForAsync(() => chat.Read(_watchPath, ProjectContext()).Count == 6);
        Assert.Equal(["First question", "From the chat", "From the round"],
            chat.Read(_watchPath, ProjectContext()).Where(turn => turn.Role == OrchestratorChatRoles.User).Select(turn => turn.Text));
        Assert.Empty(service.FollowUps(_watchPath, ProjectContext()));
        await AssertNoFurtherTurnAsync(chat, 6);
    }

    [SkippableFact]
    public async Task Edited_and_removed_messages_are_sent_as_they_stand_when_the_turn_ends()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, chat, _) = CreateService();
        service.Start(Project, _watchPath, new SendOrchestratorChatRequest("First question", null), null, ProjectContext());
        await WaitForAsync(() => File.Exists(PromptFile(0)));
        var keep = service.QueueFollowUp(Project, _watchPath,
            new SendOrchestratorChatRequest("Draft follow-up", null), null, ProjectContext());
        var drop = service.QueueFollowUp(Project, _watchPath,
            new SendOrchestratorChatRequest("Never mind this one", null), null, ProjectContext());

        Assert.Equal("Edited follow-up",
            service.EditFollowUp(_watchPath, ProjectContext(), keep.Item.Id, "Edited follow-up")!.Request.Text);
        Assert.True(service.RemoveFollowUp(_watchPath, ProjectContext(), drop.Item.Id));
        Assert.False(service.RemoveFollowUp(_watchPath, ProjectContext(), drop.Item.Id));
        Assert.Null(service.EditFollowUp(_watchPath, ProjectContext(), drop.Item.Id, "Too late"));

        File.WriteAllText(_release, "");
        await WaitForAsync(() => chat.Read(_watchPath, ProjectContext()).Count == 4);
        Assert.Equal("Edited follow-up", chat.Read(_watchPath, ProjectContext())[2].Text);
        await AssertNoFurtherTurnAsync(chat, 4);
    }

    [SkippableFact]
    public async Task A_message_queued_while_no_turn_runs_is_sent_at_once()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        File.WriteAllText(_release, "");
        var (service, chat, _) = CreateService();

        var queued = service.QueueFollowUp(Project, _watchPath,
            new SendOrchestratorChatRequest("Nothing is running", null), null, ProjectContext());

        Assert.NotNull(queued.StartedTurnId);
        Assert.Empty(service.FollowUps(_watchPath, ProjectContext()));
        await WaitForAsync(() => chat.Read(_watchPath, ProjectContext()).Count == 2);
        Assert.Equal("Nothing is running", chat.Read(_watchPath, ProjectContext())[0].Text);
    }

    [SkippableFact]
    public async Task Send_now_stops_the_turn_and_starts_one_turn_with_the_partial_answer_steps_and_queue()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var (service, chat, _) = CreateService();
        var running = service.Start(Project, _watchPath, new SendOrchestratorChatRequest("Long question", null),
            null, ProjectContext());
        await WaitForAsync(() => service.Events(running.ContextKey, running.TurnId, 0)!.Events
            .Any(item => item.Type == OrchestratorChatTurnEventTypes.TextCompleted));
        var earlier = service.QueueFollowUp(Project, _watchPath,
            new SendOrchestratorChatRequest("Queued earlier", null), null, ProjectContext());
        var now = service.QueueFollowUp(Project, _watchPath,
            new SendOrchestratorChatRequest("Do this now", null), null, ProjectContext());
        Assert.Null(earlier.StartedTurnId);

        var accepted = await service.SendFollowUpNowAsync(Project, _watchPath, null, ProjectContext(), now.Item.Id,
            TimeSpan.FromSeconds(5));

        Assert.NotNull(accepted);
        Assert.Equal(running.TurnId, accepted!.StoppedTurnId);
        Assert.NotEqual(running.TurnId, accepted.TurnId);
        Assert.Equal(OrchestratorChatTurnStatus.Stopped,
            service.Events(running.ContextKey, running.TurnId, 0)!.Status);
        Assert.Empty(service.FollowUps(_watchPath, ProjectContext()));
        await WaitForAsync(() => service.Events(accepted.ContextKey, accepted.TurnId, 0)!.Status
            != OrchestratorChatTurnStatus.Running);

        // The transcript shows both turns: the stopped one with its partial
        // answer, then the Send now turn.
        var turns = chat.Read(_watchPath, ProjectContext());
        Assert.Equal(4, turns.Count);
        Assert.Equal("Long question", turns[0].Text);
        Assert.Equal("Partial answer.", turns[1].Text);
        Assert.Equal(
            """
            I stopped your previous answer to send this message now.

            Your answer before the stop:
            Partial answer.

            Steps you finished before the stop:
            - Run dotnet --info

            Messages I queued while you worked:
            Queued earlier

            New message:
            Do this now
            """.ReplaceLineEndings("\n"),
            turns[2].Text);
        Assert.Equal("Answer 1", turns[3].Text);
        Assert.Contains("Partial answer.", File.ReadAllText(PromptFile(1)));
        // The stopped turn started no follow-up turn of its own.
        await AssertNoFurtherTurnAsync(chat, 4);
        Assert.False(File.Exists(PromptFile(2)));
        Assert.Null(await service.SendFollowUpNowAsync(Project, _watchPath, null, ProjectContext(), now.Item.Id,
            TimeSpan.Zero));
    }

    [SkippableFact]
    public async Task Follow_up_routes_queue_edit_remove_list_and_send_now_per_context()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var basePath = $"/api/runner/project:{Project}/orchestrator-chat";
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        using var started = await client.PostAsJsonAsync(basePath + "/turns",
            new SendOrchestratorChatRequest("Long question", null));
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var runningTurnId = JsonDocument.Parse(await started.Content.ReadAsStringAsync())
            .RootElement.GetProperty("turnId").GetString();
        await WaitForAsync(() => File.Exists(PromptFile(0)));

        using var empty = await client.PostAsJsonAsync(basePath + "/follow-ups", new { text = " " });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        using var queued = await client.PostAsJsonAsync(basePath + "/follow-ups",
            new SendOrchestratorChatRequest("Queued by route", null));
        Assert.Equal(HttpStatusCode.OK, queued.StatusCode);
        var queuedBody = JsonDocument.Parse(await queued.Content.ReadAsStringAsync()).RootElement;
        var id = queuedBody.GetProperty("item").GetProperty("id").GetString()!;
        Assert.Equal(JsonValueKind.Null, queuedBody.GetProperty("startedTurnId").ValueKind);
        using var other = await client.PostAsJsonAsync(basePath + "/follow-ups",
            new SendOrchestratorChatRequest("Remove me", null));
        var otherId = JsonDocument.Parse(await other.Content.ReadAsStringAsync())
            .RootElement.GetProperty("item").GetProperty("id").GetString()!;

        using var edited = await client.PutAsJsonAsync($"{basePath}/follow-ups/{id}", new { text = "Edited by route" });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        using var removed = await client.DeleteAsync($"{basePath}/follow-ups/{otherId}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var removedAgain = await client.DeleteAsync($"{basePath}/follow-ups/{otherId}");
        Assert.Equal(HttpStatusCode.NotFound, removedAgain.StatusCode);

        var list = JsonDocument.Parse(await client.GetStringAsync(basePath + "/follow-ups")).RootElement;
        Assert.Equal("project:" + Project, list.GetProperty("contextKey").GetString());
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal("Edited by route", item.GetProperty("request").GetProperty("text").GetString());
        // A browser that did not start the turn (a reload) learns which one runs.
        Assert.Equal(runningTurnId, list.GetProperty("runningTurnId").GetString());

        // Queues are per context: the task context of the same project is empty.
        var taskList = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/runner/task:{Project}/DEMO-1/orchestrator-chat/follow-ups")).RootElement;
        Assert.Equal($"task:{Project}/DEMO-1", taskList.GetProperty("contextKey").GetString());
        Assert.Empty(taskList.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, taskList.GetProperty("runningTurnId").ValueKind);

        using var sendNow = await client.PostAsync($"{basePath}/follow-ups/{id}/send-now", null);
        Assert.Equal(HttpStatusCode.Accepted, sendNow.StatusCode);
        var sendNowBody = JsonDocument.Parse(await sendNow.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(runningTurnId, sendNowBody.GetProperty("stoppedTurnId").GetString());
        var newTurnId = sendNowBody.GetProperty("turnId").GetString();
        Assert.NotEqual(runningTurnId, newTurnId);
        using var gone = await client.PostAsync($"{basePath}/follow-ups/{id}/send-now", null);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        await WaitForAsync(() => JsonDocument.Parse(client.GetStringAsync($"{basePath}/turns/{newTurnId}/events")
            .GetAwaiter().GetResult()).RootElement.GetProperty("status").GetString() == OrchestratorChatTurnStatus.Completed);
        Assert.Contains("Edited by route", File.ReadAllText(PromptFile(1)));
    }

    /// <summary>
    /// The first turn reports a finished step and a partial answer, then
    /// waits for the release file; later turns answer at once with
    /// "Answer n". Each prompt is saved as prompt-n.txt.
    /// </summary>
    private string WriteFakeCodex()
    {
        var path = Path.Combine(_root, "fake-codex.sh");
        File.WriteAllText(path, $$$"""
            #!/usr/bin/env bash
            n=$(ls '{{{_prompts}}}' | wc -l | tr -d ' ')
            cat > '{{{_prompts}}}/prompt-'$n'.txt.tmp'
            mv '{{{_prompts}}}/prompt-'$n'.txt.tmp' '{{{_prompts}}}/prompt-'$n'.txt'
            echo '{"type":"thread.started","thread_id":"t-follow-ups"}'
            if [ "$n" = 0 ]; then
              cat <<'JSON'
            {"type":"item.started","item":{"id":"c1","type":"command_execution","command":"bash -lc 'dotnet --info'","status":"in_progress"}}
            {"type":"item.completed","item":{"id":"c1","type":"command_execution","command":"bash -lc 'dotnet --info'","exit_code":0,"status":"completed"}}
            {"type":"item.completed","item":{"id":"m0","type":"agent_message","text":"Partial answer."}}
            JSON
              while [ ! -f '{{{_release}}}' ]; do sleep 0.05; done
            fi
            printf '{"type":"item.completed","item":{"id":"m%s","type":"agent_message","text":"Answer %s"}}\n' "$n" "$n"
            echo '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":5}}'
            """.ReplaceLineEndings("\n") + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private string PromptFile(int index) => Path.Combine(_prompts, $"prompt-{index}.txt");

    private Dictionary<string, string?> Settings(string codexPath) => new()
    {
        ["TaskRepository"] = _root,
        ["CodexCli:Path"] = codexPath,
        ["WatchPaths:0:Name"] = Project,
        ["WatchPaths:0:Path"] = _watchPath,
        ["WatchPaths:0:RootPath"] = _watchPath,
    };

    private (OrchestratorChatTurnService Service, OrchestratorChat Chat, OrchestratorChatFollowUpStore Store) CreateService()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(Settings(WriteFakeCodex())).AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();
        var sessionStore = new GlobalOrchestratorSessionStore(config, NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new AgentStudio.Review.SummaryGenerationService(
                NullLogger<AgentStudio.Review.SummaryGenerationService>.Instance, config));
        var runner = CreateRunner(config, NullLogger<OrchestratorRunner>.Instance);
        var bootstrap = new GlobalOrchestratorBootstrap(NullLogger<GlobalOrchestratorBootstrap>.Instance,
            sessionStore, runner, scanner, config);
        var chat = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance);
        var chatService = new OrchestratorChatService(TokenTestServices.Pricing(), chat, runner, sessionStore,
            bootstrap, scanner, config, NullLogger<OrchestratorChatService>.Instance);
        var store = new OrchestratorChatFollowUpStore(NullLogger<OrchestratorChatFollowUpStore>.Instance);
        return (new OrchestratorChatTurnService(chatService, NullLogger<OrchestratorChatTurnService>.Instance,
            followUps: store), chat, store);
    }

    private WebApplicationFactory<Program> CreateFactory()
    {
        var codex = WriteFakeCodex();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(Settings(codex)));
            builder.ConfigureTestServices(services =>
            {
                // Dispatch the admitted Codex route straight to the fake CLI.
                services.RemoveAll<OrchestratorRunner>();
                services.AddSingleton(provider => CreateRunner(provider.GetRequiredService<IConfiguration>(),
                    provider.GetRequiredService<ILogger<OrchestratorRunner>>()));
            });
        });
    }

    private static OrchestratorRunner CreateRunner(IConfiguration config, ILogger<OrchestratorRunner> logger)
    {
        var parsers = new CliUsageParserRegistry([new CodexUsageParser()]);
        var models = new CliModelRegistry();
        return new OrchestratorRunner(logger, parsers, models,
            new CliOneShotRegistry([new CodexOneShot(config, NullLogger<CodexOneShot>.Instance, parsers, models)]));
    }

    private static OrchestratorContextKey ProjectContext()
    {
        Assert.True(OrchestratorContextKey.TryParse("project:" + Project, out var key));
        return key!;
    }

    private async Task AssertNoFurtherTurnAsync(OrchestratorChat chat, int expected)
    {
        await Task.Delay(300);
        Assert.Equal(expected, chat.Read(_watchPath, ProjectContext()).Count);
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.Elapsed > limit) throw new TimeoutException("Condition was not reached in time.");
            await Task.Delay(20);
        }
    }
}
