using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ModelInvocationProtocolTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hosted_jobs_checkpoint_protocol_evidence_and_replay_after_delivery_failure(bool teamMember)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("model-usage-probe-");
        try
        {
            var binary = CarStubCli.Write(directory.FullName, teamMember ? """
                cat >/dev/null
                printf '%s\n' '{"type":"assistant","message":{"id":"msg_fixture_private","model":"claude-sonnet-4-5","content":[{"type":"text","text":"private-output"}],"usage":{"input_tokens":10,"output_tokens":2,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}}'
                printf '%s\n' '{"type":"result","result":"private-output","usage":{"input_tokens":10,"output_tokens":2,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}'
                """ : """
                cat >/dev/null
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"private-output"}}'
                printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":11,"output_tokens":3,"cached_input_tokens":5}}'
                """);
            var options = new RunnerOptions
            {
                ServerUrl = "http://studio", RunnerId = "runner-a", RunnerName = "runner",
                Hostname = "host-a", BackendName = "test", WorkDir = directory.FullName,
                StateDir = directory.FullName, BaseBranch = "main", ClaudeCliBin = binary, CodexCliBin = binary,
            };
            var handler = new DeliveryHandler();
            using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
            using var client = new TaskServerClient(http, options.RunnerId);
            var prompt = "private-prompt-" + Guid.NewGuid().ToString("N");
            if (teamMember)
                await new TeamMemberLeaseRunner(options, client, _ => { }).RunAsync(new("occurrence", "claim", "workspace",
                    "team-member", "role", prompt, "claude-sonnet-4-5", "low", 30, 1000, 100, false, null, null,
                    UsageGrant: "fixture-grant"), default);
            else
            {
                var job = new OrchestratorDecisionJobWork(Guid.NewGuid().ToString("N"), "claim", prompt, "codex",
                    "gpt-6-sol", "medium", 30, default, CredentialGeneration: "generation",
                    UsageGrant: "fixture-grant");
                Assert.Equal(0, await new OrchestratorDecisionJobRunner(options, client, _ => { },
                    _ => new(null, "generation")).RunAsync(job, default));
            }

            Assert.Equal(1, handler.Completions);
            var outbox = new ModelInvocationOutbox(directory.FullName, "claimed:runner-a", _ => { });
            await Assert.ThrowsAsync<TaskServerException>(() =>
                outbox.FlushAsync<ClaimedModelInvocation>(client.DeliverClaimedInvocationAsync, default));
            var reopened = new ModelInvocationOutbox(directory.FullName, "claimed:runner-a", _ => { });
            await reopened.FlushAsync<ClaimedModelInvocation>(client.DeliverClaimedInvocationAsync, default);
            await reopened.FlushAsync<ClaimedModelInvocation>(client.DeliverClaimedInvocationAsync, default);
            Assert.Equal(2, handler.Deliveries.Count);
            Assert.Equal(handler.Deliveries[0], handler.Deliveries[1]);
            var payload = handler.Deliveries[0];
            Assert.DoesNotContain(prompt, payload);
            Assert.DoesNotContain("private-output", payload);
            Assert.DoesNotContain("msg_fixture_private", payload);
            var invocation = JsonSerializer.Deserialize<ClaimedModelInvocation>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("completed", invocation.Usage.Outcome);
            Assert.Equal(teamMember ? 10 : 11, invocation.Usage.Receipt!.PromptTokens);
            Assert.Equal(teamMember ? 1 : 0, invocation.Usage.Responses.Count);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Claude_coding_worker_uses_the_fenced_capture_and_keeps_the_session_receipt()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("claude-coding-probe-");
        try
        {
            var binary = CarStubCli.Write(directory.FullName, """
                cat >/dev/null
                printf '%s\n' '{"type":"assistant","message":{"id":"msg_coding_fixture","model":"claude-sonnet-4-5","content":[{"type":"text","text":"private-coding-output"}],"usage":{"input_tokens":10,"output_tokens":2,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}}'
                printf '%s\n' '{"type":"result","result":"private-coding-output","usage":{"input_tokens":10,"output_tokens":2,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}'
                """);
            var spec = new DetachedJobSpec(binary, [], directory.FullName, "private-coding-prompt", directory.FullName,
                15, CliType: "claude", Model: "claude-sonnet-4-5", RunId: "run-fixture",
                ModelCallCapture: new(directory.FullName, "runner-a", "host-a", "project-a", "run-fixture",
                    "lease-a", "instance-a", 7));

            var result = await CarWorkerExecution.RunAsync(spec, directory.FullName, (_, _) => { },
                cleanContextUserHome: directory.FullName);

            Assert.False(result.LaunchFailed);
            Assert.False(result.TimedOut);
            var delivered = new List<CodingModelInvocation>();
            await new ModelInvocationOutbox(directory.FullName, "coding:runner-a", _ => { })
                .FlushAsync<CodingModelInvocation>((delivery, _) =>
                {
                    delivered.Add(delivery);
                    return Task.FromResult(new OneShotLedgerAck("committed"));
                }, default);
            var invocation = Assert.Single(delivered);
            Assert.Equal(7, invocation.Launch.Fence);
            Assert.Equal("run-fixture", invocation.Launch.RunId);
            Assert.Equal("session", invocation.Usage.ReceiptGranularity);
            Assert.Equal(10, invocation.Usage.Receipt!.PromptTokens);
            Assert.Single(invocation.Usage.Responses);
            Assert.DoesNotContain("private-coding", JsonSerializer.Serialize(invocation));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Opaque_session_preserves_gap_without_turn_or_response()
    {
        var checkpoints = new List<ModelInvocationUsage>();
        using var capture = new ModelInvocationCapture("gemini", (usage, _) => checkpoints.Add(usage), "session");
        capture.Started();
        capture.Observe("""{"type":"message","role":"assistant","content":"private provider text"}""");
        capture.Finish("completed");

        Assert.Equal(2, checkpoints.Count);
        Assert.Equal("interrupted", checkpoints[0].Outcome);
        Assert.Equal("session", checkpoints[1].ReceiptGranularity);
        Assert.True(checkpoints[1].ProcessStarted);
        Assert.Null(checkpoints[1].Receipt);
        Assert.Empty(checkpoints[1].Responses);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(checkpoints));
    }

    private sealed class DeliveryHandler : HttpMessageHandler
    {
        public int Completions { get; private set; }
        public List<string> Deliveries { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/complete", StringComparison.Ordinal))
            {
                Completions++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { accepted = true }) };
            }
            Assert.Equal("/api/runner/model-calls/invocations", path);
            Deliveries.Add(await request.Content!.ReadAsStringAsync(ct));
            return Deliveries.Count == 1
                ? new(HttpStatusCode.ServiceUnavailable)
                : new(HttpStatusCode.OK) { Content = JsonContent.Create(new OneShotLedgerAck("replayed")) };
        }
    }
}
