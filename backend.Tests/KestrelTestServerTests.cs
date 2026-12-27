using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5516: real test servers never compete for Kestrel's default port 5000.</summary>
public sealed class KestrelTestServerTests : IDisposable
{
    private const int KestrelDefaultPort = 5000;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kestrel-test-server-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Two_servers_start_side_by_side_while_the_default_port_is_occupied()
    {
        using var occupant = OccupyDefaultPort();
        await using var first = Factory("first");
        await using var second = Factory("second");

        var addresses = await Task.WhenAll(
            Task.Run(() => first.StartOnFreePort()),
            Task.Run(() => second.StartOnFreePort()));

        var ports = addresses.Select(address => new Uri(address).Port).ToArray();
        Assert.NotEqual(ports[0], ports[1]);
        Assert.DoesNotContain(KestrelDefaultPort, ports);
        using var http = new HttpClient();
        foreach (var address in addresses)
        {
            Assert.StartsWith("http://127.0.0.1:", address, StringComparison.Ordinal);
            using var health = await http.GetAsync(address + "/healthz");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
    }

    private static TcpListener? OccupyDefaultPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, KestrelDefaultPort);
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            // Another process on this machine already occupies the port, which is the state the test needs.
            listener.Dispose();
            return null;
        }
    }

    private WebApplicationFactory<Program> Factory(string name)
    {
        var workspace = Path.Combine(_root, name);
        Directory.CreateDirectory(workspace);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseTestSettings(new Dictionary<string, string?>
            {
                ["TaskRepository"] = workspace,
                ["AllowedHosts"] = "*",
                ["ReviewDecisionOrchestrator:Enabled"] = "false",
            });
        });
    }
}
