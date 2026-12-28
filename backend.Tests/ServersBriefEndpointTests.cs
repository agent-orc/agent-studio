using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Management;
using AgentStudio.Operator;
using AgentStudio.Review;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5591 on the real host: runners report, the collector stores the day, the route answers.</summary>
public sealed class ServersBriefEndpointTests : IDisposable
{
    private const string Route = "/api/operator/servers/brief";
    private const string Password = "correct horse battery staple!";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "servers-brief-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        if (Directory.Exists(_root + "-keys")) Directory.Delete(_root + "-keys", true);
    }

    [Fact]
    public async Task Two_processes_of_one_machine_are_one_server_with_one_value_per_day()
    {
        await using var host = Factory();
        Report(host, "kori-coding", "kori", CapabilityProtocol.CodingExecutor, cpu: 20, disk: 40);
        Report(host, "kori-review", "kori", CapabilityProtocol.ReviewExecutor, cpu: 20, disk: 40);
        await Collect(host);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Report(host, "kori-coding", "kori", CapabilityProtocol.CodingExecutor, cpu: 40, disk: 41);
        await Collect(host);
        await Collect(host);

        var server = Server(await Read(host), "kori");
        Assert.Equal("ok", Text(server, "state"));
        Assert.Equal("Coding work of the agents and checks of finished work", Text(server, "job"));
        Assert.Equal((40, 25, 41), (server.GetProperty("processor").GetDouble(), server.GetProperty("memory").GetDouble(), server.GetProperty("disk").GetDouble()));
        Assert.Equal(0, server.GetProperty("running").GetInt32());
        Assert.Equal(JsonValueKind.Null, server.GetProperty("backup").ValueKind);
        // Nothing is filled in backwards.
        var day = Assert.Single(server.GetProperty("history").EnumerateArray());
        Assert.Equal(("2026-12-27", 30, 41), (Text(day, "day"), day.GetProperty("processor").GetDouble(), day.GetProperty("disk").GetDouble()));
    }

    [Fact]
    public async Task A_machine_that_stopped_reporting_comes_first_and_the_answer_holds_no_address()
    {
        await using var host = Factory();
        Report(host, "gate-1", "deploy@10.0.0.7", CapabilityProtocol.CodingExecutor, cpu: 20, disk: 40);
        _clock.Advance(TimeSpan.FromHours(3));
        Report(host, "kori-coding", "kori", CapabilityProtocol.CodingExecutor, cpu: 20, disk: 40);

        using var client = Client(host);
        var response = await client.GetAsync(Route);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.DoesNotContain("10.0.0.7", text);
        Assert.DoesNotContain("deploy@", text);
        Assert.DoesNotContain(_root, text);
        var silent = JsonDocument.Parse(text).RootElement.GetProperty("servers").EnumerateArray()
            .Single(server => Text(server, "sentence") == "It has not reported for three hours.");
        Assert.Equal(("warning", "Server"), (Text(silent, "state"), Text(silent, "name")));
        Assert.Equal("kori", Text(JsonDocument.Parse(text).RootElement.GetProperty("servers").EnumerateArray().Last(server => Text(server, "state") == "ok"), "id"));
    }

    [Fact]
    public async Task Only_the_machine_with_the_data_needs_a_backup()
    {
        await using var host = Factory();
        Report(host, "kori-coding", "kori", CapabilityProtocol.CodingExecutor, cpu: 20, disk: 40);
        var studio = Assert.Single((await Read(host)).GetProperty("servers").EnumerateArray(), server => server.GetProperty("backup").ValueKind != JsonValueKind.Null);
        Assert.Contains("The studio", Text(studio, "job"));
        Assert.Equal(("warning", "There is no good backup yet."), (Text(studio, "state"), Text(studio, "sentence")));

        // The same read model as the backups route: a verified backup of today.
        var service = host.Services.GetRequiredService<StudioBackupService>();
        var catalog = new BackupCatalog(service.Options.Directory);
        Directory.CreateDirectory(catalog.Directory);
        const string id = "studio-backup-one";
        var created = Now.AddHours(-1);
        File.WriteAllText(catalog.ArchivePath(id), "archive");
        catalog.Save(new(id, Path.GetFileName(catalog.ArchivePath(id)), created.ToString("O"), 7, "sha", "key", null, 1, 7,
            new(true, true, 0, false, 0, 0, 0, 0, 0, 0, [], []), new(Now.ToString("O"), "verified", "", 1)));
        var expected = service.Overview().LastGood;
        await Collect(host);
        studio = (await Read(host)).GetProperty("servers").EnumerateArray().Single(server => server.GetProperty("backup").ValueKind != JsonValueKind.Null);
        Assert.NotNull(expected);
        Assert.Equal(created, studio.GetProperty("backup").GetProperty("lastGoodAt").GetDateTime().ToUniversalTime());
        Assert.NotEqual("There is no good backup yet.", Text(studio, "sentence"));
    }

    [Fact]
    public async Task A_machine_whose_days_cannot_be_stored_stops_neither_the_others_nor_the_answer()
    {
        await using var host = Factory();
        Report(host, "a-coding", "alpha-host", CapabilityProtocol.CodingExecutor, cpu: 20, disk: 40);
        Report(host, "b-coding", "beta-host", CapabilityProtocol.CodingExecutor, cpu: 20, disk: 40);
        // A folder where the file belongs makes the write fail.
        var blocked = Path.Combine(_root, "server-history", "alpha-host.json");
        Directory.CreateDirectory(blocked);
        await Collect(host);
        var answer = await Read(host);
        Assert.Equal(40, Server(answer, "alpha-host").GetProperty("disk").GetDouble());
        Assert.Empty(Server(answer, "alpha-host").GetProperty("history").EnumerateArray());
        Assert.Single(Server(answer, "beta-host").GetProperty("history").EnumerateArray());

        Directory.Delete(blocked);
        await Collect(host);
        Assert.Single(Server(await Read(host), "alpha-host").GetProperty("history").EnumerateArray());
    }

    [Fact]
    public async Task Without_the_right_nobody_sees_a_machine()
    {
        await using var host = Factory(networked: true);
        Report(host, "kori-coding", "kori", CapabilityProtocol.CodingExecutor, cpu: 20, disk: 40);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var invite = security.InviteUser(new InviteUserRequest("viewer", "viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("alpha"))]), owner.User.Id);
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));

        using var anonymous = Client(host);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        using var reads = Client(host, viewer.SessionToken, viewer.CsrfToken);
        var restricted = await reads.GetFromJsonAsync<JsonElement>(Route);
        Assert.True(restricted.GetProperty("restricted").GetBoolean());
        Assert.Equal(0, restricted.GetProperty("servers").GetArrayLength());
        using var all = Client(host, owner.SessionToken, owner.CsrfToken);
        var full = await all.GetFromJsonAsync<JsonElement>(Route);
        Assert.False(full.TryGetProperty("restricted", out _));
        Assert.Equal("kori", Text(Server(full, "kori"), "name"));
    }

    private static async Task Collect(WebApplicationFactory<Program> host)
        => await host.Services.GetRequiredService<ServerHistoryCollector>().RefreshAsync(CancellationToken.None);

    private async Task<JsonElement> Read(WebApplicationFactory<Program> host)
    {
        // The reports are kept for some seconds.
        _clock.Advance(TimeSpan.FromSeconds(10));
        using var client = Client(host);
        return await client.GetFromJsonAsync<JsonElement>(Route);
    }

    private static JsonElement Server(JsonElement answer, string id)
        => answer.GetProperty("servers").EnumerateArray().Single(server => Text(server, "id") == id);

    private static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;

    private void Report(WebApplicationFactory<Program> host, string runner, string machine, string capability, double cpu, int disk)
    {
        var registry = host.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.RegisterWithRestartObservation(runner, new(runner, machine, "instance-" + runner, "1.0.0", TaskServerProtocol.Current,
            [capability == CapabilityProtocol.CodingExecutor ? ReviewCapabilities.CodingExecutor : ReviewCapabilities.ReviewExecutor]));
        registry.AdvertiseCapabilities(runner, new(runner, "instance-" + runner, CapabilityProtocol.CurrentSchemaVersion, Now, 180, Now.Ticks,
            [new(capability, "executor")], new(Now, cpu, 1, 1, 1, 25, 100, 0, 0, 0, 0, 4, 0,
                Filesystems: [new("runner work", "/srv/secret-path", 100 - disk, 100)])));
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, string? session = null, string? csrf = null)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        if (session is null) return client;
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        return client;
    }

    private WebApplicationFactory<Program> Factory(bool networked = false)
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            Directory.CreateDirectory(Path.Combine(_root, "projects", "alpha"));
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "alpha", ["WatchPaths:0:Path"] = Path.Combine(_root, "projects", "alpha"),
                ["TaskRepository"] = _root, ["Security:Profile"] = networked ? "networked" : "local", ["AllowedHosts"] = "*",
                ["Secrets:KeyFile"] = Path.Combine(_root + "-keys", "secrets.kek"), ["InstanceDeploy:SourceProject"] = "none",
                ["Backup:Directory"] = Path.Combine(_root + "-keys", "backups"),
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
            });
        });
}
