using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5515: a route change drops the refusal of the old route and keeps every other one.</summary>
public sealed class DispatchRejectionRouteChangeTests : IDisposable
{
    private const string OldKey = "model-acceptance:claude:" + ModelIds.ClaudeOpus55;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rejection-route-" + Guid.NewGuid().ToString("N"));
    private string Jobs => Path.Combine(_root, "jobs");

    [Theory]
    // The refused model is left, by provider or by model.
    [InlineData("host-capability-missing", OldKey, null, "codex", ModelIds.Gpt6Sol, true)]
    [InlineData("host-model-unavailable", OldKey, null, "claude", ModelIds.ClaudeSonnet55, true)]
    // The new route is the refused one, or nothing but its spelling changed.
    [InlineData("host-capability-missing", "model-acceptance:codex:" + ModelIds.Gpt6Sol, null, "codex", ModelIds.Gpt6Sol, false)]
    [InlineData("host-capability-missing", OldKey, null, "Claude", ModelIds.ClaudeOpus55, false)]
    // A provider refusal still holds for another model of that provider.
    [InlineData("host-capability-missing", "provider-auth:claude", null, "codex", ModelIds.Gpt6Sol, true)]
    [InlineData("capability-mismatch", "provider-auth:claude", null, "codex", ModelIds.Gpt6Sol, true)]
    [InlineData("capability-mismatch", "provider-auth:claude", null, "claude", ModelIds.ClaudeSonnet55, false)]
    [InlineData("quota-admission", null, "claude", "codex", ModelIds.Gpt6Sol, true)]
    // A hard pin the host does not accept is stored as a quota wait, so another model ends it.
    [InlineData("quota-admission", null, "claude", "claude", ModelIds.ClaudeSonnet55, true)]
    [InlineData("quota-admission", null, "claude", "claude", ModelIds.ClaudeOpus55, false)]
    [InlineData("quota-admission", null, "codex", "codex", ModelIds.Gpt6Sol, false)]
    [InlineData("quota-evidence-missing", null, null, "codex", ModelIds.Gpt6Sol, true)]
    [InlineData(ClaudeParallelCap.Code, null, null, "codex", ModelIds.Gpt6Sol, true)]
    [InlineData(ClaudeParallelCap.Code, null, null, "claude", ModelIds.ClaudeSonnet55, false)]
    [InlineData("codex-sign-in-busy", null, null, "codex", ModelIds.Gpt6Sol, false)]
    [InlineData("model-unsupported", null, null, "claude", ModelIds.ClaudeSonnet55, true)]
    // Independent of the route.
    [InlineData("capability-mismatch", "git:push", null, "codex", ModelIds.Gpt6Sol, false)]
    [InlineData("capability-mismatch", null, null, "codex", ModelIds.Gpt6Sol, false)]
    [InlineData("host-disk-pressure", null, null, "codex", ModelIds.Gpt6Sol, false)]
    [InlineData("completion-pending", null, null, "codex", ModelIds.Gpt6Sol, false)]
    public void Policy_judges_the_refusal_against_the_new_route(string code, string? capability, string? quotaCli,
        string toCli, string toModel, bool obsolete)
        => Assert.Equal(obsolete, DispatchRejectionRoutePolicy.IsObsolete(
            new() { Code = code, Capability = capability, QuotaCliType = quotaCli },
            CliTypes.Claude, ModelIds.ClaudeOpus55, toCli, toModel));

    [Fact]
    public void Policy_drops_a_codex_sign_in_refusal_when_the_card_leaves_codex()
    {
        Assert.True(DispatchRejectionRoutePolicy.IsObsolete(new() { Code = RemoteDispatchRejection.CodexSignInRequiredCode },
            CliTypes.Codex, ModelIds.Gpt6Sol, CliTypes.Claude, ModelIds.ClaudeOpus55));
        Assert.True(DispatchRejectionRoutePolicy.IsObsolete(new() { Code = RemoteDispatchRejection.CodexResultsWriteUnavailableCode },
            CliTypes.Codex, ModelIds.Gpt6Sol, CliTypes.Claude, ModelIds.ClaudeOpus55));
        Assert.False(DispatchRejectionRoutePolicy.IsObsolete(null, CliTypes.Codex, null, CliTypes.Claude, null));
    }

    [Fact]
    public async Task Route_endpoints_keep_refusals_that_do_not_belong_to_the_old_route()
    {
        string[] routes = ["route", "model", "cli-type"];
        string[] independent = ["host-disk-pressure", RemoteDispatchRejection.CompletionPendingCode];
        foreach (var route in routes)
            foreach (var code in independent)
                Seed($"{route}-{code}", CliTypes.Claude, ModelIds.ClaudeOpus55, new() { Code = code });
        Seed("thinking", CliTypes.Claude, ModelIds.ClaudeOpus55, Refusal(OldKey));
        Seed("thinking-by-route", CliTypes.Claude, ModelIds.ClaudeOpus55, Refusal(OldKey));
        Seed("other-lane", CliTypes.Claude, ModelIds.ClaudeOpus55, Refusal(OldKey), TaskStates.Preparation);
        await using var factory = Factory();
        using var client = Client(factory);

        foreach (var route in routes)
            foreach (var code in independent)
            {
                object body = route switch
                {
                    "model" => new { model = ModelIds.ClaudeSonnet55 },
                    "cli-type" => new { cliType = CliTypes.Codex },
                    _ => new { cliType = CliTypes.Codex, model = ModelIds.Gpt6Sol, thinkingLevel = "medium" },
                };
                await Put(client, $"{route}-{code}", route, body);
                Assert.NotEqual(ModelIds.ClaudeOpus55, Card($"{route}-{code}").GetProperty("model").GetString());
                Assert.Equal(code, Stored($"{route}-{code}")?.Code);
            }
        await Put(client, "thinking", "thinking-level", new { thinkingLevel = "low" });
        await Put(client, "thinking-by-route", "route",
            new { cliType = CliTypes.Claude, model = ModelIds.ClaudeOpus55, thinkingLevel = "low" });
        foreach (var id in new[] { "thinking", "thinking-by-route" })
        {
            Assert.Equal("low", Card(id).GetProperty("thinkingLevel").GetString());
            Assert.Equal(OldKey, Stored(id)?.Capability);
        }
        await Put(client, "other-lane", "model", new { model = ModelIds.ClaudeSonnet55 });
        Assert.NotNull(Stored("other-lane", TaskStates.Preparation));
    }

    [Fact]
    public async Task Project_model_migration_drops_the_refusal_of_the_old_model()
    {
        Seed("refused", CliTypes.Codex, ModelIds.Gpt56Sol, Refusal("model-acceptance:codex:" + ModelIds.Gpt56Sol));
        Seed("disk", CliTypes.Codex, ModelIds.Gpt56Sol, new() { Code = "host-disk-pressure" });
        await using var factory = Factory();
        using var client = Client(factory);
        var project = factory.Services.GetRequiredService<ProjectRegistry>()
            .EnsureProjectForStorage(Jobs, "Refusal Project", "default");

        using var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/model-migrations/apply",
            new ApplyProjectModelMigrationRequest(ModelIds.Gpt56Sol));
        response.EnsureSuccessStatusCode();

        foreach (var id in new[] { "refused", "disk" })
            Assert.Equal(ModelIds.Gpt62Sol, Card(id).GetProperty("model").GetString());
        Assert.Null(Stored("refused"));
        Assert.Null(factory.Services.GetRequiredService<TaskScannerService>().FindJob("refused", Jobs)!.RemoteDispatchRejection);
        Assert.Equal("host-disk-pressure", Stored("disk")?.Code);
    }

    private static RemoteDispatchRejection Refusal(string capability)
        => new() { Code = "host-capability-missing", Capability = capability };

    private static async Task Put(HttpClient client, string id, string route, object body)
    {
        using var response = await client.PutAsJsonAsync($"/api/tasks/{id}/{route}", body);
        Assert.True(response.IsSuccessStatusCode, $"{id} {route}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private WebApplicationFactory<Program> Factory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = "Refusal Project",
                ["WatchPaths:0:Path"] = Jobs,
                ["WatchPaths:0:RootPath"] = _root,
                ["Logging:BackendFile:LogDirectory"] = Path.Combine(_root, "logs"),
            }));
        });

    private void Seed(string id, string cliType, string model, RemoteDispatchRejection refusal, string state = TaskStates.Ready)
    {
        var folder = Path.Combine(Jobs, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = id, title = id, state, order = 1, cliType, model, modelExplicit = true,
            thinkingLevel = "high", remoteDispatchRejection = refusal,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "A refused card.");
    }

    private JsonElement Card(string id)
        => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(Jobs, TaskStates.Ready, id, "task.json")));

    private RemoteDispatchRejection? Stored(string id, string state = TaskStates.Ready)
        => RemoteDispatchRejectionStore.Read(Path.Combine(Jobs, state, id));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* A watcher may finish after the test. */ }
    }
}
