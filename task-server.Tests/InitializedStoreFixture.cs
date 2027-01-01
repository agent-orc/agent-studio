using AgentStudio.TaskServer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// Shares schema creation across the suite, while every test receives its own empty database.
/// Tests exercising fresh installation or migrations from older schemas still create a blank directory.
/// </summary>
public sealed class InitializedStoreFixture : IAsyncLifetime
{
    // The test temp root owns the template for the lifetime of the test process.
    private static readonly Lazy<string> Template = new(CreateTemplate);

    public Task InitializeAsync()
    {
        _ = Template.Value;
        return Task.CompletedTask;
    }

    internal static TempDirectory CreateInitializedDirectory()
    {
        var directory = new TempDirectory();
        SeedNewDatabase(directory.Path);
        return directory;
    }

    internal TempDirectory CreateDirectory() => CreateInitializedDirectory();

    internal static void SeedNewDatabase(string dataDirectory)
    {
        var destination = Path.Combine(dataDirectory, "task-server.db");
        if (File.Exists(destination)) return; // A restart must open the original database.
        Directory.CreateDirectory(dataDirectory);
        File.Copy(Template.Value, destination);
    }

    private static string CreateTemplate()
    {
        var directory = new TempDirectory();
        var store = new TaskServerStore(Options.Create(new TaskServerOptions
        {
            DataDirectory = directory.Path,
        }), new ManualTimeProvider(DateTimeOffset.UnixEpoch));
        store.InitializeAsync().GetAwaiter().GetResult();

        // The real startup creates a fresh identity in every copied database.
        // Close the non-pooled connection before any test can copy the file.
        using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM meta WHERE key IN ('server_id', 'installation_id', 'installation_created_at');";
        command.ExecuteNonQuery();
        return store.DatabasePath;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

/// <summary>
/// For endpoint tests that exercise an installed server. Each host still runs
/// the normal startup and owns its database, options and services.
/// </summary>
internal abstract class InitializedTaskServerFactory : WebApplicationFactory<Program>
{
    protected InitializedTaskServerFactory(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        InitializedStoreFixture.SeedNewDatabase(dataDirectory);
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            // These endpoint fixtures drive the services under test explicitly.
            // Keep registration/hosting and synchronous Program startup intact,
            // but prevent unrelated periodic maintenance racing their assertions.
            // Visibility refresh and the routing publisher are kept because some
            // HTTP tests exercise their integration with the endpoint services.
            foreach (var registration in services.Where(registration =>
                registration.ServiceType == typeof(IHostedService)
                && registration.ImplementationType is { } implementation
                && typeof(BackgroundService).IsAssignableFrom(implementation)
                && implementation != typeof(GitHubAppVisibilityRefreshService)
                && implementation != typeof(ModelRouteExecutionPublisher)).ToArray())
                services.Remove(registration);
        });
        return base.CreateHost(builder);
    }

    protected string DataDirectory { get; }
}
