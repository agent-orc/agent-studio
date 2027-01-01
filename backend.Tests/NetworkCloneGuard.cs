using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Xunit.Sdk;

[assembly: AgentStudio.Tests.NetworkCloneGuard]

namespace AgentStudio.Tests;

/// <summary>Reject external transports before Git starts. A saved URL can start
/// an asynchronous checkout whose error never reaches the HTTP response.</summary>
public sealed class NetworkCloneGuard : BeforeAfterTestAttribute
{
    private static readonly ConcurrentQueue<string> Violations = new();

    internal static void Check(ProcessStartInfo git)
    {
        if (BlockedSource(git) is not { } address) return;
        var message = $"Test attempted a network clone from {address}. Use a local Git repository "
            + "or WithoutAutomaticCheckout() for a host that only needs the address.";
        Violations.Enqueue(message);
        throw new XunitException(message);
    }

    public override void After(MethodInfo methodUnderTest)
    {
        if (Violations.TryDequeue(out var message)) throw new XunitException(message);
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
