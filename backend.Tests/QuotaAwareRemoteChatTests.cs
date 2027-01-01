using AgentStudio.Cli;
using AgentStudio.Orchestrator;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class QuotaAwareRemoteChatTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "quota-remote-chat-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("task:fallback-remote-chat/AGT-2901", false, true)]
    [InlineData("workbench:fallback-remote-chat/AGT-W43", false, true)]
    [InlineData(null, true, true)]
    [InlineData(null, true, false)]
    public async Task Chat_uses_local_fallback_only_outside_networked_profile(
        string? contextKey, bool networked, bool runnerConfigured)
    {
        const string projectName = "fallback-remote-chat";
        var watchPath = Path.Combine(_root, "projects", projectName);
        var repositoryPath = Path.Combine(_root, "repository");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(repositoryPath);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = networked ? "networked" : "local",
                ["WatchPaths:0:Name"] = projectName,
                ["WatchPaths:0:Path"] = watchPath,
                ["WatchPaths:0:RootPath"] = repositoryPath,
                ["WatchPaths:0:RepositoryPath"] = repositoryPath,
            })
            .AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();
        var settings = new ProjectSettingsService(
            NullLogger<ProjectSettingsService>.Instance, configuration);
        if (runnerConfigured)
            settings.SetExecutionRunner(projectName, "runner-offline", remoteExecutionEnabled: true);
        var projects = new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance);
        var project = projects.EnsureProjectForStorage(watchPath, projectName, "default");
        projects.AddUrl(project.Id, "repo", "https://example.invalid/fallback-remote-chat.git",
            actor: new StudioUser
            {
                Id = "usr_test_owner", Username = "test.owner", DisplayName = "Test Owner",
                Role = StudioRoles.Owner, PasswordHash = "unused",
            });
        var summaries = new SummaryGenerationService(
            NullLogger<SummaryGenerationService>.Instance, configuration);
        var scanner = new TaskScannerService(
            configuration, NullLogger<TaskScannerService>.Instance, summaries);
        var runner = new FallbackLocalRunner();
        var sessionStore = new GlobalOrchestratorSessionStore(
            configuration, NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var bootstrap = new GlobalOrchestratorBootstrap(
            NullLogger<GlobalOrchestratorBootstrap>.Instance,
            sessionStore, runner, scanner, configuration);
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(),
            NullLogger<RemoteChatWorkBroker>.Instance,
            TimeSpan.FromMilliseconds(20));
        var chat = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance);
        var service = new OrchestratorChatService(TokenTestServices.Pricing(),
            chat,
            runner, sessionStore, bootstrap, scanner, configuration,
            NullLogger<OrchestratorChatService>.Instance,
            projectSettings: settings, projects: projects, remoteWork: broker);

        OrchestratorContextKey? context = null;
        if (contextKey is not null)
            Assert.True(OrchestratorContextKey.TryParse(contextKey, out context));
        var reply = await service.SendAsync(
            projectName, watchPath,
            new SendOrchestratorChatRequest(
                "Answer briefly.", Attachments: null,
                Model: ModelIds.Gpt56Sol, ThinkingLevel: "medium"),
            clientId: null, context, CancellationToken.None);

        if (networked)
        {
            Assert.False(runner.WasCalled);
            Assert.Contains(runnerConfigured ? "unreachable" : "No remote runner is configured",
                reply.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cannot run on the Studio host", reply.ErrorMessage);
            if (runnerConfigured)
                Assert.Equal("remote", service.ResolveExecutionContext(
                    projectName, watchPath, context).ExecutionKind);
            return;
        }

        Assert.True(runner.WasCalled);
        Assert.Contains("Ran on the workstation because runner-offline was unreachable.", reply.Text);
        Assert.Contains("local reply", reply.Text);
        Assert.NotNull(reply.QueuedAt);
        Assert.NotNull(reply.StartedAt);
        Assert.NotNull(reply.FinishedAt);
        Assert.True(reply.QueuedAt <= reply.StartedAt);
        Assert.True(reply.StartedAt <= reply.FinishedAt);
        // AGT-2970: every chat kind, including a Dossier (workbench) session,
        // carries the turn metadata and persists it into its own transcript.
        var metadata = Assert.IsType<ChatTurnMetadata>(reply.Metadata);
        Assert.Equal(ModelIds.Gpt56Sol, metadata.Model);
        Assert.Equal("medium", metadata.Effort);
        Assert.Equal("local-thread", metadata.ProviderThreadId);
        Assert.Equal(Environment.MachineName, metadata.Host);
        Assert.Equal(reply.QueuedAt, metadata.QueuedAt);
        Assert.Equal(reply.StartedAt, metadata.StartedAt);
        Assert.Equal(12, metadata.InputTokens);
        Assert.Equal(3, metadata.OutputTokens);
        Assert.True(metadata.Capabilities.Tokens);
        var persisted = chat.Read(watchPath, context)
            .Single(turn => turn.Role == OrchestratorChatRoles.Orchestrator);
        Assert.Equal(metadata.ProviderThreadId, persisted.Metadata?.ProviderThreadId);
        Assert.Equal(metadata.InputTokens, persisted.Metadata?.InputTokens);
        Assert.Equal(metadata.Cost, persisted.Metadata?.Cost);
        var repository = RemoteProjectRepositoryResolver.Resolve(
            projects.FindByStorageLocation(watchPath),
            settings.Get(projectName).IntegrationBranch);
        Assert.NotNull(repository);
        var route = new RemoteChatWorkRoute(
            "runner-offline", repository.ProjectId, projectName,
            repository.RepositoryUrl, repository.DefaultBranch)
            { ContextKey = contextKey };
        Assert.Equal("local", broker.GetContext(route)?.ExecutionKind);
        Assert.Equal("local", service.ResolveExecutionContext(projectName, watchPath, context).ExecutionKind);
        if (contextKey is not null)
            Assert.Null(broker.GetContext(route with { ContextKey = null }));
    }

    [Fact]
    public async Task Remote_project_chat_claim_carries_resolved_family_and_configured_provenance()
    {
        const string projectName = "quota-remote-chat";
        const string runnerId = "runner-01";
        var watchPath = Path.Combine(_root, "projects", projectName);
        var repositoryPath = Path.Combine(_root, "repository");
        Directory.CreateDirectory(watchPath);
        Directory.CreateDirectory(repositoryPath);
        var now = new DateTime(2026, 9, 8, 7, 0, 0, DateTimeKind.Utc);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = projectName,
                ["WatchPaths:0:Path"] = watchPath,
                ["WatchPaths:0:RootPath"] = repositoryPath,
                ["WatchPaths:0:RepositoryPath"] = repositoryPath,
            })
            .AddInMemoryCollection(ChatModelTestSettings.GptOnly).Build();
        var quotaStore = new QuotaCacheStore(
            configuration,
            NullLogger<QuotaCacheStore>.Instance);
        quotaStore.Write([
            Snapshot(CliTypes.Codex, 100, now),
            Snapshot(CliTypes.Claude, 20, now),
        ]);
        var quota = new QuotaService(
            NullLogger<QuotaService>.Instance,
            [],
            configuration,
            quotaStore);
        var admission = new QuotaAdmissionService(
            quota,
            new CliQuotaCapsService(
                NullLogger<CliQuotaCapsService>.Instance,
                configuration),
            new CliQuotaFallbackService(
                configuration,
                NullLogger<CliQuotaFallbackService>.Instance,
                new ModelEquivalenceCatalog(TokenTestServices.Pricing())),
            new CliQuotaWaitPolicyService(
                NullLogger<CliQuotaWaitPolicyService>.Instance,
                configuration),
            new ProjectSettingsService(
                NullLogger<ProjectSettingsService>.Instance,
                configuration),
            new FixedTimeProvider(now));
        var settings = new ProjectSettingsService(
            NullLogger<ProjectSettingsService>.Instance,
            configuration);
        settings.SetExecutionRunner(projectName, runnerId, remoteExecutionEnabled: true);
        var projects = new ProjectRegistry(
            configuration,
            NullLogger<ProjectRegistry>.Instance);
        var project = projects.EnsureProjectForStorage(watchPath, projectName, "default");
        projects.AddUrl(project.Id, "repo", "https://example.invalid/quota-remote-chat.git");
        var summaries = new SummaryGenerationService(
            NullLogger<SummaryGenerationService>.Instance,
            configuration);
        var scanner = new TaskScannerService(
            configuration,
            NullLogger<TaskScannerService>.Instance,
            summaries);
        var runner = new UnexpectedLocalRunner();
        var sessionStore = new GlobalOrchestratorSessionStore(
            configuration,
            NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var bootstrap = new GlobalOrchestratorBootstrap(
            NullLogger<GlobalOrchestratorBootstrap>.Instance,
            sessionStore,
            runner,
            scanner,
            configuration);
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(),
            NullLogger<RemoteChatWorkBroker>.Instance);
        var service = new OrchestratorChatService(TokenTestServices.Pricing(),
            new OrchestratorChat(NullLogger<OrchestratorChat>.Instance),
            runner,
            sessionStore,
            bootstrap,
            scanner,
            configuration,
            NullLogger<OrchestratorChatService>.Instance,
            projectSettings: settings,
            projects: projects,
            remoteWork: broker,
            quotaAdmission: admission);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var send = service.SendAsync(
            projectName,
            watchPath,
            new SendOrchestratorChatRequest(
                "Inspect quota routing.",
                Attachments: null,
                Model: ModelIds.Gpt62Sol,
                ThinkingLevel: "medium"),
            timeout.Token);
        RemoteChatWorkClaimResponse claim;
        do
        {
            claim = broker.TryClaim(new RemoteChatWorkClaimRequest(
                runnerId, "runner-01", "host-01"));
            if (claim.Status == RemoteChatWorkClaimStatuses.Empty)
                await Task.Delay(10, timeout.Token);
        } while (claim.Status == RemoteChatWorkClaimStatuses.Empty);

        Assert.NotNull(claim.Work);
        Assert.Equal(CliTypes.Claude, claim.Work!.CliType);
        Assert.Equal(ModelIds.ClaudeSonnet5, claim.Work.Model);
        Assert.Equal("high", claim.Work.ThinkingLevel);
        Assert.Equal(CliTypes.Codex, claim.Work.ConfiguredCliType);
        Assert.Equal(ModelIds.Gpt62Sol, claim.Work.ConfiguredModel);
        Assert.Contains("codex", claim.Work.QuotaFallbackReason);

        Assert.True(broker.Complete(new RemoteChatWorkCompletionRequest(
            claim.Work.WorkId,
            claim.Work.ClaimToken,
            runnerId,
            true,
            "resolved reply",
            claim.Work.Model,
            null,
            null,
            new ChatExecutionContext(
                "remote", "host-01", "/runner/repo", "main", "abc", "ready", now))));
        var reply = await send;

        Assert.Equal("resolved reply", reply.Text);
        Assert.Equal(CliTypes.Claude, reply.CliType);
        Assert.Equal(ModelIds.ClaudeSonnet5, reply.Model);
        Assert.Equal(ModelIds.Gpt62Sol, reply.ConfiguredModel);
        Assert.Equal(claim.Work.QuotaFallbackReason, reply.QuotaFallbackReason);
        Assert.False(runner.WasCalled);
    }

    private static QuotaSnapshot Snapshot(string cliType, double usedPct, DateTime now) => new()
    {
        CliType = cliType,
        FetchedAt = now,
        Windows =
        [
            new QuotaWindow
            {
                Label = "Weekly",
                UsedPct = usedPct,
                ResetAt = now.AddHours(4),
            },
        ],
    };

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow);
    }

    private sealed class UnexpectedLocalRunner : OrchestratorRunner
    {
        public UnexpectedLocalRunner()
            : base(NullLogger<OrchestratorRunner>.Instance)
        {
        }

        public bool WasCalled { get; private set; }

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(
            string prompt,
            string model,
            string? thinkingLevel,
            string workingDirectory,
            CancellationToken ct = default,
            string? projectName = null,
            string? watchPath = null)
        {
            WasCalled = true;
            throw new InvalidOperationException("Remote chat unexpectedly used the local runner.");
        }
    }

    private sealed class FallbackLocalRunner : OrchestratorRunner
    {
        public FallbackLocalRunner()
            : base(NullLogger<OrchestratorRunner>.Instance) { }

        public bool WasCalled { get; private set; }

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(
            string prompt, string model, string? thinkingLevel,
            string workingDirectory, CancellationToken ct = default,
            string? projectName = null, string? watchPath = null)
        {
            WasCalled = true;
            return Task.FromResult(new OrchestratorDecisionResult(
                true, "local reply", model,
                new OrchestratorTokenUsage { Model = model, InputTokens = 12, OutputTokens = 3 },
                null, null)
            {
                CliType = CliTypes.Codex,
                ProviderThreadId = "local-thread",
            });
        }
    }
}
