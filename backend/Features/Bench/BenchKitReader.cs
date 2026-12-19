using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Bench;

/// <summary>Reads the manifest at the requested Git revision using Studio's repository access.</summary>
internal sealed class BenchKitReader(ProjectRegistry projects, IConfiguration configuration,
    GitHubAppBroker broker, IHttpClientFactory clients)
{
    internal async Task VerifyAsync(BenchKit kit, CancellationToken ct)
    {
        byte[] manifest;
        try { manifest = await ReadAsync(kit, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
            or GitHubAppException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            throw Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Unavailable();
        }
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(manifest)), kit.Checksum, StringComparison.OrdinalIgnoreCase))
            throw new SecurityOperationException(400, "bench-kit-checksum-mismatch", "The kit manifest checksum does not match.");
    }

    private async Task<byte[]> ReadAsync(BenchKit kit, CancellationToken ct)
    {
        var path = $"kit/{kit.Version}/SHA256SUMS";
        var configuredRepository = configuration["Bench:KitRepository"];
        var name = GitHubRepositoryName.TryParse(kit.Repository);
        var configured = string.Equals(configuredRepository, kit.Repository, StringComparison.OrdinalIgnoreCase)
            || name is not null && GitHubRepositoryName.TryParse(configuredRepository)?.Canonical == name.Canonical;
        var project = projects.List().FirstOrDefault(candidate => !candidate.Archived &&
            (string.Equals(candidate.Id, kit.Repository, StringComparison.OrdinalIgnoreCase)
             || string.Equals(candidate.DisplayName, kit.Repository, StringComparison.OrdinalIgnoreCase)
             || name is not null && GitHubRepositoryName.TryParse(
                 RemoteProjectRepositoryResolver.ResolveRepositoryUrl(candidate))?.Canonical == name.Canonical));
        name ??= GitHubRepositoryName.TryParse(RemoteProjectRepositoryResolver.ResolveRepositoryUrl(project));
        var checkout = configured ? configuration["Bench:KitCheckout"] : null;
        if (checkout is null && name is null) checkout = project?.RepositoryPath;
        if (checkout is not null)
        {
            var start = GitCommandRunner.CreateStartInfo(checkout, ["cat-file", "blob", $"{kit.Ref}:{path}"]);
            start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
            var result = GitProcessBoundary.RunBinary(start, null, 4 * 1024 * 1024, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (!result.Success || result.OutputTruncated) throw Unavailable();
            return result.StandardOutput;
        }

        if (name is null || (!configured && project is null)) throw Unavailable();
        var credentials = await broker.IssueAllAsync(RepositoryAccess.Read, "benchmark-kit", ct,
            includeStudioOnly: true, admits: item => GitHubRepositoryName.TryParse(item.RepositoryUrl)?.Canonical == name.Canonical);
        var credential = credentials.SingleOrDefault();
        if (credential is null) throw Unavailable();
        using var client = clients.CreateClient("github-app");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{name.Owner}/{name.Name}/contents/{path}?ref={Uri.EscapeDataString(kit.Ref)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Token);
        request.Headers.UserAgent.ParseAdd("AgentStudio-Bench");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw Unavailable();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (json.RootElement.GetProperty("encoding").GetString() != "base64"
            || json.RootElement.GetProperty("content").GetString() is not { } content) throw Unavailable();
        return Convert.FromBase64String(content);
    }

    private static SecurityOperationException Unavailable() =>
        new(400, "bench-kit-unavailable", "The kit manifest could not be read at the requested revision.");
}
