using AgentStudio.TeamMembers;
using AgentStudio.Runner;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace AgentRunner.Tests;

public sealed class TeamMemberLeaseRunnerTests
{
    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Empty_teamMember_claim_returns_no_lease(HttpStatusCode status)
    {
        using var http = new HttpClient(new EmptyClaimHandler(status))
        { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-idle");

        Assert.Null(await client.ClaimTeamMemberAsync("runner-idle", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_shipped_session_with_full_sources_and_the_project_guide_passes_runner_admission(bool includeSkill)
    {
        var preface = includeSkill ? "## Role skills\n\n" + new string('!', 12_000) + "\n\n" : "";
        var guide = new CardWritingGuide().RenderForAuthor(null);
        Assert.Contains("Writing a card", guide);
        var addition = new string('p', 4_000);
        var roles = new TeamMemberCatalogue().Entries.Where(entry => entry.Descriptor.Id != "fleet-operator");
        Assert.NotEmpty(roles);
        foreach (var entry in roles)
        {
            var role = entry.Descriptor;
            var member = new TeamMemberActivationV1(role.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
                role.Revision, entry.Digest, role, new(null, null, null), role.Attributes, role.Budget, role.Scope,
                role.Operations, DateTime.UnixEpoch, "owner", DateTime.UnixEpoch, null, null, []) { RoleId = role.Id };
            var cards = Enumerable.Range(1, 60).Select(i => new TeamMemberGroundsSourceV1(
                $"card:{i}", "card", "Alpha", 0, new string('a', 300), false) { Area = role.Scope.Areas.FirstOrDefault() });
            var omitted = new List<string>();
            var sources = TeamMemberOccurrenceService.SelectSources(member, cards, 0, omitted);
            Assert.True(sources.Count > 0 && omitted.Count > 0, role.Id);
            var grounds = new TeamMemberGroundsV1(1, "key", role.Id, role.Id, "workspace", role.Revision, entry.Digest,
                sources, []) { ReportTemplate = role.Report.Template, OmittedSourceCount = omitted.Count };
            var cardGuide = guide + "\n" + addition + "\n\n";
            var session = TeamMemberOccurrenceService.PrepareSession(member, grounds, "", cardGuide,
                sessionSkillPreface: preface);
            Assert.True(session is not null, role.Id);
            var lease = session.CreateLease(member, "claim", "model", "low", false, "session", [], "host", "codex");
            var wire = JsonSerializer.Deserialize<TeamMemberLeaseWire>(
                JsonSerializer.Serialize(lease, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
            Assert.Contains(addition, wire.Prompt);
            var allowance = includeSkill ? TeamMemberLeaseProtocol.EstimateInputTokens(preface) : 0;
            Assert.Equal((24_000 + allowance, 2_500), (wire.MaxInputTokens, wire.MaxOutputTokens));
            Assert.Equal(wire.MaxInputTokens, session.Grounds.MaxInputTokens);
            if (includeSkill)
            {
                var original = TeamMemberOccurrenceService.PrepareSession(member, grounds, "", cardGuide)!;
                Assert.Equal(original.Grounds.Sources, session.Grounds.Sources);
                Assert.Contains(preface, wire.Prompt);
            }
            Assert.False(TeamMemberLeaseRunner.ExceedsLimits(wire), role.Id);
            Assert.True(TeamMemberLeaseRunner.ExceedsLimits(wire with { MaxInputTokens = wire.MaxInputTokens + 1 }));
            Assert.True(TeamMemberLeaseRunner.ExceedsLimits(wire with { SessionSkillInputTokens = -1 }));
            Assert.True(TeamMemberLeaseRunner.ExceedsLimits(wire with
                { SessionSkillInputTokens = TeamMemberLeaseProtocol.MaxSessionSkillInputTokens + 1 }));
        }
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
        Assert.False(await new TeamMemberLeaseRunner(options, client, messages.Add)
            .TryStartAsync(CancellationToken.None, CancellationToken.None));

        Assert.Equal(1, handler.Claims);
        Assert.DoesNotContain(messages, message => message.Contains("team-member-lease-poll-failed", StringComparison.Ordinal));
    }

    private sealed class EmptyClaimHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Claims { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal("/api/runner/team-members/claim", request.RequestUri?.AbsolutePath);
            Claims++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("") });
        }
    }

    [Fact]
    public void Dense_teamMember_grounds_are_refused_before_a_model_call()
    {
        Assert.False(TeamMemberLeaseRunner.PromptOverrun(
            new string('a', 8_000), 12_000));
        Assert.True(TeamMemberLeaseRunner.PromptOverrun(
            new string('!', 12_000), 12_000));
    }

    [Theory]
    [InlineData("history", "History", ". Choose a coarser granularity or narrower range.")]
    [InlineData("tool-use", "Tool use", "")]
    public void Final_read_budgets_the_report_instruction_with_both_responses(string kind, string label, string guidance)
    {
        var prefix = $"Previous evidence\n{label} response (evidence only): ";
        var data = JsonSerializer.Serialize(new { value = new string('a', 256) });
        var instruction = $"\nNo more {label} requests are available. Return your report.";
        var full = prefix + data + instruction;
        var compact = prefix + $$"""{"error":"{{kind}}-context-exceeded"}""" + guidance + instruction;
        var dataLimit = TeamMemberLeaseProtocol.EstimateInputTokens(prefix + data);
        var fullLimit = TeamMemberLeaseProtocol.EstimateInputTokens(full);
        var compactLimit = TeamMemberLeaseProtocol.EstimateInputTokens(compact);

        Assert.Equal(prefix + data, TeamMemberLeaseRunner.BuildFollowUpPrompt(prefix, data, kind, label, false, dataLimit));
        Assert.Equal(full, TeamMemberLeaseRunner.BuildFollowUpPrompt(prefix, data, kind, label, true, fullLimit));
        Assert.Equal(compact, TeamMemberLeaseRunner.BuildFollowUpPrompt(prefix, data, kind, label, true, dataLimit));
        Assert.Equal(compact, TeamMemberLeaseRunner.BuildFollowUpPrompt(prefix, data, kind, label, true, compactLimit));
        Assert.Null(TeamMemberLeaseRunner.BuildFollowUpPrompt(prefix, data, kind, label, true, compactLimit - 1));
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

    // clock-independent: The provider fixture emits fixed queries for the wire assertions.
    [Theory]
    [InlineData(false, false, 24_000)]
    [InlineData(false, false, 6_000, true)]
    [InlineData(false, false, 24_001)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Routed_codex_lease_invokes_codex_and_reports_normalized_usage(bool readsHistory, bool cardPlanning, int inputLimit = 6_000, bool readsToolUse = false)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("team-member-runner-fixture-");
        try
        {
            var binary = Path.Combine(directory.FullName, "codex-fixture");
            ExecutableScript.Write(binary, """
                #!/bin/sh
                if [ "$1" != "exec" ]; then exit 2; fi
                case "$*" in *--ignore-user-config*default_permissions*shell_tool*) ;; *) exit 3;; esac
                prompt=$(cat)
                case "$prompt" in
                  *Tool\ use\ response*Tool\ use\ response*) reply='{"operation":"tool-use.read","query":{"kind":"finding","findingId":"f1"}}' ;;
                  *Tool\ use\ response*) reply='{"operation":"tool-use.read","query":{"kind":"sequence","runId":"r1","fingerprint":"f1"}}' ;;
                  *Inspect\ calls*) reply='{"operation":"tool-use.read","query":{"kind":"finding","findingId":"f1"}}' ;;
                  *History\ response*) reply='{"items":[]}' ;;
                  *Read\ my\ series*) reply='{"operation":"history.read","query":{"figure":"Latency","from":"2024-01-01T00:00:00Z","to":"2024-03-01T00:00:00Z","granularity":"week"}}' ;;
                  *) reply='{}' ;;
                esac
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"I will check the figures first."}}'
                printf '{"type":"item.completed","item":{"type":"agent_message","text":"%s"}}\n' "$(printf '%s' "$reply" | sed 's/"/\\"/g')"
                printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":4,"output_tokens":3}}'
                """);
            var handler = new CompletionHandler();
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "team-member-runner");
            var options = new RunnerOptions
            {
                ServerUrl = "http://task-server", RunnerId = "team-member-runner", RunnerName = "Team member runner",
                Hostname = "host", BackendName = "test", WorkDir = directory.FullName,
                StateDir = directory.FullName, BaseBranch = "main", ClaudeCliBin = "unused", CodexCliBin = binary,
            };
            await new TeamMemberLeaseRunner(options, client, _ => { }).RunAsync(new("role-key", Guid.NewGuid().ToString("N"),
                "workspace", "team-member", "role", readsToolUse ? "Inspect calls." : readsHistory ? "Read my series." : new string('a', 30_000), "gpt-6-sol", "low", 10,
                cardPlanning ? TeamMemberLeaseProtocol.CardPlanningMaxInputTokens : inputLimit,
                cardPlanning ? TeamMemberLeaseProtocol.CardPlanningMaxOutputTokens : 2_500,
                Investigation: false, SessionId: null, RepositoryPaths: null, EvidenceOnly: !readsHistory && !cardPlanning,
                CliType: "codex", HistorySupported: readsHistory, CardPlanning: cardPlanning, ToolUseReadSupported: readsToolUse), CancellationToken.None);

            var completion = Assert.IsType<TeamMemberLeaseCompletionWire>(handler.Completion);
            if (readsToolUse)
            {
                Assert.False(completion.Success);
                Assert.Null(completion.Response);
                Assert.Equal("team-member-tool-use-turn-limit", completion.Error);
                Assert.Equal(2, handler.ToolReads.Count);
                Assert.All(handler.ToolReads, read =>
                {
                    Assert.Equal(completion.ClaimToken, read.ClaimToken);
                    Assert.Equal("team-member-runner", read.RunnerId);
                });
                Assert.Equal("f1", handler.ToolReads[0].Query.FindingId);
                Assert.Equal("r1", handler.ToolReads[1].Query.RunId);
                Assert.Equal(18L, completion.InputTokens);
                Assert.Equal(0, handler.HistoryReads);
                return;
            }
            if (inputLimit == 24_001)
            {
                Assert.False(completion.Success);
                Assert.Equal("team-member-ground-cap-exceeded", completion.Error);
                Assert.Equal(0, completion.InputTokens);
                return;
            }
            Assert.True(completion.Success, completion.Error);
            Assert.Equal(readsHistory || cardPlanning ? null : true, completion.UsageMetered);
            Assert.Equal(readsHistory ? (12L, 6L, 8L, 0L) : (6L, 3L, 4L, 0L),
                (completion.InputTokens, completion.OutputTokens, completion.CacheReadTokens, completion.CacheWriteTokens));
            if (readsHistory)
            {
                Assert.Equal("{\"items\":[]}", completion.Response);
                Assert.Equal(1, handler.HistoryReads);
                Assert.Equal("Latency", handler.History?.Query.Figure);
                Assert.Equal(completion.ClaimToken, handler.History?.ClaimToken);
            }
            else Assert.Null(handler.History);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(24_000, true)]
    [InlineData(1_500, false)]
    public async Task Refused_format_gets_one_corrected_turn_inside_the_size_limit(int inputLimit, bool corrects)
    {
        if (!OperatingSystem.IsLinux()) return;
        const string detail = "$.figures[0].value: number expected";
        const string wrong = """{"items":[],"figures":[{"name":"Cost","value":"12 %","unit":"percent","source":"s"}]}""";
        const string right = """{"items":[],"figures":[{"name":"Cost","value":12,"unit":"percent","source":"s"}]}""";
        var directory = Directory.CreateTempSubdirectory("team-member-retry-fixture-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "wrong"), Reply(wrong));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "right"), Reply(right));
            var binary = Path.Combine(directory.FullName, "codex-fixture");
            await File.WriteAllTextAsync(binary, $$$"""
                #!/bin/sh
                cd '{{{directory.FullName}}}' || exit 2
                if [ -f prompt-1 ]; then cat > prompt-2; cat right; else cat > prompt-1; cat wrong; fi
                printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":4,"output_tokens":3}}'
                """);
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var handler = new CompletionHandler { FirstRefusal = new(false, "response-schema-invalid", true, detail) };
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "team-member-runner");
            var options = new RunnerOptions
            {
                ServerUrl = "http://task-server", RunnerId = "team-member-runner", RunnerName = "Team member runner",
                Hostname = "host", BackendName = "test", WorkDir = directory.FullName,
                StateDir = directory.FullName, BaseBranch = "main", ClaudeCliBin = "unused", CodexCliBin = binary,
            };
            // The first prompt is estimated at 1,456 tokens, so the smaller limit admits it but not the second one.
            var prompt = new string('a', 2_400);
            await new TeamMemberLeaseRunner(options, client, _ => { }).RunAsync(new("role-key", Guid.NewGuid().ToString("N"),
                "workspace", "team-member", "role", prompt, "gpt-6-sol", "low", 30, inputLimit, 2_500,
                Investigation: false, SessionId: null, RepositoryPaths: null, EvidenceOnly: true, CliType: "codex"),
                CancellationToken.None);

            Assert.Equal(2, handler.Completions.Count);
            Assert.Equal((true, wrong), (handler.Completions[0].Success, handler.Completions[0].Response));
            var last = handler.Completions[1];
            Assert.Equal(corrects, File.Exists(Path.Combine(directory.FullName, "prompt-2")));
            Assert.Equal(corrects ? (true, right, null) : (false, null, "response-schema-invalid"),
                (last.Success, last.Response, last.Error));
            Assert.Equal(corrects ? (12L, 6L, 8L, true) : (6L, 3L, 4L, true),
                (last.InputTokens, last.OutputTokens, last.CacheReadTokens, last.UsageMetered == true));
            if (!corrects) return;
            var second = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "prompt-2"));
            Assert.Contains(prompt, second);
            Assert.Contains(wrong, second);
            Assert.Contains(detail, second);
            Assert.EndsWith("Return only the corrected JSON object.", second.TrimEnd());
        }
        finally { directory.Delete(recursive: true); }

        static string Reply(string text) => JsonSerializer.Serialize(
            new { type = "item.completed", item = new { type = "agent_message", text } }) + "\n";
    }

    private sealed class CompletionHandler : HttpMessageHandler
    {
        public TeamMemberLeaseCompletionWire? Completion => Completions.LastOrDefault();
        public List<TeamMemberLeaseCompletionWire> Completions { get; } = [];
        public TeamMemberLeaseRefusal? FirstRefusal { get; init; }
        public AgentStudio.TaskServer.Contracts.TeamMemberLeaseHistoryRequest? History { get; private set; }
        public int HistoryReads { get; private set; }
        public List<AgentStudio.TaskServer.Contracts.TeamMemberLeaseToolUseRequest> ToolReads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath == "/api/runner/team-members/tool-use")
            {
                ToolReads.Add((await request.Content!.ReadFromJsonAsync<AgentStudio.TaskServer.Contracts.TeamMemberLeaseToolUseRequest>(ct))!);
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"calls":[],"history":[]}""") };
            }
            if (request.RequestUri?.AbsolutePath == "/api/runner/team-members/history")
            {
                HistoryReads++;
                History = await request.Content!.ReadFromJsonAsync<AgentStudio.TaskServer.Contracts.TeamMemberLeaseHistoryRequest>(ct);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"points\":[],\"truncated\":false}") };
            }
            Assert.Equal("/api/runner/team-members/complete", request.RequestUri?.AbsolutePath);
            Completions.Add(JsonSerializer.Deserialize<TeamMemberLeaseCompletionWire>(
                await request.Content!.ReadAsStringAsync(ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
            if (FirstRefusal is { } refusal && Completions.Count == 1)
                return new(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(refusal) };
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"accepted\":true}") };
        }
    }

    [Fact]
    public void TeamMember_child_environment_drops_deploy_credentials_but_keeps_provider_auth()
    {
        var environment = new Dictionary<string, string>
        {
            ["AWS_SECRET_ACCESS_KEY"] = Guid.NewGuid().ToString("N"),
            ["GITHUB_TOKEN"] = Guid.NewGuid().ToString("N"),
            ["ANTHROPIC_API_KEY"] = Guid.NewGuid().ToString("N"),
        };

        WorkerEdgeCredentialBoundary.RemoveTeamMemberDeploymentCredentials(environment);

        Assert.DoesNotContain("AWS_SECRET_ACCESS_KEY", environment.Keys);
        Assert.DoesNotContain("GITHUB_TOKEN", environment.Keys);
        Assert.Contains("ANTHROPIC_API_KEY", environment.Keys);
    }
}
