using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Connector;
using AgentStudio.Docs;
using AgentStudio.Host;
using AgentStudio.Orchestrator;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Naming baseline (AGT-5002): identifiers that leave the process under an
/// Orchestrator, Runner, Quota or Workbench name. Each assertion names the
/// literal, so renaming the C# symbol stays free while a changed spelling
/// fails. Inventory: docs/naming-glossary/contract-baseline.md.
/// </summary>
public sealed class NamingContractIdentifierBaselineTests
{
    private static readonly string[] JobsHubEvents =
    [
        "runnerStatusChanged",
        "workbenchCreated",
        "workbenchUpdated",
        "workbenchStatusChanged",
        "workbenchDecisionRecorded",
        "workbenchReviewRecorded",
        "orchestratorContextChanged",
    ];

    [Fact]
    public void Pipeline_step_ids_keep_their_spelling()
    {
        Assert.Equal("post-orchestrator-review", PipelineCatalogue.OrchestratorReviewStepId);
        Assert.Equal("post-orchestrator-decision", PipelineCatalogue.OrchestratorDecisionStepId);
        Assert.Equal("post-concept-workbench-placement", PipelineCatalogue.ConceptWorkbenchPlacementStepId);
    }

    [Theory]
    [InlineData("global", "global", "global")]
    [InlineData("project:AGT", "project", "project~3AAGT")]
    [InlineData("task:AGT/AGT-5002", "task", "task~3AAGT~2FAGT-5002")]
    [InlineData("workbench:AGT/AGT-W3492", "workbench", "workbench~3AAGT~2FAGT-W3492")]
    public void Context_kinds_and_encoded_keys_keep_their_spelling(string raw, string kind, string encoded)
    {
        Assert.True(OrchestratorContextKey.TryParse(raw, out var key));
        Assert.Equal(kind, key!.Kind);
        Assert.Equal(encoded, key.Encode());
        Assert.True(OrchestratorContextKey.TryDecode(encoded, out var decoded));
        Assert.Equal(raw, decoded!.Value);
    }

    [Fact]
    public void Task_server_context_kinds_principal_kinds_and_scopes_keep_their_spelling()
    {
        Assert.Equal(("project", "task", "workbench"),
            (OrchestratorContextKinds.Project, OrchestratorContextKinds.Task, OrchestratorContextKinds.Workbench));
        Assert.Equal(("studio", "engine", "runner", "operations"),
            (TaskServerPrincipalKinds.Studio, TaskServerPrincipalKinds.Engine, TaskServerPrincipalKinds.Runner,
                TaskServerPrincipalKinds.Operations));
        Assert.Equal(("runs:claim", "runs:write", "orchestration:claim", "orchestration:write", "events:subscribe"),
            (TaskServerScopes.RunsClaim, TaskServerScopes.RunsWrite, TaskServerScopes.OrchestrationClaim,
                TaskServerScopes.OrchestrationWrite, TaskServerScopes.EventsSubscribe));
        Assert.Equal("/hubs/v1/studio", TaskServerHubProtocol.StudioHubPath);
    }

    [Fact]
    public void Remote_runner_credential_scopes_and_token_prefix_keep_their_spelling()
    {
        Assert.Equal(
            ["orchestration.write", "runner.claim", "runner.lease", "runner.logs", "runner.events", "runner.artifacts",
                "runner.completion", "runner.deploy", "runner.release", "gate.execute"],
            [RunnerScopes.Orchestration, RunnerScopes.Claim, RunnerScopes.Lease, RunnerScopes.Logs, RunnerScopes.Events,
                RunnerScopes.Artifacts, RunnerScopes.Completion, RunnerScopes.Deploy, RunnerScopes.Release, RunnerScopes.Gate]);
        Assert.Equal(("rt_pre_", "1"), (RunnerIdentity.TokenPrefix, RunnerIdentity.CurrentProtocolVersion));
    }

    [Fact]
    public void Settings_keys_bind_under_their_current_names()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OrchestratorApi:Profile"] = "connector",
            ["Runner:Id"] = "Runner-Fixture",
            ["Runner:Name"] = "runner fixture",
            ["Runner:BackendName"] = "backend-fixture",
            ["Runner:Role"] = "test-subject",
            ["Orchestration:DecisionModel:Cli"] = "claude",
            ["Orchestration:DecisionModel:Model"] = "claude-opus-5-5",
        }).Build();

        Assert.True(ConnectorProfile.IsEnabled(config));
        var identity = RunnerIdentity.Resolve(config, "host-fixture");
        Assert.Equal(("runner-fixture", "runner fixture", "backend-fixture"),
            (identity.RunnerId, identity.RunnerName, identity.BackendName));
        Assert.Equal(RunnerRole.TestSubject, RunnerRoles.ResolveFromConfig(config));
        var route = DecisionGroundsCollector.Route(config);
        Assert.Equal(("claude", "claude-opus-5-5"), (route.Cli, route.Model));
        Assert.Equal(("Quota:Mode", "Quota:DemoAnchorUtc"), (DemoQuotaSnapshots.ModeKey, DemoQuotaSnapshots.AnchorKey));
    }

    [Fact]
    public void Dossier_reference_and_hub_event_payload_keys_keep_their_spelling()
    {
        using var references = JsonDocument.Parse(JsonSerializer.Serialize(new TaskReferences { Workbenches = ["AGT-W3492"] }));
        Assert.Equal("AGT-W3492", references.RootElement.GetProperty("workbenches")[0].GetString());
        Assert.Equal("workbenches", TaskReferenceKinds.Workbenches);

        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(
            new WorkbenchHubEvent("decisionRecorded", "AGT", "naming-glossary", null, "decision-pending", DateTime.UnixEpoch),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(["type", "projectName", "workbenchId", "workbench", "previousStatus", "occurredAtUtc"],
            payload.RootElement.EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public void Dossier_notifications_reach_the_jobs_hub_under_their_event_names()
    {
        var root = Path.Combine(Path.GetTempPath(), "naming-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = root,
            }).Build();
            var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
            var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
            var hub = new RecordingHubContext();
            var broadcaster = new WorkbenchHubBroadcaster(hub,
                new WorkbenchCatalogueService(scanner, projects, new GitService(NullLogger<GitService>.Instance, scanner, config)),
                projects, NullLogger<WorkbenchHubBroadcaster>.Instance);
            var notifier = new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance);
            broadcaster.Attach(new TaskWatcherService(scanner, NullLogger<TaskWatcherService>.Instance, config), notifier);

            notifier.PublishDecisionRecorded("AGT", "naming-glossary", "decision-pending", "decided");
            notifier.PublishReviewRecorded("AGT", "naming-glossary");

            Assert.Equal(["workbenchDecisionRecorded", "workbenchStatusChanged", "workbenchReviewRecorded"], hub.Methods);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Jobs_hub_senders_and_the_frontend_client_agree_on_event_names()
    {
        var repository = RepositoryRoot();
        var senders = string.Join("\n", new[]
        {
            "backend/Host/Program.cs",
            "backend/Host/Hubs/WorkbenchHubBroadcaster.cs",
            "backend/Host/Hubs/OrchestratorContextHubBroadcaster.cs",
        }.Select(path => File.ReadAllText(Path.Combine(repository, path))));
        var client = File.ReadAllText(Path.Combine(repository, "frontend/src/app/services/jobs-hub-client.service.ts"));

        Assert.All(JobsHubEvents, name =>
        {
            Assert.Contains($"\"{name}\"", senders, StringComparison.Ordinal);
            Assert.Contains($"conn.on('{name}'", client, StringComparison.Ordinal);
        });
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "agent-taskboard.sln")))
                return directory.FullName;
        throw new InvalidOperationException("Repository root not found above the test output.");
    }

    private sealed class RecordingHubContext : IHubContext<TaskHub>
    {
        private readonly RecordingClients _clients = new();
        public List<string> Methods => _clients.Proxy.Methods;
        public IHubClients Clients => _clients;
        public IGroupManager Groups { get; } = new NoGroups();
    }

    private sealed class RecordingClients : IHubClients
    {
        public RecordingProxy Proxy { get; } = new();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }

    private sealed class RecordingProxy : IClientProxy
    {
        public List<string> Methods { get; } = [];

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Methods.Add(method);
            return Task.CompletedTask;
        }
    }

    private sealed class NoGroups : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
