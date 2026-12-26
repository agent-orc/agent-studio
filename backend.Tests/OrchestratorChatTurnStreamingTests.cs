extern alias Runner;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Orchestrator;
using AgentStudio.Registry;
using AgentStudio.Projects;
using AgentStudio.Security;
using RunnerApi = Runner::AgentRunner;
using AgentStudio.Runner;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// CH-1 (decision CH-D1 option A): a chat turn streams the Codex one-shot's
/// <c>--experimental-json</c> items as step and text events through the
/// orchestrator context hub, keeps a bounded replay log, and can be stopped.
/// The service tests drive the real path: turn service, chat service,
/// orchestrator runner, one-shot registry and <see cref="CodexOneShot"/>
/// with a fake <c>codex</c> executable.
/// </summary>
public sealed class OrchestratorChatTurnStreamingTests : IDisposable
{
    private const string Project = "project-a";
    private static readonly DateTime CapturedAt = new(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string FixturePath = Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "cli", "codex", "0.166.0", "orchestrator-chat-turn.jsonl");

    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    private readonly string _root;
    private readonly string _watchPath;

    public OrchestratorChatTurnStreamingTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "atp-chat-turns-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "projects", Project);
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) { SilentCatch.Note(exception, "test cleanup"); }
    }

    [Fact]
    public void Recorded_codex_chat_fixture_maps_to_ordered_step_and_text_events()
    {
        var stream = new OrchestratorChatTurnStream("project:" + Project, "turn-1", Project);
        foreach (var line in File.ReadLines(FixturePath))
            stream.ObserveCodexLine(line);

        var events = stream.Page(0).Events;
        Assert.Equal(Enumerable.Range(1, events.Count).Select(seq => (long)seq), events.Select(item => item.Seq));
        Assert.Equal(
            [
                "text.completed:item_0", "step.started:item_1", "step.started:item_2",
                "step.completed:item_1", "step.completed:item_2", "step.started:item_3",
                "step.completed:item_3", "step.started:item_4", "step.completed:item_4",
                "text.completed:item_5",
            ],
            events.Select(item => $"{item.Type}:{item.StepId}"));
        var search = events.Single(item => item is { Type: "step.started", StepId: "item_3" });
        Assert.Equal(CodexItemKinds.Search, search.Kind);
        Assert.Equal("Search rg -niw 'retention' .", search.Label);
        Assert.Equal(OrchestratorChatTurnStatus.Running, search.Status);
        // The recorded commands failed in the CLI sandbox; their completion says so.
        Assert.All(events.Where(item => item.Type == "step.completed"),
            item => Assert.Equal(OrchestratorChatTurnStatus.Failed, item.Status));
        Assert.All(events, item => Assert.Equal("project:" + Project, item.ContextKey));
        Assert.All(events, item => Assert.Equal("turn-1", item.TurnId));
        // Codex emits whole agent messages; the partial answer joins them the
        // way the one-shot result does.
        var oneShot = CodexOneShot.ParseOutput(0, File.ReadAllText(FixturePath), "", "gpt-6.2-sol",
            CapturedAt, CapturedAt, new CodexUsageParser(), new CliModelRegistry());
        Assert.Equal(oneShot.ParsedText, stream.PartialText);
    }

    [Fact]
    public void Step_events_and_activity_markers_read_the_same_renderer_mapping()
    {
        var renderer = new CodexOutputRenderer();
        foreach (var line in File.ReadLines(FixturePath).Where(line => line.Contains("\"item.completed\"")))
        {
            using var document = JsonDocument.Parse(line);
            var item = CodexOutputRenderer.ReadItem(document.RootElement)!;
            var markers = renderer.Render(new CliOutputLine { Stream = "stdout", Text = line, Timestamp = CapturedAt }).ToList();
            if (item.Kind == CodexItemKinds.AgentMessage)
                Assert.Equal(CliMarkerFormat.SplitLines(item.Text!), markers.Select(marker => marker.Text));
            else
                Assert.Equal("● " + item.Label, Assert.Single(markers).Text);
        }
    }

    [Theory]
    [InlineData("""{"type":"item.completed","item":{"id":"r1","type":"reasoning","text":"Checking the board first."}}""", "reasoning", "Reasoning")]
    [InlineData("""{"type":"item.completed","item":{"id":"w1","type":"web_search","query":"codex exec json"}}""", "web_search", "Search web codex exec json")]
    [InlineData("""{"type":"item.started","item":{"id":"t1","type":"mcp_tool_call","server":"studio","tool":"board","status":"in_progress"}}""", "tool_call", "Tool studio.board")]
    [InlineData("""{"type":"item.started","item":{"id":"c1","type":"command_execution","command":"/bin/bash -lc \"sed -n 1,80p docs/README.md\"","status":"in_progress"}}""", "read", "Read docs/README.md")]
    [InlineData("""{"type":"item.started","item":{"id":"c2","type":"command_execution","command":"bash -lc 'dotnet --info'","status":"in_progress"}}""", "command", "Run dotnet --info")]
    [InlineData("""{"type":"item.completed","item":{"id":"f1","type":"file_change","changes":[{"path":"a.md","kind":"add"}]}}""", "file_change", "Edit a.md")]
    public void Codex_items_map_to_typed_steps_with_short_labels(string frame, string kind, string label)
    {
        using var document = JsonDocument.Parse(frame);
        var item = CodexOutputRenderer.ReadItem(document.RootElement)!;
        Assert.Equal(kind, item.Kind);
        Assert.Equal(label, item.StepLabel);

        var stream = new OrchestratorChatTurnStream("project:" + Project, "turn-1", Project);
        stream.ObserveCodexLine(frame);
        var step = Assert.Single(stream.Page(0).Events);
        Assert.Equal(kind, step.Kind);
        Assert.Equal(label, step.Label);
        if (kind == CodexItemKinds.Reasoning) Assert.Equal("Checking the board first.", step.Text);
    }

    [Fact]
    public void Non_item_frames_and_noise_produce_no_events()
    {
        var stream = new OrchestratorChatTurnStream("project:" + Project, "turn-1", Project);
        stream.ObserveCodexLine("""{"type":"thread.started","thread_id":"t"}""");
        stream.ObserveCodexLine("""{"type":"turn.completed","usage":{"input_tokens":1}}""");
        stream.ObserveCodexLine("""{"type":7}""");
        stream.ObserveCodexLine("not json");
        stream.ObserveCodexLine("{ broken");
        Assert.Empty(stream.Page(0).Events);
    }

    [Fact]
    public void Event_log_is_bounded_and_always_keeps_the_terminal_event()
    {
        var stream = new OrchestratorChatTurnStream("project:" + Project, "turn-1", Project);
        for (var index = 0; index < OrchestratorChatTurnStream.MaxEvents + 25; index++)
            stream.ObserveCodexLine($$$"""{"type":"item.started","item":{"id":"c{{{index}}}","type":"command_execution","command":"ls"}}""");
        stream.Finish(OrchestratorChatTurnStatus.Completed, "reply-1", null);

        var page = stream.Page(0);
        Assert.Equal(OrchestratorChatTurnStream.MaxEvents + 1, page.Events.Count);
        Assert.Equal(25, page.DroppedEvents);
        Assert.Equal(OrchestratorChatTurnEventTypes.TurnFinished, page.Events[^1].Type);
        Assert.Equal(page.LastSeq, page.Events[^1].Seq);
    }

    [Fact]
    public async Task Streamed_turn_reaches_the_context_hub_in_order_and_replays_after_a_sequence_number()
    {
        var codex = WriteFakeCodex($"""
            cat > /dev/null
            while IFS= read -r line; do printf '%s\n' "$line"; sleep 0.02; done < '{FixturePath}'
            """);
        var hub = new CapturingClientProxy();
        var (service, chat) = CreateService(codex, hub);

        var accepted = service.Start(Project, _watchPath,
            new SendOrchestratorChatRequest("What is this project about?", null), null, ProjectContext());
        Assert.Equal(OrchestratorChatTurnStatus.Running, accepted.Status);
        await WaitForAsync(() => service.Events(accepted.ContextKey, accepted.TurnId, 0)!.Status
            != OrchestratorChatTurnStatus.Running);

        var page = service.Events(accepted.ContextKey, accepted.TurnId, 0)!;
        Assert.Equal(OrchestratorChatTurnStatus.Completed, page.Status);
        Assert.Equal(OrchestratorChatTurnEventTypes.TurnFinished, page.Events[^1].Type);
        Assert.Equal(11, page.Events.Count);
        await WaitForAsync(() => hub.Sends.Count == page.Events.Count);
        Assert.All(hub.Sends, send => Assert.Equal("orchestratorChatTurnEvent", send.Method));
        Assert.Equal(page.Events, hub.Sends.Select(send => (OrchestratorChatTurnEvent)send.Args[0]!));

        var replay = service.Events(accepted.ContextKey, accepted.TurnId, 4)!;
        Assert.Equal(page.Events.Skip(4), replay.Events);
        Assert.Null(service.Events("project:other", accepted.TurnId, 0));

        var turns = chat.Read(_watchPath, ProjectContext());
        Assert.Equal(OrchestratorChatRoles.Orchestrator, turns[^1].Role);
        Assert.Equal(turns[^1].Id, page.Events[^1].ReplyTurnId);
        Assert.NotNull(page.FirstEventAt);
        Assert.NotNull(page.FirstTextAt);
        Assert.True(page.FirstEventAt <= page.FirstTextAt);
        Assert.Equal(page.Events[0].At, page.FirstEventAt);
        Assert.Equal(page.Events.First(item => item.Type == "text.completed").At, page.FirstTextAt);
        Assert.Equal(page.FirstEventAt, turns[^1].FirstEventAt);
        Assert.Equal(page.FirstTextAt, turns[^1].Metadata?.FirstTextAt);
        var turnJson = JsonSerializer.Serialize(turns[^1], new JsonSerializerOptions(JsonSerializerDefaults.Web));
        _output.WriteLine(turnJson);
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { Length: > 0 } results)
            await File.WriteAllTextAsync(Path.Combine(results, "turn-timing.json"), turnJson);
        Assert.Equal(string.Join("\n", page.Events.Where(item => item.Type == "text.completed").Select(item => item.Text)),
            turns[^1].Text);
    }

    [SkippableFact]
    public async Task Remote_claude_turn_replays_live_deltas_and_finishes_with_the_full_answer()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake Claude uses POSIX shell.");
        var release = Path.Combine(_root, "release-claude");
        var cli = WriteFakeCodex($$$$"""
            if [ "$1" = "--version" ]; then echo "2.1.269 (Claude Code)"; exit 0; fi
            case " $* " in *" --include-partial-messages "*) ;; *) exit 15 ;; esac
            printf '%s\n' '{"type":"system","subtype":"init"}'
            printf '%s\n' '{"type":"stream_event","event":{"type":"message_start","message":{"id":"msg-1"}}}'
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_start","content_block":{"type":"tool_use","id":"tool-1","name":"Read"}}}'
            printf '%s\n' '{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tool-1"}]}}'
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hello"}}}'
            while [ ! -f '{{{{release}}}}' ]; do sleep 0.05; done
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":" world"}}}'
            printf '%s\n' '{"type":"assistant","message":{"id":"msg-1","content":[{"type":"text","text":"Hello world"}]}}'
            printf '%s\n' '{"type":"result","result":"Hello world","is_error":false,"usage":{"input_tokens":7,"output_tokens":2}}'
            """);
        var origin = Path.Combine(_root, "origin");
        Directory.CreateDirectory(origin);
        foreach (var args in new[]
        {
            new[] { "init", "-b", "main" },
            new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "--allow-empty", "-m", "seed" },
        })
        {
            var result = await RunnerApi.ProcessRunner.RunAsync("git", args, origin);
            Assert.True(result.Success, result.StdErr);
        }
        using var factory = CreateFactory(cli);
        using var client = CreateClient(factory);
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = projects.EnsureProjectForStorage(_watchPath, Project, "default");
        projects.AddUrl(project.Id, "repo", "https://example.invalid/chat.git", actor: new StudioUser
        {
            Id = "usr_test_owner", Username = "test.owner", DisplayName = "Test Owner",
            Role = StudioRoles.Owner, PasswordHash = "unused",
        });
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        settings.SetExecutionRunner(Project, "runner-01", remoteExecutionEnabled: true);
        settings.SetIntegrationBranch(Project, "main");
        var broker = factory.Services.GetRequiredService<RemoteChatWorkBroker>();
        var claimRequest = new RemoteChatWorkClaimRequest("runner-01", "runner-01", "fixture-host");
        // Claim directly from the broker to isolate provider capability admission.
        broker.TryClaim(claimRequest);
        var turnId = await StartSessionTurnAsync(client, "Say hello.");
        RemoteChatWorkItem? work = null;
        await WaitForAsync(() => (work = broker.TryClaim(claimRequest).Work) is not null);
        // Use the fixture repository and provider in the claimed execution;
        // the HTTP progress and completion calls use the actual claim fence.
        work = work! with { RepositoryUrl = origin, CliType = "claude", Model = "claude-opus-5" };
        var options = new RunnerApi.RunnerOptions
        {
            ServerUrl = "http://localhost", RunnerId = "runner-01", RunnerName = "runner-01",
            Hostname = "fixture-host", BackendName = "test", WorkDir = Path.Combine(_root, "runner"),
            StateDir = Path.Combine(_root, "state"), BaseBranch = "main", RunTimeoutSeconds = 25,
            ClaudeCliBin = cli,
        };
        using var runnerClient = new RunnerApi.TaskServerClient(CreateClient(factory), options.RunnerId, configuredClientId: "local-default");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = new RunnerApi.RemoteProjectChatRunner(options, runnerClient, _output.WriteLine)
            .RunAsync(work, timeout.Token);
        var eventsRoute = $"/api/runner/project:{Project}/orchestrator-chat/turns/{turnId}/events";
        try
        {
            OrchestratorChatTurnEventPage? live = null;
            do
            {
                live = await client.GetFromJsonAsync<OrchestratorChatTurnEventPage>(eventsRoute, timeout.Token);
                Assert.Equal("running", live!.Status);
                if (live.Events.Any(item => item.Type == "text.delta")) break;
                await Task.Delay(20, timeout.Token);
            } while (true);

            Assert.Equal(new[] { "step.started", "step.completed", "text.delta" }, live.Events.Select(item => item.Type));
            Assert.Equal("Hello", live.Events[^1].Text);
            Assert.False(run.IsCompleted);

            var stale = new RemoteChatWorkProgressRequest(work.WorkId, "stale", options.RunnerId,
                2, [new("text.delta", CapturedAt, "Answer", Text: "unfenced")]);
            using var refused = await client.PostAsJsonAsync("/api/runner/project-chat/progress", stale);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var replay = await client.GetFromJsonAsync<OrchestratorChatTurnEventPage>(eventsRoute + "?after=1", timeout.Token);
            Assert.Equal(live.Events.Skip(1), replay!.Events);

            File.WriteAllText(release, "");
            Assert.Equal(0, await run);
            var final = await WaitForTerminalAsync(client, turnId);
            Assert.Equal("completed", final.Status);
            Assert.Equal(new[] { "step.started", "step.completed", "text.delta", "text.delta", "text.completed", "turn.finished" },
                final.Events.Select(item => item.Type));
            Assert.Equal(Enumerable.Range(1, final.Events.Count).Select(i => (long)i), final.Events.Select(item => item.Seq));
            var reply = await ReadReplyAsync(client, final.Events[^1].ReplyTurnId!);
            Assert.Equal("Hello world", reply.GetProperty("text").GetString());
            Assert.Equal(live.Events[^1].At, final.FirstTextAt);
            Assert.True(final.FirstEventAt <= final.FirstTextAt);
            var sequence = string.Join("\n", final.Events.Select(item => $"{item.At:O} {item.Seq} {item.Type} {item.Text ?? item.Label}"));
            _output.WriteLine(sequence);
            if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { Length: > 0 } results)
                await File.WriteAllTextAsync(Path.Combine(results, "fake-claude-event-sequence.txt"), sequence + "\n");
        }
        finally
        {
            File.WriteAllText(release, "");
            await run;
        }
    }

    [SkippableFact]
    public async Task Stop_kills_the_codex_process_tree_within_two_seconds_and_stores_the_partial_answer()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX shell script.");
        var childPidFile = Path.Combine(_root, "child.pid");
        var codex = WriteFakeCodex($$$"""
            cat > /dev/null
            printf '%s\n' '{"type":"thread.started","thread_id":"t-stop"}'
            printf '%s\n' '{"type":"item.started","item":{"id":"item_1","type":"command_execution","command":"/bin/bash -lc \"sed -n 1,40p README.md\"","status":"in_progress"}}'
            printf '%s\n' '{"type":"item.completed","item":{"id":"item_2","type":"agent_message","text":"Partial answer before the stop."}}'
            sleep 60 &
            echo $! > '{{{childPidFile}}}'
            wait
            """);
        var hub = new CapturingClientProxy();
        var (service, chat) = CreateService(codex, hub);
        var accepted = service.Start(Project, _watchPath,
            new SendOrchestratorChatRequest("Summarise the board.", null), null, ProjectContext());
        await WaitForAsync(() => File.Exists(childPidFile) && File.ReadAllText(childPidFile).Trim().Length > 0
            && service.Events(accepted.ContextKey, accepted.TurnId, 0)!.Events
                .Any(item => item.Type == OrchestratorChatTurnEventTypes.TextCompleted));
        var childPid = int.Parse(File.ReadAllText(childPidFile).Trim());
        Assert.True(IsAlive(childPid));

        // The process tree must be gone within 2 s of the stop request.
        var stopping = service.StopAsync(accepted.ContextKey, accepted.TurnId, TimeSpan.FromSeconds(5));
        await WaitForAsync(() => !IsAlive(childPid), TimeSpan.FromSeconds(2));
        var stopped = await stopping;

        Assert.Equal(OrchestratorChatTurnStatus.Stopped, stopped!.Status);
        var page = service.Events(accepted.ContextKey, accepted.TurnId, 0)!;
        Assert.Equal(OrchestratorChatTurnEventTypes.TurnStopped, page.Events[^1].Type);
        var reply = chat.Read(_watchPath, ProjectContext())[^1];
        Assert.Equal(OrchestratorChatRoles.Orchestrator, reply.Role);
        Assert.Equal("Partial answer before the stop.", reply.Text);
        Assert.Null(reply.ErrorMessage);
        Assert.Equal(reply.Id, page.Events[^1].ReplyTurnId);

        // Stop is idempotent: a second stop changes nothing.
        var again = await service.StopAsync(accepted.ContextKey, accepted.TurnId, TimeSpan.FromSeconds(5));
        Assert.Equal(OrchestratorChatTurnStatus.Stopped, again!.Status);
        Assert.Equal(page.Events, service.Events(accepted.ContextKey, accepted.TurnId, 0)!.Events);
        Assert.Equal(2, chat.Read(_watchPath, ProjectContext()).Count);
    }

    [Fact]
    public async Task A_new_service_instance_after_restart_reports_no_earlier_turn_as_running()
    {
        var codex = WriteFakeCodex("cat > /dev/null\nsleep 30\n");
        var (before, _) = CreateService(codex, new CapturingClientProxy());
        var accepted = before.Start(Project, _watchPath,
            new SendOrchestratorChatRequest("Still there?", null), null, ProjectContext());
        Assert.Equal(OrchestratorChatTurnStatus.Running,
            before.Events(accepted.ContextKey, accepted.TurnId, 0)!.Status);

        var (after, _) = CreateService(codex, new CapturingClientProxy());
        Assert.Null(after.Events(accepted.ContextKey, accepted.TurnId, 0));
        Assert.Null(await after.StopAsync(accepted.ContextKey, accepted.TurnId, TimeSpan.Zero));

        // Host shutdown stops the running turn instead of leaving the CLI behind.
        before.Dispose();
        Assert.Equal(OrchestratorChatTurnStatus.Stopped,
            before.Events(accepted.ContextKey, accepted.TurnId, 0)!.Status);
    }

    [Fact]
    public void Start_refuses_a_mismatched_envelope_before_a_turn_exists()
    {
        var (service, chat) = CreateService(WriteFakeCodex("exit 1\n"), new CapturingClientProxy());
        var envelope = new OrchestratorContextEnvelope(
            new OrchestratorConversationScope("project", "project:other", "other", null),
            null, [], new OrchestratorContextBudget(), CapturedAt);

        var error = Assert.Throws<OrchestratorContextEnvelopeException>(() => service.Start(Project, _watchPath,
            new SendOrchestratorChatRequest("Question", null, ContextEnvelope: envelope), null, ProjectContext()));

        Assert.Equal("context-scope-mismatch", error.Code);
        Assert.Empty(chat.Read(_watchPath, ProjectContext()));
    }

    [Fact]
    public async Task Turns_route_accepts_before_the_model_finishes_and_events_route_replays_until_a_restart()
    {
        var codex = WriteFakeCodex($"""
            cat > /dev/null
            while IFS= read -r line; do printf '%s\n' "$line"; sleep 0.1; done < '{FixturePath}'
            """);
        var turnsPath = $"/api/runner/project:{Project}/orchestrator-chat/turns";
        string turnId;
        using (var factory = CreateFactory(codex))
        using (var client = CreateClient(factory))
        {
            using var accepted = await client.PostAsJsonAsync(turnsPath,
                new SendOrchestratorChatRequest("What is this project about?", null));
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            using (var body = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync()))
            {
                turnId = body.RootElement.GetProperty("turnId").GetString()!;
                Assert.Equal(OrchestratorChatTurnStatus.Running, body.RootElement.GetProperty("status").GetString());
                Assert.Equal("project:" + Project, body.RootElement.GetProperty("contextKey").GetString());
            }

            var eventsPath = $"{turnsPath}/{turnId}/events";
            JsonElement page = default;
            await WaitForAsync(() =>
            {
                page = JsonDocument.Parse(client.GetStringAsync(eventsPath).GetAwaiter().GetResult()).RootElement;
                return page.GetProperty("status").GetString() != OrchestratorChatTurnStatus.Running;
            });
            Assert.Equal(OrchestratorChatTurnStatus.Completed, page.GetProperty("status").GetString());
            var all = page.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("seq").GetInt64()).ToArray();
            Assert.Equal(Enumerable.Range(1, all.Length).Select(seq => (long)seq), all);
            Assert.Equal("turn.finished", page.GetProperty("events")[all.Length - 1].GetProperty("type").GetString());

            var replay = JsonDocument.Parse(await client.GetStringAsync($"{eventsPath}?after=4")).RootElement;
            Assert.Equal(all.Skip(4), replay.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("seq").GetInt64()));

            using var stop = await client.PostAsync($"{turnsPath}/{turnId}/stop", null);
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
            Assert.Equal(OrchestratorChatTurnStatus.Completed,
                JsonDocument.Parse(await stop.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
            using var unknown = await client.GetAsync($"{turnsPath}/{Guid.NewGuid():N}/events");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        using (var restarted = CreateFactory(codex))
        using (var client = CreateClient(restarted))
        {
            using var afterRestart = await client.GetAsync($"{turnsPath}/{turnId}/events");
            Assert.Equal(HttpStatusCode.NotFound, afterRestart.StatusCode);
        }
    }

    [SkippableFact]
    public async Task Default_runtime_and_unapproved_session_setting_use_one_shot()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake codex is a POSIX script.");
        // Codex exec reads the prompt from stdin before replying.
        var codex = WriteFakeCodex("""
            test "$1" = exec &&
                cat > /dev/null &&
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"One-shot answer."}}'
            """);
        var admission = new SessionAdmission(new ChatSessionSignIn("test-sender", Path.Combine(_root, "codex")));
        using var defaults = CreateFactory(codex, null, admission);
        using var client = CreateClient(defaults);
        var turn = await StartSessionTurnAsync(client, "Default");
        var page = await WaitForTerminalAsync(client, turn);
        Assert.True(page.Status == OrchestratorChatTurnStatus.Completed, JsonSerializer.Serialize(page));
        Assert.Equal("One-shot answer.", Assert.Single(page.Events, item => item.Type == "text.completed").Text);
        Assert.Empty(admission.Requests);

        using var denied = CreateFactory(codex, "codex-app-server");
        using var deniedClient = CreateClient(denied);
        turn = await StartSessionTurnAsync(deniedClient, "Terms are unrecorded");
        page = await WaitForTerminalAsync(deniedClient, turn);
        Assert.True(page.Status == OrchestratorChatTurnStatus.Completed, JsonSerializer.Serialize(page));
        Assert.Equal("One-shot answer.", Assert.Single(page.Events, item => item.Type == "text.completed").Text);
    }

    [SkippableFact]
    public async Task App_server_streams_maps_and_persists_stop_then_recovers_from_crash_and_host_restart()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake app-server uses Python over POSIX stdio.");
        var (codex, home, admission) = CreateFakeAppServer();
        const string turnRoute = $"/api/runner/project:{Project}/orchestrator-chat/turns";
        string thread;
        using (var factory = CreateFactory(codex, "codex-app-server", admission))
        using (var client = CreateClient(factory))
        {
            var attachment = new OrchestratorChatAttachment { InlineBase64 = "AA==", MimeType = "image/png" };
            var accepted = await StartSessionTurnAsync(client, "First", attachment);
            var completed = await WaitForTerminalAsync(client, accepted);
            Assert.Equal("completed", completed.Status);
            Assert.Equal("turn.finished", completed.Events[^1].Type);
            Assert.Equal("Read README.md", completed.Events.Single(item => item.Type == "step.started").Label);
            Assert.Equal("failed", completed.Events.Single(item => item.Type == "step.completed").Status);
            Assert.Equal("Partial answer.\n", string.Concat(completed.Events
                .Where(item => item.Type == "text.delta").Select(item => item.Text)));
            Assert.Equal("Partial answer.", completed.Events.Single(item => item.Type == "text.completed").Text);
            var requests = ReadRequests(home);
            Assert.Contains(requests, frame => frame.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String && id.GetString() == "approval"
                && frame.GetProperty("result").GetProperty("decision").GetString() == "decline");
            var firstInput = requests.Single(frame => IsMethod(frame, "turn/start")).GetProperty("params").GetProperty("input");
            Assert.Equal("data:image/png;base64,AA==", firstInput[1].GetProperty("url").GetString());
            thread = requests.Single(frame => IsMethod(frame, "turn/start")).GetProperty("params")
                .GetProperty("threadId").GetString()!;

            var updated = await StartSessionTurnAsync(client, "Use the updated evidence",
                navigation: new ChatNavigationContext(CurrentPage: "Measurement view"));
            Assert.Equal("completed", (await WaitForTerminalAsync(client, updated)).Status);
            var update = ReadRequests(home).Last(frame => IsMethod(frame, "turn/start")).GetProperty("params");
            Assert.Equal(thread, update.GetProperty("threadId").GetString());
            var updatedInput = update.GetProperty("input")[0].GetProperty("text").GetString();
            Assert.Contains("CURRENT CONTEXT EVIDENCE", updatedInput);
            Assert.Contains("Measurement view", updatedInput);
            Assert.Single(ReadRequests(home), frame => IsMethod(frame, "thread/start"));

            var holding = await StartSessionTurnAsync(client, "Hold");
            await WaitForTextAsync(client, holding);
            using var stop = await client.PostAsync($"{turnRoute}/{holding}/stop", null);
            stop.EnsureSuccessStatusCode();
            var stopped = await WaitForTerminalAsync(client, holding);
            var stoppedReply = await ReadReplyAsync(client, stopped.Events[^1].ReplyTurnId!);
            Assert.Equal("turn.stopped", stopped.Events[^1].Type);
            Assert.Equal("stopped", stoppedReply.GetProperty("metadata").GetProperty("status").GetString());
            Assert.Equal("Partial answer.", stoppedReply.GetProperty("text").GetString()?.TrimEnd());
            Assert.Contains(ReadRequests(home), frame => IsMethod(frame, "turn/interrupt"));

            var crash = await StartSessionTurnAsync(client, "Crash");
            Assert.Equal("turn.failed", (await WaitForTerminalAsync(client, crash)).Events[^1].Type);
            var recovered = await StartSessionTurnAsync(client, "Recover");
            Assert.Equal("completed", (await WaitForTerminalAsync(client, recovered)).Status);
            requests = ReadRequests(home);
            Assert.Equal(2, requests.Count(frame => IsMethod(frame, "initialize")));
            Assert.Single(requests, frame => IsMethod(frame, "thread/start"));
            Assert.Equal(thread, requests.Single(frame => IsMethod(frame, "thread/resume"))
                .GetProperty("params").GetProperty("threadId").GetString());
            Assert.Contains("CURRENT CONTEXT EVIDENCE", requests.Last(frame => IsMethod(frame, "turn/start"))
                .GetProperty("params").GetProperty("input")[0].GetProperty("text").GetString());

            var diagnostics = await client.GetFromJsonAsync<JsonElement>("/api/diagnostics/memory-footprint");
            Assert.Equal(1, diagnostics.GetProperty("chatSessions").GetProperty("openSessions").GetInt32());
            Assert.Equal(1, diagnostics.GetProperty("chatSessions").GetProperty("appServerProcesses").GetInt32());
            if (OperatingSystem.IsLinux())
                Assert.True(diagnostics.GetProperty("chatSessions").GetProperty("appServerTreeRssBytes").GetInt64() > 0);
        }

        using var restarted = CreateFactory(codex, "codex-app-server", admission);
        using var restartedClient = CreateClient(restarted);
        var resumed = await StartSessionTurnAsync(restartedClient, "Restart");
        Assert.Equal("completed", (await WaitForTerminalAsync(restartedClient, resumed)).Status);
        Assert.Equal(thread, ReadRequests(home).Last(frame => IsMethod(frame, "thread/resume"))
            .GetProperty("params").GetProperty("threadId").GetString());
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_now_steers_or_starts_next_turn_when_provider_has_ended(bool rejected)
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake app-server uses Python over POSIX stdio.");
        var (codex, home, admission) = CreateFakeAppServer();
        using var factory = CreateFactory(codex, "codex-app-server", admission);
        using var client = CreateClient(factory);
        const string route = $"/api/runner/project:{Project}/orchestrator-chat/follow-ups";
        var running = await StartSessionTurnAsync(client, rejected ? "Reject steer" : "Hold");
        await WaitForTextAsync(client, running);
        using var queued = await client.PostAsJsonAsync(route, new SendOrchestratorChatRequest("Change direction", null));
        queued.EnsureSuccessStatusCode();
        var item = (await queued.Content.ReadFromJsonAsync<OrchestratorChatFollowUpQueued>())!.Item;
        using var send = await client.PostAsync($"{route}/{item.Id}/send-now", null);
        send.EnsureSuccessStatusCode();
        var accepted = (await send.Content.ReadFromJsonAsync<OrchestratorChatSendNowAccepted>())!;
        Assert.True(accepted.SessionSend);
        Assert.Null(accepted.StoppedTurnId);
        var original = await WaitForTerminalAsync(client, running);
        var requests = ReadRequests(home);
        var steer = requests.Single(frame => IsMethod(frame, "turn/steer")).GetProperty("params");
        Assert.Equal("Change direction", steer.GetProperty("input")[0].GetProperty("text").GetString());
        Assert.DoesNotContain(requests, frame => IsMethod(frame, "turn/interrupt"));
        if (rejected)
        {
            Assert.NotEqual(running, accepted.TurnId);
            Assert.Equal("completed", (await WaitForTerminalAsync(client, accepted.TurnId)).Status);
            Assert.DoesNotContain(original.Events, item => item.Type == "steering.message");
            Assert.Equal(2, ReadRequests(home).Count(frame => IsMethod(frame, "turn/start")));
        }
        else
        {
            Assert.Equal(running, accepted.TurnId);
            Assert.Equal("Change direction", original.Events.Single(item => item.Type == "steering.message").Text);
            var reply = await ReadReplyAsync(client, original.Events[^1].ReplyTurnId!);
            Assert.Equal("Change direction", reply.GetProperty("steeringMessages")[0].GetProperty("text").GetString());
            Assert.Single(requests, frame => IsMethod(frame, "turn/start"));
        }
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, "No active turn", true)]
    [InlineData(false, "turn has ended", true)]
    [InlineData(false, "turn is not running", true)]
    [InlineData(false, "invalid input", false)]
    [InlineData(false, null, false)]
    public void Steer_rejection_only_starts_a_next_turn_when_target_ended(bool completed, string? detail, bool expected)
        => Assert.Equal(expected, CodexAppServerChatRuntime.SteerTargetEnded(completed, detail));

    [SkippableFact]
    public async Task A_provider_refusal_preserves_the_queue_order_and_allows_steering_retry()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake app-server uses Python over POSIX stdio.");
        var (codex, home, admission) = CreateFakeAppServer();
        using var factory = CreateFactory(codex, "codex-app-server", admission);
        using var client = CreateClient(factory);
        const string route = $"/api/runner/project:{Project}/orchestrator-chat/follow-ups";
        var running = await StartSessionTurnAsync(client, "Hold");
        await WaitForTextAsync(client, running);
        using var earlier = await client.PostAsJsonAsync(route, new SendOrchestratorChatRequest("Queued earlier", null));
        earlier.EnsureSuccessStatusCode();
        using var chosen = await client.PostAsJsonAsync(route, new SendOrchestratorChatRequest("Refuse this input", null));
        chosen.EnsureSuccessStatusCode();
        var item = (await chosen.Content.ReadFromJsonAsync<OrchestratorChatFollowUpQueued>())!.Item;

        var turns = factory.Services.GetRequiredService<OrchestratorChatTurnService>();
        var mismatch = await Assert.ThrowsAsync<OrchestratorContextEnvelopeException>(() =>
            turns.SendFollowUpNowAsync(Project, _watchPath, "different-sender", ProjectContext(), item.Id,
                TimeSpan.FromSeconds(5), new ChatSessionSender("different-sender", null)));
        Assert.Equal("sender-mismatch", mismatch.Code);
        Assert.DoesNotContain(ReadRequests(home), frame => IsMethod(frame, "turn/steer"));

        using var refused = await client.PostAsync($"{route}/{item.Id}/send-now", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var queue = (await client.GetFromJsonAsync<OrchestratorChatFollowUpList>(route))!;
        Assert.Equal(running, queue.RunningTurnId);
        Assert.Equal(new[] { "Queued earlier", "Refuse this input" }, queue.Items.Select(message => message.Request.Text));
        using var edited = await client.PutAsJsonAsync($"{route}/{item.Id}", new EditOrchestratorChatFollowUpRequest("Change direction"));
        edited.EnsureSuccessStatusCode();
        using var sent = await client.PostAsync($"{route}/{item.Id}/send-now", null);
        sent.EnsureSuccessStatusCode();
        var accepted = (await sent.Content.ReadFromJsonAsync<OrchestratorChatSendNowAccepted>())!;
        Assert.Equal(running, accepted.TurnId);
        var terminal = await WaitForTerminalAsync(client, running);
        Assert.Equal("Change direction", terminal.Events.Single(message => message.Type == "steering.message").Text);
        var requests = ReadRequests(home);
        Assert.Equal(2, requests.Count(frame => IsMethod(frame, "turn/steer")));
        Assert.DoesNotContain(requests, frame => IsMethod(frame, "turn/interrupt"));
    }

    [SkippableFact]
    public async Task Members_in_one_context_use_distinct_threads_in_the_same_app_server()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake app-server uses Python over POSIX stdio.");
        var (codex, home, admission) = CreateFakeAppServer();
        var (developer, reviewer) = SeedChatMembers();
        using var factory = CreateFactory(codex, "codex-app-server", admission);
        using var client = CreateClient(factory);

        foreach (var member in new[] { developer, reviewer, developer })
        {
            var turnId = await StartSessionTurnAsync(client, $"Question for {member.Handle}.");
            var completed = await WaitForTerminalAsync(client, turnId);
            Assert.Equal("completed", completed.Status);
            var reply = await ReadReplyAsync(client, completed.Events[^1].ReplyTurnId!);
            Assert.Equal(member.InstanceId, reply.GetProperty("memberInstanceId").GetString());
        }

        var requests = ReadRequests(home);
        Assert.Single(requests, frame => IsMethod(frame, "initialize"));
        var starts = requests.Where(frame => IsMethod(frame, "thread/start")).ToArray();
        Assert.Equal(2, starts.Length);
        Assert.Contains(developer.Descriptor.Charter, starts[0].GetProperty("params").GetProperty("developerInstructions").GetString());
        Assert.Contains(reviewer.Descriptor.Charter, starts[1].GetProperty("params").GetProperty("developerInstructions").GetString());
        var ids = requests.Where(frame => IsMethod(frame, "turn/start")).Select(frame =>
            frame.GetProperty("params").GetProperty("threadId").GetString()).ToArray();
        Assert.Equal(ids[0], ids[2]);
        Assert.NotEqual(ids[0], ids[1]);
    }

    private (TeamMemberActivationV1 Developer, TeamMemberActivationV1 Reviewer) SeedChatMembers()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();
        var workspace = new WorkspaceRegistry(config, NullLogger<WorkspaceRegistry>.Instance).EnsureDefaultWorkspace();
        var project = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance)
            .EnsureProjectForStorage(_watchPath, Project, workspace.Id);
        var catalogue = new TeamMemberCatalogue();
        var developer = Member("developer", "prs_000000000001", "@dev-project-a");
        var reviewer = Member("quality-lead", "prs_000000000002", "@review-project-a");
        var directory = Path.Combine(_root, ".metadata", "team-members");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, workspace.Id + ".json"),
            JsonSerializer.Serialize(new TeamMemberWorkspaceStateV1(1, workspace.Id, [developer, reviewer], []),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return (developer, reviewer);

        TeamMemberActivationV1 Member(string role, string id, string handle)
        {
            var descriptor = catalogue.Find(role)!.Descriptor;
            return new(id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1, descriptor.Revision,
                TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null), descriptor.Attributes,
                descriptor.Budget, new([project.Id], descriptor.Scope.Areas), descriptor.Operations,
                CapturedAt, "fixture-owner", CapturedAt, null, null, [])
            {
                InstanceId = id,
                RoleId = role,
                Name = descriptor.Title,
                Handle = handle,
                Place = new(TeamMemberPlaces.Project, project.Id),
            };
        }
    }

    [SkippableFact]
    public async Task App_server_closes_lru_and_idle_threads_then_resumes_them()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake app-server uses Python over POSIX stdio.");
        var (codex, home, admission) = CreateFakeAppServer();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var factory = CreateFactory(codex, "codex-app-server", admission, clock);
        using var client = CreateClient(factory);
        var first = await StartSessionTurnAsync(client, "One");
        Assert.Equal("completed", (await WaitForTerminalAsync(client, first)).Status);
        var second = await StartSessionTurnAsync(client, "Two", scope: $"task:{Project}/CARD-1");
        Assert.Equal("completed", (await WaitForTerminalAsync(client, second, $"task:{Project}/CARD-1")).Status);
        var reopened = await StartSessionTurnAsync(client, "One again");
        Assert.Equal("completed", (await WaitForTerminalAsync(client, reopened)).Status);

        var frames = ReadRequests(home);
        Assert.Equal(2, frames.Count(frame => IsMethod(frame, "thread/start")));
        Assert.Equal(2, frames.Count(frame => IsMethod(frame, "thread/unsubscribe")));
        Assert.Single(frames, frame => IsMethod(frame, "thread/resume"));
        clock.Advance(TimeSpan.FromMinutes(15));
        await WaitForAsync(() => ReadRequests(home).Count(frame => IsMethod(frame, "thread/unsubscribe")) == 3);
        var afterIdle = await StartSessionTurnAsync(client, "One after idle");
        Assert.Equal("completed", (await WaitForTerminalAsync(client, afterIdle)).Status);
        Assert.Equal(2, ReadRequests(home).Count(frame => IsMethod(frame, "thread/resume")));
    }

    [SkippableFact]
    public async Task An_unresponsive_interrupt_retires_the_app_server_and_the_next_turn_resumes()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake app-server uses Python over POSIX stdio.");
        var (codex, home, admission) = CreateFakeAppServer();
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "ignore-stop"), "");
        using var factory = CreateFactory(codex, "codex-app-server", admission);
        using var client = CreateClient(factory);
        var turnId = await StartSessionTurnAsync(client, "Hold");
        await WaitForTextAsync(client, turnId);
        using var stop = await client.PostAsync($"/api/runner/project:{Project}/orchestrator-chat/turns/{turnId}/stop", null);
        stop.EnsureSuccessStatusCode();
        Assert.Equal("stopped", (await WaitForTerminalAsync(client, turnId)).Status);
        var next = await StartSessionTurnAsync(client, "After timeout");
        Assert.Equal("completed", (await WaitForTerminalAsync(client, next)).Status);
        var requests = ReadRequests(home);
        Assert.Equal(2, requests.Count(frame => IsMethod(frame, "initialize")));
        Assert.Single(requests, frame => IsMethod(frame, "thread/resume"));
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Scripted_app_server_latency_evidence()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake app-server uses Python over POSIX stdio.");
        var (codex, _, admission) = CreateFakeAppServer();
        using var factory = CreateFactory(codex, "codex-app-server", admission);
        using var client = CreateClient(factory);
        using var warmup = await client.GetAsync($"/api/runner/project:{Project}/orchestrator-chat");
        warmup.EnsureSuccessStatusCode();

        var clock = Stopwatch.StartNew();
        var first = await StartSessionTurnAsync(client, "Warm the thread");
        var done = await WaitForTerminalAsync(client, first);
        Assert.Equal("completed", done.Status);
        var coldFinal = clock.Elapsed.TotalMilliseconds;

        clock.Restart();
        var warm = await StartSessionTurnAsync(client, "Measure the warm thread");
        await WaitForTextAsync(client, warm);
        var warmFirstText = clock.Elapsed.TotalMilliseconds;
        Assert.Equal("completed", (await WaitForTerminalAsync(client, warm)).Status);
        var warmFinal = clock.Elapsed.TotalMilliseconds;

        var held = await StartSessionTurnAsync(client, "Hold");
        await WaitForTextAsync(client, held);
        clock.Restart();
        using var stop = await client.PostAsync($"/api/runner/project:{Project}/orchestrator-chat/turns/{held}/stop", null);
        stop.EnsureSuccessStatusCode();
        var stopped = await WaitForTerminalAsync(client, held);
        var stored = await ReadReplyAsync(client, stopped.Events[^1].ReplyTurnId!);
        var stopPersisted = clock.Elapsed.TotalMilliseconds;
        Assert.Equal("stopped", stored.GetProperty("metadata").GetProperty("status").GetString());
        Assert.StartsWith("Partial answer.", stored.GetProperty("text").GetString());
        _output.WriteLine(JsonSerializer.Serialize(new
        {
            runtime = "scripted fake Codex app-server through the Studio HTTP turn service",
            coldFinalMilliseconds = coldFinal,
            warmFirstTextMilliseconds = warmFirstText,
            warmFinalMilliseconds = warmFinal,
            stopPersistedMilliseconds = stopPersisted,
        }));
        Assert.True(stopPersisted < 1000, $"Partial reply persisted after {stopPersisted:F0} ms.");
    }

    private (string Codex, string Home, SessionAdmission Admission) CreateFakeAppServer()
    {
        var path = Path.Combine(_root, "fake-app-server.py");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "codex", "fake-chat-app-server.py"), path);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var home = Path.Combine(_root, "codex");
        return (path, home, new SessionAdmission(new ChatSessionSignIn("test-sender", home)));
    }

    private sealed class SessionAdmission(ChatSessionSignIn signIn) : IChatSessionAdmission
    {
        public System.Collections.Concurrent.ConcurrentQueue<ChatSessionAdmission> Requests { get; } = new();

        public ChatSessionSignIn? Resolve(ChatSessionAdmission request)
        {
            Requests.Enqueue(request);
            return request is { CliType: "codex", Runtime: "codex-app-server", StudioProfile: "local", ClientId: "local-default" }
                ? signIn : null;
        }
    }

    private static JsonElement[] ReadRequests(string home)
        => File.ReadAllLines(Path.Combine(home, "requests.jsonl"))
            .Where(line => line.EndsWith('}'))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    private static bool IsMethod(JsonElement frame, string method)
        => frame.TryGetProperty("method", out var value) && value.GetString() == method;

    private static async Task<string> StartSessionTurnAsync(HttpClient client, string text,
        OrchestratorChatAttachment? attachment = null, string scope = $"project:{Project}",
        ChatNavigationContext? navigation = null)
    {
        using var response = await client.PostAsJsonAsync($"/api/runner/{scope}/orchestrator-chat/turns",
            new SendOrchestratorChatRequest(text, attachment is null ? null : [attachment], navigation));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OrchestratorChatTurnAccepted>())!.TurnId;
    }

    private static async Task<OrchestratorChatTurnEventPage> WaitForTerminalAsync(HttpClient client, string turnId,
        string scope = $"project:{Project}")
    {
        OrchestratorChatTurnEventPage? page = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        do
        {
            page = await client.GetFromJsonAsync<OrchestratorChatTurnEventPage>(
                $"/api/runner/{scope}/orchestrator-chat/turns/{turnId}/events", timeout.Token);
            if (page!.Status == "running") await Task.Delay(20, timeout.Token);
        } while (page.Status == "running");
        return page;
    }

    private static async Task WaitForTextAsync(HttpClient client, string turnId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var page = await client.GetFromJsonAsync<OrchestratorChatTurnEventPage>(
                $"/api/runner/project:{Project}/orchestrator-chat/turns/{turnId}/events", timeout.Token);
            if (page!.Events.Count(item => item.Type == "text.delta") >= 2) return;
            Assert.Equal("running", page.Status);
            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<JsonElement> ReadReplyAsync(HttpClient client, string replyId)
    {
        var transcript = await client.GetFromJsonAsync<JsonElement>($"/api/runner/project:{Project}/orchestrator-chat");
        return transcript.GetProperty("turns").EnumerateArray().Single(item => item.GetProperty("id").GetString() == replyId);
    }

    private WebApplicationFactory<Program> CreateFactory(string codexPath, string? sessionRuntime = null,
        SessionAdmission? admission = null, TimeProvider? clock = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["CodexCli:Path"] = codexPath,
                ["Orchestrator:ChatSessionRuntime"] = sessionRuntime,
                ["Orchestrator:ChatMaxOpenSessions"] = clock is null ? "8" : "1",
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<CodexAppServerChatRuntime>();
                services.AddSingleton(provider => new CodexAppServerChatRuntime(
                    provider.GetRequiredService<IConfiguration>(),
                    NullLogger<CodexAppServerChatRuntime>.Instance,
                    new AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter(),
                    admission, Path.Combine(_root, "app-server-state"), clock ?? new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
                    TimeSpan.FromMinutes(15)));
                // Dispatch the admitted Codex route straight to the fake CLI;
                // the host's one-shot quota routing is not under test here.
                services.RemoveAll<OrchestratorRunner>();
                services.AddSingleton(provider =>
                {
                    var configuration = provider.GetRequiredService<IConfiguration>();
                    var parsers = new CliUsageParserRegistry([new CodexUsageParser()]);
                    var models = new CliModelRegistry();
                    return new OrchestratorRunner(provider.GetRequiredService<ILogger<OrchestratorRunner>>(), parsers,
                        models, new CliOneShotRegistry([new CodexOneShot(configuration,
                            NullLogger<CodexOneShot>.Instance, parsers, models)]));
                });
            });
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static OrchestratorContextKey ProjectContext()
    {
        Assert.True(OrchestratorContextKey.TryParse("project:" + Project, out var key));
        return key!;
    }

    private string WriteFakeCodex(string body)
    {
        var path = Path.Combine(_root, "fake-codex-" + Guid.NewGuid().ToString("N")[..8] + ".sh");
        File.WriteAllText(path, "#!/usr/bin/env bash\n" + body.Replace("\r\n", "\n") + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private (OrchestratorChatTurnService Service, OrchestratorChat Chat) CreateService(
        string codexPath, CapturingClientProxy hub)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["CodexCli:Path"] = codexPath,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            })
            .AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();
        var sessionStore = new GlobalOrchestratorSessionStore(config, NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new AgentStudio.Review.SummaryGenerationService(
                NullLogger<AgentStudio.Review.SummaryGenerationService>.Instance, config));
        var parsers = new CliUsageParserRegistry([new CodexUsageParser()]);
        var models = new CliModelRegistry();
        var runner = new OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance, parsers, models,
            new CliOneShotRegistry([new CodexOneShot(config, NullLogger<CodexOneShot>.Instance, parsers, models)]));
        var bootstrap = new GlobalOrchestratorBootstrap(NullLogger<GlobalOrchestratorBootstrap>.Instance,
            sessionStore, runner, scanner, config);
        var chat = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance);
        var chatService = new OrchestratorChatService(TokenTestServices.Pricing(), chat, runner, sessionStore,
            bootstrap, scanner, config, NullLogger<OrchestratorChatService>.Instance);
        var broadcaster = new OrchestratorContextHubBroadcaster(new FakeHubContext(hub),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            NullLogger<OrchestratorContextHubBroadcaster>.Instance);
        return (new OrchestratorChatTurnService(chatService, NullLogger<OrchestratorChatTurnService>.Instance,
            broadcaster), chat);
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

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal sealed class CapturingClientProxy : IClientProxy
    {
        private readonly object _gate = new();
        private readonly List<(string Method, object?[] Args)> _sends = [];

        public IReadOnlyList<(string Method, object?[] Args)> Sends
        {
            get { lock (_gate) return _sends.ToArray(); }
        }

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            lock (_gate) _sends.Add((method, args));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHubClients(IClientProxy proxy) : IHubClients
    {
        public IClientProxy All => proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy Client(string connectionId) => proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => proxy;
        public IClientProxy Group(string groupName) => proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy User(string userId) => proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => proxy;
    }

    private sealed class FakeGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    internal sealed class FakeHubContext(IClientProxy proxy) : IHubContext<TaskHub>
    {
        public IHubClients Clients { get; } = new FakeHubClients(proxy);
        public IGroupManager Groups { get; } = new FakeGroupManager();
    }
}
