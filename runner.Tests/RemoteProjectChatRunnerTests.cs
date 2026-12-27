using AgentStudio.CliHosting;
using ClaimedModelInvocation = AgentStudio.TaskServer.Contracts.ClaimedModelInvocation;
using System.Net;
using System.Text.Json;

using AgentRunner;

using Xunit;
using Xunit.Abstractions;

namespace AgentRunner.Tests;

public sealed partial class RemoteProjectChatRunnerTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "remote-project-chat-" + Guid.NewGuid().ToString("N"));

    public RemoteProjectChatRunnerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort for test cleanup */ }
    }

    [Fact]
    public void Claude_result_envelope_is_parsed_for_cross_family_chat_claim()
    {
        var process = new ProcessResult(
            0,
            "{\"type\":\"result\",\"session_id\":\"claude-session-1\",\"result\":\"fallback reply\",\"is_error\":false,\"usage\":{\"input_tokens\":7,\"output_tokens\":3,\"cache_read_input_tokens\":2,\"cache_creation_input_tokens\":1}}\n",
            "");

        var parsed = RemoteProjectChatRunner.ParseClaude(process, "claude-opus-5");

        Assert.True(parsed.Success);
        Assert.Equal("fallback reply", parsed.ReplyText);
        Assert.Equal(7, parsed.TokenUsage?.InputTokens);
        Assert.Equal(3, parsed.TokenUsage?.OutputTokens);
        Assert.Equal(2, parsed.TokenUsage?.CacheReadTokens);
        Assert.Equal(1, parsed.TokenUsage?.CacheCreationTokens);
        Assert.False(parsed.TokenUsage?.InputIncludesCached);
        Assert.Equal("claude-session-1", parsed.ProviderThreadId);
    }

    [Fact]
    public void Codex_turn_completed_normalizes_cached_subset()
    {
        var process = new ProcessResult(
            0,
            "{\"type\":\"thread.started\",\"thread_id\":\"codex-thread-1\"}\n" +
            "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"ok\"}}\n" +
            "{\"type\":\"turn.completed\",\"model\":\"gpt-5.6-sol\",\"usage\":{\"input_tokens\":14983295,\"output_tokens\":24305,\"cached_input_tokens\":14786304,\"reasoning_output_tokens\":123}}\n",
            "");

        var parsed = RemoteProjectChatRunner.ParseCodex(process, "gpt-5.6-sol");

        Assert.True(parsed.Success);
        Assert.Equal(196991, parsed.TokenUsage?.InputTokens);
        Assert.Equal(14786304, parsed.TokenUsage?.CacheReadTokens);
        Assert.True(parsed.TokenUsage?.InputIncludesCached);
        Assert.Equal(123, parsed.TokenUsage?.ReasoningTokens);
        Assert.Equal("codex-thread-1", parsed.ProviderThreadId);
    }

    [Theory]
    [InlineData(new[] { "First.", "Answer." }, false, "Answer.")]
    [InlineData(new[] { "{}", "Here is the report: {}" }, false, "Here is the report: {}")]
    [InlineData(new[] { "Answer.", "  " }, false, "Answer.")]
    [InlineData(new string[0], false, "")]
    [InlineData(new[] { "First.", "Partial." }, true, "Partial.")]
    public void Codex_last_message_only_takes_the_last_non_empty_message(string[] messages, bool failed, string expected)
    {
        var lines = messages.Select(text => JsonSerializer.Serialize(
            new { type = "item.completed", item = new { type = "agent_message", text } }));
        if (failed) lines = lines.Append("""{"type":"turn.failed","error":{"message":"stream lost"}}""");

        var parsed = RemoteProjectChatRunner.ParseCodex(
            new ProcessResult(0, string.Join('\n', lines), ""), "gpt-6-sol", lastMessageOnly: true);

        Assert.Equal(expected, parsed.ReplyText);
        Assert.Equal(!failed, parsed.Success);
        Assert.Equal(failed ? "stream lost" : null, parsed.ErrorMessage);
    }

    [Fact]
    public async Task Codex_chat_turn_reports_every_message_joined_with_a_line_break()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var cli = await WriteFixtureAsync("fake-codex-two-messages", """
            cat >/dev/null
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"I will look first."}}'
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"All is well."}}'
            printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":1,"cached_input_tokens":0,"output_tokens":1}}'
            """);
        var options = Options(cli);
        var handler = new CompletionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);

        Assert.Equal(0, await new RemoteProjectChatRunner(options, client, _output.WriteLine)
            .RunAsync(Work(origin, "claude") with { CliType = "codex", Model = "gpt-5.5" }, CancellationToken.None));

        using var completion = JsonDocument.Parse(handler.CompletionJson!);
        Assert.Equal("I will look first.\nAll is well.", completion.RootElement.GetProperty("replyText").GetString());
    }

    [Fact]
    public async Task Concurrent_chat_checkouts_are_isolated_and_idle_checkout_is_cleaned_for_reuse()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var options = Options("unused-codex");
        var first = new ProjectChatWorkspace(options, "PROJ-002", origin, "main", _output.WriteLine);
        var second = new ProjectChatWorkspace(options, "PROJ-002", origin, "main", _output.WriteLine);
        var firstCheckout = await first.PrepareAsync(CancellationToken.None);
        var secondCheckout = await second.PrepareAsync(CancellationToken.None);
        Assert.NotEqual(firstCheckout.RepoPath, secondCheckout.RepoPath);
        var leftover = Path.Combine(firstCheckout.RepoPath, "chat-output.txt");
        await File.WriteAllTextAsync(leftover, "temporary chat output");
        first.Release();

        var reused = new ProjectChatWorkspace(options, "PROJ-002", origin, "main", _output.WriteLine);
        var reusedCheckout = await reused.PrepareAsync(CancellationToken.None);
        Assert.Equal(firstCheckout.RepoPath, reusedCheckout.RepoPath);
        Assert.False(File.Exists(leftover));
        second.Release();
        reused.Release();
    }

    [Fact]
    public async Task Turn_runs_from_host_project_checkout_and_reports_path_branch_and_head()
    {
        if (OperatingSystem.IsWindows())
            return;

        var origin = Path.Combine(_root, "origin.git");
        var expectedHead = await SeedOriginAsync(origin);
        var codex = await WriteCodexFixtureAsync();
        var options = Options(codex);
        var handler = new CompletionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteProjectChatRunner(options, client, _output.WriteLine);
        var work = new RemoteChatWorkItem(
            "work-1",
            "claim-1",
            RemoteChatWorkKinds.Turn,
            "PROJ-002",
            "Agent Studio",
            origin,
            "main",
            "Report the current working directory.",
            "gpt-5.5",
            "high",
            DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(2), UsageGrant: "claim-grant");

        var exitCode = await runner.RunAsync(work, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.NotNull(handler.CompletionJson);
        Assert.Collection(handler.Progress.SelectMany(batch => batch.Events),
            item => Assert.Equal("step.started", item.Type),
            item => Assert.Equal("step.completed", item.Type),
            item => Assert.Equal("text.completed", item.Type));
        using var completion = JsonDocument.Parse(handler.CompletionJson!);
        var root = completion.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("thread-fixture", root.GetProperty("providerThreadId").GetString());
        var firstEvent = root.GetProperty("firstEventAt").GetDateTime();
        var firstText = root.GetProperty("firstTextAt").GetDateTime();
        Assert.True(firstEvent <= firstText);

        var context = root.GetProperty("executionContext");
        var repoPath = context.GetProperty("repoPath").GetString();
        Assert.NotNull(repoPath);
        Assert.True(Directory.Exists(repoPath));
        Assert.StartsWith(Path.GetFullPath(options.WorkDir), Path.GetFullPath(repoPath!));
        Assert.Equal("remote", context.GetProperty("executionKind").GetString());
        Assert.Equal("agent-runner-01", context.GetProperty("hostName").GetString());
        Assert.Equal("main", context.GetProperty("branch").GetString());
        Assert.Equal(expectedHead, context.GetProperty("headSha").GetString());

        // The fake Codex process emits its actual PWD as tool output. Matching
        // that value to the reported context proves execution happened inside
        // the host checkout, not merely that metadata named such a path.
        var reply = root.GetProperty("replyText").GetString();
        Assert.Contains($"tool-output cwd={repoPath}", reply);
        _output.WriteLine(reply);
        var outbox = new ModelInvocationOutbox(options.StateDir, $"claimed:{options.RunnerId}", _output.WriteLine);
        await outbox.FlushAsync<ClaimedModelInvocation>(client.DeliverClaimedInvocationAsync, default);
        Assert.NotNull(handler.UsageJson);
        Assert.DoesNotContain("Report the current working directory", handler.UsageJson);
        Assert.DoesNotContain(repoPath!, handler.UsageJson);
        using var evidence = JsonDocument.Parse(handler.UsageJson);
        var usage = evidence.RootElement.GetProperty("usage");
        Assert.Empty(usage.GetProperty("responses").EnumerateArray());
        Assert.Equal(3, usage.GetProperty("receipt").GetProperty("promptTokens").GetInt64());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claude_completes_with_full_reply_when_progress_is_unavailable(bool oldServer)
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var cli = await WriteFixtureAsync("fake-claude", """
            if [ "$1" = "--version" ]; then echo "2.1.269 (Claude Code)"; exit 0; fi
            case " $* " in *" --include-partial-messages "*) ;; *) exit 15 ;; esac
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hello"}}}'
            sleep 0.6
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":" world"}}}'
            printf '%s\n' '{"type":"result","result":"Hello world","is_error":false,"usage":{"input_tokens":7,"output_tokens":2}}'
            """);
        var options = Options(cli);
        var handler = new CompletionHandler(oldServer ? HttpStatusCode.NotFound : null, loseProgress: !oldServer);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteProjectChatRunner(options, client, _output.WriteLine);

        Assert.Equal(0, await runner.RunAsync(Work(origin, "claude"), CancellationToken.None));
        Assert.Single(handler.Progress);
        using var completion = JsonDocument.Parse(handler.CompletionJson!);
        Assert.Equal("Hello world", completion.RootElement.GetProperty("replyText").GetString());
        Assert.Equal(handler.Progress[0].Events[0].At, completion.RootElement.GetProperty("firstTextAt").GetDateTime());
    }

    [Fact]
    public async Task Agy_streams_text_and_completes_from_the_native_result()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var cli = await WriteFixtureAsync("fake-agy", """
            case " $* " in *" --mode plan "*) ;; *) exit 15 ;; esac
            IFS= read -r prompt
            printf '%s\n' '{"event":"init","init":{}}'
            printf '%s\n' '{"event":"step_update","step_update":{"step_type":"agent_response","text_delta":"Hello"}}'
            sleep 0.6
            printf '%s\n' '{"event":"step_update","step_update":{"step_type":"agent_response","text_delta":" world"}}'
            printf '%s\n' '{"event":"result","result":{"status":"SUCCESS","conversation_id":"1936e314-4af2-4efb-b588-e1355a32ad16"}}'
            """);
        var options = Options(cli);
        var handler = new CompletionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteProjectChatRunner(options, client, _output.WriteLine);

        Assert.Equal(0, await runner.RunAsync(Work(origin, "gemini"), CancellationToken.None));
        var events = handler.Progress.SelectMany(batch => batch.Events).ToArray();
        Assert.Equal("Hello world", string.Concat(events.Select(item => item.Text)));
        Assert.All(events, item => Assert.Equal("text.delta", item.Type));
        using var completion = JsonDocument.Parse(handler.CompletionJson!);
        Assert.Equal("Hello world", completion.RootElement.GetProperty("replyText").GetString());
        Assert.Equal(events[0].At, completion.RootElement.GetProperty("firstTextAt").GetDateTime());
    }

    private static RemoteChatWorkItem Work(string origin, string cli)
        => new("work-1", "claim-1", RemoteChatWorkKinds.Turn, "PROJ-002", "Agent Studio",
            origin, "main", "Say hello.", cli == "claude" ? "claude-opus-5" : "gemini-4-argon",
            "high", DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(2), CliType: cli);

    private async Task<string> WriteFixtureAsync(string name, string body)
    {
        var path = Path.Combine(_root, name);
        await File.WriteAllTextAsync(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private RunnerOptions Options(string codex) => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "runner-01",
        RunnerName = "assigned-runner",
        Hostname = "agent-runner-01",
        BackendName = "test",
        WorkDir = Path.Combine(_root, "runner-work"),
        StateDir = Path.Combine(_root, "runner-state"),
        BaseBranch = "main",
        ClaudeCliBin = codex,
        AgyCliBin = codex,
        CodexCliBin = codex,
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 20,
        HostMaxParallelism = 1,
        PollSeconds = 1,
    };

    private async Task<string> WriteCodexFixtureAsync()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "fake-codex");
        await File.WriteAllTextAsync(path, """
            #!/bin/sh
            cat >/dev/null
            printf '{"type":"thread.started","thread_id":"thread-fixture"}\n'
            printf '{"type":"item.started","item":{"id":"read","type":"command_execution","command":"cat README.md"}}\n'
            printf '{"type":"item.completed","item":{"id":"read","type":"command_execution","command":"cat README.md","exit_code":0}}\n'
            printf '{"type":"item.completed","item":{"type":"agent_message","text":"tool-output cwd=%s"}}\n' "$PWD"
            printf '{"type":"turn.completed","usage":{"input_tokens":3,"output_tokens":2,"cached_input_tokens":1}}\n'
            """);
        var chmod = await ProcessRunner.RunAsync("chmod", ["u+x", path], workingDirectory: _root);
        Assert.True(chmod.Success, $"chmod failed ({chmod.ExitCode}): {chmod.StdErr}");
        return path;
    }

    private async Task<string> SeedOriginAsync(string origin)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", origin);
        await GitAsync(_root, "init", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "remote project chat fixture");
        await GitAsync(seed, "add", "--all");
        await GitAsync(
            seed,
            "-c", "user.name=Test",
            "-c", "user.email=test@example.invalid",
            "commit", "-m", "seed");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        return (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
    }

    private static async Task<ProcessResult> GitAsync(string workingDirectory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory: workingDirectory);
        Assert.True(
            result.Success,
            $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr}");
        return result;
    }

    private sealed class CompletionHandler(HttpStatusCode? progressStatus = null, bool loseProgress = false) : HttpMessageHandler
    {
        public string? CompletionJson { get; private set; }
        public string? UsageJson { get; private set; }
        public List<RemoteChatWorkProgressRequest> Progress { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/api/runner/project-chat/progress")
            {
                Progress.Add(JsonSerializer.Deserialize<RemoteChatWorkProgressRequest>(
                    await request.Content!.ReadAsStringAsync(cancellationToken), new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
                if (loseProgress) throw new HttpRequestException("Simulated lost progress connection.");
                if (progressStatus is { } status) return new HttpResponseMessage(status);
            }
            if (request.RequestUri?.AbsolutePath == "/api/runner/project-chat/complete")
                CompletionJson = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri?.AbsolutePath == "/api/runner/model-calls/invocations")
            {
                UsageJson = await request.Content!.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"disposition":"committed"}"""),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
            };
        }
    }
}
