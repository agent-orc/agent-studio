using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace AgentStudio.Tests;

/// <summary>Starts the Studio under test on a real Kestrel listener.</summary>
internal static class KestrelTestServer
{
    /// <summary>
    /// Starts <paramref name="factory"/> on 127.0.0.1 with a port the system
    /// assigns and returns the address the server listens on.
    /// </summary>
    /// <remarks>
    /// <c>UseKestrel(0)</c> does not work here. A factory from
    /// <c>WithWebHostBuilder</c> keeps the port, but delegates <c>CreateHost</c>
    /// to the factory it came from, which applies its own unset port. Kestrel
    /// then falls back to port 5000. The options callback is applied by the
    /// derived factory itself, so an explicit endpoint reaches the server.
    /// </remarks>
    public static string StartOnFreePort(this WebApplicationFactory<Program> factory, Action<ListenOptions>? configure = null)
    {
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => configure?.Invoke(listen)));
        factory.StartServer();
        return factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }
}
