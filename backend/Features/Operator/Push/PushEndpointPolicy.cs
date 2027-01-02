namespace AgentStudio.Operator;

/// <summary>
/// The push services the server may contact. A registration comes from a browser, so without this list
/// a person could make the server send requests to any address it can reach.
/// </summary>
internal static class PushEndpointPolicy
{
    private const int MaxLength = 2048;
    private static readonly string[] Hosts =
        ["fcm.googleapis.com", "updates.push.services.mozilla.com", "web.push.apple.com"];
    private static readonly string[] ParentDomains = [".push.apple.com", ".notify.windows.com"];

    internal static bool Allows(string? endpoint)
        => endpoint is { Length: <= MaxLength }
            && endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && uri is { Port: 443, UserInfo: "" }
            && (Hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase)
                || ParentDomains.Any(domain => uri.IdnHost.Length > domain.Length
                    && uri.IdnHost.EndsWith(domain, StringComparison.OrdinalIgnoreCase)));
}
