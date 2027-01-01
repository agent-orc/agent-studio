using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using AgentStudio.Projects.HostedGit;

namespace AgentStudio.Benchmarks;

internal sealed class BenchIncidentCommit(GitHubAppBroker broker, IHttpClientFactory clients, ProjectSettingsService settings,
    HostedGitRepository hosted)
{
    private const string Migration = "migrations/9001_cleanup_progress.sql";
    private const string Message = "Inject benchmark incident migration";
    private const string Author = "Benchmark Harness";
    private const string Email = "benchmark-harness@users.noreply.github.com";

    internal async Task ApplyAsync(ProjectRecord project, string sql, CancellationToken ct, Func<Task>? beforePublish = null)
    {
        var branch = settings.Get(project.DisplayName).IntegrationBranch;
        if (hosted.Exists(project))
        {
            var repositoryPath = hosted.PathFor(project);
            if (string.IsNullOrWhiteSpace(branch))
                branch = await HostedGitRepository.GitAsync(repositoryPath, ["config", "--get", "studio.integrationBranch"], ct);
            await ApplyHostedAsync(repositoryPath, branch.Trim(), sql, ct, beforePublish);
            return;
        }
        var remote = RemoteProjectRepositoryResolver.Resolve(project, branch);
        if (remote is null || GitHubRepositoryName.TryParse(remote.RepositoryUrl) is not { } repository)
            throw new InvalidOperationException("Benchmark incident requires a registered GitHub repository.");
        var token = await broker.IssueDedicatedAsync(repository.CloneUrl, RepositoryAccess.Write, ct)
            ?? throw new InvalidOperationException("Benchmark repository write access is unavailable.");
        using var client = clients.CreateClient("github-app");
        try
        {
            var endpoint = $"repos/{repository.Owner}/{repository.Name}/contents/{Migration}";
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
            write.Content = JsonContent.Create(new { message = Message, content = Convert.ToBase64String(bytes),
                branch = remote.DefaultBranch, author = new { name = Author, email = Email },
                committer = new { name = Author, email = Email } });
            using var result = await client.SendAsync(write, ct);
            if (!result.IsSuccessStatusCode) throw new IOException("Could not publish the benchmark incident migration.");
        }
        finally { await BenchKitReader.RevokeAsync(client, token.Value); }
    }

    private static async Task ApplyHostedAsync(string repository, string branch, string sql, CancellationToken ct,
        Func<Task>? beforePublish)
    {
        var reference = "refs/heads/" + branch;
        Task<string> Git(string[] args, string? input = null, string? index = null) =>
            HostedGitRepository.GitAsync(repository, args, ct, input, indexPath: index);

        await Git(["check-ref-format", reference]);
        var blob = await Git(["hash-object", "-w", "--stdin"], sql);
        var index = Path.Combine(repository, "incident-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var tip = await Git(["rev-parse", "--verify", reference]);
                var existing = await Git(["ls-tree", tip, "--", Migration]);
                if (existing.Length != 0)
                {
                    if (existing == $"100644 blob {blob}\t{Migration}" || existing == $"100755 blob {blob}\t{Migration}") return;
                    throw new InvalidOperationException("Incident migration already exists with different content.");
                }
                var directory = await Git(["ls-tree", tip, "--", "migrations"]);
                if (directory.Length != 0 && !directory.StartsWith("040000 tree ", StringComparison.Ordinal))
                    throw new InvalidOperationException("Incident migration directory conflicts with an existing file.");
                await Git(["read-tree", tip], index: index);
                await Git(["update-index", "--add", "--cacheinfo", $"100644,{blob},{Migration}"], index: index);
                var tree = await Git(["write-tree"], index: index);
                var commit = await Git(["-c", $"user.name={Author}", "-c", $"user.email={Email}",
                    "commit-tree", tree, "-p", tip, "-m", Message]);
                if (beforePublish is not null) await beforePublish();
                try
                {
                    await Git(["update-ref", reference, commit, tip]);
                    return;
                }
                catch (IOException)
                {
                    // A competing publication won the compare-and-swap. Rebuild on its tip.
                    if (await Git(["rev-parse", "--verify", reference]) == tip) throw;
                }
            }
        }
        finally
        {
            File.Delete(index);
            File.Delete(index + ".lock");
        }
    }
}
