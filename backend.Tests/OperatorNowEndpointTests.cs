using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5398: <c>GET /api/operator/now</c> over the real host and task folders.</summary>
public sealed partial class OperatorNowEndpointTests : IDisposable
{
    private const string Route = "/api/operator/now";
    // 11:00 in Berlin.
    private static readonly DateTime At = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "operator-now-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Days_follow_the_workspace_time_zone_and_count_archived_cards_on_the_day_they_were_finished()
    {
        WriteCard("ALPHA-1", TaskStates.Completed, new DateTime(2026, 11, 27, 22, 59, 0, DateTimeKind.Utc));
        WriteCard("ALPHA-2", TaskStates.Completed, new DateTime(2026, 11, 27, 23, 1, 0, DateTimeKind.Utc));
        // Finished on the 25th, archived today.
        var archived = WriteCard("ALPHA-3", TaskStates.Archive, At.AddHours(-1));
        LaneChange(archived, new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc), TaskStates.Completed);
        LaneChange(archived, At.AddHours(-1), TaskStates.Archive);
        WriteCard("ALPHA-4", TaskStates.Completed, At.AddDays(-9));
        // Archived without ever being finished.
        WriteCard("ALPHA-5", TaskStates.Archive, At.AddHours(-2));

        using var factory = Build();
        factory.Services.GetRequiredService<WorkspaceSettingsService>()
            .SetUsageCalendar(DefaultWorkspace.Id, "Europe/Berlin", DayOfWeek.Monday);
        using var http = Client(factory);
        // The second read answers from the remembered completion times.
        for (var read = 0; read < 2; read++)
        {
            var now = await Body(await http.GetAsync(Route));
            Assert.Equal("Europe/Berlin", (string?)now["timeZone"]);
            Assert.Equal([("2026-11-22", 0), ("2026-11-23", 0), ("2026-11-24", 0), ("2026-11-25", 1), ("2026-11-26", 0),
                ("2026-11-27", 1), ("2026-11-28", 1)],
                now["days"]!.AsArray().Select(day => ((string)day!["date"]!, (int)day["finished"]!)));
            Assert.Equal(1, (int)now["counts"]!["finishedToday"]!);
        }
    }

    [Fact]
    public async Task Counts_and_running_cards_stay_below_twenty_kilobytes()
    {
        for (var index = 1; index <= 23; index++)
            WriteCard($"ALPHA-{index}", TaskStates.Progress, At.AddMinutes(-index),
                $"Ünïcode title {index} " + new string('ä', 200), "**Short** version " + new string('ö', 900));
        WriteCard("ALPHA-30", TaskStates.Ready, At.AddHours(-1));
        WriteCard("ALPHA-31", TaskStates.AutoReview, At.AddHours(-1));

        using var factory = Build();
        using var http = Client(factory);
        using var response = await http.GetAsync(Route);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(bytes.Length < 20 * 1024, $"{bytes.Length} bytes");
        var now = JsonNode.Parse(bytes)!;
        Assert.Equal(23, (int)now["counts"]!["running"]!);
        Assert.Equal(2, (int)now["counts"]!["waiting"]!);
        Assert.Equal(1, (int)now["counts"]!["inReview"]!);
        Assert.Equal(0, (int)now["recoveries"]!);
        var running = now["running"]!.AsArray();
        Assert.Equal(20, running.Count);
        var first = running[0]!;
        Assert.Equal(("ALPHA-1", "Alpha project", "coding", 1),
            ((string)first["key"]!, (string)first["project"]!, (string)first["step"]!, (int)first["minutes"]!));
        Assert.StartsWith("Ünïcode title 1 ", (string)first["title"]!);
    }

    [Fact]
    public async Task A_source_that_cannot_be_read_is_named_and_the_rest_is_answered()
    {
        WriteCard("ALPHA-1", TaskStates.Progress, At.AddMinutes(-5));
        var state = Path.Combine(_root, "deployments", "instance", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, "{ broken");

        using var factory = Build();
        using var http = Client(factory);
        var now = await Body(await http.GetAsync(Route));
        Assert.Null(now["version"]);
        Assert.Null(now["quickChanges"]);
        Assert.Equal(["version", "quickChanges"], now["unavailable"]!.AsArray().Select(part => (string)part!));
        Assert.Equal(1, (int)now["counts"]!["running"]!);
        Assert.Equal("good", (string?)now["health"]!["state"]);
    }

    [Fact]
    public async Task A_source_that_times_out_is_a_missing_check_and_not_a_failed_route()
    {
        WriteCard("ALPHA-1", TaskStates.Progress, At.AddMinutes(-5));
        using var factory = Build(configure: services =>
            services.AddSingleton<IOperatorDecisionFactSource, TimedOutFactSource>());
        using var http = Client(factory);
        var now = await Body(await http.GetAsync(Route));
        Assert.Equal(["health"], now["unavailable"]!.AsArray().Select(part => (string)part!));
        Assert.Equal(1, (int)now["counts"]!["running"]!);
    }

    private sealed class TimedOutFactSource : IOperatorDecisionFactSource
    {
        public IReadOnlyList<string> Types => [OperatorDecisionTypes.HostDiskPressure];
        public IReadOnlyList<OperatorDecisionFact>? Collect(DateTime nowUtc) => throw new TaskCanceledException("source timeout");
    }

    [Fact]
    public async Task The_route_never_builds_the_task_index_itself()
    {
        WriteCard("ALPHA-1", TaskStates.Progress, At.AddMinutes(-5));
        using var factory = Build(scan: false);
        using var http = Client(factory);
        var published = factory.Services.GetRequiredService<TaskScannerService>().TryGetPublishedBoard();
        // Not in any published board, so only a scan by the route could show it.
        WriteCard("ALPHA-2", TaskStates.Progress, At.AddMinutes(-4));
        var now = await Body(await http.GetAsync(Route));
        Assert.DoesNotContain("ALPHA-2", now.ToJsonString());
        if (published is not null) return;
        Assert.Null(now["counts"]);
        Assert.Superset(new HashSet<string> { "counts", "days", "running" },
            now["unavailable"]!.AsArray().Select(part => (string)part!).ToHashSet());
    }

    [Fact]
    public async Task The_route_needs_the_permission_and_keeps_to_the_projects_of_the_reader()
    {
        WriteCard("ALPHA-1", TaskStates.Progress, At.AddMinutes(-5));
        using var factory = Build(networked: true);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        var invite = security.InviteUser(new InviteUserRequest("beta.viewer", "Beta", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("beta"))]), owner.User.Id);
        var other = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, "viewer password phrase!"));

        using var signedOut = Client(factory);
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.GetAsync(Route)).StatusCode);

        using var http = Client(factory, other.SessionToken, other.CsrfToken);
        var now = await Body(await http.GetAsync(Route));
        Assert.Equal(0, (int)now["counts"]!["running"]!);
        Assert.Empty(now["subscriptions"]!.AsArray());
        Assert.Null(now["recoveries"]);
        Assert.DoesNotContain("recoveries", now["unavailable"]!.AsArray().Select(part => (string)part!));
        Assert.DoesNotContain("ALPHA-1", now.ToJsonString());

        // Signed in, but no role grants project.read any more.
        foreach (var binding in security.ReadIamSnapshot().Bindings.Where(row => row.PrincipalId == other.User.Id).ToArray())
            security.RemoveBinding(binding.Id, owner.User.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(Route)).StatusCode);
    }

    private WebApplicationFactory<Program> Build(bool networked = false, bool scan = true,
        Action<IServiceCollection>? configure = null)
    {
        var store = Path.Combine(_root, "tasks");
        var repository = Path.Combine(_root, "repository");
        Directory.CreateDirectory(store);
        Directory.CreateDirectory(repository);
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = networked ? "networked" : "local",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = _root + ".kek",
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = store,
                ["WatchPaths:0:RootPath"] = repository,
                ["WatchPaths:0:RepositoryPath"] = repository,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(At))));
                configure?.Invoke(services);
            });
        });
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        // The host registers the watch path under its own name; the page shows the name a person gave.
        projects.Rename(projects.EnsureProjectForStorage(store, "alpha", DefaultWorkspace.Id).Id, "Alpha project");
        if (networked) projects.EnsureProjectForStorage(Path.Combine(_root, "beta-tasks"), "beta", DefaultWorkspace.Id);
        if (scan) factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        return factory;
    }

    private string WriteCard(string key, string state, DateTime enteredLaneAt, string? title = null, string? summary = null)
    {
        var folder = Path.Combine(_root, "tasks", state, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = title ?? key, summary, state, kind = "task", createdBy = "requester", enteredLaneAt,
            createdAt = enteredLaneAt,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Do it.");
        return folder;
    }

    private static void LaneChange(string folder, DateTime at, string to)
    {
        var path = TaskPaths.TimelineLog(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, JsonSerializer.Serialize(new TimelineEvent
        {
            Ts = at, Kind = TimelineEventKinds.LaneChanged, Summary = to, Details = new() { ["to"] = to },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n");
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {content}");
        return JsonNode.Parse(content)!;
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory, string? session = null, string? csrf = null)
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        if (session is null) return http;
        http.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        http.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        http.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return http;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        File.Delete(_root + ".kek");
    }
}
