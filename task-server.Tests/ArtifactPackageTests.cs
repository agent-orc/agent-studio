using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

/// <summary>AGT-5484: several result files of one run in one request.</summary>
public sealed class ArtifactPackageTests
{
    private const long MaxFileBytes = 4096;

    [Fact]
    public async Task A_package_stores_each_file_and_names_each_refused_one()
    {
        await using var host = await Host.StartAsync();
        var limits = await host.Client.GetFromJsonAsync<ArtifactTransferLimitsResponse>("/api/v1/artifact-limits");
        Assert.Equal(ArtifactPackageProtocol.MaxFiles, limits!.MaxFilesPerRequest);
        var changed = host.File("changed.txt", 10) with { Sha256 = new string('0', 64) };

        var answer = await host.SendAsync(
            [host.File("a.txt", 10), host.File("large.bin", 5000), changed, host.File("b.txt", 20)]);

        Assert.Equal(["results/a.txt", "results/b.txt"], answer.Stored);
        Assert.Equal([("results/large.bin", 413), ("results/changed.txt", 400)],
            answer.Refused.Select(refusal => (refusal.Path, refusal.StatusCode)));
        Assert.Contains("artifact-request-too-large", answer.Refused[0].Reason, StringComparison.Ordinal);
        Assert.Contains("SHA-256 does not match", answer.Refused[1].Reason, StringComparison.Ordinal);
        Assert.Equal(["results/a.txt", "results/b.txt"], (await host.StoredAsync()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_repeated_package_and_a_file_sent_again_alone_store_nothing_twice()
    {
        await using var host = await Host.StartAsync();
        var files = Enumerable.Range(0, 50).Select(index => host.File($"{index}.txt", index + 1)).ToList();

        var first = await host.SendAsync(files);
        var repeated = await host.SendAsync(files.Select(file => file with { ArtifactId = "again-" + file.ArtifactId }).ToList());
        var single = files[3];
        using var alone = await host.Client.PostAsJsonAsync($"/api/v1/runs/{host.RunId}/artifacts",
            new ArtifactIngestRequest("alone", single.Name, single.MediaType, single.ContentBase64, single.Sha256,
                single.IdempotencyKey, host.Lease.Fence, "package-runner", "package-runner:1", host.Lease.LeaseId));

        Assert.True(alone.IsSuccessStatusCode, await alone.Content.ReadAsStringAsync());
        Assert.Equal(50, first.Stored.Count);
        Assert.Equal(first.Stored, repeated.Stored);
        Assert.Equal(50, (await host.StoredAsync()).Count);
    }

    [Fact]
    public async Task A_conflicting_file_is_refused_and_does_not_hold_back_the_others()
    {
        await using var host = await Host.StartAsync();
        var known = host.File("known.txt", 10);
        await host.SendAsync([known, host.File("a.txt", 5)]);

        var answer = await host.SendAsync(
            [host.File("other.txt", 11) with { IdempotencyKey = known.IdempotencyKey }, host.File("b.txt", 6)]);

        Assert.Equal(["results/b.txt"], answer.Stored);
        Assert.Equal(409, Assert.Single(answer.Refused).StatusCode);
    }

    [Fact]
    public async Task A_stale_fence_refuses_the_whole_package()
    {
        await using var host = await Host.StartAsync();

        using var response = await host.PostAsync([host.File("a.txt", 10), host.File("b.txt", 10)], host.Lease.Fence + 1);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(await host.StoredAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task A_package_outside_the_file_count_is_refused(int count)
    {
        await using var host = await Host.StartAsync();

        using var response = await host.PostAsync(
            Enumerable.Range(0, count).Select(index => host.File($"{index}.txt", 3)).ToList(), host.Lease.Fence);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await host.StoredAsync());
    }

    private sealed class Host(TempDirectory directory, Factory factory, HttpClient client, ClaimResponse claim) : IAsyncDisposable
    {
        public HttpClient Client => client;
        public string RunId => claim.Run!.RunId;
        public LeaseDto Lease => claim.Lease!;

        public static async Task<Host> StartAsync()
        {
            var directory = new TempDirectory();
            var factory = new Factory(directory.Path);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
            var store = factory.Services.GetRequiredService<TaskServerStore>();
            var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Packages"), "test", default);
            var project = await store.CreateProjectAsync(
                new CreateProjectRequest(workspace.WorkspaceId, "Packages", "PKG"), "test", default);
            await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Many files", State: "2-ready"), "test", default);
            await store.RegisterRunnerAsync("package-runner",
                new RegisterRunnerRequest("package-runner", "host", "package-runner:1", "1.0.0",
                    TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]), "test", default);
            var claim = await store.ClaimAsync(new ClaimRequest("package-runner", "package-runner:1"), "test", default);
            return new Host(directory, factory, client, claim);
        }

        public ArtifactPackageFile File(string name, int size)
        {
            var bytes = Encoding.UTF8.GetBytes(new string('x', size));
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new ArtifactPackageFile("art-" + name, "results/" + name, "text/plain",
                Convert.ToBase64String(bytes), sha, $"runner-artifact:{RunId}:results/{name}:{sha}");
        }

        public Task<HttpResponseMessage> PostAsync(IReadOnlyList<ArtifactPackageFile> files, long fence)
            => client.PostAsJsonAsync($"/api/v1/runs/{RunId}/artifacts/package",
                new ArtifactPackageRequest(files, fence, "package-runner", "package-runner:1", Lease.LeaseId));

        public async Task<ArtifactPackageResponse> SendAsync(IReadOnlyList<ArtifactPackageFile> files)
        {
            using var response = await PostAsync(files, Lease.Fence);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<ArtifactPackageResponse>())!;
        }

        public async Task<IReadOnlyList<string>> StoredAsync()
            => (await factory.Services.GetRequiredService<TaskServerStore>().ListArtifactsAsync(RunId, default))
                .Select(artifact => artifact.Name).ToList();

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await factory.DisposeAsync();
            directory.Dispose();
        }
    }

    private sealed class Factory(string dataDirectory) : InitializedTaskServerFactory(dataDirectory)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = DataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                    ["TaskServer:ResultArtifactMaxFileBytes"] = MaxFileBytes.ToString(),
                }));
        }
    }
}
