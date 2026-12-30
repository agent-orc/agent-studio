using System.Runtime.CompilerServices;
using AgentStudio.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The route permission cache must not keep a stopped host's endpoints alive.
/// The other route permission tests are in backend.Tests
/// (<c>RoutePermissionInventoryTests</c>); this one forces collections.
/// </summary>
public sealed class RoutePermissionRetentionTests
{
    [Fact]
    public void Resolving_a_route_does_not_retain_its_disposed_host_delegate()
    {
        var (endpoint, delegateOwner) = ResolveTemporaryRoute();

        for (var attempt = 0; attempt < 10 && (endpoint.IsAlive || delegateOwner.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(endpoint.IsAlive, "The route permission cache retained an endpoint after its host was released.");
        Assert.False(delegateOwner.IsAlive, "The route permission cache retained the endpoint's request delegate owner.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Endpoint, WeakReference DelegateOwner) ResolveTemporaryRoute()
    {
        var owner = new object();
        var endpoint = new RouteEndpoint(context =>
        {
            GC.KeepAlive(owner);
            return Task.CompletedTask;
        }, RoutePatternFactory.Parse("/api/tasks/{jobId}"),
            0, EndpointMetadataCollection.Empty, null);
        Assert.Equal(IamPermissions.ProjectRead, RoutePermissionCatalog.Resolve(endpoint, "GET")?.Permission);
        return (new WeakReference(endpoint), new WeakReference(owner));
    }
}
