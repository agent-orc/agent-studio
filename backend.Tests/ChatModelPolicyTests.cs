using AgentStudio.Orchestrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// CH-10: the chat model allow-list (<c>Orchestrator:ChatModelAllowList</c>)
/// decides which CLI, model and effort a chat turn may use, and the send path
/// follows it instead of its former <c>gpt-</c> prefix check.
/// </summary>
public sealed class ChatModelPolicyTests : IDisposable
{
    // clock-independent: the refusal happens before the capture time is compared with anything.
    private readonly string _root;
    private readonly string _watchPath;

    public ChatModelPolicyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ats-chat-models-" + Guid.NewGuid().ToString("N")[..8]);
        _watchPath = Path.Combine(_root, "project-a");
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private static ChatModelAllowList Configured(Dictionary<string, string?> values)
        => ChatModelAllowList.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    [Fact]
    public void Without_configuration_the_builtin_list_allows_claude_codex_and_agy_with_a_claude_default()
    {
        var list = Configured([]);

        Assert.Equal([CliTypes.Claude, CliTypes.Codex, CliTypes.Gemini], list.Entries.Select(entry => entry.CliType));
        Assert.Equal(new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "low"), list.Default);
        Assert.Equal([ModelIds.Gpt62Sol, ModelIds.Gpt61Sol, ModelIds.Gpt6Astra, ModelIds.Gpt6Luna],
            list.Find(CliTypes.Codex)!.Models);
        Assert.Equal(["low", "medium", "high"], list.Find(CliTypes.Claude)!.ThinkingLevels);
        Assert.Equal(new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "low"),
            ChatModelPolicy.Resolve(list, null, null, null).Route);
    }

    [Fact]
    public void A_model_without_a_cli_takes_the_cli_whose_list_names_it()
    {
        var decision = ChatModelPolicy.Resolve(ChatModelAllowList.Builtin, null, ModelIds.Gpt62Sol, "high");

        Assert.Equal(new ChatModelRoute(CliTypes.Codex, ModelIds.Gpt62Sol, "high"), decision.Route);
    }

    [Fact]
    public void A_cli_without_a_model_or_effort_takes_its_first_listed_model_and_effort()
    {
        var decision = ChatModelPolicy.Resolve(ChatModelAllowList.Builtin, "codex", null, null);

        Assert.Equal(new ChatModelRoute(CliTypes.Codex, ModelIds.Gpt62Sol, "low"), decision.Route);
    }

    [Fact]
    public void Agy_names_the_gemini_cli_and_takes_no_effort()
    {
        var decision = ChatModelPolicy.Resolve(ChatModelAllowList.Builtin, "agy", "gemini-4-carbon-low", "high");

        Assert.Equal(new ChatModelRoute(CliTypes.Gemini, "gemini-4-carbon-low", null), decision.Route);
    }

    [Theory]
    [InlineData("copilot", "gpt-6.2-sol", null, "does not include the copilot CLI")]
    [InlineData("claude", "claude-opus-4-8", null, "does not include 'claude-opus-4-8' for the claude CLI")]
    [InlineData("codex", "gpt-6.2-sol", "xhigh", "does not include effort 'xhigh' for the codex CLI")]
    [InlineData(null, "gpt-5.4-mini", null, "does not include 'gpt-5.4-mini'")]
    public void A_route_outside_the_list_is_refused_with_its_reason(
        string? cli, string model, string? thinking, string reason)
    {
        var decision = ChatModelPolicy.Resolve(ChatModelAllowList.Builtin, cli, model, thinking);

        Assert.Null(decision.Route);
        Assert.Contains(reason, decision.Refusal);
    }

    [Fact]
    public void A_configured_prefix_list_replaces_the_builtin_list_and_restores_the_gpt_only_mode()
    {
        var list = Configured(new()
        {
            [$"{ChatModelAllowList.SectionKey}:codex:Models:0"] = "gpt-*",
            [$"{ChatModelAllowList.SectionKey}:codex:ThinkingLevels:0"] = "medium",
        });

        Assert.Equal(new ChatModelRoute(CliTypes.Codex, "gpt-6.3-astra", "medium"),
            ChatModelPolicy.Resolve(list, "codex", "gpt-6.3-astra", null).Route);
        Assert.Contains("does not include the claude CLI",
            ChatModelPolicy.Resolve(list, "claude", ModelIds.ClaudeOpus55, "low").Refusal);
        // The builtin Claude default is not on this list, so the default moves onto it.
        Assert.Equal(CliTypes.Codex, list.Default.CliType);
        Assert.StartsWith("gpt-", list.Default.Model);
        Assert.DoesNotContain("*", list.Default.Model);
        Assert.Equal("medium", list.Default.ThinkingLevel);
    }

    [Fact]
    public void A_configured_default_outside_the_list_falls_back_to_the_first_listed_model()
    {
        var list = Configured(new()
        {
            [$"{ChatModelAllowList.DefaultKey}:CliType"] = "claude",
            [$"{ChatModelAllowList.DefaultKey}:Model"] = "claude-opus-4-8",
        });

        Assert.Equal(new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "low"), list.Default);
    }

    [Fact]
    public void A_configured_default_on_the_list_is_used()
    {
        var list = Configured(new()
        {
            [$"{ChatModelAllowList.DefaultKey}:Model"] = ModelIds.Gpt6Luna,
            [$"{ChatModelAllowList.DefaultKey}:ThinkingLevel"] = "medium",
        });

        Assert.Equal(new ChatModelRoute(CliTypes.Codex, ModelIds.Gpt6Luna, "medium"), list.Default);
    }

    private static readonly ChatModelChoice MemberSonnet = new("claude", ModelIds.ClaudeSonnet55, "medium");
    private static readonly ChatModelChoice SwitchedLuna = new("codex", ModelIds.Gpt6Luna, "high");

    [Fact]
    public void A_conversation_switch_wins_over_the_member_chat_model()
    {
        var resolution = ChatModelPolicy.ResolveConversation(ChatModelAllowList.Builtin, SwitchedLuna, MemberSonnet);

        Assert.Equal(new ChatModelRoute(CliTypes.Codex, ModelIds.Gpt6Luna, "high"), resolution.Route);
        Assert.Equal(ChatModelSources.Conversation, resolution.Source);
    }

    [Fact]
    public void Without_a_switch_the_member_chat_model_applies()
    {
        var resolution = ChatModelPolicy.ResolveConversation(ChatModelAllowList.Builtin,
            new ChatModelChoice(null, " ", null), MemberSonnet);

        Assert.Equal(new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeSonnet55, "medium"), resolution.Route);
        Assert.Equal(ChatModelSources.Member, resolution.Source);
    }

    [Fact]
    public void A_member_without_a_chat_model_and_the_studio_chat_take_the_list_default()
    {
        var member = ChatModelPolicy.ResolveConversation(ChatModelAllowList.Builtin, null, null);
        var effortOnly = ChatModelPolicy.ResolveConversation(ChatModelAllowList.Builtin, null,
            new ChatModelChoice("claude", ModelIds.ClaudeHaiku55, null));

        Assert.Equal(new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "low"), member.Route);
        Assert.Equal(ChatModelSources.Default, member.Source);
        // A member chat model without an effort takes the default's effort on the same CLI.
        Assert.Equal(new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeHaiku55, "low"), effortOnly.Route);
    }

    [Fact]
    public void A_member_chat_model_the_list_no_longer_allows_falls_back_to_the_default()
    {
        var resolution = ChatModelPolicy.ResolveConversation(ChatModelAllowList.Builtin, null,
            new ChatModelChoice("claude", "claude-opus-4-8", "low"));

        Assert.Equal(ChatModelAllowList.Builtin.Default, resolution.Route);
        Assert.Equal(ChatModelSources.Default, resolution.Source);
        Assert.Null(resolution.Refusal);
        Assert.Contains("does not include 'claude-opus-4-8'", resolution.MemberRefusal);
    }

    [Fact]
    public void A_conversation_switch_outside_the_list_is_refused_and_not_replaced_by_the_member_model()
    {
        var resolution = ChatModelPolicy.ResolveConversation(ChatModelAllowList.Builtin,
            new ChatModelChoice("codex", ModelIds.Gpt6Luna, "xhigh"), MemberSonnet);

        Assert.Null(resolution.Route);
        Assert.Equal(ChatModelSources.Conversation, resolution.Source);
        Assert.Contains("does not include effort 'xhigh'", resolution.Refusal);
    }

    [Fact]
    public async Task A_stored_switch_runs_its_conversation_and_a_new_conversation_starts_on_the_default()
    {
        var (service, runner, sessions) = ServiceWithSessions();
        Assert.True(OrchestratorContextKey.TryParse("task:project-a/AGT-1", out var switched));
        Assert.True(OrchestratorContextKey.TryParse("task:project-a/AGT-2", out var next));
        sessions.SetChatModelOverride(switched.Value, new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeHaiku55, "high"));

        await service.SendAsync("project-a", _watchPath, new SendOrchestratorChatRequest("Hi", Attachments: null),
            null, switched, CancellationToken.None);
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeHaiku55, "high"), runner.LastCall);

        await service.SendAsync("project-a", _watchPath, new SendOrchestratorChatRequest("Hi", Attachments: null),
            null, next, CancellationToken.None);
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeOpus56, "low"), runner.LastCall);
        Assert.Null(sessions.ReadChatModelOverride(next.Value));

        // A stored switch the list no longer allows is passed over instead of refusing every send.
        sessions.SetChatModelOverride(next.Value, new ChatModelRoute(CliTypes.Claude, "claude-opus-4-8", "low"));
        var reply = await service.SendAsync("project-a", _watchPath, new SendOrchestratorChatRequest("Hi", Attachments: null),
            null, next, CancellationToken.None);
        Assert.Null(reply.ErrorMessage);
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeOpus56, "low"), runner.LastCall);

        // A model in the send body is the person's choice for that message and wins over the stored switch.
        await service.SendAsync("project-a", _watchPath, new SendOrchestratorChatRequest("Hi", Attachments: null,
            Model: ModelIds.ClaudeSonnet55, CliType: "claude"), null, switched, CancellationToken.None);
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeSonnet55, "low"), runner.LastCall);
    }

    [Fact]
    public async Task A_send_without_a_model_runs_the_claude_default_with_its_effort()
    {
        var (service, runner) = Service();

        var reply = await service.SendAsync("project-a", _watchPath,
            new SendOrchestratorChatRequest("Hi", Attachments: null), CancellationToken.None);

        Assert.Null(reply.ErrorMessage);
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeOpus56, "low"), runner.LastCall);
        Assert.Equal(CliTypes.Claude, reply.CliType);
        Assert.Equal(ModelIds.ClaudeOpus56, reply.ConfiguredModel);
        Assert.Null(runner.CodexModel);
    }

    [Fact]
    public async Task A_send_with_a_model_outside_the_list_is_refused_before_anything_is_stored_or_run()
    {
        var (service, runner) = Service();
        var request = new SendOrchestratorChatRequest("Hi", Attachments: null, Model: "claude-opus-4-8", CliType: "claude");

        var refusal = Assert.Throws<OrchestratorContextEnvelopeException>(() =>
            service.ValidateSend("project-a", request, null, new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc)));
        await Assert.ThrowsAsync<OrchestratorContextEnvelopeException>(() =>
            service.SendAsync("project-a", _watchPath, request, CancellationToken.None));

        Assert.Equal("chat-model-not-allowed", refusal.Code);
        Assert.Empty(service.Read(_watchPath));
        Assert.Null(runner.LastCall);
        Assert.Null(runner.CodexModel);
    }

    [Fact]
    public async Task A_turn_that_ran_another_model_stores_the_configured_and_the_executed_model()
    {
        var (service, runner) = Service();
        runner.CodexExecutes = (CliTypes.Claude, ModelIds.ClaudeHaiku55);

        var reply = await service.SendAsync("project-a", _watchPath,
            new SendOrchestratorChatRequest("Hi", Attachments: null, Model: ModelIds.Gpt62Sol, ThinkingLevel: "medium",
                CliType: "codex"), CancellationToken.None);

        Assert.Equal(ModelIds.Gpt62Sol, runner.CodexModel);
        var stored = Assert.Single(service.Read(_watchPath), turn => turn.Role == OrchestratorChatRoles.Orchestrator);
        Assert.Equal(ModelIds.Gpt62Sol, stored.ConfiguredModel);
        Assert.Equal(ModelIds.ClaudeHaiku55, stored.Model);
        Assert.Equal(CliTypes.Claude, stored.CliType);
        Assert.Equal(reply.Id, stored.Id);
    }

    private (OrchestratorChatService Service, RecordingRunner Runner) Service()
    {
        var (service, runner, _) = ServiceWithSessions();
        return (service, runner);
    }

    private (OrchestratorChatService Service, RecordingRunner Runner, OrchestratorSessionRegistry Sessions) ServiceWithSessions()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = "project-a",
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            })
            .Build();
        var sessionStore = new GlobalOrchestratorSessionStore(config, NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new AgentStudio.Review.SummaryGenerationService(
                NullLogger<AgentStudio.Review.SummaryGenerationService>.Instance, config));
        var runner = new RecordingRunner();
        var bootstrap = new GlobalOrchestratorBootstrap(
            NullLogger<GlobalOrchestratorBootstrap>.Instance, sessionStore, runner, scanner, config);
        var sessions = new OrchestratorSessionRegistry(config, sessionStore, NullLogger<OrchestratorSessionRegistry>.Instance);
        var service = new OrchestratorChatService(TokenTestServices.Pricing(),
            new OrchestratorChat(NullLogger<OrchestratorChat>.Instance), runner, sessionStore, bootstrap, scanner, config,
            NullLogger<OrchestratorChatService>.Instance, sessions: sessions);
        return (service, runner, sessions);
    }

    private sealed class RecordingRunner() : OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance)
    {
        public (string Cli, string? Model, string? Thinking)? LastCall { get; private set; }
        public string? CodexModel { get; private set; }
        public (string Cli, string Model)? CodexExecutes { get; set; }

        public override Task<OrchestratorDecisionResult> DecideWithCliAsync(
            string cliType, string prompt, string? model, string? thinkingLevel,
            string workingDirectory, CancellationToken ct = default)
        {
            LastCall = (cliType, model, thinkingLevel);
            return Task.FromResult(new OrchestratorDecisionResult(true, "ok", model ?? "", null, null, null)
            {
                CliType = cliType,
            });
        }

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(
            string prompt, string model, string? thinkingLevel, string workingDirectory,
            CancellationToken ct = default, string? projectName = null, string? watchPath = null)
        {
            CodexModel = model;
            var executed = CodexExecutes ?? (CliTypes.Codex, model);
            return Task.FromResult(new OrchestratorDecisionResult(true, "ok", executed.Model, null, null, null)
            {
                CliType = executed.Cli,
                ConfiguredModel = model,
            });
        }
    }
}
