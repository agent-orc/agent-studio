using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static AgentRunner.Tests.AuthorCheckGitTests;

namespace AgentRunner.Tests;

public sealed class AuthorCheckWorkerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Withheld_oversized_output_counts_original_bytes(bool multiline)
    {
        var output = new AuthorCheckOutput();
        var marker = string.Join('.', "api", Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        var label = "PRIVATE" + " KEY";
        var key = multiline ? $"-----BEGIN {label}-----\n{Guid.NewGuid():N}\n-----END {label}----- " : "";
        var oversized = Encoding.UTF8.GetBytes(key + new string('é', 16 * 1024 + 1) + " " + marker);
        output.Add("build started\n"u8);
        output.Add(oversized);
        output.Add("\nbuild finished\n"u8);

        var (log, omitted, redacted) = output.Complete();

        Assert.Equal("build started\n[oversized line withheld]\nbuild finished\n", Encoding.UTF8.GetString(log));
        Assert.Equal(oversized.Length, omitted);
        Assert.True(redacted);
    }

    [Fact]
    public void Truncated_output_masks_an_unterminated_key_and_counts_dropped_source_bytes()
    {
        var output = new AuthorCheckOutput();
        var label = "PRIVATE" + " KEY";
        var prefix = Encoding.UTF8.GetBytes($"build started\n-----BEGIN {label}-----\n{Guid.NewGuid():N}\n");
        output.Add(prefix);
        // The byte limit cuts through the final UTF-8 character on the unfinished line.
        var tail = new byte[AuthorCheckProtocol.LogLimit - prefix.Length + 1];
        Array.Fill(tail, (byte)'a');
        "é"u8.CopyTo(tail.AsSpan(tail.Length - 2));
        output.Add(tail);

        var (log, omitted, redacted) = output.Complete();

        Assert.Equal("build started\n[REDACTED_CREDENTIAL]", Encoding.UTF8.GetString(log));
        Assert.Equal(tail.Length, omitted);
        Assert.True(redacted);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Command_host_returns_input_errors_and_accepts_the_next_connection()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var root = new TemporaryDirectory();
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException("Invalid requests cannot call Task Server.")));
        using var client = new TaskServerClient(http, "coding");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var parent = new AuthorCheckParent("run", "coding", "instance", "lease", 1);
        await using var host = new AuthorCheckCommandHost(client, parent, root.Path, deadline.Token);
        foreach (var (input, error) in new[]
        {
            (""" "name":"dotnet build" """, "approved check name"),
            (""" "name":"test","testClass":{"fullyQualifiedName":"A.B|C.D"} """, "one fully qualified test class"),
            (""" "name":"build","environment":{"OTHER":"value"} """, "invalid or unsupported fields"),
        })
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(host.SocketPath), deadline.Token);
            using var stream = new NetworkStream(socket);
            var request = Encoding.UTF8.GetBytes($"{{\"requestId\":\"{Guid.NewGuid()}\",\"additions\":[],{input}}}");
            var size = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(size, request.Length);
            await stream.WriteAsync(size, deadline.Token);
            await stream.WriteAsync(request, deadline.Token);
            using var response = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
            Assert.Contains(error, response.RootElement.GetProperty("error").GetString());
        }
    }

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
    [InlineData(false, false, null, false)]
    [InlineData(true, false, null, false)]
    [InlineData(true, true, null, false)]
    [InlineData(false, false, "write", false)]
    [InlineData(true, false, "write", false)]
    [InlineData(true, false, "rename", false)]
    [InlineData(true, false, "read-final", false)]
    [InlineData(true, true, "read-reserve", false)]
    [InlineData(true, true, "read-all", false)]
    [InlineData(true, false, "fifo-final", false)]
    [InlineData(false, false, null, true)]
    public async Task Completed_result_survives_cleanup_and_settlement_failures(
        bool restart, bool settlementAlreadyCommitted, string? checkpointFailure, bool namedPlan)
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

        var token = $"sat.{Guid.NewGuid():N}.{Guid.NewGuid():N}";
        var keyLabel = "PRIVATE" + " KEY";
        var key = $"-----BEGIN {keyLabel}-----\n{Guid.NewGuid():N}\n{Guid.NewGuid():N}\n-----END {keyLabel}-----";
        await File.WriteAllTextAsync(Path.Combine(root.Path, "output"), $"fixture build failed\n{token}\n{key}\n");
        const string safeLog = "fixture build failed\n[REDACTED_CREDENTIAL]\n[REDACTED_CREDENTIAL]\n";
        var runtime = Path.Combine(root.Path, "runtime");
        await File.WriteAllTextAsync(runtime, """
            #!/bin/sh
            cd "$(dirname "$0")"
            case "$1" in
                run) printf 'start\n' >> starts; printf '%s\n' "$@" > argv; cat output; exit 1 ;;
                ps) if [ ! -e cleanup-retried ]; then touch cleanup-retried; exit 1; fi ;;
            esac
            """);
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var lease = new PostWorkLease("attempt", "ac_check", "lease", "container", "executor", "instance",
            "host", 1, 1, now, now.AddSeconds(30), 1, 4);
        var work = new AuthorCheckWork(snapshot, new("repository", prerequisite, "check.sln", Options(runtime).Image!,
            10, 4, 512, TypedPlan: namedPlan
                ? new("revision", [new("dotnet-restore", "check.sln"), new("dotnet-format", "check.sln")]) : null),
            "plan", now.AddMinutes(2));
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
                        var savedPath = checkpointFailure switch
                        {
                            "write" => checkpoint + ".reserve",
                            "rename" => checkpoint + ".tmp",
                            _ => checkpoint,
                        };
                        var saved = JsonSerializer.Deserialize<AuthorCheckSettlement>(await File.ReadAllTextAsync(savedPath))!;
                        Assert.Equal(safeLog, Encoding.UTF8.GetString(saved.Log));
                        Assert.True(saved.LogRedacted);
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
            if (checkpointFailure == "fifo-final")
            {
                File.Move(checkpoint, checkpoint + ".reserve", overwrite: true);
                using var mkfifo = System.Diagnostics.Process.Start("mkfifo", [checkpoint]);
                await mkfifo.WaitForExitAsync();
                Assert.Equal(0, mkfifo.ExitCode);
            }
            using var lockedFinal = checkpointFailure is "read-final" or "read-all" ? LockCheckpoint(checkpoint) : null;
            using var lockedReserve = checkpointFailure is "read-reserve" or "read-all" ? LockCheckpoint(checkpoint + ".reserve") : null;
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
        var args = await File.ReadAllLinesAsync(Path.Combine(root.Path, "argv"));
        var expected = namedPlan
            ? new[] { "dotnet-restore", "./check.sln", "dotnet-format", "./check.sln" }
            : new[] { "dotnet-build", "./check.sln" };
        Assert.Equal(expected, args[^expected.Length..]);
        Assert.Contains("--network=none", args);
        if (checkpointFailure == "read-all")
            Assert.Single(reports);
        else
        {
            Assert.Equal(2, reports.Count);
            Assert.Equal(reports[0].Authority, reports[1].Authority);
            Assert.Equal(reports[0].ElapsedMs, reports[1].ElapsedMs);
        }
        Assert.All(reports, report =>
        {
            Assert.Equal("failed", report.Status);
            Assert.Equal(1, report.ExitCode);
            Assert.Equal(safeLog, Encoding.UTF8.GetString(report.Log));
            Assert.True(report.LogRedacted);
            Assert.Equal(0, report.OmittedLogBytes);
        });
        Assert.Equal(settlementAlreadyCommitted ? 1 : 0, contained);
        Assert.False(Directory.Exists(workDirectory));
        Assert.Empty(Directory.GetFiles(staging, "*.settlement.json*"));
        if (obstruction is not null)
            Assert.True(Directory.Exists(obstruction));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_and_shutdown_stop_source_import_and_remove_grant_staging(bool shutdownDuringImport)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var root = new TemporaryDirectory();
        var staging = Path.Combine(root.Path, "attempt-1");
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var lease = new PostWorkLease("attempt", "ac_check", "lease", "container", "executor", "instance",
            "host", 1, 1, now, now.AddSeconds(30), 1, 4);
        var work = new AuthorCheckWork(new("base", "commit", "tree", "digest", 1),
            new("repository", "base", "check.sln", Options("/bin/true").Image!, 1, 4, 512), "plan",
            now.AddSeconds(30), now.AddSeconds(1));
        var imports = 0;
        var contained = 0;
        AuthorCheckSettlement? result = null;
        using var shutdown = new CancellationTokenSource();
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            switch (request.RequestUri!.Segments[^1])
            {
                case "source":
                    imports++;
                    if (shutdownDuringImport) shutdown.Cancel();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new InvalidOperationException("Source import should have been interrupted.");
                case "settle":
                    Assert.False(Directory.Exists(staging));
                    result = await request.Content!.ReadFromJsonAsync<AuthorCheckSettlement>(cancellationToken: ct);
                    return JsonResponse(new AuthorCheckReceipt("ac_check", "timed-out", "tree", "plan", 1));
                case "contained":
                    Assert.False(Directory.Exists(staging));
                    contained++;
                    return JsonResponse(true);
                default:
                    throw new InvalidOperationException("Unexpected author-check request.");
            }
        })) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, "executor", usesDurableTaskServer: true);

        var worker = new AuthorCheckWorker(client, Options("/bin/true"), root.Path, clock);
        await worker.RunAsync(work, "grant", lease, staging, shutdown.Token);

        Assert.Equal(1, imports);
        Assert.False(Directory.Exists(staging));
        Assert.Empty(Directory.GetFiles(root.Path));
        Assert.Equal(shutdownDuringImport ? 1 : 0, contained);
        Assert.Equal(shutdownDuringImport ? null : "timed-out", result?.Status);
    }

    [Fact]
    public Task Exit_125_before_step_evidence_is_preserved_when_inspect_cannot_confirm_refusal()
        => Named_worker_runs_approved_steps_and_settles_observed_results("exit-125-before-evidence", "unavailable");

    [Theory]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [InlineData("prepare", "passed")]
    [InlineData("build", "passed")]
    [InlineData("test", "passed")]
    [InlineData("class", "passed")]
    [InlineData("missing-class", "failed")]
    [InlineData("lint", "passed")]
    [InlineData("red-build", "failed")]
    [InlineData("exit-124", "failed")]
    [InlineData("unavailable-build", "unavailable")]
    [InlineData("slow-build", "timed-out")]
    [InlineData("expired-build", "timed-out")]
    public async Task Named_worker_runs_approved_steps_and_settles_observed_results(string scenario, string expectedStatus)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var root = new TemporaryDirectory();
        var repo = Directory.CreateDirectory(Path.Combine(root.Path, "repo")).FullName;
        var capture = Directory.CreateDirectory(Path.Combine(root.Path, "capture")).FullName;
        var checkout = Path.Combine(root.Path, "work");
        if (scenario == "unavailable-build") Directory.CreateDirectory(checkout);
        var project = "Fixture.Tests.csproj";
        var fixtureClass = typeof(AuthorCheckExactClassFixture).FullName!;
        var assembly = typeof(AuthorCheckExactClassFixture).Assembly.Location;
        await File.WriteAllTextAsync(Path.Combine(repo, project),
            $"<Project><PropertyGroup><TargetPath>{System.Security.SecurityElement.Escape(assembly)}</TargetPath></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(repo, "source.txt"), "fixture\n");
        await Git(repo, "init", "--template=");
        await Git(repo, "add", ".");
        await Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "Base");
        var prerequisite = (await Git(repo, "rev-parse", "HEAD")).Trim();
        var snapshot = await AuthorCheckGit.CaptureAsync(repo, capture, prerequisite, [], default);
        var runtime = Path.Combine(root.Path, scenario switch
        {
            "slow-build" => "slow-runtime",
            "exit-125-before-evidence" => "exit-125-runtime",
            _ => "runtime",
        });
        await File.WriteAllTextAsync(runtime, """
            #!/bin/sh
            set -eu
            if [ "${0##*/}" = exit-125-runtime ]; then
                [ "$1" != inspect ] || exit 1
                [ "$1" != run ] || exec sh -c 'exit 125'
            fi
            [ "$1" = run ] || exit 0
            shift
            while [ "$1" != --entrypoint ]; do
                if [ "$1" = --mount ]; then
                    snapshot=${2#type=bind,src=}
                    snapshot=${snapshot%,dst=/snapshot,readonly}
                    shift
                fi
                shift
            done
            shift 7
            script=$1 label=$2
            shift 4
            if [ "${0##*/}" = slow-runtime ]; then
                set -- /bin/sh -ec "$script" "$label" "$(dirname "$0")/work" "$snapshot" "$@"
                exec timeout 2s "$@"
            fi
            exec /bin/sh -ec "$script" "$label" "$(dirname "$0")/work" "$snapshot" "$@"
            """);
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = Options(runtime);
        const int budget = 240;
        var profile = new AuthorCheckProfile("repository", prerequisite, "check.sln", options.Image!, budget, 4, 512,
            new string('b', 64));
        var name = scenario switch
        {
            "class" or "missing-class" => "test",
            "red-build" or "exit-124" or "exit-125-before-evidence" or "unavailable-build" or "slow-build" or "expired-build" => "build",
            _ => scenario,
        };
        var planSteps = new List<AuthorCheckPlanStep> { new("prepare", "test -f source.txt; touch prepared") };
        if (name is "build" or "test")
            planSteps.Add(new("build-1", scenario switch
            {
                "red-build" => "test -f prepared; printf 'Error: fixture build failed\n'; exit 9",
                "exit-124" => "exit 124",
                "slow-build" => "printf 'Started slow build\n'; sleep 20",
                _ => "test -f prepared; touch built",
            }));
        if (name == "lint")
            planSteps.Add(new("lint-1", "test -f prepared; printf 'Fixture lint passed\n'"));
        AuthorCheckTestClass? selector = null;
        if (name == "test")
        {
            if (scenario == "test")
                planSteps.Add(new("test-1", $"test -f built; dotnet vstest '{assembly}' " +
                    $"'/TestCaseFilter:FullyQualifiedName={fixtureClass}.ExercisesTheory'"));
            else
            {
                selector = new(scenario == "class" ? fixtureClass : "AgentRunner.Tests.MissingClass");
                planSteps.Add(new("test-1", "unused by the adapter", project));
            }
        }

        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var acquired = scenario == "expired-build" ? now.AddSeconds(-budget - 1) : now;
        var lease = new PostWorkLease("attempt", "ac_check", "lease", "container", "executor", "instance",
            "host", 1, 1, acquired, now.AddSeconds(30), 1, 4);
        if (scenario == "exit-125-before-evidence")
            lease = lease with { PhysicalGrant = new("host", 1, 4, new(512L << 20, 256)) };
        var work = new AuthorCheckWork(snapshot, profile, AuthorCheckProtocol.PlanDigest(profile.PlanRevision!, name),
            now.AddSeconds(AuthorCheckProtocol.WorkSeconds), Plan: new(name, AuthorCheckProtocol.ProfileDigest(profile), budget, planSteps, selector));
        AuthorCheckSettlement? settlement = null;
        using var http = new HttpClient(new Handler(async request =>
        {
            switch (request.RequestUri!.Segments[^1])
            {
                case "source":
                    Assert.NotEqual("expired-build", scenario);
                    return new(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(capture, "source.bundle"))),
                    };
                case "renew":
                    clock.Advance(TimeSpan.FromSeconds(1));
                    return JsonResponse(lease with { ExpiresAt = clock.GetUtcNow().UtcDateTime.AddSeconds(30) });
                case "settle":
                    settlement = await request.Content!.ReadFromJsonAsync<AuthorCheckSettlement>();
                    return JsonResponse(new AuthorCheckReceipt("ac_check", expectedStatus, snapshot.Tree, work.PlanDigest, snapshot.Bytes));
                default:
                    throw new InvalidOperationException($"Unexpected author-check request {request.RequestUri}.");
            }
        })) { BaseAddress = new Uri("http://localhost") };
        using var client = new TaskServerClient(http, "executor", usesDurableTaskServer: true);
        var worker = new AuthorCheckWorker(client, options, repo, clock);
        await worker.RunAsync(work, "grant", lease, Path.Combine(root.Path, "staging"), default);

        Assert.NotNull(settlement);
        var log = Encoding.UTF8.GetString(settlement.Log);
        Assert.True(expectedStatus == settlement.Status, $"Expected {expectedStatus}, got {settlement.Status}.\n{log}");
        var observed = settlement.Steps!;
        if (scenario == "expired-build")
        {
            Assert.Empty(observed);
            Assert.False(Directory.Exists(checkout));
        }
        else if (scenario is "unavailable-build" or "exit-125-before-evidence")
            Assert.Empty(observed);
        else
            Assert.Equal(planSteps.Select(step => step.Id), observed.Select(step => step.Id));
        if (scenario is "test" or "class") Assert.Matches(@"Total:\s+2\b", log);
        if (scenario == "class") Assert.True(observed[^1].TestsMatched);
        if (scenario == "missing-class")
        {
            Assert.False(observed[^1].TestsMatched);
            Assert.Contains("No tests matched the exact class AgentRunner.Tests.MissingClass.", log);
        }
        if (scenario == "red-build")
        {
            Assert.Equal(9, observed[^1].ExitCode);
            Assert.Contains("Error: fixture build failed", log);
        }
        if (scenario == "exit-124") Assert.Equal(124, observed[^1].ExitCode);
        if (scenario == "exit-125-before-evidence") Assert.Equal(125, settlement.ExitCode);
        if (expectedStatus == "timed-out")
        {
            Assert.Equal(124, settlement.ExitCode);
            Assert.Contains("Execution deadline reached", log);
            if (scenario == "slow-build") Assert.Null(observed[^1].ExitCode);
        }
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

    private static FileStream LockCheckpoint(string path)
    {
        var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<IOException>(() => File.OpenRead(path));
        return locked;
    }

    private static HttpResponseMessage JsonResponse<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : this((request, _) => respond(request)) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => respond(request, ct);
    }

    private sealed class TemporaryDirectory(string parent = "/tmp") : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateDirectory(
            System.IO.Path.Combine(parent, "author-check-" + Guid.NewGuid().ToString("N")));
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}

public sealed class AuthorCheckExactClassFixture
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ExercisesTheory(int value) => Assert.InRange(value, 1, 2);
}

public sealed class AuthorCheckExactClassFixtureSibling
{
    [Fact]
    public void NeighbouringClass() => Assert.True(typeof(AuthorCheckExactClassFixtureSibling).IsClass);
}
