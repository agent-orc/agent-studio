using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts.BatchGate;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

public sealed partial class BoardEndpointBenchmarks
{
    private const int MixedRounds = 8;
    private const int ProjectCount = 4;
    private const int BatchPending = 7;
    private const int ReviewPending = 4;
    private const string ReplayRunner = "benchmark-runner";
    private const string ReviewInstance = "benchmark-review";

    [SkippableTheory]
    [InlineData(1_500)]
    [InlineData(7_500)]
    [InlineData(30_000)]
    public void Batch_planner_publication_lookup_replay(int count)
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("RUN_BOARD_MIXED_REPLAY") == "1",
            "Set RUN_BOARD_MIXED_REPLAY=1 to measure the batch planner.");
        using var root = new AgentStudio.TestSupport.TempWorkspace("atp-plan-perf");
        var watch = Path.Combine(root.Path, "projects", "benchmark");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "benchmark",
            ["WatchPaths:0:Path"] = watch,
            ["TaskRepository"] = root.Path,
            ["TaskIndexCache:ReaderDiagnostics"] = "true",
            ["TaskIndexCache:SafetyTtlSeconds"] = "3600",
        }).Build();

        using var baseFactory = new TestHostFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddConfiguration(config));
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
            builder.ConfigureLogging(logging => logging.ClearProviders());
        });
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scanner = services.GetRequiredService<TaskScannerService>();
        var archiveCount = count * 85 / 100;
        var cards = Enumerable.Range(0, count).Select(i => new TaskInfo
        {
            Id = $"card-{i}", Key = $"PERF-{i}", TaskKey = $"path-alias-{i}",
            State = i < archiveCount ? TaskStates.Archive : TaskStates.AutoReview,
            WatchPath = watch, FolderPath = Path.Combine(watch, $"card-{i}"), ProjectName = "benchmark",
            Tags = [$"area:{i % 5}"],
        }).ToList();
        var index = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config,
            () => cards, timeProvider: new FakeTimeProvider());
        scanner.SetIndexCache(index);
        var publication = index.GetSnapshotPublication();
        using var pin = scanner.PinBoardRead(publication);
        var store = services.GetRequiredService<BatchGateStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        foreach (var card in publication.Live.Take(BatchPending))
        {
            SeedReview(authority, card);
            SeedDeferredBatch(store, card, now);
        }
        var waiting = store.ListPending();
        var git = services.GetRequiredService<AgentStudio.Git.GitService>();
        var scanBuilder = new BatchGateSnapshotBuilder(store, authority, scanner, git, scanner.FindJob);
        var indexedBuilder = new BatchGateSnapshotBuilder(store, authority, scanner, git);
        var options = new BatchGateFormationOptions();
        const int rounds = 6;
        const int repetitions = 128;
        var samples = new List<object>();
        using var process = Process.GetCurrentProcess();
        var hostLoadBefore = ReadLoad();
        var before = Build(scanBuilder);
        var indexFirstRead = Measure(indexedBuilder, 1);
        Assert.Equal(publication.Live.Count + count, indexFirstRead.Work.SnapshotRows);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(Build(indexedBuilder)));
        Assert.Equal(BatchPending, before.Waiting.Count);

        // Warm both paths before alternating the order of paired CPU samples.
        for (var i = 0; i < 32; i++)
        {
            Build(scanBuilder);
            Build(indexedBuilder);
        }

        for (var round = 0; round < rounds; round++)
        {
            PlannerSample scan;
            PlannerSample indexed;
            if (round % 2 == 0)
            {
                scan = Measure(scanBuilder, repetitions);
                indexed = Measure(indexedBuilder, repetitions);
            }
            else
            {
                indexed = Measure(indexedBuilder, repetitions);
                scan = Measure(scanBuilder, repetitions);
            }
            Assert.Equal((long)repetitions * BatchPending * publication.Live.Count, scan.Work.IdentityRows);
            Assert.Equal((long)repetitions * BatchPending, indexed.Work.IdentityRows);
            samples.Add(new { round, scan, indexed });
        }

        var result = JsonSerializer.Serialize(new
        {
            count, live = publication.Live.Count, archived = archiveCount, waiting = BatchPending,
            repetitions, indexFirstRead, samples, hostLoadBefore, hostLoadAfter = ReadLoad(),
            maximumTicksPerHour = 120,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        if (Environment.GetEnvironmentVariable("BOARD_MIXED_REPLAY_OUT") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"batch-planner-{count}.json"), result);
        }
        else
        {
            output.WriteLine(result);
        }

        BatchPlanInput Build(BatchGateSnapshotBuilder builder)
            => builder.Build("benchmark", "develop", waiting, options, now);

        PlannerSample Measure(BatchGateSnapshotBuilder builder, int runs)
        {
            var work = index.Work!;
            var before = work.Snapshot().GetValueOrDefault("batch-plan-input");
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < runs; i++)
                Build(builder);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            process.Refresh();
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            return new(cpuMs, elapsed, allocatedBytes,
                work.Snapshot()["batch-plan-input"] - before);
        }
    }

    private sealed record PlannerSample(double CpuMs, double ElapsedMs,
        long AllocatedBytes, TaskIndexWorkTotals Work);

    [SkippableTheory]
    [InlineData(1_500)]
    [InlineData(7_500)]
    [InlineData(30_000)]
    public async Task Mixed_file_workspace_replay(int count)
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("RUN_BOARD_MIXED_REPLAY") == "1",
            "Set RUN_BOARD_MIXED_REPLAY=1 to measure the mixed replay.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var ct = deadline.Token;
        var root = Directory.CreateTempSubdirectory("board-mixed-replay-").FullName;
        var projects = Enumerable.Range(0, ProjectCount).Select(i => Path.Combine(root, "projects", $"benchmark-{i}")).ToArray();
        var settings = new Dictionary<string, string?>
        {
            ["TaskRepository"] = root,
            ["Board:Source"] = BoardSourceSetting.Workspace,
            ["TaskIndexCache:ReaderDiagnostics"] = "true",
            ["TaskIndexCache:RefreshCoalesceMilliseconds"] = "0",
            ["TaskIndexCache:ReconciliationSeconds"] = "3600",
            ["GitStateIndex:MaxRetries"] = "0",
        };
        for (var i = 0; i < projects.Length; i++)
        {
            settings[$"WatchPaths:{i}:Name"] = Path.GetFileName(projects[i]);
            settings[$"WatchPaths:{i}:Path"] = projects[i];
            settings[$"WatchPaths:{i}:RootPath"] = projects[i];
        }

        try
        {
            Seed(projects[0], count, projects);
            using var baseFactory = new TestHostFactory();
            using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(settings));
                builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
                builder.ConfigureLogging(logging => logging.ClearProviders());
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
            var services = factory.Services;
            var index = services.GetRequiredService<TaskIndexCache>();
            var scanner = services.GetRequiredService<TaskScannerService>();
            var batch = services.GetRequiredService<BatchGatePilotService>();
            var batchStore = services.GetRequiredService<BatchGateStore>();
            var authority = services.GetRequiredService<AttemptAuthorityService>();
            var replay = new List<ReplaySample>();
            var hostLoadBefore = ReadLoad();
            using var process = Process.GetCurrentProcess();

            // Each cold publication has a fresh scanner and index. Host boot,
            // seeding and the process-wide filesystem cache are outside it.
            for (var sample = 0; sample < 3; sample++)
            {
                var freshScanner = ActivatorUtilities.CreateInstance<TaskScannerService>(services);
                var coldIndex = new TaskIndexCache(freshScanner, NullLogger<TaskIndexCache>.Instance,
                    services.GetRequiredService<IConfiguration>(), new FakeTimeProvider());
                await Measure("cold-publication", async () =>
                {
                    await coldIndex.WaitForFirstPublicationAsync(ct);
                    Assert.Equal(count, coldIndex.TryGetPublished()!.Live.Count + coldIndex.TryGetPublished()!.Archive.Count);
                    return 0;
                }, coldIndex);
            }

            await index.WaitForFirstPublicationAsync(ct);
            var publication = index.TryGetPublished()!;
            Assert.Equal(count * 85 / 100, publication.Archive.Count);
            Assert.Equal(count - publication.Archive.Count, publication.Live.Count);
            Assert.Equal(ProjectCount, publication.Live.Select(task => task.ProjectName).Distinct().Count());

            using var registration = await client.PutAsJsonAsync($"/api/v1/runners/{ReplayRunner}",
                new Contract.RegisterRunnerRequest(ReplayRunner, "review-host", ReviewInstance, "1.0.0",
                    Contract.TaskServerProtocol.Current, [Contract.ReviewCapabilities.ReviewExecutor,
                        Contract.ReviewCapabilities.BaselineComparison, Contract.ReviewCapabilities.DependencyPreparation,
                        Contract.ReviewCapabilities.GitMaterialization, Contract.ReviewCapabilities.SemanticReview]), ct);
            await RequireStatus(registration, HttpStatusCode.OK, ct);
            foreach (var card in publication.Live.Where(task => task.State == TaskStates.AutoReview).Take(ReviewPending))
                SeedReview(authority, card);
            var clock = services.GetRequiredService<TimeProvider>();
            foreach (var card in publication.Live.Where(task => task.State == TaskStates.Backlog).Take(BatchPending))
                SeedDeferredBatch(batchStore, card, clock.GetUtcNow());

            const string board = "/api/tasks/grouped?includeLegacyReviewLane=false";
            var editable = publication.Live.First(task => task.State == TaskStates.Backlog);
            var editRoute = $"/api/tasks/{editable.Id}/title?watchPath={Uri.EscapeDataString(editable.WatchPath)}";
            var archiveCard = publication.Archive[0];
            string? tag = null;
            var serial = 0;

            // Cold initialization leaves the first full reconciliation due.
            // Prime it before timing the steady targeted edit path.
            await Reconcile();
            await ReadBoard(HttpStatusCode.OK);
            await Claim();
            await Review();
            await Tick();
            await Measure("task-search-cold", Search);
            for (var round = 0; round < MixedRounds; round++)
            {
                // The preceding reconciliation can advance the signature even
                // when the rebuilt body still matches the client's ETag.
                var boardPoll = round % 2 == 0 ? "board-304" : "board-304-after-reconciliation";
                await Measure(boardPoll, () => ReadBoard(HttpStatusCode.NotModified));
                await Measure("coding-claim", Claim);
                await Measure("review-claim", Review);
                await Measure("batch-tick", Tick);
                await Measure("task-search", Search);
                await Measure("project-filter", () =>
                {
                    Assert.NotEmpty(scanner.ScanAutomationJobsWithArchive(projects[round % projects.Length]));
                    return Task.FromResult(0L);
                });
                await Measure("archive-lookup", () =>
                {
                    Assert.Equal(archiveCard.Id, scanner.FindJob(archiveCard.Id, archiveCard.WatchPath)?.Id);
                    return Task.FromResult(0L);
                });
                await Measure("one-card-edit", Edit);
                await Measure("board-rebuild", () => ReadBoard(HttpStatusCode.OK));
                if (round % 2 == 0)
                    await Measure("reconciliation", Reconcile);
            }

            Assert.Equal(BatchPending, batchStore.ListPending().Count);
            Assert.Equal(ReviewPending, authority.ListPendingReviewAttempts().Count);
            Assert.All(replay.Where(sample => sample.Operation == "one-card-edit"), sample =>
            {
                Assert.True(sample.Work["one-card-edit"].IdentityRows > 0);
                Assert.Equal(1, sample.Work["targeted-publication"].Calls);
                Assert.Equal(publication.Live.Count - 1, sample.Work["targeted-publication"].MarkerRows);
            });
            Assert.All(replay.Where(sample => sample.Operation == "batch-tick"), sample =>
                Assert.True(sample.Work["batch-tick"].IdentityRows >= BatchPending * publication.Live.Count));
            Assert.All(replay.Where(sample => sample.Operation is "board-304" or "board-304-after-reconciliation"), sample =>
                Assert.Equal(0, sample.ResponseBytes));
            Assert.All(replay.Where(sample => sample.Operation == "reconciliation"), sample =>
                Assert.Equal(count, sample.FolderStampProbes));
            Assert.All(replay.Where(sample => sample.Operation == "archive-lookup"), sample =>
                Assert.Equal(count, sample.Work["find-job"].IdentityRows));

            var summary = replay.GroupBy(sample => sample.Operation).Select(group =>
            {
                var rate = TriggersPerHour(group.Key);
                var meanCpu = group.Average(sample => sample.CpuMs);
                return new
                {
                    operation = group.Key, samples = group.Count(), triggersPerHour = rate,
                    cpuSecondsPerHour = rate * meanCpu / 1000,
                    elapsedMs = Percentiles(group.Select(sample => sample.ElapsedMs)),
                    cpuMs = Percentiles(group.Select(sample => sample.CpuMs)),
                    allocatedBytes = Percentiles(group.Select(sample => (double)sample.AllocatedBytes)),
                };
            }).OrderByDescending(row => row.cpuSecondsPerHour).ToArray();
            var result = JsonSerializer.Serialize(new
            {
                count, live = publication.Live.Count, archived = publication.Archive.Count,
                archiveShare = (double)publication.Archive.Count / count, projects = ProjectCount,
                fanOut = new { requestConcurrency = 1, coldScannerWorkers = Math.Min(4, Environment.ProcessorCount),
                    boardClients = 1, codingRunners = 1, reviewExecutors = 1, reviewPending = ReviewPending,
                    batchPending = BatchPending },
                host = new { Environment.MachineName, os = RuntimeInformation.OSDescription,
                    runtime = RuntimeInformation.FrameworkDescription, Environment.ProcessorCount,
                    before = hostLoadBefore, after = ReadLoad(), cgroupCpu = ReadOptional("/sys/fs/cgroup/cpu.max") },
                totalCpuSecondsPerHour = summary.Sum(row => row.cpuSecondsPerHour), summary, replay,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            output.WriteLine(string.Join(Environment.NewLine, summary.Select(row =>
                $"{row.operation,-20} {row.cpuSecondsPerHour:F3} CPU s/h | p50 {row.elapsedMs.P50:F2} ms | p95 {row.elapsedMs.P95:F2} ms")));
            if (Environment.GetEnvironmentVariable("BOARD_MIXED_REPLAY_OUT") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(Path.Combine(directory, $"mixed-replay-{count}.json"), result, ct);
            }
            else
            {
                output.WriteLine(result);
            }

            async Task Measure(string operation, Func<Task<long>> action, TaskIndexCache? measuredIndex = null)
            {
                var source = measuredIndex ?? index;
                var work = source.Work!;
                var before = work.Snapshot();
                var folderReloads = Interlocked.Read(ref source.FolderReloads);
                var folderStampProbes = Interlocked.Read(ref source.FolderStampProbes);
                var cpu = process.TotalProcessorTime;
                var allocations = GC.GetTotalAllocatedBytes(precise: true);
                var start = Stopwatch.GetTimestamp();
                var responseBytes = await action();
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocations;
                process.Refresh();
                var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                var delta = work.Snapshot()
                    .Select(pair => (pair.Key, Work: pair.Value - before.GetValueOrDefault(pair.Key)))
                    .Where(pair => pair.Work != default)
                    .ToDictionary(pair => pair.Key, pair => pair.Work, StringComparer.Ordinal);
                replay.Add(new ReplaySample(operation, elapsed, cpuMs, allocated, responseBytes,
                    Interlocked.Read(ref source.FolderReloads) - folderReloads,
                    Interlocked.Read(ref source.FolderStampProbes) - folderStampProbes, delta));
            }

            async Task<long> ReadBoard(HttpStatusCode expected)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, board);
                if (expected == HttpStatusCode.NotModified)
                    request.Headers.TryAddWithoutValidation("If-None-Match", tag);
                using var response = await client.SendAsync(request, ct);
                await RequireStatus(response, expected, ct);
                tag = response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("Board ETag is missing.");
                return (await response.Content.ReadAsByteArrayAsync(ct)).LongLength;
            }

            async Task<long> Claim()
            {
                using var response = await client.PostAsJsonAsync("/api/runner/claim",
                    new RunnerClaimRequest(ReplayRunner, ReplayRunner, "coding-host", 1, "benchmark",
                        BootstrapMaxParallelism: 1), ct);
                using var json = await ReadJson(response, ct);
                Assert.Equal("empty", json.RootElement.GetProperty("status").GetString());
                return response.Content.Headers.ContentLength ?? 0;
            }

            async Task<long> Review()
            {
                using var response = await client.PostAsJsonAsync($"/api/v1/runners/{ReplayRunner}/review-claims",
                    new Contract.ReviewClaimRequest(ReplayRunner, ReviewInstance, 120, 1), ct);
                using var json = await ReadJson(response, ct);
                Assert.Equal(Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements,
                    json.RootElement.GetProperty("reason").GetString());
                return response.Content.Headers.ContentLength ?? 0;
            }

            async Task<long> Tick()
            {
                await batch.TickAsync(ct);
                return 0;
            }

            async Task<long> Search()
            {
                using var response = await client.GetAsync($"/api/search?domains=tasks&q=PERF-{count}", ct);
                using var json = await ReadJson(response, ct);
                Assert.Equal($"PERF-{count}", json.RootElement.GetProperty("tasks")[0].GetProperty("referenceKey").GetString());
                return response.Content.Headers.ContentLength ?? 0;
            }

            async Task<long> Edit()
            {
                var title = "Mixed replay edit " + ++serial;
                using var response = await client.PutAsJsonAsync(editRoute, new { title }, ct);
                await RequireStatus(response, HttpStatusCode.OK, ct);
                var current = await index.WaitForCurrentMutationPublicationAsync(ct);
                Assert.Contains(current.Live, card => card.Id == editable.Id && card.Title == title);
                return response.Content.Headers.ContentLength ?? 0;
            }

            async Task<long> Reconcile()
            {
                var generation = index.TryGetPublished()!.Generation;
                await index.QueueReconciliation().WaitAsync(ct);
                Assert.True(index.TryGetPublished()!.Generation > generation);
                return 0;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Model one hour of triggers. Sample repetitions are for quantiles, not rate estimation.
    private static int TriggersPerHour(string operation) => operation switch
    {
        "board-304" => 236,
        "board-304-after-reconciliation" => 4,
        "coding-claim" => 720,
        "review-claim" => 720,
        "batch-tick" => 120,
        "one-card-edit" or "board-rebuild" => 40,
        "project-filter" or "task-search" => 60,
        "reconciliation" => 4,
        "cold-publication" or "task-search-cold" => 1,
        "archive-lookup" => 0, // Diagnostic control. Batch identity lookups are already charged to the tick.
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };

    private static void SeedReview(AttemptAuthorityService authority, TaskInfo card)
    {
        var key = card.Key!;
        var run = authority.AcquireRun(key, card.ProjectName, null, "coding-runner", "coding-host", 60, "acquire-" + key).RunAttempt!;
        var sha = new string('7', 40);
        var envelope = new Contract.ImmutableResultEnvelope(run.RepositoryId, run.AttemptId, new string('0', 40), sha,
            "refs/agent-studio/results/" + run.AttemptId, null, new string('1', 64));
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + key),
            Outcome = "done", ResultSha = sha, ResultEnvelope = envelope,
            ResultEnvelopeDigest = Contract.ResultEnvelopeDigest.Compute(envelope),
        });
        Assert.True(settled.Accepted, settled.Message);
        var plan = new Contract.ReviewPlanDto(
            [new Contract.ReviewCommandDto("verify-1", "build-tests", "sh", ["-lc", "dotnet test"],
                TimeoutSeconds: 120, CompareToBaseline: true)],
            ["build-tests"], LibraryVersion: Contract.ReviewLibraryStepPolicy.Version);
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            key, card.ProjectName, sha, run.AttemptId, "requirements-hash", "policy-hash", [],
            "review-create-" + key, Plan: plan));
        Assert.True(review.Accepted, review.Message);
    }

    private static void SeedDeferredBatch(BatchGateStore store, TaskInfo card, DateTimeOffset now)
    {
        var key = card.Key!;
        var subject = new BatchGateSubject(key, card.ProjectName, card.WatchPath, "develop",
            "default", "profile", "benchmark", "refs/agent-studio/results/" + key, new string('7', 40),
            "run-" + key, 1, 1, new string('7', 40), SettledEnvelope: true, ModelReviewPassed: true,
            BuildTestDeferredToBatch: true, CurrentGeneration: false, ActivePerTaskGate: false,
            OwningBatchId: null, DocumentationOnly: false, ReviewCompletedAtUtc: now, EnqueueSequence: 0);
        store.Enqueue(new BatchGatePendingRecord("review-" + key, subject, card.WatchPath, card.WatchPath,
            card.FolderPath, "batch", "task", now));
    }

    private static async Task<JsonDocument> ReadJson(HttpResponseMessage response, CancellationToken ct)
    {
        await RequireStatus(response, HttpStatusCode.OK, ct);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }

    private static async Task RequireStatus(HttpResponseMessage response, HttpStatusCode expected, CancellationToken ct)
    {
        if (response.StatusCode != expected)
            Assert.Fail($"Expected {(int)expected}, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
    }

    private static Quantiles Percentiles(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return new(ordered[(int)Math.Ceiling(ordered.Length * 0.50) - 1],
            ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1]);
    }

    private static double[]? ReadLoad() => ReadOptional("/proc/loadavg")?.Split(' ').Take(3)
        .Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();

    private static string? ReadOptional(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

    private sealed record Quantiles(double P50, double P95);
    private sealed record ReplaySample(string Operation, double ElapsedMs, double CpuMs, long AllocatedBytes,
        long ResponseBytes, long FolderReloads, long FolderStampProbes, IReadOnlyDictionary<string, TaskIndexWorkTotals> Work);
}
