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

    [Fact]
    public void Every_shipped_session_with_full_sources_and_the_project_guide_passes_runner_admission()
    {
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
            var session = TeamMemberOccurrenceService.PrepareSession(member, grounds, "", guide + "\n" + addition + "\n\n");
            Assert.True(session is not null, role.Id);
            var lease = session.CreateLease(member, "claim", "model", "low", false, "session", [], "host", "codex");
            var wire = JsonSerializer.Deserialize<TeamMemberLeaseWire>(
                JsonSerializer.Serialize(lease, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
            Assert.Contains(addition, wire.Prompt);
            Assert.Equal((24_000, 2_500), (wire.MaxInputTokens, wire.MaxOutputTokens));
            Assert.False(TeamMemberLeaseRunner.ExceedsLimits(wire), role.Id);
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

    // clock-independent: The fake provider emits a fixed history query that the test only checks on the wire.
    [Theory]
    [InlineData(false, false, 24_000)]
    [InlineData(false, false, 24_001)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Routed_codex_lease_invokes_codex_and_reports_normalized_usage(bool readsHistory, bool cardPlanning, int inputLimit = 6_000)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("team-member-runner-fixture-");
        try
        {
            var binary = Path.Combine(directory.FullName, "codex-fixture");
            await File.WriteAllTextAsync(binary, """
                #!/bin/sh
                if [ "$1" != "exec" ]; then exit 2; fi
                case "$*" in *--ignore-user-config*default_permissions*shell_tool*) ;; *) exit 3;; esac
                prompt=$(cat)
                case "$prompt" in
                  *History\ response*) reply='{"items":[]}' ;;
                  *Read\ my\ series*) reply='{"operation":"history.read","query":{"figure":"Latency","from":"2024-01-01T00:00:00Z","to":"2024-03-01T00:00:00Z","granularity":"week"}}' ;;
                  *) reply='{}' ;;
                esac
                printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"I will check the figures first."}}'
                printf '{"type":"item.completed","item":{"type":"agent_message","text":"%s"}}\n' "$(printf '%s' "$reply" | sed 's/"/\\"/g')"
                printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":4,"output_tokens":3}}'
                """);
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
                "workspace", "team-member", "role", readsHistory ? "Read my series." : new string('a', 30_000), "gpt-6-sol", "low", 10,
                cardPlanning ? TeamMemberLeaseProtocol.CardPlanningMaxInputTokens : inputLimit,
                cardPlanning ? TeamMemberLeaseProtocol.CardPlanningMaxOutputTokens : 2_500,
                Investigation: false, SessionId: null, RepositoryPaths: null, EvidenceOnly: !readsHistory && !cardPlanning,
                CliType: "codex", HistorySupported: readsHistory, CardPlanning: cardPlanning), CancellationToken.None);

            var completion = Assert.IsType<TeamMemberLeaseCompletionWire>(handler.Completion);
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

    private sealed class CompletionHandler : HttpMessageHandler
    {
        public TeamMemberLeaseCompletionWire? Completion { get; private set; }
        public AgentStudio.TaskServer.Contracts.TeamMemberLeaseHistoryRequest? History { get; private set; }
        public int HistoryReads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath == "/api/runner/team-members/history")
            {
                HistoryReads++;
                History = await request.Content!.ReadFromJsonAsync<AgentStudio.TaskServer.Contracts.TeamMemberLeaseHistoryRequest>(ct);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"points\":[],\"truncated\":false}") };
            }
            Assert.Equal("/api/runner/team-members/complete", request.RequestUri?.AbsolutePath);
            Completion = JsonSerializer.Deserialize<TeamMemberLeaseCompletionWire>(
                await request.Content!.ReadAsStringAsync(ct), new JsonSerializerOptions(JsonSerializerDefaults.Web));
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
