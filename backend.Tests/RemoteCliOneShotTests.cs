extern alias TaskServerAssembly;

using System.Net;
using System.Text;
using AgentStudio.Tags;
using AgentStudio.Cli;
using AgentStudio.Projects;
using AgentStudio.Prompts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskServerStore = TaskServerAssembly::AgentStudio.TaskServer.TaskServerStore;
using TaskServerOptions = TaskServerAssembly::AgentStudio.TaskServer.TaskServerOptions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RemoteCliOneShotTests
{
    [Fact]
    public async Task Networked_one_shot_uses_job_transport_and_surfaces_waiting_host()
    {
        var handler = new RecordingHandler();
        var client = new HttpClient(handler) { BaseAddress = new Uri("http://task-server/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskServer:BaseUrl"] = "http://task-server/",
            ["Security:Profile"] = "networked",
        }).Build();
        var oneShot = new RemoteCliOneShot("codex", new ClientFactory(client), config);
        var result = await oneShot.RunAsync(new("codex", "gpt-6-sol", "Summarize this card."));
        Assert.False(result.Ok);
        Assert.True(result.HostWaiting);
        Assert.False(result.QuotaDeferred);
        Assert.Equal("waiting for a host with model-acceptance:codex:gpt-6-sol", result.Error);
        Assert.Equal("/api/v1/one-shot-jobs", handler.Path);
        Assert.Contains("Summarize this card.", handler.Body);
    }

    [Fact]
    public async Task Remote_auto_tag_waiting_for_a_host_defers_for_capacity()
    {
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://task-server/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskServer:BaseUrl"] = "http://task-server/",
            ["TaskRepository"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
        }).Build();
        var oneShot = new RemoteCliOneShot("claude", new ClientFactory(client), config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var tags = new TagRegistryService(NullLogger<TagRegistryService>.Instance, config);
        var classifier = new AutoTagClassifier(new CliOneShotRegistry([oneShot]),
            new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance),
            new AreaRegistryService(tags, settings), settings);
        var creation = Guid.NewGuid().ToString("N");
        var item = new TagMaintenanceItem("Agent Studio", "card", "tag-test", "Test", [], "Test content", true)
        {
            Creation = new(AutoTagClassifier.StepId, "project-a", null, creation, "auto-tag.md", null,
                "workspace-a", "initiator"),
        };

        var result = await classifier.Prepare(item.Project, item, new([], [], [], []), "low", recordPrompt: false)
            .RunAsync(_ => { }, CancellationToken.None);

        Assert.Equal(AutoTagOutcome.CapacityDeferred, result.Outcome);
        Assert.Null(result.Usage);
        Assert.Contains("\"claudeMaxOutputTokens\":4096", handler.PostBody);
        using var body = System.Text.Json.JsonDocument.Parse(handler.PostBody!);
        var ledger = body.RootElement.GetProperty("ledger");
        Assert.Equal(creation, ledger.GetProperty("creationId").GetString());
        Assert.Equal("project-a", ledger.GetProperty("project").GetString());
        Assert.Equal("workspace-a", ledger.GetProperty("workspace").GetString());
        Assert.Equal("initiator", ledger.GetProperty("actor").GetString());
        Assert.Equal("auto-tag.md", ledger.GetProperty("template").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, ledger.GetProperty("task").ValueKind);
        Assert.Equal("/api/v1/one-shot-jobs", handler.Path);
    }

    [Fact]
    public async Task Completed_remote_job_returns_text_and_token_usage()
    {
        var handler = new RecordingHandler { Complete = true };
        var client = new HttpClient(handler) { BaseAddress = new Uri("http://task-server/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskServer:BaseUrl"] = "http://task-server/",
        }).Build();
        var result = await new RemoteCliOneShot("codex", new ClientFactory(client), config)
            .RunAsync(new("codex", "gpt-6-sol", "Summarize this card."));
        Assert.True(result.Ok);
        Assert.Equal("Remote summary", result.ParsedText);
        Assert.Equal(12, result.Usage?.InputTokens);
        Assert.Equal(3, result.Usage?.OutputTokens);
        Assert.Equal("/api/v1/one-shot-jobs/job-1", handler.Path);
    }

    [Fact]
    public async Task Truncated_remote_job_keeps_failure_usage_and_sends_the_inference_limit()
    {
        var handler = new RecordingHandler { Complete = true, Truncated = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://task-server/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskServer:BaseUrl"] = "http://task-server/",
        }).Build();
        var oneShot = new RemoteCliOneShot("claude", new ClientFactory(client), config, pollInterval: TimeSpan.Zero);

        var result = await oneShot.RunAsync(new("claude", "claude-haiku-4-5", "Classify this card.")
        {
            ClaudeMaxOutputTokens = 512,
        });

        Assert.Contains("\"claudeMaxOutputTokens\":512", handler.PostBody);
        Assert.False(result.Ok);
        Assert.Equal(AgentStudio.TaskServer.Contracts.OneShotJobErrors.OutputTokenLimit, result.Error);
        Assert.Equal(512, result.Usage?.OutputTokens);
        Assert.Equal(400, result.Usage?.ReasoningTokens);
        // This job has no cause, as from an older Task Server.
        Assert.Equal(AgentStudio.TaskServer.Contracts.ProviderCallCauses.OutputLimitReached,
            result.Cause ?? AgentStudio.TaskServer.Contracts.ProviderOutagePolicy.ForError("claude", result.Error));
    }

    [Theory]
    [InlineData("sign-in-rejected", "sign-in-rejected")]
    [InlineData("added-later", "unknown")]
    public async Task A_failed_remote_job_keeps_the_cause_its_runner_reported(string reported, string expected)
    {
        using var client = new HttpClient(new RecordingHandler { Complete = true, FailedCause = reported })
            { BaseAddress = new Uri("http://task-server/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskServer:BaseUrl"] = "http://task-server/",
        }).Build();

        var result = await new RemoteCliOneShot("claude", new ClientFactory(client), config, pollInterval: TimeSpan.Zero)
            .RunAsync(new("claude", "claude-haiku-4-5", "Classify this card."));

        Assert.False(result.Ok);
        Assert.Equal(expected, result.Cause);
    }

    [Fact]
    public async Task Claim_observed_after_the_queue_deadline_keeps_the_claimed_run_budget()
    {
        var clock = new FakeTimeProvider();
        var handler = new LateClaimHandler(clock);
        var client = new HttpClient(handler) { BaseAddress = new Uri("http://task-server/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskServer:BaseUrl"] = "http://task-server/",
        }).Build();
        var oneShot = new RemoteCliOneShot("codex", new ClientFactory(client), config,
            timeProvider: clock, pollInterval: TimeSpan.Zero);

        var result = await oneShot.RunAsync(new("codex", "gpt-6-sol", "Summarize this card.")
        {
            Timeout = TimeSpan.FromSeconds(1),
        });

        Assert.True(result.Ok);
        Assert.Equal("Late summary", result.ParsedText);
        Assert.Equal(3, handler.Polls);
    }

    [Fact]
    public async Task Capacity_wait_pauses_remote_run_budget_until_admission_resumes()
    {
        var clock = new FakeTimeProvider();
        using var client = new HttpClient(new LateClaimHandler(clock, capacityWait: true))
            { BaseAddress = new Uri("http://task-server/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskServer:BaseUrl"] = "http://task-server/",
        }).Build();
        var oneShot = new RemoteCliOneShot("codex", new ClientFactory(client), config,
            timeProvider: clock, pollInterval: TimeSpan.Zero);
        var result = await oneShot.RunAsync(new("codex", "gpt-6-sol", "Review this card.")
        {
            Timeout = TimeSpan.FromSeconds(1),
            SelectionConsumer = AgentStudio.TaskServer.Contracts.SelectionConsumers.ReviewAspect,
        });
        Assert.True(result.Ok);
        Assert.Equal("Late summary", result.ParsedText);
    }

    [Fact]
    public async Task Combined_one_shot_without_capable_host_waits_without_spawning_a_provider()
    {
        var directory = Path.Combine(Path.GetTempPath(), "combined-one-shot-wait-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:Profile"] = "networked",
                ["CodexCli:Path"] = "/missing/provider-cli",
            }).Build();
            var handler = new RecordingHandler();
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero));
            var jobs = new CombinedOneShotJobs(new TaskServerStore(
                Options.Create(new TaskServerOptions { DataDirectory = directory }), clock));
            var oneShot = new RemoteCliOneShot("codex",
                new ClientFactory(new HttpClient(handler)), config, combinedJobs: jobs);
            var result = await oneShot.RunAsync(new("codex", "gpt-6-sol", "Hello"));
            Assert.False(result.Ok);
            Assert.Equal("waiting for a host with model-acceptance:codex:gpt-6-sol", result.Error);
            Assert.Null(handler.Path);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public bool Complete { get; init; }
        public bool Truncated { get; init; }
        public string? FailedCause { get; init; }
        public string? PostBody { get; private set; }
        public string? Path { get; private set; }
        public string Body { get; private set; } = string.Empty;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Path = request.RequestUri?.AbsolutePath;
            Body = request.Content is null ? string.Empty :
                await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.Method == HttpMethod.Post) PostBody = Body;
            var responseBody = Complete
                ? request.Method == HttpMethod.Post
                    ? """{"jobId":"job-1","status":"pending","capability":"model-acceptance:codex:gpt-6-sol"}"""
                    : FailedCause is not null
                        ? $$"""{"jobId":"job-1","status":"failed","capability":"model-acceptance:claude:claude-haiku-4-5","error":"Claude reported is_error=true.","cause":"{{FailedCause}}"}"""
                    : Truncated
                        ? """{"jobId":"job-1","status":"failed","capability":"model-acceptance:claude:claude-haiku-4-5","error":"One-shot output reached the token limit.","usage":{"inputTokens":12,"outputTokens":512,"cacheReadTokens":10,"cacheCreationTokens":6,"model":"claude-haiku-4-5","reasoningTokens":400}}"""
                        : """{"jobId":"job-1","status":"completed","capability":"model-acceptance:codex:gpt-6-sol","text":"Remote summary","usage":{"inputTokens":12,"outputTokens":3,"cacheReadTokens":0,"cacheCreationTokens":0,"model":"gpt-6-sol"}}"""
                : """
                    {"jobId":"","status":"waiting","capability":"model-acceptance:codex:gpt-6-sol","error":"waiting for a host with model-acceptance:codex:gpt-6-sol"}
                    """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class LateClaimHandler(FakeTimeProvider clock, bool capacityWait = false) : HttpMessageHandler
    {
        public int Polls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body;
            if (request.Method == HttpMethod.Post)
            {
                body = """{"jobId":"job-1","status":"pending","capability":"model-acceptance:codex:gpt-6-sol"}""";
            }
            else
            {
                Polls++;
                body = capacityWait ? Polls switch
                {
                    1 or 4 => """{"jobId":"job-1","status":"claimed","capability":"model-acceptance:codex:gpt-6-sol"}""",
                    2 or 3 => """{"jobId":"job-1","status":"claimed","capability":"model-acceptance:codex:gpt-6-sol","error":"codex-sign-in-busy"}""",
                    5 => """{"jobId":"job-1","status":"completed","capability":"model-acceptance:codex:gpt-6-sol","text":"Late summary"}""",
                    _ => throw new InvalidOperationException("Unexpected extra poll."),
                } : Polls switch
                {
                    1 => """{"jobId":"job-1","status":"pending","capability":"model-acceptance:codex:gpt-6-sol"}""",
                    2 => """{"jobId":"job-1","status":"claimed","capability":"model-acceptance:codex:gpt-6-sol"}""",
                    3 => """{"jobId":"job-1","status":"completed","capability":"model-acceptance:codex:gpt-6-sol","text":"Late summary"}""",
                    _ => throw new InvalidOperationException("Unexpected extra poll."),
                };
                // The claim occurs just before the queue deadline, but its
                // response arrives just after it. Completion uses the run budget.
                clock.Advance(capacityWait ? TimeSpan.FromSeconds(Polls is 3 or 4 ? 60 : 1) : Polls switch
                {
                    1 => TimeSpan.FromMilliseconds(30_500),
                    2 => TimeSpan.FromMilliseconds(600),
                    _ => TimeSpan.FromMilliseconds(30_500),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
