using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Benchmarks;

internal sealed record VerifiedBenchKit(string Commit, string Checksum, string? Brief);

internal sealed class BenchKitReader(GitService git, GitHubAppBroker broker, IHttpClientFactory clients,
    IConfiguration configuration)
{
    private const int MaxManifestBytes = 1024 * 1024;

    internal async Task<VerifiedBenchKit> ReadAsync(BenchKit kit, CancellationToken ct)
    {
        var path = $"kit/{kit.Version}/SHA256SUMS";
        var briefPath = $"kit/{kit.Version}/brief.md";
        var checkout = string.Equals(configuration["Bench:KitRepository"], kit.Repository, StringComparison.Ordinal)
            ? configuration["Bench:KitCheckout"] : null;
        if (checkout is null && !SecurityProfiles.IsNetworked(configuration) && Path.IsPathFullyQualified(kit.Repository))
            checkout = kit.Repository;
        if (checkout is not null)
        {
            var commit = git.ResolveCommitId(checkout, kit.Ref) ?? git.GetRefShaFresh(checkout, kit.Ref);
            if (commit is null) throw Unavailable();
            var files = git.ReadFileDigestsAtRevision(checkout, commit, [path]);
            if (files.Failure is not null || files.Files.GetValueOrDefault(path) is not { } checksum) throw Unavailable();
            var brief = git.ReadFilesAtRevision(checkout, commit, [briefPath]);
            if (brief.Failure is not null || brief.Files.GetValueOrDefault(briefPath) is not { } content) throw Unavailable();
            return new(commit, checksum, content);
        }

        if (GitHubRepositoryName.TryParse(kit.Repository) is not { } repository)
            throw new SecurityOperationException(400, "invalid-kit-repository", "Use a GitHub repository URL.");
        var token = await broker.IssueDedicatedAsync(repository.CloneUrl, RepositoryAccess.Read, ct);
        if (token is null) throw Unavailable();
        using var client = clients.CreateClient("github-app");
        try
        {
            using var commitRequest = Request($"repos/{repository.Owner}/{repository.Name}/commits/{Uri.EscapeDataString(kit.Ref)}", token.Value);
            using var commitResponse = await client.SendAsync(commitRequest, ct);
            if (!commitResponse.IsSuccessStatusCode) throw Unavailable();
            using var commitDocument = JsonDocument.Parse(await commitResponse.Content.ReadAsStreamAsync(ct));
            var commit = commitDocument.RootElement.GetProperty("sha").GetString()!;
            var manifest = await ReadBlob($"repos/{repository.Owner}/{repository.Name}/contents/{path}?ref={commit}", token.Value, client, ct);
            var brief = await ReadBlob($"repos/{repository.Owner}/{repository.Name}/contents/{briefPath}?ref={commit}", token.Value, client, ct);
            return new(commit, Convert.ToHexStringLower(SHA256.HashData(manifest)), System.Text.Encoding.UTF8.GetString(brief));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await new GitHubAppClient(client, TimeProvider.System).RevokeInstallationTokenAsync(token.Value, cleanup.Token); }
            catch (Exception error) { SilentCatch.Note(error, "Benchmark kit read token revocation"); }
        }
    }

    private static async Task<byte[]> ReadBlob(string path, string token, HttpClient client, CancellationToken ct)
    {
        using var request = Request(path, token);
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxManifestBytes) throw Unavailable();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (body.Length + count > MaxManifestBytes) throw Unavailable();
            body.Write(buffer, 0, count);
        }
        return body.ToArray();
    }

    private static HttpRequestMessage Request(string path, string token)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.github.com/" + path));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        message.Headers.UserAgent.ParseAdd("AgentStudio");
        message.Headers.Accept.ParseAdd("application/vnd.github+json");
        message.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return message;
    }

    private static SecurityOperationException Unavailable() =>
        new(400, "kit-unavailable", "Studio could not read the kit manifest or brief at the requested kit ref.");
}
