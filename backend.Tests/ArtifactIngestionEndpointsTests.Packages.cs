extern alias Runner;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Xunit;
using ArtifactAcknowledgementJournal = Runner::AgentRunner.ArtifactAcknowledgementJournal;
using ArtifactTransferCandidate = Runner::AgentRunner.ArtifactTransferCandidate;
using ResultFileOwner = Runner::AgentRunner.ResultFileOwner;
using ResultFileTransfer = Runner::AgentRunner.ResultFileTransfer;
using ResultFileTransferOutcome = Runner::AgentRunner.ResultFileTransferOutcome;
using RunnerClient = Runner::AgentRunner.TaskServerClient;
using RunnerWireRequest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;

namespace AgentStudio.Tests;

/// <summary>AGT-5484: the runner's own transfer against the real ingest endpoint.</summary>
public sealed partial class ArtifactIngestionEndpointsTests
{
    private const int SmallFile = 65 * 1024;

    [Fact]
    public async Task Four_hundred_files_arrive_in_at_most_ten_requests_with_their_digests()
    {
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt);
        var run = host.AcquireRun("AGT-1");
        var files = WriteResultFiles(400, SmallFile);
        var wire = new PackageWire(host.Handler());

        var outcome = await SendAsync(wire, run, files);

        Assert.Equal(400, outcome.Uploaded);
        Assert.Empty(outcome.Issues);
        Assert.InRange(wire.Uploads.Count, 1, 10);
        Assert.All(wire.Uploads, paths => Assert.InRange(paths.Count, 1, 50));
        AssertStored(host, files);
        Assert.Equal(new TaskResultUpload(400, 400), host.Leases.ResultUpload(run.Lease!.LeaseId));
    }

    [Fact]
    public async Task A_refused_file_of_a_package_gets_the_answer_it_gets_alone_and_the_others_are_stored()
    {
        // The runner holds older, wider limits than the server applies.
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt, maxRequestBodyBytes: 128 * 1024);
        var run = host.AcquireRun("AGT-1");
        var files = WriteResultFiles(4, 1024);
        var large = WriteResultFile("large.png", 200 * 1024, seed: 99);
        var wide = new ArtifactTransferLimitsResponse(
            25L * 1024 * 1024, 8L * 1024 * 1024, 100L * 1024 * 1024, MaxFilesPerRequest: 50);
        var packaged = new PackageWire(host.Handler());
        var alone = new PackageWire(host.Handler());

        var outcome = await SendAsync(packaged, run, [.. files.Take(2), large, .. files.Skip(2)], wide);
        var single = await SendAsync(alone, run, [large], wide, journal: "alone");

        Assert.Single(packaged.Uploads);
        Assert.Equal(4, outcome.Uploaded);
        AssertStored(host, files);
        Assert.False(File.Exists(StoredPath(host, large)));
        var refused = Assert.Single(outcome.Issues);
        Assert.Equal("results/large.png", refused.Path);
        Assert.Equal(Runner::AgentRunner.ArtifactTransferOutcomes.ArtifactTooLarge, refused.Outcome);
        Assert.Contains("artifact-request-too-large", refused.Reason, StringComparison.Ordinal);
        var refusedAlone = Assert.Single(single.Issues);
        Assert.Equal(refusedAlone.Outcome, refused.Outcome);
        Assert.Contains("\"receivedBytes\":204800", refusedAlone.Reason, StringComparison.Ordinal);
        Assert.Contains("\"receivedBytes\":204800", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lost_package_answer_is_repeated_under_the_same_key_and_stores_each_file_once()
    {
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt);
        var run = host.AcquireRun("AGT-1");
        var files = WriteResultFiles(20, 2048);
        var wire = new PackageWire(host.Handler()) { LoseAnswerOf = 1 };

        var outcome = await SendAsync(wire, run, files);

        Assert.Equal(20, outcome.Uploaded);
        Assert.Empty(outcome.Issues);
        Assert.Equal(2, wire.Uploads.Count);
        Assert.Single(wire.Keys.Distinct());
        AssertStored(host, files);
        Assert.Equal(20, Directory.GetFiles(
            Path.Combine(host.TaskFolder("AGT-1"), "results"), "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task A_restarted_runner_sends_only_the_files_without_an_acknowledgement()
    {
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt);
        var run = host.AcquireRun("AGT-1");
        var files = WriteResultFiles(200, 1024);
        var stopped = new PackageWire(host.Handler()) { StopAfter = 2 };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync(stopped, run, files, stop: stopped.Stop));
        var restarted = new PackageWire(host.Handler());

        var outcome = await SendAsync(restarted, run, files);

        Assert.Equal(100, outcome.AlreadyStored);
        Assert.Equal(100, outcome.Uploaded);
        Assert.Equal(files.Skip(100).Select(file => file.RelativePath), restarted.Uploads.SelectMany(paths => paths));
        AssertStored(host, files);
        Assert.Equal(new TaskResultUpload(200, 200), host.Leases.ResultUpload(run.Lease!.LeaseId));
    }

    [Fact]
    public async Task A_server_that_takes_one_file_per_request_receives_every_file()
    {
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt);
        var run = host.AcquireRun("AGT-1");
        var files = WriteResultFiles(12, 1024);
        var wire = new PackageWire(host.Handler()) { HidePackageSupport = true };

        var outcome = await SendAsync(wire, run, files);

        Assert.Equal(12, outcome.Uploaded);
        Assert.Equal(12, wire.Uploads.Count);
        Assert.All(wire.Uploads, paths => Assert.Single(paths));
        AssertStored(host, files);
    }

    [Fact]
    public async Task A_package_the_server_cannot_take_is_sent_again_file_by_file()
    {
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt);
        var run = host.AcquireRun("AGT-1");
        var files = WriteResultFiles(5, 1024);
        var wire = new PackageWire(host.Handler()) { RefusePackages = HttpStatusCode.RequestEntityTooLarge };

        var outcome = await SendAsync(wire, run, files);

        Assert.Equal(5, outcome.Uploaded);
        Assert.Empty(outcome.Issues);
        AssertStored(host, files);
    }

    [Fact]
    public async Task A_repeated_package_repeats_its_refusals()
    {
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt);
        var run = host.AcquireRun("AGT-1");
        var good = Encoding.UTF8.GetBytes("good");
        var request = host.Upload(run, "unused.md") with
        {
            Artifacts =
            [
                new RunnerArtifactUpload("results/good.txt", Convert.ToBase64String(good), Sha(good)),
                new RunnerArtifactUpload("results/changed.txt", Convert.ToBase64String(good), new string('0', 64)),
                new RunnerArtifactUpload("../escape.txt", Convert.ToBase64String(good), Sha(good)),
            ],
        };

        for (var delivery = 0; delivery < 2; delivery++)
        {
            using var response = await host.Http.PostAsJsonAsync("/api/runner/artifacts", request);
            var answer = await response.Content.ReadFromJsonAsync<ArtifactIngestResponse>();
            Assert.Equal(["results/good.txt"], answer!.Files);
            Assert.Equal(["results/changed.txt", "../escape.txt"], answer.Refused!.Select(refusal => refusal.Path));
            Assert.All(answer.Refused!, refusal => Assert.Equal(400, refusal.StatusCode));
        }
        Assert.False(File.Exists(Path.Combine(host.TaskFolder("AGT-1"), "results", "changed.txt")));
    }

    [Fact]
    public async Task A_single_file_with_a_wrong_digest_is_refused_and_one_without_a_digest_is_stored()
    {
        await using var host = await ArtifactHost.StartAsync(_root, SettledAt);
        var run = host.AcquireRun("AGT-1");
        var older = host.Upload(run, "report.md");
        var wrong = older with
        {
            Artifacts = [older.Artifacts[0] with { Path = "wrong.md", Sha256 = new string('0', 64) }],
            IdempotencyKey = "wrong",
        };

        using var refused = await host.Http.PostAsJsonAsync("/api/runner/artifacts", wrong);
        using var stored = await host.Http.PostAsJsonAsync("/api/runner/artifacts", older);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        Assert.False(File.Exists(Path.Combine(host.TaskFolder("AGT-1"), "results", "wrong.md")));
        Assert.True(File.Exists(Path.Combine(host.TaskFolder("AGT-1"), "results", "report.md")));
    }

    private async Task<ResultFileTransferOutcome> SendAsync(
        PackageWire wire, RunAttemptDto run, IReadOnlyList<ArtifactTransferCandidate> files,
        ArtifactTransferLimitsResponse? limits = null, string journal = "attempt", CancellationToken stop = default)
    {
        using var http = new HttpClient(wire) { BaseAddress = new Uri("http://localhost") };
        using var client = new RunnerClient(http, RunnerId);
        limits ??= await client.GetArtifactTransferLimitsAsync(run.TaskKey, default);
        return await new ResultFileTransfer(client, _ => { }).SendAsync(
            new ResultFileOwner(run.TaskKey, RunnerId, run.Lease!.LeaseId, run.LastFence, run.AttemptId, run.AuthorityEpoch),
            files, limits,
            ArtifactAcknowledgementJournal.Open(Path.Combine(_root, "runner"), run.TaskKey, journal),
            fileAttempts: 3, stop);
    }

    private List<ArtifactTransferCandidate> WriteResultFiles(int count, int size)
        => Enumerable.Range(0, count).Select(index => WriteResultFile($"proof/{index:D3}.png", size, index)).ToList();

    private ArtifactTransferCandidate WriteResultFile(string name, int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        var path = Path.Combine(_root, "local", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return new ArtifactTransferCandidate(path, "results/" + name, size, Sha(bytes));
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string StoredPath(ArtifactHost host, ArtifactTransferCandidate file)
        => Path.Combine(host.TaskFolder("AGT-1"), file.RelativePath);

    private static void AssertStored(ArtifactHost host, IReadOnlyList<ArtifactTransferCandidate> files)
        => Assert.All(files, file => Assert.Equal(file.Sha256, Sha(File.ReadAllBytes(StoredPath(host, file)))));

    /// <summary>Records each upload request and stands in for an unreliable or older server.</summary>
    private sealed class PackageWire(HttpMessageHandler server) : DelegatingHandler(server)
    {
        private readonly CancellationTokenSource _stop = new();
        public ConcurrentQueue<List<string>> Uploads { get; } = new();
        public ConcurrentQueue<string?> Keys { get; } = new();
        public int LoseAnswerOf { get; init; }
        public int StopAfter { get; init; }
        public bool HidePackageSupport { get; init; }
        public HttpStatusCode? RefusePackages { get; init; }
        public CancellationToken Stop => _stop.Token;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/artifacts", StringComparison.Ordinal))
            {
                var limits = await base.SendAsync(request, cancellationToken);
                if (HidePackageSupport)
                {
                    var known = await limits.Content.ReadFromJsonAsync<ArtifactTransferLimitsResponse>(cancellationToken);
                    limits.Content = JsonContent.Create(known! with { MaxFilesPerRequest = null });
                }
                return limits;
            }
            var body = JsonSerializer.Deserialize<RunnerWireRequest>(
                await request.Content!.ReadAsStringAsync(cancellationToken), JsonSerializerOptions.Web)!;
            if (StopAfter > 0 && Uploads.Count == StopAfter)
            {
                _stop.Cancel();
                _stop.Token.ThrowIfCancellationRequested();
            }
            Uploads.Enqueue(body.Artifacts.Select(artifact => artifact.Path).ToList());
            Keys.Enqueue(body.IdempotencyKey);
            if (RefusePackages is { } refusal && body.Artifacts.Count > 1)
                return new HttpResponseMessage(refusal) { Content = new StringContent("proxy limit") };
            var response = await base.SendAsync(request, cancellationToken);
            if (Uploads.Count != LoseAnswerOf) return response;
            response.Dispose();
            throw new HttpRequestException("the answer was lost");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _stop.Dispose();
            base.Dispose(disposing);
        }
    }
}
