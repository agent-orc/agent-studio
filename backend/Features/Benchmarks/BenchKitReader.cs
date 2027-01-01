using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Benchmarks;

internal sealed record VerifiedBenchKit(string Commit, string Checksum, IReadOnlyDictionary<string, string> Files);

internal sealed class BenchKitReader(GitService git, GitHubAppBroker broker, IHttpClientFactory clients,
    IConfiguration configuration)
{
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private static readonly string[] Required = ["brief.md", "content.json", "change-request.md",
        "incident/9001_cleanup_progress.sql", "incident/seed.sql", "incident/report.txt", "checks/probes.json", "jury.md", "variants.json"];

    internal async Task<VerifiedBenchKit> ReadAsync(BenchKit kit, CancellationToken ct)
    {
        var prefix = $"kit/{kit.Version}/";
        var checkout = string.Equals(configuration["Bench:KitRepository"], kit.Repository, StringComparison.Ordinal)
            ? configuration["Bench:KitCheckout"] : null;
        if (checkout is null && !SecurityProfiles.IsNetworked(configuration) && Path.IsPathFullyQualified(kit.Repository))
            checkout = kit.Repository;
        if (checkout is not null)
        {
            var commit = git.ResolveCommitId(checkout, kit.Ref) ?? git.GetRefShaFresh(checkout, kit.Ref);
            if (commit is null) throw Unavailable();
            var manifest = git.ReadFileBytesAtRevision(checkout, commit, [prefix + "SHA256SUMS"]);
            if (manifest.Failure is not null || manifest.Files.GetValueOrDefault(prefix + "SHA256SUMS") is not { } body) throw Unavailable();
            var manifestBytes = Convert.FromBase64String(body);
            var checksum = Digest(manifestBytes);
            var entries = ParseManifest(kit, Encoding.UTF8.GetString(manifestBytes), checksum);
            var blobs = git.ReadFileBytesAtRevision(checkout, commit, entries.Keys.Select(path => prefix + path).ToArray());
            if (blobs.Failure is not null) throw Unavailable();
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (blobs.Files.GetValueOrDefault(prefix + entry.Key) is not { } encoded) throw Mismatch();
                var bytes = Convert.FromBase64String(encoded);
                if (Digest(bytes) != entry.Value) throw Mismatch();
                if (Required.Contains(entry.Key) || entry.Key.StartsWith("checks/", StringComparison.Ordinal)
                    && (entry.Key.EndsWith(".json", StringComparison.Ordinal) || entry.Key.EndsWith(".mjs", StringComparison.Ordinal)))
                    files.Add(entry.Key, Decode(bytes));
            }
            return VerifySql(new(commit, checksum, files));
        }

        if (GitHubRepositoryName.TryParse(kit.Repository) is not { } repository)
            throw new SecurityOperationException(400, "invalid-kit-repository", "Use a GitHub repository URL.");
        var token = await broker.IssueDedicatedAsync(repository.CloneUrl, RepositoryAccess.Read, ct);
        if (token is null) throw Unavailable();
        using var client = clients.CreateClient("github-app");
        try
        {
            var endpoint = $"repos/{repository.Owner}/{repository.Name}/";
            using var commitRequest = Request(HttpMethod.Get, endpoint + $"commits/{Uri.EscapeDataString(kit.Ref)}", token.Value);
            using var commitResponse = await client.SendAsync(commitRequest, ct);
            if (!commitResponse.IsSuccessStatusCode) throw Unavailable();
            using var commitDocument = JsonDocument.Parse(await commitResponse.Content.ReadAsStreamAsync(ct));
            var commit = commitDocument.RootElement.GetProperty("sha").GetString()!;
            async Task<byte[]> Read(string path)
            {
                using var request = Request(HttpMethod.Get, endpoint + "contents/" + string.Join('/', (prefix + path).Split('/').Select(Uri.EscapeDataString)) + "?ref=" + commit, token.Value);
                request.Headers.Accept.Clear();
                request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound && path != "SHA256SUMS") throw Mismatch();
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxFileBytes) throw Unavailable();
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var body = new MemoryStream();
                var buffer = new byte[8192];
                int count;
                while ((count = await stream.ReadAsync(buffer, ct)) != 0)
                {
                    if (body.Length + count > MaxFileBytes) throw Unavailable();
                    body.Write(buffer, 0, count);
                }
                return body.ToArray();
            }
            var manifest = await Read("SHA256SUMS");
            var checksum = Digest(manifest);
            var entries = ParseManifest(kit, Encoding.UTF8.GetString(manifest), checksum);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            long totalBytes = manifest.Length;
            foreach (var entry in entries)
            {
                var bytes = await Read(entry.Key);
                totalBytes += bytes.Length;
                if (totalBytes > MaxFileBytes) throw Unavailable();
                if (Digest(bytes) != entry.Value) throw Mismatch();
                if (Required.Contains(entry.Key) || entry.Key.StartsWith("checks/", StringComparison.Ordinal)
                    && (entry.Key.EndsWith(".json", StringComparison.Ordinal) || entry.Key.EndsWith(".mjs", StringComparison.Ordinal)))
                    files.Add(entry.Key, Decode(bytes));
            }
            return VerifySql(new(commit, checksum, files));
        }
        finally { await RevokeAsync(client, token.Value); }
    }

    private static VerifiedBenchKit VerifySql(VerifiedBenchKit kit)
    {
        foreach (var name in new[] { "incident/seed.sql", "incident/9001_cleanup_progress.sql" })
        {
            var sql = kit.Files[name];
            if (sql.Length is 0 or > 32000 || sql.Contains("$bench$", StringComparison.Ordinal) || sql.Contains("$seed$", StringComparison.Ordinal))
                throw new SecurityOperationException(400, "invalid-kit-sql", "Benchmark incident SQL is empty or exceeds the managed operation contract.");
        }
        return kit;
    }

    private static Dictionary<string, string> ParseManifest(BenchKit kit, string body, string checksum)
    {
        if (!string.Equals(kit.Checksum, checksum, StringComparison.OrdinalIgnoreCase)) throw Mismatch();
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var value = line.TrimEnd('\r');
            if (value.Length < 67 || value[64] != ' ' || value[65] is not (' ' or '*') || !value[..64].All(Uri.IsHexDigit)) throw Mismatch();
            var path = value[66..];
            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
            if (path.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.Any(c => char.IsControl(c) || c == '\\'))
                || path == "SHA256SUMS" || !entries.TryAdd(path, value[..64].ToLowerInvariant())) throw Mismatch();
        }
        if (entries.Count > GitService.MaxRevisionFileReadPaths || Required.Any(path => !entries.ContainsKey(path))) throw Mismatch();
        return entries;
    }

    private static string Decode(byte[] bytes) => new UTF8Encoding(false, true).GetString(bytes);

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static HttpRequestMessage Request(HttpMethod method, string path, string token)
    {
        var message = new HttpRequestMessage(method, new Uri("https://api.github.com/" + path));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        message.Headers.UserAgent.ParseAdd("AgentStudio");
        message.Headers.Accept.ParseAdd("application/vnd.github+json");
        message.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return message;
    }

    internal static async Task RevokeAsync(HttpClient client, string token)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await new GitHubAppClient(client, TimeProvider.System).RevokeInstallationTokenAsync(token, cleanup.Token); }
        catch (Exception error) { SilentCatch.Note(error, "Benchmark repository token revocation"); }
    }

    private static SecurityOperationException Mismatch() =>
        new(400, "kit-checksum-mismatch", "The kit manifest or a listed file does not match the expected checksum.");
    private static SecurityOperationException Unavailable() =>
        new(400, "kit-unavailable", "Studio could not read the kit files at the requested ref.");
}
