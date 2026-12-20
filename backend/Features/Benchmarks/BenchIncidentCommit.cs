using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Benchmarks;

internal sealed class BenchIncidentCommit(GitHubAppBroker broker, IHttpClientFactory clients, ProjectSettingsService settings)
{
    internal async Task ApplyAsync(ProjectRecord project, string sql, CancellationToken ct)
    {
        var remote = RemoteProjectRepositoryResolver.Resolve(project, settings.Get(project.DisplayName).IntegrationBranch);
        if (remote is null || GitHubRepositoryName.TryParse(remote.RepositoryUrl) is not { } repository)
            throw new InvalidOperationException("Benchmark incident requires a registered GitHub repository.");
        var token = await broker.IssueDedicatedAsync(repository.CloneUrl, RepositoryAccess.Write, ct)
            ?? throw new InvalidOperationException("Benchmark repository write access is unavailable.");
        using var client = clients.CreateClient("github-app");
        try
        {
            var endpoint = $"repos/{repository.Owner}/{repository.Name}/contents/migrations/9001_cleanup_progress.sql";
            using var read = BenchKitReader.Request(HttpMethod.Get, endpoint + "?ref=" + Uri.EscapeDataString(remote.DefaultBranch), token.Value);
            using var response = await client.SendAsync(read, ct);
            var bytes = Encoding.UTF8.GetBytes(sql);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
                var existing = Convert.FromBase64String(document.RootElement.GetProperty("content").GetString()!);
                if (!existing.AsSpan().SequenceEqual(bytes)) throw new InvalidOperationException("Incident migration already exists with different content.");
                return;
            }
            if (response.StatusCode != HttpStatusCode.NotFound) throw new IOException("Could not inspect the incident migration.");
            using var write = BenchKitReader.Request(HttpMethod.Put, endpoint, token.Value);
            write.Content = JsonContent.Create(new { message = "Inject benchmark incident migration", content = Convert.ToBase64String(bytes),
                branch = remote.DefaultBranch, author = new { name = "Benchmark Harness", email = "benchmark-harness@users.noreply.github.com" },
                committer = new { name = "Benchmark Harness", email = "benchmark-harness@users.noreply.github.com" } });
            using var result = await client.SendAsync(write, ct);
            if (!result.IsSuccessStatusCode) throw new IOException("Could not publish the benchmark incident migration.");
        }
        finally { await BenchKitReader.RevokeAsync(client, token.Value); }
    }
}
