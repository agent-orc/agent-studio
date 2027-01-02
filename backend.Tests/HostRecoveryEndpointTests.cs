using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Diagnostics;
using AgentStudio.Diagnostics.HostRecovery;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5350: the outage watch hands a closed outage over once, the Studio host
/// reports its services, and the operations view shows both.
/// </summary>
public sealed class HostRecoveryEndpointTests : IDisposable
{
    // clock-independent: fixed instants describe the outage the watcher saw; the server stores them as sent.
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 11, 44, 0, TimeSpan.Zero);
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "host-recovery-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Outage_record_is_stored_exactly_once_and_shows_start_end_and_duration()
    {
        using var factory = Factory(unclean: false);
        using var client = factory.CreateClient();
        var outage = Outage("a1b2c3");

        using var first = await client.PostAsJsonAsync(HostRecoveryRoutes.StudioOutages("kori"), outage);
        using var repeat = await client.PostAsJsonAsync(HostRecoveryRoutes.StudioOutages("kori"), outage);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True((await first.Content.ReadFromJsonAsync<StudioOutageHandoverResponse>())!.Recorded);
        Assert.False((await repeat.Content.ReadFromJsonAsync<StudioOutageHandoverResponse>())!.Recorded);

        using var view = JsonDocument.Parse(await client.GetStringAsync(HostRecoveryRoutes.OperationsView));
        var outages = view.RootElement.GetProperty("outages");
        var item = Assert.Single(outages.EnumerateArray());
        Assert.Equal("a1b2c3", item.GetProperty("outage").GetProperty("id").GetString());
        Assert.Equal(Start, item.GetProperty("outage").GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(Start.AddMinutes(31), item.GetProperty("outage").GetProperty("endedAt").GetDateTimeOffset());
        Assert.Equal(31 * 60, item.GetProperty("durationSeconds").GetInt64());
        Assert.False(view.RootElement.GetProperty("previousRun").GetProperty("unclean").GetBoolean());

        // The record survives an API restart.
        var reloaded = new HostRecoveryStore(HostRecoveryStore.FolderFor(factory.Services.GetRequiredService<IConfiguration>()));
        Assert.Single(reloaded.Outages());
    }

    [Fact]
    public async Task Open_or_malformed_outage_is_refused_so_the_watcher_does_not_drop_a_good_one()
    {
        using var factory = Factory(unclean: false);
        using var client = factory.CreateClient();

        using var open = await client.PostAsJsonAsync(HostRecoveryRoutes.StudioOutages("kori"), Outage("open") with { EndedAt = null });
        using var noId = await client.PostAsJsonAsync(HostRecoveryRoutes.StudioOutages("kori"), Outage(" "));

        Assert.Equal(HttpStatusCode.BadRequest, open.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noId.StatusCode);
        Assert.Empty(factory.Services.GetRequiredService<HostRecoveryStore>().Outages());
    }

    [Fact]
    public async Task After_an_unclean_stop_the_view_names_the_services_and_containers_that_do_not_run()
    {
        using var factory = Factory(unclean: true);
        using var client = factory.CreateClient();
        var report = new HostServiceReport("runner-01", Start.AddMinutes(34), Start.AddMinutes(31), "boot-1",
        [
            new HostServiceState(HostServiceKinds.Unit, "agent-studio-website.service", "failed", false, "result exit-code"),
            new HostServiceState(HostServiceKinds.Unit, "agent-runner.service", "failed", false, "exit code 4"),
            new HostServiceState(HostServiceKinds.Container, "agent-studio-api", "running (healthy)", true, null),
        ]);

        using var posted = await client.PostAsJsonAsync(HostRecoveryRoutes.HostServices("runner-01"), report);
        Assert.Equal(HttpStatusCode.NoContent, posted.StatusCode);

        using var view = JsonDocument.Parse(await client.GetStringAsync(HostRecoveryRoutes.OperationsView));
        Assert.True(view.RootElement.GetProperty("previousRun").GetProperty("unclean").GetBoolean());
        Assert.Equal("SilentKill", view.RootElement.GetProperty("previousRun").GetProperty("verdict").GetString());
        var host = Assert.Single(view.RootElement.GetProperty("hosts").EnumerateArray());
        Assert.Equal(3, host.GetProperty("checkedCount").GetInt32());
        Assert.Equal(["agent-studio-website.service", "agent-runner.service"],
            host.GetProperty("notRunning").EnumerateArray().Select(service => service.GetProperty("name").GetString()).ToArray());
    }

    [Fact]
    public void Store_failure_leaves_the_record_unaccepted_for_a_retry()
    {
        Directory.CreateDirectory(_workspace);
        var blocker = Path.Combine(_workspace, "not-a-folder");
        File.WriteAllText(blocker, "");
        var store = new HostRecoveryStore(blocker);

        Assert.ThrowsAny<IOException>(() => store.RecordOutage(Outage("x1")));
        Assert.Empty(store.Outages());
    }

    [Fact]
    public void Outage_retry_confirms_a_visible_but_unconfirmed_publication()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = new HostRecoveryStore(_workspace);
        var outage = Outage("uncertain");

        using (AtomicFilePublication.OverrideDirectoryOperationsForTests(_ => 42, _ => -1, _ => { }))
        {
            Assert.Throws<DirectoryDurabilityException>(() => store.RecordOutage(outage));
            Assert.Throws<DirectoryDurabilityException>(() => store.RecordOutage(outage));
            Assert.Throws<DirectoryDurabilityException>(() => new HostRecoveryStore(_workspace).RecordOutage(outage));
        }

        Assert.False(store.RecordOutage(outage));
        Assert.False(new HostRecoveryStore(_workspace).RecordOutage(outage));
        Assert.Single(store.Outages());
        Assert.True(store.RecordOutage(Outage("next")));
        Assert.Equal(2, new HostRecoveryStore(_workspace).Outages().Count);
    }

    [Fact]
    public void An_unreadable_store_file_is_kept_aside_instead_of_being_overwritten()
    {
        Directory.CreateDirectory(_workspace);
        File.WriteAllText(Path.Combine(_workspace, "host-recovery.json"), "{ not json");

        var store = new HostRecoveryStore(_workspace);
        Assert.Empty(store.Outages());
        Assert.True(store.RecordOutage(Outage("after")));

        Assert.Equal("{ not json", File.ReadAllText(Path.Combine(_workspace, "host-recovery.json.unreadable")));
        Assert.Single(new HostRecoveryStore(_workspace).Outages());
    }

    [Fact]
    public void Routes_use_runner_and_operator_permissions()
    {
        Assert.Equal(IamPermissions.RunnerService,
            RoutePermissionCatalog.Resolve("POST", HostRecoveryRoutes.StudioOutages("kori"))?.Permission);
        Assert.Equal(IamPermissions.RunnerService,
            RoutePermissionCatalog.Resolve("POST", HostRecoveryRoutes.HostServices("runner-01"))?.Permission);
        Assert.Equal(IamPermissions.WorkspaceOperate,
            RoutePermissionCatalog.Resolve("GET", HostRecoveryRoutes.OperationsView)?.Permission);
    }

    private static StudioOutageRecord Outage(string id) => new(id, "kori", "https://studio.example/healthz",
        Start, Start.AddMinutes(5), Start.AddMinutes(31), 31, [StudioOutageSymptoms.NoConnection], "Connection refused");

    private WebApplicationFactory<Program> Factory(bool unclean)
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:Profile"] = SecurityProfiles.Local,
                ["AllowedHosts"] = "*",
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BackendPreviousRun>();
                services.AddSingleton(new BackendPreviousRun(unclean
                    ? new PreviousRunReport(PreviousRunVerdict.SilentKill, Start.UtcDateTime.AddDays(-1), 4242, null, null)
                    : new PreviousRunReport(PreviousRunVerdict.GracefulShutdown, Start.UtcDateTime.AddDays(-1), 4242, Start.UtcDateTime, null)));
            });
        });
        _ = factory.Server;
        return factory;
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
    }
}
