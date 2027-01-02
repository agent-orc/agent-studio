using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.RunnerWire;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5789: how many heavy Codex runs may share one sign-in is echoed on every poll of both
/// claim planes, granted or not, and the daemon adopts a changed value into the sign-in pool
/// file without a restart - so every process sharing that pool (including one already running)
/// picks it up too.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class CentralCodexRunsPerSignInTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"central-codex-rps-{Guid.NewGuid():N}");
    private readonly string? _codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");

    public CentralCodexRunsPerSignInTests()
        => Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(_root, ".codex"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODEX_HOME", _codexHome);
        ResilientDirectory.TryDelete(_root);
    }

    [Fact]
    public async Task Legacy_claim_plane_adopts_a_changed_limit_and_then_no_choice_without_a_restart()
    {
        var server = new LegacyClaimServer();
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-legacy", options: null);

        server.CodexRunsPerSignIn = 5;
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Assert.Equal(5, ResolvedLimit());

        var worker = ProviderProcessAdmission.ForHost();
        server.CodexRunsPerSignIn = 2;
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Assert.Equal(2, worker.CodexInventory().Single().PlaceLimit);

        // "No choice" removes the adopted file and returns the host to its own value/recommendation.
        server.CodexRunsPerSignIn = null;
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Assert.Equal(ProviderProcessAdmission.RecommendedCodexRunsPerSignIn, ResolvedLimit());
        Assert.False(File.Exists(ProviderProcessAdmission.AdoptedRunsPerSignInPath(ProviderProcessAdmission.ResolveCodexHome())));
    }

    [Fact]
    public async Task V1_claim_plane_adopts_a_changed_limit_without_a_restart()
    {
        var server = new V1ClaimServer();
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-v1", usesDurableTaskServer: true,
            options: null, runnerInstanceId: "runner-v1:fixture");

        server.CodexRunsPerSignIn = 4;
        await client.ClaimAsync(LegacyRequest("runner-v1"), CancellationToken.None);
        Assert.Equal(4, ResolvedLimit());

        server.CodexRunsPerSignIn = null;
        server.Pending = true;
        await client.ClaimAsync(LegacyRequest("runner-v1"), CancellationToken.None);
        Assert.Equal(4, ResolvedLimit());

        server.Pending = false;
        await client.ClaimAsync(LegacyRequest("runner-v1"), CancellationToken.None);
        Assert.Equal(ProviderProcessAdmission.RecommendedCodexRunsPerSignIn, ResolvedLimit());

        server.CodexRunsPerSignIn = 6;
        await client.ClaimAsync(LegacyRequest("runner-v1"), CancellationToken.None);
        Assert.Equal(6, ResolvedLimit());
    }

    [Fact]
    public async Task A_review_only_host_adopts_the_limit_through_capability_advertisement()
    {
        // A review- or gate-only host never sends a coding claim, so this is the only active
        // polling path it shares with a coding host - the limit must still reach it from here.
        var server = new CapabilityServer { CodexRunsPerSignIn = 4 };
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-review-only",
            RunnerName = "review-host",
            Hostname = "review-host",
            BackendName = "fake-task-server",
            WorkDir = Path.Combine(_root, "work"),
            BaseBranch = "main",
            Role = "review",
        };
        using var client = new TaskServerClient(http, options.RunnerId, usesDurableTaskServer: true,
            options: options, runnerInstanceId: "review-host:fixture");

        await client.AdvertiseCapabilitiesAsync(
            [new AdvertisedCapabilityDto(CapabilityProtocol.ReviewExecutor, "executor")], null, 1, CancellationToken.None);
        Assert.Equal(4, ResolvedLimit());

        server.CodexRunsPerSignIn = null;
        server.Pending = true;
        await client.AdvertiseCapabilitiesAsync(
            [new AdvertisedCapabilityDto(CapabilityProtocol.ReviewExecutor, "executor")], null, 2, CancellationToken.None);
        Assert.Equal(4, ResolvedLimit());

        server.Pending = false;
        await client.AdvertiseCapabilitiesAsync(
            [new AdvertisedCapabilityDto(CapabilityProtocol.ReviewExecutor, "executor")], null, 3, CancellationToken.None);
        Assert.Equal(ProviderProcessAdmission.RecommendedCodexRunsPerSignIn, ResolvedLimit());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(null)]
    public async Task The_next_poll_repairs_a_late_answer_from_another_service(int? current)
    {
        // Start with an existing pool so the first reset succeeds even on a new host.
        Assert.True(ProviderProcessAdmission.WriteAdoptedRunsPerSignIn(ProviderProcessAdmission.ResolveCodexHome(), 4));
        var server = new V1ClaimServer { CodexRunsPerSignIn = current };
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-v1", usesDurableTaskServer: true,
            options: null, runnerInstanceId: "runner-v1:fixture");
        await client.ClaimAsync(LegacyRequest("runner-v1"), CancellationToken.None);

        using (var lateHttp = new HttpClient(new LegacyClaimServer { CodexRunsPerSignIn = 6 })
            { BaseAddress = new Uri("http://task-server") })
        using (var late = new TaskServerClient(lateHttp, "runner-legacy", options: null))
            await late.ClaimAsync(LegacyRequest(), CancellationToken.None);

        Assert.Equal(6, ResolvedLimit());
        await client.ClaimAsync(LegacyRequest("runner-v1"), CancellationToken.None);
        Assert.Equal(current ?? ProviderProcessAdmission.RecommendedCodexRunsPerSignIn, ResolvedLimit());
        var path = ProviderProcessAdmission.AdoptedRunsPerSignInPath(ProviderProcessAdmission.ResolveCodexHome());
        Assert.Equal(current.HasValue, File.Exists(path));
    }

    [Fact]
    public async Task Identical_polls_retry_a_failed_write_and_a_failed_reset()
    {
        var server = new LegacyClaimServer { CodexRunsPerSignIn = 2 };
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-legacy", options: null);
        var path = ProviderProcessAdmission.AdoptedRunsPerSignInPath(ProviderProcessAdmission.ResolveCodexHome());

        // A directory at the destination prevents both replacement and deletion.
        Directory.CreateDirectory(path);
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Directory.Delete(path);
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Assert.Equal("2", File.ReadAllText(path));

        server.CodexRunsPerSignIn = null;
        File.Move(path, path + ".saved");
        Directory.CreateDirectory(path);
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Directory.Delete(path);
        File.Move(path + ".saved", path);
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task An_out_of_range_or_unchanged_value_does_not_rewrite_the_pool_file()
    {
        var server = new LegacyClaimServer();
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-legacy", options: null);

        server.CodexRunsPerSignIn = 5;
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        var path = ProviderProcessAdmission.AdoptedRunsPerSignInPath(ProviderProcessAdmission.ResolveCodexHome());
        var firstWrite = File.GetLastWriteTimeUtc(path);

        server.CodexRunsPerSignIn = 9; // outside 1-6: ignored, the adopted value stands.
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Assert.Equal(5, ResolvedLimit());

        server.CodexRunsPerSignIn = 5; // unchanged: no rewrite.
        await client.ClaimAsync(LegacyRequest(), CancellationToken.None);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(path));
    }

    private static int ResolvedLimit() => ProviderProcessAdmission.ForHost().CodexInventory().Single().PlaceLimit;

    private static RunnerClaimRequest LegacyRequest(string runnerId = "runner-legacy") =>
        new(runnerId, "runner-name", "test-host", 1, "fake-task-server");

    private sealed class LegacyClaimServer : HttpMessageHandler
    {
        public int? CodexRunsPerSignIn { get; set; }
        public ConcurrentQueue<RunnerClaimRequest> Claims { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/api/runner/claim")
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                Claims.Enqueue(JsonSerializer.Deserialize<RunnerClaimRequest>(body, Json)!);
                return Ok(new RunnerClaimResponse(RunnerClaimStatus.Empty, CodexRunsPerSignIn: CodexRunsPerSignIn));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        }

        private static HttpResponseMessage Ok(object response) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response, Json)) };
    }

    private sealed class V1ClaimServer : HttpMessageHandler
    {
        public int? CodexRunsPerSignIn { get; set; }
        public bool Pending { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.StartsWith("/api/v1/runners/", StringComparison.Ordinal) && path.EndsWith("/claims", StringComparison.Ordinal))
                return Task.FromResult(Ok(new ClaimResponse("empty", CodexRunsPerSignIn: CodexRunsPerSignIn, CodexRunsPerSignInPending: Pending)));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }

        private static HttpResponseMessage Ok(object response) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response, Json)) };
    }

    /// <summary>The capability-advertisement plane every role polls, coding or not.</summary>
    private sealed class CapabilityServer : HttpMessageHandler
    {
        private static readonly DateTime FixedInstant = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        public int? CodexRunsPerSignIn { get; set; }
        public bool Pending { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Method == HttpMethod.Put && path.StartsWith("/api/v1/runners/", StringComparison.Ordinal)
                && path.EndsWith("/capabilities", StringComparison.Ordinal))
            {
                return Task.FromResult(Ok(new RunnerCapabilitySnapshotDto(
                    "runner-review-only", "review-host", "review-host", "review-host:fixture", "1.0.0",
                    TaskServerProtocol.Current, "active", FixedInstant, FixedInstant,
                    new RemoteHostAdmissionDto("review-host", "admitted", null, null, null, null),
                    [], null, CodexRunsPerSignIn: CodexRunsPerSignIn, CodexRunsPerSignInPending: Pending)));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }

        private static HttpResponseMessage Ok(object response) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response, Json)) };
    }
}
