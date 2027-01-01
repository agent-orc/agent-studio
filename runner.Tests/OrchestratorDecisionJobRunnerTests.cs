using System.Net;
using System.Net.Http.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-3063 runner-hosted shadow decision job.</summary>
public sealed class OrchestratorDecisionJobRunnerTests
{
    // clock-independent: completion mapping and admission take start and end times as data and never read "now".
    private static readonly DateTime At = new(2026, 10, 15, 8, 0, 0, DateTimeKind.Utc);
    private static readonly OrchestratorDecisionJobWork Work = new("odj_1", "claim-1", "prompt", "codex",
        "gpt-6-sol", "medium", 540, At.AddMinutes(10));

    [Fact]
    public void Codex_turn_reports_one_frame_keyed_by_thread_with_uncached_input()
    {
        var process = new ProcessResult(0, string.Join('\n',
            """{"type":"thread.started","thread_id":"thread-7"}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"{\"chosenActions\":[]}"}}""",
            """{"type":"turn.completed","usage":{"input_tokens":7000,"cached_input_tokens":6000,"output_tokens":200}}"""),
            "");
        var parsed = RemoteProjectChatRunner.ParseCodex(process, "gpt-6-sol");

        var completion = OrchestratorDecisionJobRunner.Completion(Work, "runner-one", "codex", parsed, At, At.AddSeconds(9));

        Assert.True(completion.Success);
        var frame = Assert.Single(completion.Usage);
        Assert.Equal(new DecisionUsageFrameV1("codex:thread-7", "gpt-6-sol", 1_000, 6_000, 0, 200, false), frame);
        Assert.False(completion.TransportFailure);
        Assert.Equal(("odj_1", "claim-1", "runner-one"), (completion.JobId, completion.ClaimToken, completion.RunnerId));
    }

    [Fact]
    public async Task Codex_sentence_before_the_decision_is_not_part_of_the_reply()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("decision-last-message-");
        try
        {
            var binary = CarStubCli.Write(directory.FullName, """
                cat >/dev/null
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"I will weigh the grounds."}}'
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"{\"chosenActions\":[]}"}}'
                printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":4,"output_tokens":3}}'
                """);
            var options = new RunnerOptions
            {
                ServerUrl = "http://studio", RunnerId = "runner-one", RunnerName = "runner",
                Hostname = "host", BackendName = "test", WorkDir = directory.FullName,
                StateDir = directory.FullName, BaseBranch = "main", ClaudeCliBin = "unused", CodexCliBin = binary,
            };
            var handler = new CompletionHandler();
            using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
            using var client = new TaskServerClient(http, options.RunnerId);
            var work = Work with { JobId = Guid.NewGuid().ToString("N"), CredentialGeneration = "generation" };

            Assert.Equal(0, await new OrchestratorDecisionJobRunner(options, client, _ => { },
                _ => new(null, "generation")).RunAsync(work, default));

            Assert.Equal("{\"chosenActions\":[]}", handler.Reply);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class CompletionHandler : HttpMessageHandler
    {
        public string? Reply { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/runner/orchestrator-decisions/complete", request.RequestUri?.AbsolutePath);
            Reply = (await request.Content!.ReadFromJsonAsync<OrchestratorDecisionJobCompletion>(ct))!.ResponseText;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { accepted = true }) };
        }
    }

    [Fact]
    public void Failure_without_any_usage_frame_is_a_transport_failure()
    {
        var parsed = RemoteProjectChatRunner.ParseClaude(new ProcessResult(1, "", "connection reset"), "claude-opus-5-5");

        var completion = OrchestratorDecisionJobRunner.Completion(Work, "runner-one", "claude", parsed, At, At);

        Assert.False(completion.Success);
        Assert.Empty(completion.Usage);
        Assert.True(completion.TransportFailure);
        Assert.Equal("connection reset", completion.Error);
    }

    [Fact]
    public void Prompt_beyond_the_input_envelope_is_refused_before_any_call()
    {
        var bounded = Work with { MaxInputTokens = 8_000, MaxOutputTokens = 1_000 };

        Assert.Null(OrchestratorDecisionJobRunner.PromptOverrunReason(bounded with { Prompt = new string('x', 12_000) }));
        Assert.StartsWith("call-token-cap-exceeded",
            OrchestratorDecisionJobRunner.PromptOverrunReason(bounded with { Prompt = new string('x', 14_000) }));
        Assert.StartsWith("call-token-cap-exceeded",
            OrchestratorDecisionJobRunner.PromptOverrunReason(bounded with { Prompt = new string('!', 7_000) }));
        Assert.StartsWith("call-token-cap-exceeded",
            OrchestratorDecisionJobRunner.PromptOverrunReason(bounded with { Prompt = new string('x', 64_000) }));
    }

    [Fact]
    public void Output_envelope_reaches_each_cli_through_its_native_knob()
    {
        Assert.Equal(new Dictionary<string, string> { ["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = "1000" },
            ReadOnlyCarTurn.OutputCapEnvironment("claude", 1_000));
        Assert.Null(ReadOnlyCarTurn.OutputCapEnvironment("codex", 1_000));
        // codex-cli 0.175+ rejects every -c key outside its legacy list and
        // model_max_output_tokens is not on it: "unknown configuration field
        // `model_max_output_tokens` for -c/--config" (0.177.4, 2026-12-13).
        Assert.Equal(new Dictionary<string, string> { ["model_context_window"] = "9000" },
            ReadOnlyCarTurn.DecisionCapTuning("codex", 1_000, 8_000));
        Assert.Null(ReadOnlyCarTurn.DecisionCapTuning("codex", 1_000, null));
        Assert.Null(ReadOnlyCarTurn.DecisionCapTuning("claude", 1_000, 8_000));
    }

    [Fact]
    public async Task Admission_executes_one_claimed_job_and_reports_an_empty_queue()
    {
        var executed = new List<string>();
        var claims = 0;
        var admission = new OrchestratorDecisionJobAdmission(
            _ => Task.FromResult(++claims == 1
                ? new OrchestratorDecisionJobClaimResponse(DecisionJobClaimStatuses.Claimed, Work)
                : new OrchestratorDecisionJobClaimResponse(DecisionJobClaimStatuses.Empty)),
            (work, _) => { executed.Add(work.JobId); return Task.FromResult(0); },
            _ => { });

        Assert.True(await admission.PollOnceAsync(default));
        Assert.False(await admission.PollOnceAsync(default));
        Assert.Equal(["odj_1"], executed);
    }
}
