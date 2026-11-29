using System.Net;
using System.Net.Http.Json;
using System.Text;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static AgentRunner.Tests.AuthorCheckGitTests;

namespace AgentRunner.Tests;

public sealed class AuthorCheckWorkerTests
{
    [Fact]
    public async Task Advertises_free_space_on_the_mount_used_for_staging()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm")) return;
        using var state = new TemporaryDirectory();
        using var staging = new TemporaryDirectory("/dev/shm");
        var stagingDrive = new DriveInfo(staging.Path);
        Directory.CreateSymbolicLink(Path.Combine(state.Path, "post-work"), staging.Path);
        using var http = new HttpClient();
        using var client = new TaskServerClient(http, "executor");
        var worker = new AuthorCheckWorker(client, Options("/bin/true"), state.Path);

        var request = await worker.AdvertiseAsync(new("executor", "instance", 30, 1), state.Path, default);

        Assert.True(request.AcceptAuthorCheck);
        Assert.InRange(request.AuthorCheckDiskFreeBytes!.Value, 0, stagingDrive.TotalSize);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, "write")]
    [InlineData(true, false, "write")]
    [InlineData(true, false, "rename")]
    public async Task Completed_result_survives_cleanup_and_settlement_failures(
        bool restart, bool settlementAlreadyCommitted, string? checkpointFailure)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var root = new TemporaryDirectory();
        var repo = Directory.CreateDirectory(Path.Combine(root.Path, "repo")).FullName;
        var capture = Directory.CreateDirectory(Path.Combine(root.Path, "capture")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(root.Path, "post-work")).FullName;
        var workDirectory = Path.Combine(staging, "attempt-1");
        var checkpoint = workDirectory + ".settlement.json";
        var obstruction = checkpointFailure switch
        {
            "write" => checkpoint + ".tmp",
            "rename" => checkpoint,
            _ => null,
        };
        if (obstruction is not null)
            Directory.CreateDirectory(obstruction);
        var solution = Path.Combine(repo, "check.sln");
        await Git(repo, "init", "--template=");
        await File.WriteAllTextAsync(solution, "base\n");
        await Git(repo, "add", ".");
        await Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "Base");
        var prerequisite = (await Git(repo, "rev-parse", "HEAD")).Trim();
        await File.WriteAllTextAsync(solution, "dirty\n");
        var snapshot = await AuthorCheckGit.CaptureAsync(repo, capture, prerequisite, [], default);

        var runtime = Path.Combine(root.Path, "runtime");
        await File.WriteAllTextAsync(runtime, """
            #!/bin/sh
            cd "$(dirname "$0")"
            case "$1" in
                run) printf 'start\n' >> starts; printf 'fixture build failed\n'; exit 1 ;;
                ps) if [ ! -e cleanup-retried ]; then touch cleanup-retried; exit 1; fi ;;
            esac
            """);
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var lease = new PostWorkLease("attempt", "ac_check", "lease", "container", "executor", "instance",
            "host", 1, 1, now, now.AddSeconds(30), 1, 4);
        var work = new AuthorCheckWork(snapshot, new("repository", prerequisite, "check.sln", Options(runtime).Image!,
            10, 4, 512), "plan", now.AddMinutes(2));
        var reports = new List<AuthorCheckSettlement>();
        var contained = 0;
        using var shutdown = new CancellationTokenSource();
        using var http = new HttpClient(new Handler(async request =>
        {
            switch (request.RequestUri!.Segments[^1])
            {
                case "source":
                    return new(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(capture, "source.bundle"))),
                    };
                case "renew":
                    return JsonResponse(lease with { ExpiresAt = clock.GetUtcNow().UtcDateTime.AddSeconds(30) });
                case "settle":
                    Assert.False(Directory.Exists(workDirectory));
                    reports.Add((await request.Content!.ReadFromJsonAsync<AuthorCheckSettlement>())!);
                    if (reports.Count == 1)
                    {
                        if (restart) shutdown.Cancel();
                        return new(HttpStatusCode.ServiceUnavailable);
                    }
                    return settlementAlreadyCommitted
                        ? new(HttpStatusCode.Conflict)
                        : JsonResponse(new AuthorCheckReceipt("ac_check", "failed", snapshot.Tree, "plan", snapshot.Bytes));
                case "contained":
                    contained++;
                    return JsonResponse(true);
                default:
                    throw new InvalidOperationException($"Unexpected author-check request {request.RequestUri}.");
            }
        })) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, "executor", usesDurableTaskServer: true);

        var worker = new AuthorCheckWorker(client, Options(runtime), repo, clock);
        if (restart)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => worker.RunAsync(work, "grant", lease, workDirectory, shutdown.Token));
            Assert.Single(reports);
            Assert.Equal(0, contained);
            if (checkpointFailure == "rename")
                Assert.True(File.Exists(checkpoint + ".tmp"));
            var recoveredWorker = new AuthorCheckWorker(client, Options(runtime), repo, clock);
            await File.WriteAllTextAsync(PostWorkDaemon.ClaimPath(root.Path),
                System.Text.Json.JsonSerializer.Serialize(lease));
            using var stopPolling = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var authority = new RecoveryAuthority(() =>
            {
                Assert.Null(PostWorkDaemon.ReadPersistedClaim(root.Path));
                stopPolling.Cancel();
            });
            var daemon = new PostWorkDaemon(authority, new ProcessPostWorkStepExecutor(_ => { }),
                "executor", () => "instance", root.Path, 30, TimeSpan.FromMilliseconds(10), _ => { })
            {
                AuthorCheckWorker = recoveredWorker,
            };
            await daemon.RunAsync(stopPolling.Token);
            Assert.True(authority.Polled);
        }
        else
            await worker.RunAsync(work, "grant", lease, workDirectory, default);

        Assert.Equal(new[] { "start" }, await File.ReadAllLinesAsync(Path.Combine(root.Path, "starts")));
        Assert.Equal(2, reports.Count);
        Assert.Equal(reports[0].Authority, reports[1].Authority);
        Assert.Equal(reports[0].ElapsedMs, reports[1].ElapsedMs);
        Assert.All(reports, report =>
        {
            Assert.Equal("failed", report.Status);
            Assert.Equal(1, report.ExitCode);
            Assert.Equal("fixture build failed\n", Encoding.UTF8.GetString(report.Log));
        });
        Assert.Equal(settlementAlreadyCommitted ? 1 : 0, contained);
        Assert.False(Directory.Exists(workDirectory));
        Assert.Empty(Directory.GetFiles(staging, "*.settlement.json*"));
        if (obstruction is not null)
            Assert.True(Directory.Exists(obstruction));
    }

    private sealed class RecoveryAuthority(Action onPoll) : IPostWorkAuthorityPort
    {
        public bool Polled { get; private set; }

        public Task<long> AllocationVersionAsync(CancellationToken ct)
        {
            onPoll();
            Polled = true;
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(1L);
        }

        public Task<PostWorkClaimResponse> ClaimAsync(PostWorkClaimRequest request, CancellationToken ct)
            => throw new InvalidOperationException("Unexpected claim during recovery.");

        public Task<PostWorkLease> RenewAsync(string attemptId, PostWorkRenewRequest request, CancellationToken ct)
            => throw new InvalidOperationException("Unexpected renewal during recovery.");

        public Task<PostWorkSubject> ReportAsync(string attemptId, SubmitPostWorkReportRequest request, CancellationToken ct)
            => throw new InvalidOperationException("Unexpected post-work report during recovery.");
    }

    private static PostWorkHostOptions Options(string runtime)
        => new("container", runtime, "fixture@sha256:" + new string('a', 64), "none", 30);

    private static HttpResponseMessage JsonResponse<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => respond(request);
    }

    private sealed class TemporaryDirectory(string parent = "/tmp") : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateDirectory(
            System.IO.Path.Combine(parent, "author-check-" + Guid.NewGuid().ToString("N")));
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
