extern alias Runner;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Orchestrator;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using RunnerApi = Runner::AgentRunner;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5167: chat turns run in an open CLI session per conversation. The tests
/// drive the real HTTP turn service, the session runtime and CodingAgentRunner
/// 0.9.0 against scripted fake CLIs that speak Claude Code stream-json, the Codex
/// app-server protocol and agy ACP as real processes
/// (<c>Fixtures/cli/sessions/fake-session-cli.py</c>). Every process start is
/// logged, so "no new process" is counted, not inferred.
/// </summary>
public sealed class ChatSessionRuntimeTests : IDisposable
{
    private const string Project = "project-a";
    private const string TurnsRoute = $"/api/runner/project:{Project}/orchestrator-chat/turns";
    private const string FollowUpsRoute = $"/api/runner/project:{Project}/orchestrator-chat/follow-ups";
    private const string PreambleMarker = "SCOPED ORCHESTRATOR CHAT PREAMBLE";
    private static readonly DateTime CapturedAt = new(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);

    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _bin;
    private readonly SignInAdmission _admission;

    public ChatSessionRuntimeTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "atp-chat-sessions-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "projects", Project);
        _bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(_watchPath);
        Directory.CreateDirectory(_bin);
        foreach (var cli in new[] { "claude", "codex", "agy" })
        {
            var path = Path.Combine(_bin, cli);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "sessions", "fake-session-cli.py"), path);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        // Each Codex session links its credential from the sender's approved sign-in home.
        var codexHome = Path.Combine(_root, "codex-sign-in");
        Directory.CreateDirectory(codexHome);
        File.WriteAllText(Path.Combine(codexHome, "auth.json"),
            JsonSerializer.Serialize(new { tokens = new { access_token = "fake-" + Guid.NewGuid().ToString("N") } }));
        _admission = new SignInAdmission(new ChatSessionSignIn("test-sender", codexHome));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) { SilentCatch.Note(exception, "test cleanup"); }
    }

    public sealed record CliCase(string Cli, string Model, string? ThinkingLevel)
    {
        public override string ToString() => Cli;
    }

    private static readonly CliCase Claude = new("claude", ModelIds.ClaudeSonnet55, "low");
    private static readonly CliCase Codex = new("codex", ModelIds.Gpt62Sol, "low");
    private static readonly CliCase Agy = new("agy", "gemini-4-hydrogen-low", null);

    public static TheoryData<CliCase> Clis => new() { Claude, Codex, Agy };

    [SkippableTheory]
    [MemberData(nameof(Clis))]
    public async Task Second_turn_reuses_the_session_and_sends_only_the_new_message(CliCase cli)
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        RegisterProject(factory);

        var first = await StartTurnAsync(client, cli, "First question");
        Assert.Equal("Answer: First question", await ReplyTextAsync(client, await WaitForTerminalAsync(client, first)));

        var clock = Stopwatch.StartNew();
        var second = await StartTurnAsync(client, cli, "Second question");
        var firstText = await WaitForTextAsync(client, second);
        var secondFirstText = clock.Elapsed.TotalMilliseconds;
        var done = await WaitForTerminalAsync(client, second);
        var secondFinal = clock.Elapsed.TotalMilliseconds;
        Assert.Equal("Answer: Second question", await ReplyTextAsync(client, done));
        Assert.Contains(done.Events, item => item.Type == OrchestratorChatTurnEventTypes.TurnSession);

        Assert.Single(Launches(cli.Cli));
        var prompts = Prompts(cli.Cli);
        Assert.Equal(2, prompts.Count);
        Assert.Contains(PreambleMarker, prompts[0]);
        // Only the CLIs that can write a scratch folder show the Artifact switch and are told about it.
        Assert.Equal(cli.Cli == "agy" ? 0 : 1, prompts[0].Split(ChatArtifactRules.SwitchHint).Length - 1);
        Assert.DoesNotContain("=== ARTIFACTS ===", prompts[0]);
        Assert.False(Directory.Exists(Path.Combine(OrchestratorChatService.LocalArtifactScratchRoot, first)));
        Assert.DoesNotContain(PreambleMarker, prompts[1]);
        Assert.EndsWith("Second question", prompts[1].TrimEnd());

        var evidence = JsonSerializer.Serialize(new
        {
            cli = cli.Cli,
            runtime = "fake CLI through CodingAgentRunner 0.9.0 sessions and the Studio HTTP turn service",
            secondTurnFirstTextMilliseconds = Math.Round(secondFirstText, 1),
            secondTurnFinalMilliseconds = Math.Round(secondFinal, 1),
            firstTextEvent = firstText.Text,
        });
        _output.WriteLine(evidence);
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { Length: > 0 } results)
            await File.WriteAllTextAsync(Path.Combine(results, $"session-second-turn-{cli.Cli}.json"), evidence + "\n");
    }

    [SkippableTheory]
    [MemberData(nameof(Clis))]
    public async Task Enter_steers_the_message_into_the_running_turn(CliCase cli)
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var turn = await StartTurnAsync(client, cli, "HOLD");
        await WaitForTextAsync(client, turn);
        await WaitForAsync(async () => (await ListFollowUpsAsync(client)).Steer);

        using var steer = await client.PostAsJsonAsync(FollowUpsRoute + "/steer",
            new SendOrchestratorChatRequest("Also cover the tests", null, CliType: cli.Cli, Model: cli.Model,
                ThinkingLevel: cli.ThinkingLevel));
        steer.EnsureSuccessStatusCode();
        var accepted = (await steer.Content.ReadFromJsonAsync<OrchestratorChatFollowUpQueued>())!;
        Assert.Null(accepted.StartedTurnId);
        Assert.Contains(accepted.Item.Delivery, new[] { "in-turn", "delivered" });

        var done = await WaitForTerminalAsync(client, turn);
        Assert.Equal("completed", done.Status);
        Assert.EndsWith("Steered: Also cover the tests", await ReplyTextAsync(client, done));
        Assert.Contains(done.Events, item => item.Type == "follow-up.updated" && item.Status == "delivered");
        Assert.Empty((await ListFollowUpsAsync(client)).Items);
        var transcript = await TranscriptTextsAsync(client);
        Assert.Equal(new[] { "HOLD", "Also cover the tests" }, transcript.Where(item => item.Role == "user").Select(item => item.Text));
        Assert.Single(Launches(cli.Cli));
    }

    [SkippableTheory]
    [MemberData(nameof(Clis))]
    public async Task Tab_queues_the_message_and_it_starts_after_the_turn_in_the_same_session(CliCase cli)
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var turn = await StartTurnAsync(client, cli, "PAUSE");
        await WaitForTextAsync(client, turn);

        using var queue = await client.PostAsJsonAsync(FollowUpsRoute,
            new SendOrchestratorChatRequest("Queued question", null, CliType: cli.Cli, Model: cli.Model,
                ThinkingLevel: cli.ThinkingLevel));
        queue.EnsureSuccessStatusCode();
        var queued = (await queue.Content.ReadFromJsonAsync<OrchestratorChatFollowUpQueued>())!;
        Assert.Null(queued.StartedTurnId);
        Assert.Null(queued.Item.Delivery);

        Assert.Equal("Done waiting.", (await ReplyTextAsync(client, await WaitForTerminalAsync(client, turn))).Trim()
            .Split("\n\n")[^1]);
        await WaitForAsync(async () => (await TranscriptTextsAsync(client)).Count == 4);
        var transcript = await TranscriptTextsAsync(client);
        Assert.Equal(new[] { "PAUSE", null, "Queued question", "Answer: Queued question" },
            transcript.Select(item => item.Role == "user" ? item.Text : item.Text.StartsWith("Answer") ? item.Text : null));
        Assert.Single(Launches(cli.Cli));
        Assert.Equal(2, Prompts(cli.Cli).Count);
    }

    [SkippableFact]
    public async Task Send_now_hands_a_queued_message_to_a_steering_turn_without_stopping_it()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var turn = await StartTurnAsync(client, Claude, "HOLD");
        await WaitForTextAsync(client, turn);
        await WaitForAsync(async () => (await ListFollowUpsAsync(client)).Steer);
        using var queue = await client.PostAsJsonAsync(FollowUpsRoute,
            new SendOrchestratorChatRequest("Send this now", null, CliType: Claude.Cli, Model: Claude.Model,
                ThinkingLevel: Claude.ThinkingLevel));
        var queued = (await queue.Content.ReadFromJsonAsync<OrchestratorChatFollowUpQueued>())!;

        using var sendNow = await client.PostAsync($"{FollowUpsRoute}/{queued.Item.Id}/send-now", null);
        Assert.Equal(HttpStatusCode.Accepted, sendNow.StatusCode);
        var accepted = (await sendNow.Content.ReadFromJsonAsync<OrchestratorChatSendNowAccepted>())!;
        Assert.Equal((turn, (string?)null), (accepted.TurnId, accepted.StoppedTurnId));

        var done = await WaitForTerminalAsync(client, turn);
        Assert.Equal("completed", done.Status);
        Assert.EndsWith("Steered: Send this now", await ReplyTextAsync(client, done));
        Assert.Empty((await ListFollowUpsAsync(client)).Items);
        Assert.Single(Launches(Claude.Cli));
    }

    [SkippableTheory]
    [MemberData(nameof(Clis))]
    public async Task Stop_interrupts_the_turn_within_one_second_and_keeps_the_session(CliCase cli)
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var turn = await StartTurnAsync(client, cli, "HOLD");
        // Every fake reports its tool after the whole "Working on it." text, which Claude streams in two deltas.
        await WaitForEventAsync(client, turn, "step.started");

        var clock = Stopwatch.StartNew();
        using var stop = await client.PostAsync($"{TurnsRoute}/{turn}/stop", null);
        stop.EnsureSuccessStatusCode();
        // The interrupt must settle the turn within one second.
        var stopped = await WaitForTerminalAsync(client, turn, within: TimeSpan.FromSeconds(1));
        Assert.Equal("stopped", stopped.Status);
        var reply = await ReadReplyAsync(client, stopped.Events[^1].ReplyTurnId!);
        Assert.Equal("stopped", reply.GetProperty("metadata").GetProperty("status").GetString());
        Assert.StartsWith("Working on it.", reply.GetProperty("text").GetString());
        _output.WriteLine($"{cli.Cli} stop to stored reply: {clock.ElapsedMilliseconds} ms");

        var next = await StartTurnAsync(client, cli, "After stop");
        Assert.Equal("Answer: After stop", await ReplyTextAsync(client, await WaitForTerminalAsync(client, next)));
        Assert.Single(Launches(cli.Cli));
    }

    [SkippableTheory]
    [MemberData(nameof(Clis))]
    public async Task An_idle_session_closes_after_fifteen_minutes_and_the_next_turn_opens_a_new_one(CliCase cli)
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        var clock = new FakeTimeProvider();
        using var factory = CreateFactory(clock: clock);
        using var client = CreateClient(factory);
        var first = await StartTurnAsync(client, cli, "Before idle");
        Assert.Equal("completed", (await WaitForTerminalAsync(client, first)).Status);
        Assert.Equal(1, await OpenSessionsAsync(client));
        var pid = Launches(cli.Cli).Single().Pid;

        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(1, await OpenSessionsAsync(client));
        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitForAsync(async () => await OpenSessionsAsync(client) == 0);
        await WaitForAsync(() => Task.FromResult(!IsAlive(pid)));

        var second = await StartTurnAsync(client, cli, "After idle");
        Assert.Equal("Answer: After idle", await ReplyTextAsync(client, await WaitForTerminalAsync(client, second)));
        Assert.Equal(2, Launches(cli.Cli).Count);
        Assert.Contains(PreambleMarker, Prompts(cli.Cli)[^1]);
    }

    [SkippableFact]
    public async Task Codex_without_app_server_falls_back_to_one_shot_and_logs_the_reason()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        File.WriteAllText(Path.Combine(_bin, "codex-version"), "codex-cli 0.98.0");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var codex = Codex;
        var turn = await StartTurnAsync(client, codex, "Old Codex");
        Assert.Equal("One-shot answer.", await ReplyTextAsync(client, await WaitForTerminalAsync(client, turn)));
        Assert.Empty(Launches("codex"));
        Assert.Single(Launches("codex-exec"));
    }

    [SkippableFact]
    public async Task With_the_session_runtime_off_every_turn_runs_one_shot()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory(runtime: ChatSessionPolicy.Off);
        using var client = CreateClient(factory);
        var codex = Codex;
        var turn = await StartTurnAsync(client, codex, "Session off");
        Assert.Equal("One-shot answer.", await ReplyTextAsync(client, await WaitForTerminalAsync(client, turn)));
        Assert.Empty(Launches("codex"));
        Assert.Empty(_admission.Requests);
    }

    [SkippableFact]
    public async Task A_full_host_runs_the_turn_one_shot_while_every_session_is_busy()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory(maxOpen: 1);
        using var client = CreateClient(factory);
        var codex = Codex;
        var held = await StartTurnAsync(client, codex, "HOLD");
        await WaitForTextAsync(client, held);

        var other = await StartTurnAsync(client, codex, "Other conversation", $"task:{Project}/CARD-1");
        var page = await WaitForTerminalAsync(client, other, $"task:{Project}/CARD-1");
        Assert.Equal("One-shot answer.", await ReadReplyTextAsync(client, page, $"task:{Project}/CARD-1"));
        Assert.Single(Launches("codex"));
        Assert.Single(Launches("codex-exec"));

        using var stop = await client.PostAsync($"{TurnsRoute}/{held}/stop", null);
        stop.EnsureSuccessStatusCode();
        Assert.Equal("stopped", (await WaitForTerminalAsync(client, held)).Status);
    }

    [SkippableFact]
    public async Task An_unresponsive_interrupt_retires_the_session_and_the_next_turn_opens_a_new_process()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        File.WriteAllText(Path.Combine(_bin, "ignore-stop"), "");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var codex = Codex;
        var held = await StartTurnAsync(client, codex, "HOLD");
        await WaitForTextAsync(client, held);
        using var stop = await client.PostAsync($"{TurnsRoute}/{held}/stop", null);
        stop.EnsureSuccessStatusCode();
        Assert.Equal("stopped", (await WaitForTerminalAsync(client, held)).Status);
        var pid = Launches("codex").Single().Pid;
        await WaitForAsync(() => Task.FromResult(!IsAlive(pid)));

        File.Delete(Path.Combine(_bin, "ignore-stop"));
        var next = await StartTurnAsync(client, codex, "After retire");
        Assert.Equal("Answer: After retire", await ReplyTextAsync(client, await WaitForTerminalAsync(client, next)));
        Assert.Equal(2, Launches("codex").Count);
    }

    [SkippableFact]
    public async Task An_artifact_turn_keeps_the_session_and_the_next_turn_tells_it_once_what_was_stored()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        RegisterProject(factory);
        async Task<JsonElement> TurnAsync(string text, bool artifact = false)
        {
            var done = await WaitForTerminalAsync(client, await StartTurnAsync(client, Codex, text, artifact: artifact));
            Assert.True(done.Status == "completed", JsonSerializer.Serialize(done));
            return await ReadReplyAsync(client, done.Events[^1].ReplyTurnId!);
        }
        static string? Session(JsonElement reply) => reply.GetProperty("metadata").GetProperty("providerThreadId").GetString();

        var first = await TurnAsync("First question");
        var artifact = await TurnAsync("Build a pomodoro timer", artifact: true);
        var third = await TurnAsync("Third question");
        await TurnAsync("Fourth question");

        Assert.Contains("Wrote pomodoro/v1.", artifact.GetProperty("text").GetString());
        var oneShot = JsonSerializer.Deserialize<string>(Assert.Single(File.ReadAllLines(Path.Combine(_bin, "codex-exec-input.log"))))!;
        Assert.Contains("=== ARTIFACTS ===", oneShot);
        Assert.DoesNotContain(ChatArtifactRules.SwitchHint, oneShot);
        Assert.NotNull(Session(first));
        Assert.Equal(Session(first), Session(third));
        Assert.NotEqual(Session(first), Session(artifact));
        Assert.Single(Launches("codex"));
        Assert.Single(Launches("codex-exec"));

        var prompts = Prompts("codex");
        Assert.Equal(3, prompts.Count);
        Assert.Contains("\"Build a pomodoro timer\". Stored: pomodoro version 1 (prototype).", prompts[1]);
        Assert.EndsWith("=== USER MESSAGE ===\nThird question", prompts[1]);
        Assert.DoesNotContain("pomodoro version 1", prompts[2]);
    }

    [SkippableFact]
    public async Task An_artifact_request_during_a_session_turn_waits_and_send_now_runs_it_in_its_own_process()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        RegisterProject(factory);
        var held = await StartTurnAsync(client, Codex, "HOLD");
        await WaitForTextAsync(client, held);
        await WaitForAsync(async () => (await ListFollowUpsAsync(client)).Steer);

        using var steer = await client.PostAsJsonAsync(FollowUpsRoute + "/steer",
            new SendOrchestratorChatRequest("Build a pomodoro timer", null, CliType: Codex.Cli, Model: Codex.Model,
                ThinkingLevel: Codex.ThinkingLevel, Artifact: true));
        steer.EnsureSuccessStatusCode();
        var queued = (await steer.Content.ReadFromJsonAsync<OrchestratorChatFollowUpQueued>())!;
        Assert.Null(queued.Item.Delivery);
        Assert.True(Assert.Single((await ListFollowUpsAsync(client)).Items).Request.Artifact);

        using var sendNow = await client.PostAsync($"{FollowUpsRoute}/{queued.Item.Id}/send-now", null);
        var accepted = (await sendNow.Content.ReadFromJsonAsync<OrchestratorChatSendNowAccepted>())!;
        Assert.Equal((held, false), (accepted.StoppedTurnId, accepted.SessionSend));
        Assert.Contains("Wrote pomodoro/v1.", await ReplyTextAsync(client, await WaitForTerminalAsync(client, accepted.TurnId)));

        var next = await StartTurnAsync(client, Codex, "After the artifact");
        Assert.Equal("Answer: After the artifact", await ReplyTextAsync(client, await WaitForTerminalAsync(client, next)));
        Assert.Single(Launches("codex"));
        Assert.Contains("pomodoro version 1", Prompts("codex")[^1]);
    }

    [Fact]
    public void Artifact_notes_name_the_turns_of_one_session_only()
    {
        var receipt = new OrchestratorContextReceipt("project", $"project:{Project}", null, [], CapturedAt, UserTurnId: "ask");
        var ask = new OrchestratorChatTurn { Id = "ask", Text = "Build\n" + new string('x', 400) };
        var studio = new OrchestratorChatTurn { Id = "r1", Role = "orchestrator", ArtifactTurn = true, ContextReceipt = receipt };
        var member = studio with
        {
            Id = "r2", MemberInstanceId = "prs_1",
            Artifacts = [new("report", 3, "report"), new("big", Rejection: "big was not saved.")],
        };
        var normal = studio with { Id = "r3", ArtifactTurn = false };
        OrchestratorChatTurn[] history = [ask, studio, member, normal];

        var note = Assert.Single(ChatArtifactNotes.For(history, null)!);
        Assert.Equal(("r1", "- The person wrote: \"Build " + new string('x', 294) + "...\". No artifact was stored."), (note.TurnId, note.Text));
        Assert.EndsWith("Stored: report version 3 (report).", Assert.Single(ChatArtifactNotes.For(history, "prs_1")!).Text);
        Assert.Null(ChatArtifactNotes.For(history, "prs_2"));
    }

    [SkippableFact]
    public async Task Members_in_one_context_keep_separate_sessions()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        var (developer, reviewer) = SeedChatMembers();
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var codex = Codex;
        foreach (var member in new[] { developer, reviewer, developer })
        {
            var turn = await StartTurnAsync(client, codex, $"{member.Handle} Question for the member");
            var done = await WaitForTerminalAsync(client, turn);
            Assert.Equal("completed", done.Status);
            var reply = await ReadReplyAsync(client, done.Events[^1].ReplyTurnId!);
            Assert.Equal(member.InstanceId, reply.GetProperty("memberInstanceId").GetString());
        }

        var launches = Launches("codex");
        Assert.Equal(2, launches.Count);
        var prompts = Prompts("codex");
        Assert.Contains(developer.Descriptor.Charter, prompts[0]);
        Assert.Contains(reviewer.Descriptor.Charter, prompts[1]);
        Assert.DoesNotContain(PreambleMarker, prompts[2]);
    }

    [SkippableFact]
    public async Task Remote_turns_reuse_the_runner_session_and_take_steer_and_stop_through_the_renew()
    {
        Skip.If(OperatingSystem.IsWindows(), "The fake CLIs are Python over POSIX stdio.");
        var origin = Path.Combine(_root, "origin");
        Directory.CreateDirectory(origin);
        foreach (var args in new[]
                 {
                     new[] { "init", "-b", "main" },
                     new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-m", "seed" },
                 })
        {
            var result = await RunnerApi.ProcessRunner.RunAsync("git", args, origin);
            Assert.True(result.Success, result.StdErr);
        }
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var (projects, project) = RegisterProject(factory);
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
        broker.TryClaim(claimRequest);

        var options = new RunnerApi.RunnerOptions
        {
            ServerUrl = "http://localhost", RunnerId = "runner-01", RunnerName = "runner-01",
            Hostname = "fixture-host", BackendName = "test", WorkDir = Path.Combine(_root, "runner"),
            StateDir = Path.Combine(_root, "state"), BaseBranch = "main", RunTimeoutSeconds = 30,
            ClaudeCliBin = Path.Combine(_bin, "claude"), CodexCliBin = Path.Combine(_bin, "codex"),
        };
        await using var sessions = new RunnerApi.RunnerChatSessions(options, _output.WriteLine);
        using var runnerClient = new RunnerApi.TaskServerClient(CreateClient(factory), options.RunnerId,
            configuredClientId: "local-default");
        var claude = Claude;

        async Task<(string TurnId, Task<int> Run)> RemoteTurnAsync(string text)
        {
            var turnId = await StartTurnAsync(client, claude, text);
            RemoteChatWorkItem? work = null;
            await WaitForAsync(() => Task.FromResult((work = broker.TryClaim(claimRequest).Work) is not null));
            Assert.NotNull(work!.Session);
            Assert.False(work.Artifacts);
            Assert.Contains(ChatArtifactRules.SwitchHint, work.Prompt);
            Assert.DoesNotContain("=== ARTIFACTS ===", work.Prompt);
            work = work with { RepositoryUrl = origin };
            var run = new RunnerApi.RemoteProjectChatRunner(options, runnerClient, _output.WriteLine, sessions)
                .RunAsync(work, CancellationToken.None);
            return (turnId, run);
        }

        var (first, firstRun) = await RemoteTurnAsync("Remote first");
        Assert.Equal(0, await firstRun);
        Assert.Equal("Answer: Remote first", await ReplyTextAsync(client, await WaitForTerminalAsync(client, first)));
        var (second, secondRun) = await RemoteTurnAsync("Remote second");
        Assert.Equal(0, await secondRun);
        Assert.Equal("Answer: Remote second", await ReplyTextAsync(client, await WaitForTerminalAsync(client, second)));
        Assert.Single(Launches("claude"));
        Assert.DoesNotContain(PreambleMarker, Prompts("claude")[1]);

        var (steered, steeredRun) = await RemoteTurnAsync("HOLD");
        await WaitForTextAsync(client, steered);
        await WaitForAsync(async () => (await ListFollowUpsAsync(client)).Steer);
        using (var steer = await client.PostAsJsonAsync(FollowUpsRoute + "/steer",
                   new SendOrchestratorChatRequest("Remote steer", null, CliType: claude.Cli, Model: claude.Model,
                       ThinkingLevel: claude.ThinkingLevel)))
            steer.EnsureSuccessStatusCode();
        Assert.Equal(0, await steeredRun);
        Assert.EndsWith("Steered: Remote steer", await ReplyTextAsync(client, await WaitForTerminalAsync(client, steered)));
        Assert.Contains("Remote steer", (await TranscriptTextsAsync(client)).Where(item => item.Role == "user").Select(item => item.Text));
        Assert.Empty((await ListFollowUpsAsync(client)).Items);

        var (held, heldRun) = await RemoteTurnAsync("HOLD");
        await WaitForTextAsync(client, held);
        using (var stop = await client.PostAsync($"{TurnsRoute}/{held}/stop", null))
            stop.EnsureSuccessStatusCode();
        Assert.Equal("stopped", (await WaitForTerminalAsync(client, held)).Status);
        Assert.Equal(1, await heldRun.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(Launches("claude"));
    }

    [Fact]
    public void Policy_admits_owner_and_approved_turns_and_keeps_every_other_turn_one_shot()
    {
        var owner = new ChatSessionSender("local-default", "usr_owner", IsOwner: true);
        var workstation = new ChatSessionSender("local-default", null);
        var guest = new ChatSessionSender("browser", "usr_guest");
        var approved = new ChatSessionSignIn("binding", Path.GetFullPath(_root));
        ChatSessionDecision Decide(string? runtime = ChatSessionPolicy.SessionRuntime, bool local = true,
            bool streamed = true, ChatSessionSender? sender = null, string cli = "claude", ChatSessionSignIn? signIn = null)
            => ChatSessionPolicy.Decide(new ChatSessionFacts(runtime, local, streamed, sender, cli, signIn));

        Assert.True(Decide(sender: owner).UseSession);
        Assert.True(Decide(runtime: null, sender: workstation).UseSession);
        Assert.True(Decide(runtime: ChatSessionPolicy.LegacyCodexRuntime, sender: owner).UseSession);
        Assert.True(Decide(sender: owner, cli: "gemini").UseSession);
        Assert.Equal(approved, Decide(sender: guest, cli: "codex", signIn: approved).SignIn);
        Assert.False(Decide(sender: guest).UseSession);
        Assert.False(Decide(sender: guest, cli: "claude", signIn: approved).UseSession);
        Assert.False(Decide(sender: guest, cli: "codex", signIn: approved with { CodexHome = "relative" }).UseSession);
        Assert.False(Decide(runtime: ChatSessionPolicy.Off, sender: owner).UseSession);
        Assert.False(Decide(runtime: "unknown", sender: owner).UseSession);
        Assert.False(Decide(local: false, sender: owner).UseSession);
        Assert.False(Decide(streamed: false, sender: owner).UseSession);
        Assert.False(Decide(sender: null).UseSession);
        Assert.False(Decide(sender: owner, cli: "copilot").UseSession);
    }

    [Fact]
    public void Session_prompts_send_the_full_prompt_once_then_the_message_or_the_changed_context()
    {
        var hash = AgentStudio.TaskServer.Contracts.RunnerWire.ChatSessionPrompts.ContextHash("grounds", "member");
        Assert.NotEqual(hash, AgentStudio.TaskServer.Contracts.RunnerWire.ChatSessionPrompts.ContextHash("grounds", null));
        var refresh = AgentStudio.TaskServer.Contracts.RunnerWire.ChatSessionPrompts.Refresh("grounds", null, "question");
        Assert.Equal("=== CURRENT CONTEXT EVIDENCE (supersedes earlier evidence) ===\ngrounds\n=== USER MESSAGE ===\nquestion",
            refresh);
        Assert.Equal("full", AgentStudio.TaskServer.Contracts.RunnerWire.ChatSessionPrompts.Select(true, hash, hash, "full", refresh, "question"));
        Assert.Equal("question", AgentStudio.TaskServer.Contracts.RunnerWire.ChatSessionPrompts.Select(false, hash, hash, "full", refresh, "question"));
        Assert.Equal(refresh, AgentStudio.TaskServer.Contracts.RunnerWire.ChatSessionPrompts.Select(false, "old", hash, "full", refresh, "question"));
    }

    private WebApplicationFactory<Program> CreateFactory(string runtime = ChatSessionPolicy.SessionRuntime,
        TimeProvider? clock = null, int maxOpen = 8) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["ClaudeCli:Path"] = Path.Combine(_bin, "claude"),
                ["CodexCli:Path"] = Path.Combine(_bin, "codex"),
                ["AntigravityCli:Path"] = Path.Combine(_bin, "agy"),
                ["Orchestrator:ChatSessionRuntime"] = runtime,
                ["Orchestrator:ChatMaxOpenSessions"] = maxOpen.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ChatSessionRuntime>();
                services.AddSingleton(provider =>
                {
                    var configuration = provider.GetRequiredService<IConfiguration>();
                    return new ChatSessionRuntime(configuration, NullLogger.Instance, _admission,
                        ChatSessionRuntime.CarFactory(configuration, NullLogger.Instance), clock ?? new FakeTimeProvider(),
                        ChatSessionRuntime.IdleLimit, TimeSpan.FromSeconds(30));
                });
                // Launch the requested CLI as asked; quota routing is not under test here.
                services.RemoveAll<QuotaAdmissionService>();
                services.AddSingleton(new QuotaAdmissionService(new SpyModelSelectionService()));
                // The one-shot fallback runs the fake codex exec directly.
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

    /// <summary>A registered project, whose chat can write artifacts.</summary>
    private (ProjectRegistry Projects, ProjectRecord Project) RegisterProject(WebApplicationFactory<Program> factory)
    {
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        return (projects, projects.EnsureProjectForStorage(_watchPath, Project, "default"));
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static async Task<string> StartTurnAsync(HttpClient client, CliCase cli, string text,
        string scope = $"project:{Project}", bool artifact = false)
    {
        using var response = await client.PostAsJsonAsync($"/api/runner/{scope}/orchestrator-chat/turns",
            new SendOrchestratorChatRequest(text, null, Model: cli.Model, ThinkingLevel: cli.ThinkingLevel, CliType: cli.Cli,
                Artifact: artifact));
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<OrchestratorChatTurnAccepted>())!.TurnId;
    }

    private static async Task<OrchestratorChatTurnEventPage> WaitForTerminalAsync(HttpClient client, string turnId,
        string scope = $"project:{Project}", TimeSpan? within = null)
    {
        using var timeout = new CancellationTokenSource(within ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var page = await client.GetFromJsonAsync<OrchestratorChatTurnEventPage>(
                $"/api/runner/{scope}/orchestrator-chat/turns/{turnId}/events", timeout.Token);
            if (page!.Status != "running") return page;
            await Task.Delay(5, timeout.Token);
        }
    }

    private static Task<OrchestratorChatTurnEvent> WaitForTextAsync(HttpClient client, string turnId)
        => WaitForEventAsync(client, turnId, "text.delta");

    private static async Task<OrchestratorChatTurnEvent> WaitForEventAsync(HttpClient client, string turnId, string type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var page = await client.GetFromJsonAsync<OrchestratorChatTurnEventPage>(
                $"{TurnsRoute}/{turnId}/events", timeout.Token);
            if (page!.Events.FirstOrDefault(item => item.Type == type) is { } found) return found;
            Assert.True(page.Status == "running", JsonSerializer.Serialize(page));
            await Task.Delay(5, timeout.Token);
        }
    }

    private static async Task<string> ReplyTextAsync(HttpClient client, OrchestratorChatTurnEventPage page)
        => await ReadReplyTextAsync(client, page, $"project:{Project}");

    private static async Task<string> ReadReplyTextAsync(HttpClient client, OrchestratorChatTurnEventPage page, string scope)
    {
        Assert.True(page.Status == "completed", JsonSerializer.Serialize(page));
        var reply = await ReadReplyAsync(client, page.Events[^1].ReplyTurnId!, scope);
        return reply.GetProperty("text").GetString()!;
    }

    private static async Task<JsonElement> ReadReplyAsync(HttpClient client, string replyId, string scope = $"project:{Project}")
    {
        var transcript = await client.GetFromJsonAsync<JsonElement>($"/api/runner/{scope}/orchestrator-chat");
        return transcript.GetProperty("turns").EnumerateArray().Single(item => item.GetProperty("id").GetString() == replyId);
    }

    private static async Task<IReadOnlyList<(string Role, string Text)>> TranscriptTextsAsync(HttpClient client)
    {
        var transcript = await client.GetFromJsonAsync<JsonElement>($"/api/runner/project:{Project}/orchestrator-chat");
        return transcript.GetProperty("turns").EnumerateArray()
            .Select(item => (item.GetProperty("role").GetString()!, item.GetProperty("text").GetString() ?? ""))
            .ToArray();
    }

    private static async Task<OrchestratorChatFollowUpList> ListFollowUpsAsync(HttpClient client)
        => (await client.GetFromJsonAsync<OrchestratorChatFollowUpList>(FollowUpsRoute))!;

    private static async Task<int> OpenSessionsAsync(HttpClient client)
        => (await client.GetFromJsonAsync<JsonElement>("/api/diagnostics/memory-footprint"))
            .GetProperty("chatSessions").GetProperty("openSessions").GetInt32();

    private IReadOnlyList<(string Cli, int Pid)> Launches(string cli)
    {
        var path = Path.Combine(_bin, "launches.log");
        return !File.Exists(path) ? [] : File.ReadAllLines(path)
            .Select(line => line.Split(' '))
            .Where(parts => parts[0] == cli)
            .Select(parts => (parts[0], int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)))
            .ToArray();
    }

    /// <summary>The prompt text of every turn and steered message the fake CLI received, in order.</summary>
    private IReadOnlyList<string> Prompts(string cli)
    {
        var path = Path.Combine(_bin, $"{cli}-input.log");
        if (!File.Exists(path)) return [];
        var prompts = new List<string>();
        foreach (var line in File.ReadAllLines(path))
        {
            var frame = JsonDocument.Parse(line).RootElement;
            var method = frame.TryGetProperty("method", out var value) ? value.GetString() : null;
            if (cli == "claude" && frame.TryGetProperty("type", out var type) && type.GetString() == "user")
            {
                var content = frame.GetProperty("message").GetProperty("content");
                prompts.Add(content.ValueKind == JsonValueKind.String ? content.GetString()!
                    : string.Concat(content.EnumerateArray().Select(part => part.TryGetProperty("text", out var text) ? text.GetString() : "")));
            }
            else if (cli == "codex" && method is "turn/start" or "turn/steer")
                prompts.Add(frame.GetProperty("params").GetProperty("input")[0].GetProperty("text").GetString()!);
            else if (cli == "agy" && method == "session/prompt")
                prompts.Add(string.Concat(frame.GetProperty("params").GetProperty("prompt").EnumerateArray()
                    .Select(part => part.TryGetProperty("text", out var text) ? text.GetString() : "")));
        }
        return prompts;
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!await condition())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Condition was not reached in time.");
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

    private (TeamMemberActivationV1 Developer, TeamMemberActivationV1 Reviewer) SeedChatMembers()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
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

    private sealed class SignInAdmission(ChatSessionSignIn signIn) : IChatSessionAdmission
    {
        public System.Collections.Concurrent.ConcurrentQueue<ChatSessionAdmission> Requests { get; } = new();

        public ChatSessionSignIn? Resolve(ChatSessionAdmission request)
        {
            Requests.Enqueue(request);
            return request is { CliType: "codex", Runtime: ChatSessionPolicy.SessionRuntime, StudioProfile: "local" }
                ? signIn : null;
        }
    }
}
