using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Security;

/// <summary>
/// <c>sha256:</c> over the method, path, query, and body of one request. An
/// operator approval (SM-5) and a step-up confirmation both bind to it, so
/// both read a request the same way. <see cref="Complete"/> is false when the
/// body was too large to digest in full; it then contributes only its length
/// and binds nothing.
/// </summary>
internal sealed record ParameterDigest(string Value, bool Complete)
{
    internal const long MaxBodyBytes = 16L * 1024 * 1024;

    /// <summary>The digest of a running request. The body stays readable for the handler.</summary>
    internal static async Task<ParameterDigest> OfAsync(HttpRequest request, string path)
    {
        var hasBody = request.ContentLength is > 0 || request.Headers.TransferEncoding.Count > 0
            || request.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AgentStudio.Operator.DecisionDeskActionEndpoints.Command>() is not null;
        if (request.ContentLength is > MaxBodyBytes || !hasBody)
            return await ComputeAsync(request.Method, path, request.QueryString.Value, null, request.ContentLength, default);
        request.EnableBuffering();
        var digest = await ComputeAsync(request.Method, path, request.QueryString.Value, request.Body, request.ContentLength,
            request.HttpContext.RequestAborted);
        request.Body.Position = 0;
        return digest;
    }

    /// <summary>The digest a request with this content will have when it runs.</summary>
    internal static async Task<ParameterDigest> OfAsync(string method, string path, string? query, string? body, CancellationToken ct)
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(body ?? string.Empty));
        return await ComputeAsync(method, path, query, content, content.Length, ct);
    }

    /// <summary>The path form the digest and the route checks use: never empty, no trailing slash.</summary>
    internal static string NormalizePath(string? value)
    {
        var path = string.IsNullOrWhiteSpace(value) ? "/" : value;
        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static async Task<ParameterDigest> ComputeAsync(
        string method, string path, string? query, Stream? body, long? length, CancellationToken ct)
    {
        var complete = true;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{method.ToUpperInvariant()}\n{path}\n{query}\n"));
        if (length is > MaxBodyBytes)
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"body-length:{length}"));
            complete = false;
        }
        else if (body is not null)
        {
            var buffer = new byte[81920];
            int read;
            long total = 0;
            while ((read = await body.ReadAsync(buffer, ct)) > 0 && total <= MaxBodyBytes)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }
            complete = read == 0;
        }
        return new ParameterDigest("sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset()), complete);
    }
}
