using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Review;
using AgentStudio.RunnerProtocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5439: a project change issues a new key, so it is refused while a run
/// is filed under the visible key or the storage key of the card.
/// </summary>
public sealed class ChangeProjectLiveRunTests : IDisposable
{
    private const string Id = "running-card";
    private const string Key = "SRC-7";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "change-project-live-" + Guid.NewGuid().ToString("N"));
    private string Source => Path.Combine(_root, "projects", "source");
    private string Destination => Path.Combine(_root, "projects", "destination");
    private string Folder => Path.Combine(Source, TaskStates.Progress, Id);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Live_run_refuses_the_project_change_until_the_lease_has_ended(bool underStorageKey)
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var target = Target(factory);
        var leaseKey = underStorageKey ? Card(factory).TaskKey : Key;
        var attempt = Acquire(factory, leaseKey);
        var before = File.ReadAllText(Path.Combine(Folder, "task.json"));

        var destinationBefore = DestinationEntries();

        using (var refused = await ChangeAsync(client, target))
            await AssertLiveRunAsync(refused, attempt);

        Assert.Equal(before, File.ReadAllText(Path.Combine(Folder, "task.json")));
        Assert.Equal(Key, Card(factory).Key);
        Assert.Equal(target.NextTaskKeySeq, Target(factory).NextTaskKeySeq);
        Assert.Equal(destinationBefore, DestinationEntries());

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.True(authority.RevokeRunForOperatorMove(leaseKey, attempt, "ended"));

        using var changed = await ChangeAsync(client, target);

        Assert.True(changed.StatusCode == HttpStatusCode.OK, await changed.Content.ReadAsStringAsync());
        Assert.False(Directory.Exists(Folder));
        var moved = Card(factory);
        Assert.Equal(Destination, moved.WatchPath);
        Assert.StartsWith(target.ShortCode + "-", moved.Key);
    }

    [Fact]
    public async Task A_claim_that_holds_the_gate_first_wins_against_the_project_change()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var target = Target(factory);
        Task<HttpResponseMessage> pending;
        string attempt;
        await LeaseEndpoints.ClaimGate.WaitAsync();
        try
        {
            pending = ChangeAsync(client, target);
            // A change that ignores the gate finishes inside this wait. A slow
            // host only lets the request arrive later, which still answers 409.
            await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1)));
            attempt = Acquire(factory, Key);
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }

        using var refused = await pending;

        await AssertLiveRunAsync(refused, attempt);
        Assert.True(Directory.Exists(Folder));
    }

    private static async Task AssertLiveRunAsync(HttpResponseMessage response, string attempt)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("live-run", body.RootElement.GetProperty("error").GetString());
        Assert.Equal($"{Key} has a running agent ({attempt}). Stop the run or wait until it has ended, then change the project.",
            body.RootElement.GetProperty("message").GetString());
    }

    private Task<HttpResponseMessage> ChangeAsync(HttpClient client, ProjectRecord target)
        => client.PostAsJsonAsync($"/api/tasks/{Id}/change-project?watchPath={Uri.EscapeDataString(Source)}",
            new { targetProject = target.Id });

    private string[] DestinationEntries()
        => Directory.GetFileSystemEntries(Destination, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

    private static string Acquire(WebApplicationFactory<Program> factory, string key)
    {
        var claim = factory.Services.GetRequiredService<AttemptAuthorityService>()
            .AcquireRun(key, "repo", null, "runner-a", "host-a", 120, "claim");
        Assert.Equal(AttemptWriteStatus.Accepted, claim.Status);
        return claim.RunAttempt!.AttemptId;
    }

    private static TaskInfo Card(WebApplicationFactory<Program> factory)
    {
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs().Single(task => task.Id == Id);
    }

    private ProjectRecord Target(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ProjectRegistry>()
            .EnsureProjectForStorage(Destination, "Destination", DefaultWorkspace.Id);

    private WebApplicationFactory<Program> Factory()
    {
        Directory.CreateDirectory(Destination);
        Directory.CreateDirectory(Source);
        return new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root,
                    ["WatchPaths:0:Name"] = "source",
                    ["WatchPaths:0:Path"] = Source,
                    ["WatchPaths:0:RootPath"] = Source,
                    ["WatchPaths:1:Name"] = "destination",
                    ["WatchPaths:1:Path"] = Destination,
                    ["WatchPaths:1:RootPath"] = Destination,
                }));
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
    }

    /// <summary>Starts the host, then seeds the card, so startup work cannot touch it.</summary>
    private HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = Id, key = Key, title = "Running card", state = TaskStates.Progress, order = 1, agent = "codex",
        }));
        File.WriteAllText(Path.Combine(Folder, "prompt.md"), "Brief");
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return client;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
