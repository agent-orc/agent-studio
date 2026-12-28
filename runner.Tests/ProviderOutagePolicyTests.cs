using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5507: one decision whether a finished call shows a provider outage, and its use on the runner.</summary>
public sealed class ProviderOutagePolicyTests
{
    private const string Answered =
        """{"type":"assistant","message":{"id":"m1","content":[{"type":"text","text":"Working on it."}]}}""" + "\n";

    [Theory]
    [InlineData("claude", "", "Failed to authenticate. API Error: 401 authentication_error", ProviderCallCauses.SignInRejected)]
    [InlineData("claude", "", "Invalid API key. Please run /login", ProviderCallCauses.SignInRejected)]
    [InlineData("claude", """{"type":"result","is_error":true,"api_error_status":429,"result":"You've hit your session limit"}""", "", ProviderCallCauses.LimitReached)]
    [InlineData("codex", """{"type":"turn.failed","error":{"message":"You've hit your usage limit."}}""", "", ProviderCallCauses.LimitReached)]
    [InlineData("claude", """{"type":"result","is_error":true,"api_error_status":529,"result":"API Error: 529 overloaded_error"}""", "", ProviderCallCauses.ProviderUnavailable)]
    [InlineData("claude", "", "API Error: 500 api_error Internal server error", ProviderCallCauses.ProviderUnavailable)]
    [InlineData("claude", "", "API Error: Unable to connect to API (ECONNREFUSED)", ProviderCallCauses.NoConnection)]
    [InlineData("codex", """{"type":"turn.failed","error":{"message":"stream disconnected before completion: error sending request"}}""", "", ProviderCallCauses.NoConnection)]
    [InlineData("claude", "", "API Error: Request timed out.", ProviderCallCauses.TimedOut)]
    public void An_unusable_provider_is_an_outage(string cli, string stdout, string stderr, string expected)
    {
        var cause = ProviderOutagePolicy.Classify(cli, 1, stdout, stderr);

        Assert.Equal(expected, cause);
        Assert.True(ProviderOutagePolicy.IsOutage(cause));
    }

    [Theory]
    [InlineData("""{"type":"result","is_error":true,"stop_reason":"max_tokens","result":"API Error: Claude's response exceeded the 512 output token maximum."}""", "", ProviderCallCauses.OutputLimitReached)]
    [InlineData("""{"type":"result","is_error":true,"subtype":"error_max_turns"}""", "", ProviderCallCauses.OutputLimitReached)]
    [InlineData("", "error: unknown option '--not-an-option'", ProviderCallCauses.Unknown)]
    [InlineData(Answered, "tool failed: curl: (7) connection refused, HTTP 503, request timed out", ProviderCallCauses.Unknown)]
    [InlineData("", "", ProviderCallCauses.Unknown)]
    [InlineData("", "Injected failure.", ProviderCallCauses.Unknown)]
    public void A_usable_provider_or_an_unknown_cause_is_not_an_outage(string stdout, string stderr, string expected)
    {
        var cause = ProviderOutagePolicy.Classify("claude", 1, stdout, stderr);

        Assert.Equal(expected, cause);
        Assert.False(ProviderOutagePolicy.IsOutage(cause));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    [InlineData(null)]
    public void An_empty_answer_is_not_an_outage(string? answer)
    {
        var cause = ProviderOutagePolicy.ForCall(true, answer, "claude", 0, "", "");

        Assert.Equal(ProviderCallCauses.InvalidAnswer, cause);
        Assert.False(ProviderOutagePolicy.IsOutage(cause));
        Assert.Equal(ProviderCallCauses.Completed, ProviderOutagePolicy.ForCall(true, "ok", "claude", 0, "", ""));
    }

    [Fact]
    public void A_time_limit_counts_only_when_the_model_never_answered()
    {
        Assert.Equal(ProviderCallCauses.TimedOut, ProviderOutagePolicy.Classify("claude", 137, "", "", timedOut: true));
        Assert.Equal(ProviderCallCauses.Stopped, ProviderOutagePolicy.Classify("claude", 137, Answered, "", timedOut: true));
    }

    [Theory]
    [InlineData(ExecutionOutcomeKind.OperatorCancellation, ProviderCallCauses.Stopped)]
    [InlineData(ExecutionOutcomeKind.HostShutdown, ProviderCallCauses.Stopped)]
    [InlineData(ExecutionOutcomeKind.LeaseLoss, ProviderCallCauses.Stopped)]
    [InlineData(ExecutionOutcomeKind.InvalidModelOrConfiguration, ProviderCallCauses.InvalidRequest)]
    [InlineData(ExecutionOutcomeKind.ProviderRejectedRequest, ProviderCallCauses.InvalidRequest)]
    [InlineData(ExecutionOutcomeKind.ProtocolInconclusive, ProviderCallCauses.InvalidAnswer)]
    public void A_stopped_run_a_wrong_argument_and_an_invalid_answer_are_not_outages(
        ExecutionOutcomeKind outcome, string expected)
    {
        var decision = ExecutionOutcomeAdapter.Classify(new("run", ExecutionAttemptKind.Coding, ExitCode: 1))
            with { Outcome = outcome };

        Assert.Equal(expected, ProviderOutagePolicy.Classify(decision));
        Assert.False(ProviderOutagePolicy.IsOutage(expected));
    }

    [Fact]
    public void A_cause_from_a_newer_host_is_unknown_and_review_evidence_without_one_shows_no_outage()
    {
        Assert.Equal(ProviderCallCauses.Unknown, ProviderCallCauses.Normalize("added-later"));
        var evidence = new ReviewCommandEvidenceDto("aspect", "aspect", "claude", [], "a", "a", "t",
            DateTime.UnixEpoch, DateTime.UnixEpoch, 1, null, "o", "e");

        Assert.Equal(ProviderCallCauses.Unknown, ProviderOutagePolicy.ForReview(evidence));
        Assert.Equal(ProviderCallCauses.Completed, ProviderOutagePolicy.ForReview(evidence with { ExitCode = 0 }));
        Assert.DoesNotContain("providerCause", JsonSerializer.Serialize(evidence, JsonSerializerOptions.Web));
    }

    // The frames a real CLI process writes, and the cause its host reports for them.
    public static TheoryData<string, int, string> ProcessOutputs => new()
    {
        { """printf '%s\n' '{"type":"result","is_error":true,"stop_reason":"max_tokens","result":"cut"}'""", 1, ProviderCallCauses.OutputLimitReached },
        { """printf '%s\n' '{"type":"result","is_error":false,"result":""}'""", 0, ProviderCallCauses.InvalidAnswer },
        { """printf '%s\n' 'Invalid API key. Please run /login' >&2""", 1, ProviderCallCauses.SignInRejected },
        { """printf '%s\n' '{"type":"result","is_error":false,"result":"ok"}'""", 0, ProviderCallCauses.Completed },
    };

    [Theory]
    [MemberData(nameof(ProcessOutputs))]
    public async Task One_shot_jobs_and_decision_jobs_report_the_cause_of_the_process_output(
        string output, int exitCode, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("provider-cause-");
        try
        {
            var options = Options(directory.FullName, CarStubCli.Write(directory.FullName,
                $"cat >/dev/null\n{output}\nexit {exitCode}"));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var handler = new JobHandler(new(Guid.NewGuid().ToString("N"), "claim-1",
                new("claude", "claude-sonnet-5", "hello", null, 20, 4096)), stop);
            using var http = new HttpClient(handler) { BaseAddress = new Uri(options.ServerUrl) };
            using var client = new TaskServerClient(http, options.RunnerId, runnerInstanceId: "instance-a");

            await new OneShotJobAdmission(options, client, _ => { }).PollAsync(stop.Token);
            await new OrchestratorDecisionJobRunner(options, client, _ => { }, _ => new(null, "generation")).RunAsync(
                new(Guid.NewGuid().ToString("N"), "claim-1", "prompt", "claude", "claude-sonnet-5", null, 60,
                    DateTime.UnixEpoch, CredentialGeneration: "generation"), default);

            Assert.Equal(expected, handler.OneShot?.Cause);
            Assert.Equal(expected, handler.Decision?.Cause);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [MemberData(nameof(ProcessOutputs))]
    public async Task Review_agents_report_the_cause_of_the_process_output(string output, int exitCode, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("review-cause-");
        try
        {
            var options = Options(directory.FullName, CarStubCli.Write(directory.FullName,
                $"cat >/dev/null\n{output}\nexit {exitCode}"));
            string Folder(string name) => Directory.CreateDirectory(Path.Combine(directory.FullName, name)).FullName;
            var lease = new ReviewLeaseDto("lease", "review", "subject", "runner-a", "instance-a", "host", 1,
                DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(2), "active", "review-cause", 25400);
            var runner = new RemoteReviewAgentCommandRunner(options, lease, Folder("repository"), Folder("artifacts"),
                Folder("home"), _ => { });

            var execution = await runner.RunAsync(new ReviewCommandDto("aspect-code-quality", "code-quality", "claude", [],
                TimeoutSeconds: 30, ExecutionKind: ReviewCommandKinds.AgentAspect, CliType: "claude",
                Model: "claude-sonnet-5", ThinkingLevel: "low", Prompt: "Review this."), default);

            Assert.True(expected == execution.Process.ProviderCause,
                $"{execution.Process.ProviderCause}: {execution.Process.StdOut} {execution.Process.StdErr}");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static RunnerOptions Options(string directory, string binary) => new()
    {
        ServerUrl = "http://task-server/", RunnerId = "runner-a", RunnerName = "runner-a", Hostname = "localhost",
        BackendName = "test", WorkDir = directory, StateDir = directory, BaseBranch = "develop",
        ClaudeCliBin = binary, CodexCliBin = "unused",
    };

    private sealed class JobHandler(OneShotJobWork work, CancellationTokenSource stop) : HttpMessageHandler
    {
        public OneShotJobCompletion? OneShot { get; private set; }
        public OrchestratorDecisionJobCompletion? Decision { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/v1/one-shot-jobs/claim":
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(work) };
                case "/api/v1/one-shot-jobs/complete":
                    OneShot = await request.Content!.ReadFromJsonAsync<OneShotJobCompletion>(ct);
                    stop.Cancel();
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(true) };
                case "/api/runner/orchestrator-decisions/complete":
                    Decision = await request.Content!.ReadFromJsonAsync<OrchestratorDecisionJobCompletion>(ct);
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { accepted = true }) };
                default:
                    throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }
    }
}
