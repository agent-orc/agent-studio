using System.Reflection;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace AgentStudio.Tests;

/// <summary>
/// A <see cref="WebApplicationFactory{TEntryPoint}"/> whose host lives exactly as
/// long as the test that owns it (AGT-2859).
///
/// <para>The plain factory leaves three gaps that let a request outlive its
/// host and die with <see cref="ObjectDisposedException"/> on
/// <c>IServiceProvider</c> inside <c>RequestDelegateFactory.InferMetadata</c>:</para>
/// <list type="number">
///   <item>The host keeps the default <c>ConsoleLifetime</c>. It stops the
///   application on SIGINT, SIGTERM or SIGQUIT and cancels the signal so the
///   process survives. One signal to the xunit process therefore stops every
///   live test host at once while their tests are still sending requests. A
///   test host is stopped by its test, never by the process.</item>
///   <item>Routing builds its own copy of the minimal-API endpoints lazily, on
///   the first request that reaches it, and that build resolves services from
///   the host. It runs here while the host is starting, so no test request
///   ever builds endpoint metadata.</item>
///   <item>Nothing makes the host stop wait for requests still in the
///   pipeline. <see cref="InFlightRequestDrain"/> is the first hosted service
///   to stop and holds the stop until <see cref="InFlightRequestTracker"/> is
///   empty. Disposal waits for that whether the factory or the entry point's
///   own <c>app.Run()</c> stops the host.</item>
/// </list>
/// Derived factories from <c>WithWebHostBuilder</c> inherit all three, because
/// they call back into this instance's <see cref="ConfigureWebHost"/> and
/// <see cref="CreateHost"/>.
///
/// <para>A disposed factory releases its host (AGT-4719). The framework's
/// entry-point thread keeps the factory reachable until the finalizer has
/// processed that thread, and the plain factory keeps its stopped host, server
/// and clients. When the finalizer fell behind in the full run, thousands of
/// stopped hosts stayed in memory and the kernel ended the test host.</para>
/// </summary>
public class TestHostFactory : WebApplicationFactory<Program>
{
    /// <summary>Restart and lease tests can supply a directory owned by their fixture.</summary>
    public string? SharedStateRoot { get; init; }

    /// <summary>
    /// Keeps the request drain when a test needs the HTTP host but no product
    /// background worker. The drain still protects requests during disposal.
    /// Call from ConfigureTestServices after the factory's registrations.
    /// </summary>
    public static void RemoveBackgroundHostedServices(IServiceCollection services)
    {
        services.RemoveAll<IHostedService>();
        services.AddHostedService<InFlightRequestDrain>();
    }

    /// <summary>Unrouted path the start-up request uses to build the endpoints.</summary>
    public const string EndpointWarmUpPath = "/__test-host/endpoint-warm-up";

    /// <summary>Longest the host stop waits for in-flight requests, on the host's clock.</summary>
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(30);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // The optional CLI warmup runs detached from the host. A late cache
        // read can recreate agent-taskboard after the host has been disposed.
        builder.UseSetting("CodexModels:WarmupOnBoot", "false");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IHostLifetime, TestOwnedHostLifetime>();
            services.AddSingleton(provider => new InFlightRequestTracker(provider.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IStartupFilter, InFlightRequestStartupFilter>();
            // Registered last, so it is the first hosted service to stop.
            services.AddHostedService<InFlightRequestDrain>();
        });
    }

    private static readonly FieldInfo[] HostReferences = new[] { "_host", "_server", "_clients", "_derivedFactories" }
        .Select(name => typeof(WebApplicationFactory<Program>).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(WebApplicationFactory<Program>).FullName, name))
        .ToArray();

    private volatile bool _released;

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_released) return;
        _released = true;
        Release(this);
    }

    // The factory and its derived factories are disposed at this point. Their
    // Server and Services must not boot a new host, so CreateHostBuilder refuses.
    private static void Release(WebApplicationFactory<Program> factory)
    {
        if (HostReferences[3].GetValue(factory) is List<WebApplicationFactory<Program>> derived)
            foreach (var child in derived) Release(child);
        foreach (var field in HostReferences)
        {
            if (field.GetValue(factory) is System.Collections.IList list) list.Clear();
            else field.SetValue(factory, null);
        }
    }

    // Derived factories call this too, before the entry point runs.
    protected override IHostBuilder? CreateHostBuilder()
    {
        ObjectDisposedException.ThrowIf(_released, this);
        return base.CreateHostBuilder();
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // Allocate here, since each WithWebHostBuilder child starts a separate host.
        var root = SharedStateRoot is null ? TestTempRoot.Create("host") : LocalStateRoot.Ensure(SharedStateRoot);
        using var scope = LocalStateRoot.UseTestHostRoot(root);
        IHost? host = null;
        try
        {
            host = new StateHost(base.CreateHost(builder), root, SharedStateRoot is null);
            BuildEndpoints(host);
            return host;
        }
        catch
        {
            if (host is not null) host.Dispose();
            else if (SharedStateRoot is null) TestTempRoot.TryDelete(root);
            throw;
        }
    }

    // Tests also resolve lazy services directly through factory.Services, outside
    // the server's execution context. Scope that resolution to the same host.
    private sealed class StateHost(IHost host, string root, bool owned) : IHost, IAsyncDisposable
    {
        public IServiceProvider Services { get; } = new StateServices(host.Services, root);

        public Task StartAsync(CancellationToken cancellationToken) => host.StartAsync(cancellationToken);

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            using var scope = LocalStateRoot.UseTestHostRoot(root);
            await host.StopAsync(cancellationToken);
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync()
        {
            using var scope = LocalStateRoot.UseTestHostRoot(root);
            try
            {
                if (host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync();
                else host.Dispose();
            }
            finally
            {
                if (owned) TestTempRoot.TryDelete(root);
            }
        }
    }

    // Serves the host's own provider and every scope created from it. CreateScope
    // and CreateAsyncScope both ask the provider for IServiceScopeFactory.
    private sealed class StateServices(IServiceProvider services, string root) : IServiceProvider, IServiceScopeFactory
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IServiceScopeFactory)) return this;
            using var state = LocalStateRoot.UseTestHostRoot(root);
            return services.GetService(serviceType);
        }

        public IServiceScope CreateScope() => new StateScope(services.CreateScope(), root);
    }

    private sealed class StateScope(IServiceScope scope, string root) : IServiceScope, IAsyncDisposable
    {
        public IServiceProvider ServiceProvider { get; } = new StateServices(scope.ServiceProvider, root);

        public void Dispose()
        {
            using var state = LocalStateRoot.UseTestHostRoot(root);
            scope.Dispose();
        }

        // Services that are only IAsyncDisposable need the asynchronous path.
        public async ValueTask DisposeAsync()
        {
            using var state = LocalStateRoot.UseTestHostRoot(root);
            if (scope is IAsyncDisposable asyncScope) await asyncScope.DisposeAsync();
            else scope.Dispose();
        }
    }

    /// <summary>
    /// Sends one request through routing while the host is known to be alive, so
    /// the matcher and every endpoint's metadata exist before the test's first
    /// request. The answer does not matter (404 in the local profile, 401 in the
    /// networked one); a failure to build the endpoints propagates and fails
    /// the host start.
    /// </summary>
    private static void BuildEndpoints(IHost host)
    {
        var server = (TestServer)host.Services.GetRequiredService<IServer>();
        using var client = server.CreateClient();
        using var response = client.GetAsync(EndpointWarmUpPath).GetAwaiter().GetResult();
    }

    /// <summary>Host lifetime with no process-signal or console hooks.</summary>
    private sealed class TestOwnedHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class InFlightRequestStartupFilter(InFlightRequestTracker tracker) : IStartupFilter
    {
        private readonly string _root = LocalStateRoot.Resolve();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                using var state = LocalStateRoot.UseTestHostRoot(_root);
                using var _ = tracker.Enter($"{context.Request.Method} {context.Request.Path}");
                await nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class InFlightRequestDrain(InFlightRequestTracker tracker) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) =>
            tracker.DrainAsync(DrainTimeout, cancellationToken);
    }
}
