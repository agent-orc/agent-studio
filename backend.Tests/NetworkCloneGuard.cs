using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Xunit.Sdk;

[assembly: AgentStudio.Tests.NetworkCloneGuard]

namespace AgentStudio.Tests;

/// <summary>Reject external transports before Git starts. A saved URL can start
/// an asynchronous checkout whose error never reaches the HTTP response.</summary>
public sealed class NetworkCloneGuard : BeforeAfterTestAttribute
{
    private static readonly AsyncLocal<Scope?> Current = new();

    internal static void Install()
    {
        GitProcessBoundary.BeforeClone = Check;
        AgentStudio.Registry.ProjectServerCheckoutService.CheckoutStarted = Track;
        DiagnosticListener.AllListeners.Subscribe(new TestServerObserver());
    }

    // TestServer normally suppresses the calling test's execution context at the
    // HTTP boundary. Flow the owner with each request, including on shared hosts.
    private sealed class TestServerObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.Extensions.Hosting")
                listener.Subscribe(this, name => name == "HostBuilt");
        }

        public void OnNext(KeyValuePair<string, object?> notification)
        {
            if (notification is { Key: "HostBuilt", Value: IHost host }
                && host.Services.GetService(typeof(IServer)) is TestServer server)
                server.PreserveExecutionContext = true;
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    public override void Before(MethodInfo methodUnderTest) => Current.Value = new Scope();

    public override void After(MethodInfo methodUnderTest)
    {
        var scope = Current.Value!;
        Current.Value = null;
        scope.Finish();
    }

    internal static void Track(Task checkout) => Current.Value?.Track(checkout);

    private sealed class Scope
    {
        private readonly List<Task> _checkouts = [];
        internal string? Violation;

        internal void Track(Task checkout)
        {
            lock (_checkouts) _checkouts.Add(checkout);
        }

        internal void Finish()
        {
            Task[] pending;
            lock (_checkouts) pending = _checkouts.ToArray();
            if (pending.Length > 0 && !Task.WaitAll(pending, TimeSpan.FromSeconds(30)))
                throw new XunitException("A background server checkout did not finish within 30 seconds.");
            if (Violation is { } message) throw new XunitException(message);
        }
    }

    internal static void Check(ProcessStartInfo git)
    {
        if (BlockedSource(git) is not { } address) return;
        var message = $"Test attempted a network clone from {address}. Use a local Git repository "
            + "or WithoutAutomaticCheckout() for a host that only needs the address.";
        if (Current.Value is { } owner) Interlocked.CompareExchange(ref owner.Violation, message, null);
        throw new XunitException(message);
    }

    internal static string? BlockedSource(ProcessStartInfo git)
    {
        var args = git.ArgumentList.Count > 0 ? git.ArgumentList.ToArray()
            : git.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var arg in args.SkipWhile(arg => arg != "clone").Skip(1))
        {
            var source = arg.Trim('"', '\'');
            if (Path.IsPathRooted(source)) continue;
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
            {
                if (uri.IsFile ? !uri.IsUnc : uri.IsLoopback) continue;
                // ProjectRepositoryAccessTests serves GitHub through a TLS fixture on loopback.
                if (uri.Scheme == "https" && uri.Host == "github.com"
                    && git.Environment.TryGetValue("GIT_SSL_NO_VERIFY", out var tls) && tls == "1"
                    && git.Environment.TryGetValue("https_proxy", out var proxy)
                    && Uri.TryCreate(proxy, UriKind.Absolute, out var endpoint) && endpoint.IsLoopback) continue;
            }
            else if (!source.Contains(':')) continue;

            // The checkout fixtures keep the registered identity and restrict
            // Git to the local file transport after its insteadOf rewrite.
            if (git.Environment.TryGetValue("GIT_ALLOW_PROTOCOL", out var allowed) && allowed == "file"
                && git.Environment.ContainsKey("GIT_CONFIG_KEY_0")) continue;
            return source;
        }
        return null;
    }
}
