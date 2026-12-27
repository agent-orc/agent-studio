using System.Net;
using System.Text;
using System.Text.Json;
using AgentStudio.ChatSessions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5165: a remote chat turn offered artifacts gets a fresh scratch folder outside the
/// checkout, the CLI may write only there, and the completion carries what it wrote.
/// </summary>
public sealed partial class RemoteProjectChatRunnerTests
{
    private const string ArtifactHtml = "<!doctype html><html><body><p>timer</p></body></html>";

    [Fact]
    public async Task Codex_artifact_turn_runs_in_its_scratch_folder_and_hands_in_the_artifact()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var args = Path.Combine(_root, "codex-args.txt");
        var cli = await WriteFixtureAsync("fake-codex-artifacts", $"""
            prompt=$(cat)
            printf '%s\n' "$@" > '{args}'
            pwd >> '{args}'
            mkdir -p pomodoro
            printf '%s' '{ArtifactHtml}' > pomodoro/index.html
            {CodexAnswer}
            """);
        var (exitCode, completion, handler) = await RunArtifactTurnAsync(cli, "codex");

        Assert.Equal(0, exitCode);
        var lines = await File.ReadAllLinesAsync(args);
        var scratch = lines[^1];
        Assert.Equal(Path.Combine(_root, "runner-work", "chat-artifacts", "work-1"), scratch);
        Assert.Contains("workspace-write", lines);
        Assert.DoesNotContain("read-only", lines);
        Assert.Contains("sandbox_workspace_write.exclude_slash_tmp=true", lines);
        Assert.Contains("sandbox_workspace_write.network_access=false", lines);
        var artifact = Assert.Single(completion.GetProperty("artifacts").EnumerateArray());
        Assert.Equal("pomodoro", artifact.GetProperty("name").GetString());
        Assert.Equal(ArtifactHtml, Encoding.UTF8.GetString(Convert.FromBase64String(artifact.GetProperty("contentBase64").GetString()!)));
        Assert.False(Directory.Exists(scratch));
        Assert.False(handler.CompletionJson!.Contains("\"rejection\":\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Claude_artifact_turn_may_edit_only_below_its_scratch_folder()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var args = Path.Combine(_root, "claude-args.txt");
        var cli = await WriteFixtureAsync("fake-claude-artifacts", $$$"""
            if [ "$1" = "--version" ]; then echo "2.1.269 (Claude Code)"; exit 0; fi
            printf '%s\n' "$@" > '{{{args}}}'
            pwd >> '{{{args}}}'
            scratch=""
            previous=""
            for argument in "$@"; do
              if [ "$previous" = "--add-dir" ]; then scratch="$argument"; fi
              previous="$argument"
            done
            mkdir -p "$scratch/report"
            printf '%s' '{{{ArtifactHtml}}}' > "$scratch/report/index.html"
            printf '%s\n' '{"type":"result","result":"Report ready","is_error":false,"usage":{"input_tokens":7,"output_tokens":2}}'
            """);

        var (exitCode, completion, _) = await RunArtifactTurnAsync(cli, "claude");

        Assert.Equal(0, exitCode);
        var lines = await File.ReadAllLinesAsync(args);
        var scratch = Path.Combine(_root, "runner-work", "chat-artifacts", "work-1");
        Assert.Equal(["-p", "--permission-mode", "default", "--add-dir", scratch, "--allowedTools", $"Edit(/{scratch}/**)"], lines.Take(7));
        Assert.DoesNotContain("plan", lines);
        Assert.DoesNotContain("--dangerously-skip-permissions", lines);
        // Claude keeps the checkout as its working directory; only the grant names the scratch folder.
        Assert.Equal(completion.GetProperty("executionContext").GetProperty("repoPath").GetString(), lines[^1]);
        Assert.Equal("report", Assert.Single(completion.GetProperty("artifacts").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Artifact_turn_addressed_to_a_session_runs_one_shot_and_hands_in_the_artifact()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var cli = await WriteFixtureAsync("fake-codex-session-artifacts", $"""
            cat >/dev/null
            mkdir -p pomodoro
            printf '%s' '{ArtifactHtml}' > pomodoro/index.html
            {CodexAnswer}
            """);
        var factory = new RefusingSessionFactory();
        await using var sessions = new RunnerChatSessions(factory,
            new ChatSessionPool(2, RunnerChatSessions.IdleLimit, new FakeTimeProvider(), NullLogger.Instance),
            NullLogger.Instance);

        var log = new List<string>();
        var (exitCode, completion, _) = await RunArtifactTurnAsync(cli, "codex", sessions,
            new RemoteChatSessionTurn("project:project-1", "hash-1", "refresh", "Build a timer"), log.Add);

        Assert.Equal(0, exitCode);
        Assert.Contains(log, line => line.Contains("project-chat-session-skipped workId=work-1 reason=artifacts", StringComparison.Ordinal));
        Assert.Equal(0, factory.Opened);
        Assert.Equal("pomodoro", Assert.Single(completion.GetProperty("artifacts").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Turns_without_artifacts_share_the_session_and_a_note_about_an_artifact_turn_reaches_it_once()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var cli = Path.Combine(_root, "claude");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "sessions", "fake-session-cli.py"), cli);
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = Options(cli);
        var handler = new CompletionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var sessions = new RunnerChatSessions(options, log.Enqueue);
        async Task<string?> TurnAsync(string text, IReadOnlyList<ChatArtifactNote>? notes = null)
        {
            var work = Work(origin, "claude") with
            {
                Prompt = "Full prompt\n" + text,
                Session = new RemoteChatSessionTurn("project:project-1", "hash-1", "refresh", text, notes),
            };
            Assert.Equal(0, await new RemoteProjectChatRunner(options, client, log.Enqueue, sessions).RunAsync(work, CancellationToken.None));
            var completion = JsonDocument.Parse(handler.CompletionJson!).RootElement;
            Assert.Equal("Answer: " + text, completion.GetProperty("replyText").GetString());
            return completion.GetProperty("providerThreadId").GetString();
        }
        ChatArtifactNote[] notes = [new("reply-2", "- Stored: pomodoro version 1 (prototype).")];

        var first = await TurnAsync("First");
        Assert.Equal(first, await TurnAsync("Third", notes));
        Assert.Equal(first, await TurnAsync("Fourth", notes));

        Assert.NotNull(first);
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(_root, "launches.log")));
        Assert.DoesNotContain(log, line => line.Contains("project-chat-session-skipped", StringComparison.Ordinal));
        var input = (await File.ReadAllLinesAsync(Path.Combine(_root, "claude-input.log")))
            .Where(line => line.Contains("\"role\":\"user\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, input.Length);
        Assert.Equal([false, true, false], input.Select(line => line.Contains("pomodoro version 1", StringComparison.Ordinal)));
    }

    private sealed class RefusingSessionFactory : IChatCliSessionFactory
    {
        public int Opened { get; private set; }

        public Task<ChatCliSession> OpenAsync(ChatCliSessionRequest request, CancellationToken ct)
        {
            Opened++;
            throw new InvalidOperationException("An artifact turn must not open a session.");
        }
    }

    [Fact]
    public async Task Artifact_turn_that_writes_into_the_checkout_fails_and_the_checkout_is_restored()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var cli = await WriteFixtureAsync("fake-codex-escape", $"""
            prompt=$(cat)
            checkout=$(printf '%s\n' "$prompt" | sed -n 's/^Repository checkout: //p' | head -1)
            printf 'changed by the model' > "$checkout/README.md"
            printf 'new' > "$checkout/escape.txt"
            mkdir -p pomodoro
            printf '%s' '{ArtifactHtml}' > pomodoro/index.html
            {CodexAnswer}
            """);

        var (exitCode, completion, _) = await RunArtifactTurnAsync(cli, "codex");

        Assert.Equal(1, exitCode);
        Assert.False(completion.GetProperty("success").GetBoolean());
        Assert.Contains("changed the read-only checkout", completion.GetProperty("errorMessage").GetString());
        Assert.True(Absent(completion, "artifacts"));
        var checkout = completion.GetProperty("executionContext").GetProperty("repoPath").GetString()!;
        Assert.Equal("remote project chat fixture", await File.ReadAllTextAsync(Path.Combine(checkout, "README.md")));
        Assert.False(File.Exists(Path.Combine(checkout, "escape.txt")));
    }

    [Fact]
    public async Task Oversized_artifact_is_rejected_on_the_runner_without_its_content()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var cli = await WriteFixtureAsync("fake-codex-big", $$"""
            cat >/dev/null
            mkdir -p big
            { printf '<html><body>'; head -c 6000000 /dev/zero | tr '\0' 'x'; printf '</body></html>'; } > big/index.html
            {{CodexAnswer}}
            """);

        var (exitCode, completion, _) = await RunArtifactTurnAsync(cli, "codex");

        Assert.Equal(0, exitCode);
        var artifact = Assert.Single(completion.GetProperty("artifacts").EnumerateArray());
        Assert.Equal("big was not saved: index.html is 5.7 MB and the limit is 5 MB.", artifact.GetProperty("rejection").GetString());
        Assert.True(Absent(artifact, "contentBase64"));
    }

    [Fact]
    public async Task A_turn_not_offered_artifacts_keeps_the_read_only_posture()
    {
        if (OperatingSystem.IsWindows()) return;
        var origin = Path.Combine(_root, "origin.git");
        await SeedOriginAsync(origin);
        var args = Path.Combine(_root, "codex-args.txt");
        var cli = await WriteFixtureAsync("fake-codex-plain", $"""
            cat >/dev/null
            printf '%s\n' "$@" > '{args}'
            {CodexAnswer}
            """);
        var options = Options(cli);
        var handler = new CompletionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);

        Assert.Equal(0, await new RemoteProjectChatRunner(options, client, _output.WriteLine)
            .RunAsync(Work(origin, "claude") with { CliType = "codex", Model = "gpt-5.5" }, CancellationToken.None));

        Assert.Contains("read-only", await File.ReadAllLinesAsync(args));
        Assert.False(Directory.Exists(Path.Combine(options.WorkDir, "chat-artifacts", "work-1")));
        Assert.True(Absent(JsonDocument.Parse(handler.CompletionJson!).RootElement, "artifacts"));
    }

    private static bool Absent(JsonElement element, string property)
        => !element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null;

    private const string CodexAnswer = """
        printf '{"type":"thread.started","thread_id":"thread-fixture"}\n'
        printf '{"type":"item.completed","item":{"type":"agent_message","text":"done"}}\n'
        printf '{"type":"turn.completed","usage":{"input_tokens":3,"output_tokens":2,"cached_input_tokens":1}}\n'
        """;

    private async Task<(int ExitCode, JsonElement Completion, CompletionHandler Handler)> RunArtifactTurnAsync(string cli,
        string cliType, RunnerChatSessions? sessions = null, RemoteChatSessionTurn? session = null,
        Action<string>? log = null)
    {
        var options = Options(cli);
        var handler = new CompletionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var work = Work(Path.Combine(_root, "origin.git"), "claude") with
        {
            CliType = cliType,
            Model = cliType == "claude" ? "claude-opus-5" : "gpt-5.5",
            Artifacts = true,
            Session = session,
        };

        var exitCode = await new RemoteProjectChatRunner(options, client, log ?? _output.WriteLine, sessions)
            .RunAsync(work, CancellationToken.None);

        Assert.NotNull(handler.CompletionJson);
        return (exitCode, JsonDocument.Parse(handler.CompletionJson!).RootElement.Clone(), handler);
    }
}
