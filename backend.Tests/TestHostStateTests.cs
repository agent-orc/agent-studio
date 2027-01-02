using AgentStudio.Gates;
using AgentStudio.Improvements;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TestHostStateTests
{
    private const string ProjectId = "PROJ-5855";

    [Fact]
    public void Develop_check_runs_belong_to_one_host()
    {
        using var first = Host();
        using var second = Host();
        _ = first.Services;
        _ = second.Services;
        RecordRun(first);

        Assert.Empty(second.Services.GetRequiredService<PostMergeRunStore>().Read(ProjectId).Runs);
    }

    [Fact]
    public void Quarantines_belong_to_one_host()
    {
        using var first = Host();
        using var second = Host();
        var now = first.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var store = first.Services.GetRequiredService<TestQuarantineStore>();
        store.Start(ProjectId, new("hold", "Tests.Nightly", "repair", DateOnly.FromDateTime(now.AddDays(1).UtcDateTime),
            null, null, "held", "system", now, now.AddDays(1), "fingerprint", [], ["backend/Features/Gates"]), []);

        Assert.Single(store.Read(ProjectId).Entries);
        Assert.Empty(second.Services.GetRequiredService<TestQuarantineStore>().Read(ProjectId).Entries);
    }

    [Fact]
    public void Project_settings_belong_to_one_host()
    {
        using var first = Host();
        var settings = first.Services.GetRequiredService<ProjectSettingsService>();
        settings.SetAutoCommit(ProjectId, true);

        Assert.Contains(ProjectId, settings.GetAll().Keys);
        Assert.True(File.Exists(Path.Combine(Root(first), "agent-taskboard", "project-settings.json")));
        using var second = Host();
        Assert.DoesNotContain(ProjectId, second.Services.GetRequiredService<ProjectSettingsService>().GetAll().Keys);
    }

    [Fact]
    public async Task Derived_hosts_clean_up_their_own_state_after_disposal()
    {
        var suite = LocalStateRoot.Resolve();
        await using var parent = new TestHostFactory();
        string secondRoot;
        await using (var second = parent.WithWebHostBuilder(builder => builder.UseEnvironment("Test")))
        {
            string firstRoot;
            using (var first = parent.WithWebHostBuilder(builder => builder.UseEnvironment("Test")))
            {
                firstRoot = Root(first);
                secondRoot = Root(second);
                Assert.StartsWith(TestTempRoot.SuiteRoot + Path.DirectorySeparatorChar, firstRoot, StringComparison.Ordinal);
                Assert.NotEqual(firstRoot, secondRoot);
                Assert.True(Directory.Exists(firstRoot));
                Assert.Equal(suite, LocalStateRoot.Resolve());
            }
            Assert.False(Directory.Exists(firstRoot));
            Assert.True(Directory.Exists(secondRoot));
        }
        Assert.False(Directory.Exists(secondRoot));
    }

    [Fact]
    public void Restart_preserves_records_only_when_the_fixture_owns_the_directory()
    {
        using var shared = new TempWorkspace("restart");
        using (var first = Host(shared.Path)) RecordRun(first);

        using var restarted = Host(shared.Path);
        Assert.Equal(shared.Path, Root(restarted));
        Assert.Equal("first", Assert.Single(restarted.Services.GetRequiredService<PostMergeRunStore>().Read(ProjectId).Runs).Id);
    }

    [Fact]
    public void Hosts_can_share_a_machine_lease_explicitly()
    {
        using var shared = new TempWorkspace("leases");
        using var first = Host(shared.Path);
        using var second = Host(shared.Path);
        var scope = new BatchGateScope(ProjectId, "repository", "develop", "full", "digest", "v1");
        Assert.NotNull(first.Services.GetRequiredService<BatchGateLeaseService>().TryAcquire(scope, "owner"));
        Assert.Null(second.Services.GetRequiredService<BatchGateLeaseService>().TryAcquire(scope, "competitor"));
    }

    // The store must be one that host startup does not create, or the scope is not its first use.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_service_first_created_through_a_scope_uses_the_directory_of_its_host(bool nested)
    {
        using var host = Host();
        using var scope = host.Services.CreateScope();
        using var inner = nested ? scope.ServiceProvider.CreateScope() : null;
        var store = (inner ?? scope).ServiceProvider.GetRequiredService<ImprovementLossStore>();

        Assert.StartsWith(Root(host) + Path.DirectorySeparatorChar, store.Root, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_service_first_created_through_an_async_scope_uses_the_directory_of_its_host()
    {
        using var host = Host();
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ImprovementLossStore>();

        Assert.StartsWith(Root(host) + Path.DirectorySeparatorChar, store.Root, StringComparison.Ordinal);
    }

    private static string Root(WebApplicationFactory<Program> host) =>
        Directory.GetParent(host.Services.GetRequiredService<PostMergeRunStore>().Root)!.Parent!.FullName;

    private static void RecordRun(WebApplicationFactory<Program> host)
    {
        var store = host.Services.GetRequiredService<PostMergeRunStore>();
        var run = new PostMergeRunRecord("first", ProjectId, "nightly", new string('a', 40),
            null, null, null, 0, ["dotnet test"], [], "running", host.Services.GetRequiredService<TimeProvider>().GetUtcNow(), null);
        Assert.NotNull(store.Record(ProjectId, run));
        Assert.NotNull(store.Record(ProjectId, run with { Status = "green", FinishedAtUtc = run.StartedAtUtc,
            Verdicts = [new("dotnet test", 0, false)] }));
        Assert.Equal("first", Assert.Single(store.Read(ProjectId).Runs).Id);
    }

    private static WebApplicationFactory<Program> Host(string? sharedRoot = null) =>
        new TestHostFactory { SharedStateRoot = sharedRoot }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
}
