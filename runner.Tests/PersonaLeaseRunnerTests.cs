using AgentRunner;
using System.Net;
using System.Text.Json;
using Xunit;

namespace AgentRunner.Tests;

public sealed class PersonaLeaseRunnerTests
{
    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Empty_persona_claim_returns_no_lease(HttpStatusCode status)
    {
        using var http = new HttpClient(new EmptyClaimHandler(status))
        { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-idle");

        Assert.Null(await client.ClaimPersonaAsync("runner-idle", CancellationToken.None));
    }

    [Fact]
    public async Task Idle_poll_writes_no_failure_line()
    {
        var handler = new EmptyClaimHandler(HttpStatusCode.NoContent);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-idle");
        var messages = new List<string>();
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server", RunnerId = "runner-idle", RunnerName = "Idle runner",
            Hostname = "host-idle", BackendName = "test", WorkDir = Path.GetTempPath(),
            StateDir = Path.GetTempPath(), BaseBranch = "main", ClaudeCliBin = "claude",
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await new PersonaLeaseRunner(options, client, messages.Add).PollAsync(stop.Token);

        Assert.True(handler.Claims > 0);
        Assert.DoesNotContain(messages, message => message.Contains("persona-lease-poll-failed", StringComparison.Ordinal));
    }

    private sealed class EmptyClaimHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Claims { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal("/api/runner/personas/claim", request.RequestUri?.AbsolutePath);
            Claims++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("") });
        }
    }

    [Fact]
    public void Dense_persona_grounds_are_refused_before_a_model_call()
    {
        Assert.False(PersonaLeaseRunner.PromptOverrun(
            new string('a', 8_000), 12_000));
        Assert.True(PersonaLeaseRunner.PromptOverrun(
            new string('!', 12_000), 12_000));
    }

    [Fact]
    public void Evidence_only_usage_requires_all_four_meter_columns()
    {
        const string partial = """{"type":"result","result":"{}","usage":{"input_tokens":10,"output_tokens":3}}""";
        const string complete = """
            {"type":"result","result":"{}","usage":{"input_tokens":10,"output_tokens":3,"cache_read_input_tokens":7,"cache_creation_input_tokens":2}}
            """;
        var missing = RemoteProjectChatRunner.ParseClaude(new ProcessResult(0, partial, ""), "model", requireMeter: true);
        var metered = RemoteProjectChatRunner.ParseClaude(new ProcessResult(0, complete, ""), "model", requireMeter: true);

        Assert.Null(missing.TokenUsage);
        Assert.NotNull(metered.TokenUsage);
        Assert.Equal((10, 3, 7, 2), (metered.TokenUsage.InputTokens, metered.TokenUsage.OutputTokens,
            metered.TokenUsage.CacheReadTokens, metered.TokenUsage.CacheCreationTokens));
    }

    [Fact]
    public async Task Routed_codex_lease_invokes_codex_and_reports_normalized_usage()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("persona-runner-fixture-");
        try
        {
            var binary = Path.Combine(directory.FullName, "codex-fixture");
            await File.WriteAllTextAsync(binary, """
                #!/bin/sh
                if [ "$1" != "exec" ]; then exit 2; fi
                case "$*" in *--ignore-user-config*default_permissions*shell_tool*) ;; *) exit 3;; esac
                cat >/dev/null
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"{}"}}'
                printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":4,"output_tokens":3}}'
                """);
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var handler = new CompletionHandler();
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "persona-runner");
            var options = new RunnerOptions
            {
                ServerUrl = "http://task-server", RunnerId = "persona-runner", RunnerName = "Persona runner",
                Hostname = "host", BackendName = "test", WorkDir = directory.FullName,
                StateDir = directory.FullName, BaseBranch = "main", ClaudeCliBin = "unused", CodexCliBin = binary,
            };
            await new PersonaLeaseRunner(options, client, _ => { }).RunAsync(new("role-key", Guid.NewGuid().ToString("N"),
                "workspace", "persona", "role", "Report evidence.", "gpt-6-sol", "low", 10, 6_000, 1_000,
                Investigation: false, SessionId: null, RepositoryPaths: null, EvidenceOnly: true, CliType: "codex"), CancellationToken.None);

            var completion = Assert.IsType<PersonaLeaseCompletionWire>(handler.Completion);
            Assert.True(completion.Success, completion.Error);
            Assert.True(completion.UsageMetered);
            Assert.Equal((6L, 3L, 4L, 0L), (completion.InputTokens, completion.OutputTokens,
                completion.CacheReadTokens, completion.CacheWriteTokens));
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class CompletionHandler : HttpMessageHandler
    {
        public PersonaLeaseCompletionWire? Completion { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/runner/personas/complete", request.RequestUri?.AbsolutePath);
            Completion = JsonSerializer.Deserialize<PersonaLeaseCompletionWire>(
                await request.Content!.ReadAsStringAsync(ct), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"accepted\":true}") };
        }
    }

    [Fact]
    public void Persona_child_environment_drops_deploy_credentials_but_keeps_provider_auth()
    {
        var environment = new Dictionary<string, string>
        {
            ["AWS_SECRET_ACCESS_KEY"] = Guid.NewGuid().ToString("N"),
            ["GITHUB_TOKEN"] = Guid.NewGuid().ToString("N"),
            ["ANTHROPIC_API_KEY"] = Guid.NewGuid().ToString("N"),
        };

        WorkerEdgeCredentialBoundary.RemovePersonaDeploymentCredentials(environment);

        Assert.DoesNotContain("AWS_SECRET_ACCESS_KEY", environment.Keys);
        Assert.DoesNotContain("GITHUB_TOKEN", environment.Keys);
        Assert.Contains("ANTHROPIC_API_KEY", environment.Keys);
    }
}
