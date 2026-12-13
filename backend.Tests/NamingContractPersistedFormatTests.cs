using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Docs;
using AgentStudio.Orchestrator;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Naming baseline (AGT-5002): one sanitized instance of each persisted format
/// whose path or content carries an Orchestrator, Runner, Quota or Workbench
/// name, read with the current production reader. The fixtures live in
/// <c>Fixtures/naming-baseline/persisted</c> and are installed at the exact
/// store-relative path the reader resolves, so a rename that moves a path,
/// a file name or a JSON key fails here. Inventory:
/// docs/naming-glossary/contract-baseline.md.
/// </summary>
public sealed class NamingContractPersistedFormatTests : IDisposable
{
    private const string DossierChatKey = "workbench:AGT/AGT-W3492";
    private const string EncodedDossierChatKey = "workbench~3AAGT~2FAGT-W3492";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "naming-persisted-" + Guid.NewGuid().ToString("N"));
    private string Repo => Path.Combine(_root, "repo");
    private string Store => Path.Combine(_root, "store");

    [Fact]
    public void Workbench_json_descriptor_is_discovered_under_docs()
    {
        Install("dossier/workbench.json", Repo, "docs", "naming-glossary", "workbench.json");
        Install("dossier/index.html", Repo, "docs", "naming-glossary", "index.html");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = Repo,
            ["WatchPaths:0:Path"] = Path.Combine(Repo, ".orchestrator", "jobs"),
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var catalogue = new WorkbenchCatalogueService(scanner, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new GitService(NullLogger<GitService>.Instance, scanner, config));

        var item = Assert.Single(catalogue.ReadDescriptorCatalogue(Repo));

        Assert.True(item.Valid, item.Error);
        Assert.Equal("naming-glossary", item.Id);
        Assert.Equal("AGT-W3492", item.Key);
        Assert.Equal("decision-pending", item.Status);
        Assert.Equal("decision-ready", item.Phase);
        Assert.Equal(["AGT-4867"], item.SourceTaskKeys);
    }

    [Fact]
    public void Encoded_dossier_chat_key_resolves_the_stored_assistant_session()
    {
        var folder = Path.Combine(Store, ".metadata", "orchestrator-sessions", EncodedDossierChatKey);
        Install("assistant-session/session.json", folder, "session.json");
        Install("assistant-session/history.jsonl", folder, "history.jsonl");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = Store }).Build();
        var registry = new OrchestratorSessionRegistry(config,
            new GlobalOrchestratorSessionStore(config, NullLogger<GlobalOrchestratorSessionStore>.Instance),
            NullLogger<OrchestratorSessionRegistry>.Instance);

        Assert.True(OrchestratorContextKey.TryDecode(EncodedDossierChatKey, out var decoded));
        Assert.Equal(DossierChatKey, decoded!.Value);
        Assert.Equal(OrchestratorContextKey.WorkbenchKind, decoded.Kind);
        Assert.Equal(EncodedDossierChatKey, decoded.Encode());

        var session = registry.GetOrCreate(DossierChatKey);
        Assert.Equal("session-fixture-0001", session.SessionId);
        Assert.Equal("workbench", session.Kind);
        Assert.Equal("AGT", session.ProjectId);
        Assert.Equal("AGT-W3492", session.WorkbenchKey);
        Assert.Equal(4200, session.CumulativeInputTokens);
        Assert.Equal(2, session.Calls);

        // The session history has no standalone reader; its path comes from the registry and its
        // entries are indented OrchestratorSessionHistoryEntry objects read with web defaults.
        var history = registry.HistoryFilePath(decoded);
        Assert.Equal(Path.Combine(folder, OrchestratorSessionRegistry.HistoryFileName), history);
        var entry = JsonSerializer.Deserialize<OrchestratorSessionHistoryEntry>(File.ReadAllText(history),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(("turn", "turn-fixture-0001", "completed"), (entry.Kind, entry.TurnId, entry.Status));
    }

    [Fact]
    public async Task Stored_dossier_chat_is_listed_by_the_sessions_route_with_its_wire_keys()
    {
        Install("assistant-chat/context-chat.jsonl", Repo, ".orchestrator", "context-chats", EncodedDossierChatKey + ".jsonl");
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Store,
                ["WatchPaths:0:Name"] = "AGT",
                ["WatchPaths:0:RootPath"] = Repo,
                ["WatchPaths:0:Path"] = Repo,
                ["Security:Profile"] = AgentStudio.Security.SecurityProfiles.Local,
                ["AllowedHosts"] = "*",
            }));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        using var response = await client.GetAsync("/api/orchestrator/sessions");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var session = Assert.Single(json.RootElement.GetProperty("sessions").EnumerateArray(),
            entry => entry.GetProperty("contextKey").GetString() == DossierChatKey);
        Assert.Equal("workbench", session.GetProperty("kind").GetString());
        Assert.Equal("AGT", session.GetProperty("projectId").GetString());
        Assert.Equal(2, session.GetProperty("turnCount").GetInt32());
    }

    [Fact]
    public void Dossier_context_chat_transcript_is_read_by_its_encoded_key()
    {
        Install("assistant-chat/context-chat.jsonl", Repo, ".orchestrator", "context-chats", EncodedDossierChatKey + ".jsonl");
        Assert.True(OrchestratorContextKey.TryParse(DossierChatKey, out var key));

        var turns = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance).Read(Repo, key);

        Assert.Equal(["turn-user-1", "turn-reply-1"], turns.Select(turn => turn.Id));
        Assert.Equal(["user", "orchestrator"], turns.Select(turn => turn.Role));
        Assert.Equal("Dossier descriptor filename.", turns[1].Text);
    }

    [Fact]
    public void Round_journal_index_and_numbered_part_are_read()
    {
        Install("round-journal/index-v1", Repo, ".orchestrator-journal", "index-v1");
        Install("round-journal/0000000001.jsonl", Repo, ".orchestrator-journal", "0000000001.jsonl");

        var rows = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance).Read(Repo);

        Assert.Equal(["decision", "action"], rows.Select(row => row.Kind));
        Assert.Equal("AGT-5002", rows[0].JobId);
        Assert.Equal("Resumed AGT-5002", rows[1].Summary);
    }

    [Fact]
    public void Project_and_global_run_decision_sessions_are_read()
    {
        Install("run-session/orchestrator-session.json", Repo, ".orchestrator", "orchestrator-session.json");
        Install("run-session/global-orchestrator-session.json", Store, ".runtime", "global-orchestrator-session.json");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = Store }).Build();

        var project = new OrchestratorSessionStore(NullLogger<OrchestratorSessionStore>.Instance).Read(Repo);
        var global = new GlobalOrchestratorSessionStore(config, NullLogger<GlobalOrchestratorSessionStore>.Instance).Read();

        Assert.Equal(("project-session-fixture", 900L), (project?.SessionId, project?.CumulativeInputTokens ?? 0));
        Assert.Equal(("global-session-fixture", 500L), (global?.SessionId, global?.CumulativeInputTokens ?? 0));
    }

    [Fact]
    public void Provider_quota_cache_and_history_are_read()
    {
        Install("provider-quota/quota-cache.json", Store, ".runtime", "quota-cache.json");
        Install("provider-quota/quota-history-claude.jsonl", Store, ".runtime", "quota-history", "claude.jsonl");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = Store }).Build();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 11, 0, 0, TimeSpan.Zero));

        var snapshot = Assert.Single(new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Read());
        var history = new QuotaHistoryStore(config, NullLogger<QuotaHistoryStore>.Instance, clock)
            .Read("claude", new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(("claude", "subscription-fixture", "Max"), (snapshot.CliType, snapshot.SubscriptionKey, snapshot.Plan));
        Assert.Equal(["Session", "Weekly"], snapshot.Windows.Select(window => window.Label));
        Assert.Equal(41, snapshot.Windows[1].UsedPct);
        Assert.Equal([40d, 41d], history.Select(point => point.UsedPct));
        Assert.All(history, point => Assert.Equal(("Weekly", "subscription-fixture"), (point.Window, point.SubscriptionKey)));
    }

    [Fact]
    public void Workspace_budget_rules_overrides_and_audit_are_read()
    {
        Install("workspace-budget/workspace-quotas.json", Store, ".metadata", "workspace-quotas.json");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test")
                .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["TaskRepository"] = Store, ["PublicDemo:Enabled"] = "false" }))
                .ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                }));
        var quota = factory.Services.GetRequiredService<WorkspaceQuotaService>();

        Assert.True(quota.HasLimits());
        Assert.Equal(new QuotaLimits(5_000_000, 40, 2, 250, IncludeCacheReads: false), quota.Limits("workspace-fixture"));
        Assert.Equal(new QuotaLimits(1_000_000, null, null, 50), quota.Limits("workspace-fixture", "project-fixture"));
        var audit = Assert.Single(quota.Audit("workspace-fixture", "project-fixture"));
        Assert.Equal(("owner-fixture", "Release week"), (audit.Actor, audit.Reason));
    }

    private void Install(string fixture, params string[] target)
    {
        var path = Path.Combine(target);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "naming-baseline", "persisted", fixture), path);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
