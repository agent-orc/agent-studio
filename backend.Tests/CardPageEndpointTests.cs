using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

// clock-independent: the open card only needs a creation in the past; no assertion depends on its age.
namespace AgentStudio.Tests;

/// <summary>AGT-5866: the two reads of the card page over HTTP, with their refusals and property names.</summary>
public sealed class CardPageEndpointTests : IDisposable
{
    private const string Project = "Card page";
    private static readonly DateTime CreatedAt = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("card-page-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Cost_and_times_answer_for_an_open_card_and_refuse_an_unknown_one()
    {
        var storage = Path.Combine(_root, "card-page");
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(storage, state));
        var folder = Directory.CreateDirectory(Path.Combine(storage, TaskStates.Ready, "job-1")).FullName;
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "job-1", key = "CP-1", title = "Open card", state = TaskStates.Ready, order = 1, agent = "claude",
        }));
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "logs", "timeline.jsonl"), JsonSerializer.Serialize(new
        {
            ts = CreatedAt, kind = "prompt_created", actor = "human", summary = "Created",
            details = new Dictionary<string, string> { ["targetState"] = TaskStates.Ready },
        }) + "\n");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = storage,
                ["WatchPaths:0:RootPath"] = storage,
                ["Security:Profile"] = "local",
                ["AllowedHosts"] = "studio.test",
                ["Logging:BackendFile:LogDirectory"] = Path.Combine(_root, "logs"),
            }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        string Cost(string owner, string card) => $"/api/projects/{Uri.EscapeDataString(owner)}/token-usage/analysis/cards/{card}/cost";
        string Times(string owner, string card) => $"/api/projects/{Uri.EscapeDataString(owner)}/cycle-time/tasks/{card}";
        foreach (var path in new[] { Cost("missing", "job-1"), Cost(Project, "missing"), Times("missing", "job-1"), Times(Project, "missing") })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Cost(Project, "%20"))).StatusCode);

        var cost = await client.GetFromJsonAsync<JsonElement>(Cost(Project, "job-1"));
        Assert.False(cost.GetProperty("started").GetBoolean());
        Assert.Equal(0m, cost.GetProperty("costUsd").GetDecimal());
        Assert.Equal(JsonValueKind.Null, cost.GetProperty("costPer100LinesUsd").ValueKind);
        Assert.Equal(0, cost.GetProperty("records").GetArrayLength());
        Assert.Equal(30, cost.GetProperty("comparedDays").GetInt32());

        var times = await client.GetFromJsonAsync<JsonElement>(Times(Project, "job-1"));
        Assert.Equal(JsonValueKind.Null, times.GetProperty("task").ValueKind);
        Assert.Equal(TaskStates.Ready, times.GetProperty("state").GetString());
        var phases = times.GetProperty("phases");
        Assert.True(phases.GetProperty("open").GetBoolean());
        Assert.Equal(phases.GetProperty("seconds").GetDouble(),
            phases.GetProperty("totals").EnumerateArray().Sum(total => total.GetProperty("seconds").GetDouble()), 3);
    }
}
