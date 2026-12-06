using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using Anthropic;
using Xunit;

namespace AgentStudio.OrchestratorEngine.Tests;

public sealed class BatchAdvisorModelUsageTests
{
    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task Provider_response_is_one_request_and_keeps_private_content_out_of_usage(string cli)
    {
        const string openAi = """
            {"id":"resp_private","model":"gpt-6-sol","status":"completed","service_tier":"default",
             "usage":{"input_tokens":20,"input_tokens_details":{"cached_tokens":7},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":2}},
             "output":[{"type":"message","content":[{"type":"output_text","text":"private-answer"}]}]}
            """;
        const string anthropic = """
            {"id":"msg_private","type":"message","role":"assistant","model":"claude-sonnet-4-5","stop_reason":"end_turn","stop_sequence":null,
             "usage":{"input_tokens":13,"cache_read_input_tokens":7,"cache_creation_input_tokens":0,"output_tokens":5,"service_tier":"standard"},
             "content":[{"type":"text","text":"private-answer"}]}
            """;
        var token = Guid.NewGuid().ToString("N");
        using var http = new HttpClient(new Resp(cli == "claude" ? anthropic : openAi));
        using var sdk = new AnthropicClient { ApiKey = token, HttpClient = http };
        IBatchAdvisorModel advisor = cli == "claude"
            ? new AnthropicBatchAdvisorModel(sdk)
            : new OpenAiBatchAdvisorModel(new EngineOptions
            {
                ServerUrl = "http://task-server", ClientId = "engine", AdvisorOpenAiCredential = token,
            }, http);
        var checkpoints = new List<ModelInvocationUsage>();
        using var capture = new ModelInvocationCapture(cli, (usage, _) => checkpoints.Add(usage));

        Assert.Equal("private-answer", await advisor.AskAsync("fixture-model", "private-prompt", default, capture));
        capture.Finish("completed");

        var saved = checkpoints[^1];
        var response = Assert.Single(saved.Responses);
        Assert.True(response.SingleRequest);
        Assert.Equal(13, response.FreshInput);
        Assert.Equal(7, response.CachedInput);
        Assert.Equal(5, response.Output);
        Assert.Equal("standard", response.ServiceTier);
        Assert.NotNull(response.RequestStartedAtMs);
        Assert.Null(saved.Receipt);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(saved));
    }

    private sealed class Resp(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
