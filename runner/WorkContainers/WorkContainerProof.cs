using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentRunner.Execution;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.WorkContainers;

/// <summary>Records launch timings and counts runtime mutations for the denial drills.</summary>
public sealed class CountingWorkContainerRuntime(IWorkContainerRuntime inner, TimeProvider? clock = null) : IWorkContainerRuntime
{
    public sealed record Call(string Operation, string Resource, DateTimeOffset StartedAtUtc, double Milliseconds,
        bool? Succeeded, string? Output, IReadOnlyList<string> Arguments);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    public ConcurrentQueue<Call> Calls { get; } = new();
    private int _mutations;
    private int _starts;
    public int Mutations => Volatile.Read(ref _mutations);
    public int Starts => Volatile.Read(ref _starts);

    public Task<bool> IsAvailableAsync(CancellationToken ct) => inner.IsAvailableAsync(ct);
    public Task<bool> ImagePresentAsync(string image, CancellationToken ct) => inner.ImagePresentAsync(image, ct);
    public Task<WorkRuntimeResult> PullAsync(string image, CancellationToken ct)
    {
        Interlocked.Increment(ref _mutations);
        return MeasureAsync("pull", image, ["pull", "--quiet", image], () => inner.PullAsync(image, ct));
    }
    public Task<WorkRuntimeResult> CreateVolumeAsync(string name, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
    { Interlocked.Increment(ref _mutations); return inner.CreateVolumeAsync(name, labels, ct); }
    public Task<WorkRuntimeResult> CreateContainerAsync(IReadOnlyList<string> createArguments, CancellationToken ct)
    {
        Interlocked.Increment(ref _mutations);
        var name = WorkContainerLauncherPolicy.Values(createArguments, "--name").Single();
        return MeasureAsync("create", name, createArguments, () => inner.CreateContainerAsync(createArguments, ct));
    }
    public Task<WorkRuntimeResult> PrepareAsync(IReadOnlyList<string> prepareArguments, CancellationToken ct)
    { Interlocked.Increment(ref _mutations); return inner.PrepareAsync(prepareArguments, ct); }
    public Task<WorkRuntimeResult> StartAsync(string container, CancellationToken ct)
    {
        Interlocked.Increment(ref _mutations);
        Interlocked.Increment(ref _starts);
        return MeasureAsync("start", container, ["start", container], () => inner.StartAsync(container, ct));
    }

    private async Task<WorkRuntimeResult> MeasureAsync(string operation, string name, IReadOnlyList<string> arguments,
        Func<Task<WorkRuntimeResult>> call)
    {
        var watch = Stopwatch.StartNew();
        var started = _clock.GetUtcNow();
        WorkRuntimeResult? result = null;
        try
        {
            result = await call();
            return result;
        }
        finally { Calls.Enqueue(new(operation, name, started, watch.Elapsed.TotalMilliseconds, result?.Ok, result?.Output, arguments)); }
    }
    public Task<int?> WaitAsync(string container, CancellationToken ct) => inner.WaitAsync(container, ct);
    public Task<WorkRuntimeResult> LogsAsync(string container, CancellationToken ct) => inner.LogsAsync(container, ct);
    public Task<WorkRuntimeResult> RemoveContainerAsync(string container, CancellationToken ct)
    { Interlocked.Increment(ref _mutations); return inner.RemoveContainerAsync(container, ct); }
    public Task<WorkRuntimeResult> RemoveVolumeAsync(string volume, CancellationToken ct)
    { Interlocked.Increment(ref _mutations); return inner.RemoveVolumeAsync(volume, ct); }
    public Task<ManagedWorkInventory> ListManagedAsync(string hostId, string? attemptId, CancellationToken ct)
        => inner.ListManagedAsync(hostId, attemptId, ct);
}

public sealed record WorkContainerProofOptions(
    string HostId,
    string Image,
    string Source,
    string Sha,
    string RepositoryKey,
    int Attempts,
    int Parallel,
    int GrantHalfCores,
    string ReportDirectory,
    string GateScript,
    bool ImageLayersLocal,
    string? VerdictDirectory = null,
    string? WarmRepositoryKey = null);

/// <summary>
/// DP-S3 acceptance proof on a real Docker or Podman host: over-budget denial,
/// SHA mismatch before work, restart reconciliation without resurrection, N
/// container attempts with verified cleanup, and the same N attempts through
/// the process executor as the baseline. Writes proof.json and proof.md.
/// </summary>
public static class WorkContainerProof
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public sealed record ProcessAttempt(int Index, double GrantToFirstCommandMs, double MaterializeMs, double CommandMs,
        double WallMs, bool ColdRepository, IReadOnlyDictionary<string, string> Cache, int ExitCode, string Bound);

    public static Task<int> RunAsync(WorkContainerProofOptions options, WorkContainerSettings settings,
        TextWriter output, CancellationToken ct)
        => RunAsync(options, settings, new CliWorkContainerRuntime(settings.Runtime, settings.Launcher), output, ct);

    internal static async Task<int> RunAsync(WorkContainerProofOptions options, WorkContainerSettings settings,
        IWorkContainerRuntime runtime, TextWriter output, CancellationToken ct, TimeProvider? clock = null, Func<HostMemory>? readMemory = null)
    {
        Directory.CreateDirectory(options.ReportDirectory);
        var counting = new CountingWorkContainerRuntime(runtime, clock);
        readMemory ??= HostMemory.Read;
        var executor = new WorkContainerExecutor(counting, settings, readMemory, clock, log: output.WriteLine);
        var isolated = options.WarmRepositoryKey is not null;
        try
        {
            return await RunProofAsync(options, settings, counting, executor, output, readMemory, ct);
        }
        catch (Exception ex) when (isolated && ex is not OutOfMemoryException)
        {
            output.WriteLine($"Pilot interrupted: {ex.Message}");
            await File.WriteAllTextAsync(Path.Combine(options.ReportDirectory, "proof.md"),
                $"# Work container pilot\n\n## NO-GO\n\n{ex.Message}\n\n{Rollback}\n");
            return 1;
        }
        finally
        {
            if (isolated)
                await WriteJsonAsync(options, "runtime-timings.json", counting.Calls, CancellationToken.None);
        }
    }

    private const string Rollback =
        "Keep production admission unchanged. Reconcile this pilot with empty authority and retire its disposable runtime. Retain this report.";

    private static async Task<int> RunProofAsync(WorkContainerProofOptions options, WorkContainerSettings settings,
        CountingWorkContainerRuntime counting, WorkContainerExecutor executor, TextWriter output, Func<HostMemory> readMemory, CancellationToken ct)
    {
        var isolated = options.WarmRepositoryKey is not null;
        if (isolated && (options.Parallel != 1 || options.GrantHalfCores != 4 || settings.ProfileMaxHalfCores != 4
            || options.Attempts is < 2 or > 100 || options.ImageLayersLocal
            || !options.HostId.StartsWith("pilot-", StringComparison.Ordinal)
            || options.RepositoryKey != options.HostId + "-cold" || options.WarmRepositoryKey != options.HostId + "-warm"))
            throw new ArgumentException("The isolated pilot requires a fresh pilot identity, paired cache keys, 2 to 100 serial attempts and a two-CPU ceiling.");
        var command = (IReadOnlyList<string>)["/bin/sh", "-c", options.GateScript];
        // Pre-checks use their own mirror key so the measured attempts start with a cold repository cache.
        WorkContainerAttempt Attempt(string id, long fence, string? sha = null, IReadOnlyList<string>? work = null) => new(
            options.HostId, "gate", isolated ? $"{options.HostId}-{id}" : id, $"lease-{id}", fence, 1,
            id.StartsWith("proof-", StringComparison.Ordinal) ? options.RepositoryKey : options.RepositoryKey + "-prechecks",
            options.Source, sha ?? options.Sha, work ?? command);
        var grant = new WorkContainerGrant(1, 1, options.GrantHalfCores);
        var notes = new List<string>();

        // 1. Image pull, cold for this digest on this host.
        double? pullMs = null;
        var probes = new List<WorkContainerReceipt>();
        if (isolated)
        {
            if (!await counting.IsAvailableAsync(ct) || await counting.ImagePresentAsync(options.Image, ct))
                throw new InvalidOperationException("The launcher is unavailable or the pinned image is already present.");

            async Task<WorkContainerReceipt> Probe(string id, string source, string key, string script, bool prepare = false)
            {
                var attempt = Attempt(id, 1, work: ["/bin/sh", "-c", script]) with
                {
                    RepositoryKey = key, RepositorySource = source, PrepareProject = prepare,
                };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(prepare ? TimeSpan.FromMinutes(22) : TimeSpan.FromMinutes(5));
                var receipt = await executor.RunAsync(attempt, options.Image, grant, deadline.Token);
                probes.Add(receipt);
                await WriteJsonAsync(options, "samples.json", probes, ct);
                return receipt;
            }

            var cold = await Probe("empty-cold", "", options.RepositoryKey, EmptyReadiness);
            pullMs = cold.Timings.ImagePullMs;
            await Probe("empty-warm", "", options.RepositoryKey, EmptyReadiness);
            await Probe("checkout", options.Source, options.RepositoryKey, CheckoutReadiness);
            await Probe("project-cold", options.Source, options.RepositoryKey, CheckoutReadiness, prepare: true);
            await Probe("project-warm", options.Source, options.WarmRepositoryKey!, CheckoutReadiness, prepare: true);
        }
        else if (settings.Launcher is null && !await counting.ImagePresentAsync(options.Image, ct))
        {
            var watch = Stopwatch.StartNew();
            Require(await counting.PullAsync(options.Image, ct));
            pullMs = watch.Elapsed.TotalMilliseconds;
        }
        else notes.Add("The standalone pull was skipped. Use the isolated pilot to verify a cold pull through the launcher.");

        // 2. Over-budget launches: above the profile ceiling, stale allocation,
        //    and a grant the live reservations no longer leave room for.
        var overBudget = 0;
        var deniedBeforeRuntime = 0;
        async Task Deny(WorkContainerAttempt attempt, WorkContainerGrant denied, string reason)
        {
            overBudget++;
            var before = counting.Mutations;
            var receipt = await executor.RunAsync(attempt, options.Image, denied, ct);
            var inventory = await counting.ListManagedAsync(options.HostId, attempt.AttemptId, ct);
            if (receipt.Outcome == "denied" && receipt.Reason.StartsWith(reason + ":", StringComparison.Ordinal)
                && counting.Mutations == before
                && inventory.Containers.Count == 0 && inventory.Volumes.Count == 0)
                deniedBeforeRuntime++;
            else notes.Add($"over-budget attempt {attempt.AttemptId} was not denied cleanly: {receipt.Outcome} {receipt.Reason}");
        }
        await Deny(Attempt("over-profile", 1), grant with { HalfCores = settings.ProfileMaxHalfCores + 1 }, "profile-ceiling");
        await Deny(Attempt("stale-allocation", 1), new WorkContainerGrant(2, 1, options.GrantHalfCores), "allocation-stale");
        using (var holder = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var holderAttempt = Attempt("grant-holder", 1, work: ["/bin/sh", "-c", "sleep 120"]);
            if (isolated) holderAttempt = holderAttempt with { RepositorySource = "", RepositoryKey = options.RepositoryKey };
            var holding = executor.RunAsync(holderAttempt,
                options.Image, grant with { HalfCores = settings.ProfileMaxHalfCores - 1 }, holder.Token);
            try
            {
                await WaitForAsync(async token => holding.IsCompleted || (await counting.ListManagedAsync(options.HostId, holderAttempt.AttemptId, token))
                    .Containers.Any(item => item.State == "running"), ct);
                if (holding.IsCompleted) throw new InvalidOperationException($"Grant holder exited early: {(await holding).Reason}");
                await Deny(Attempt("host-grant-exhausted", 1), grant with { HalfCores = 2 }, "host-grant-exhausted");
            }
            finally
            {
                holder.Cancel();
                var held = await holding;
                if (!held.CleanupVerified || held.Outcome != "stopped")
                    throw new InvalidOperationException("Grant holder cancellation and cleanup could not be verified.");
            }
        }

        // 3. Exact-SHA failure stops before the work command.
        using var shaDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        shaDeadline.CancelAfter(TimeSpan.FromMinutes(5));
        var mismatch = await executor.RunAsync(Attempt("sha-mismatch", 1, sha: new string('0', options.Sha.Length)), options.Image, grant, shaDeadline.Token);
        var mismatchLog = mismatch.LogPath is { } path && File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : "";
        var shaGuard = mismatch.Outcome == "sha-mismatch" && !mismatchLog.Contains("AGENT_PHASE first-command", StringComparison.Ordinal)
            && mismatch.CleanupVerified;

        // 4. Restart reconciliation: build the state a crashed host leaves behind.
        using var restartDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        restartDeadline.CancelAfter(TimeSpan.FromMinutes(5));
        var resurrections = await ProveReconciliationAsync(counting, executor, settings, options, Attempt, readMemory, restartDeadline.Token);

        // 5. N container attempts with verified cleanup.
        var receipts = new ConcurrentBag<(int Index, WorkContainerReceipt Receipt)>();
        await Parallel.ForEachAsync(Enumerable.Range(1, options.Attempts),
            new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, CancellationToken = ct },
            async (index, token) =>
            {
                var attempt = Attempt($"proof-{index:D3}", 1);
                if (index > 1 && options.WarmRepositoryKey is { } warm) attempt = attempt with { RepositoryKey = warm };
                receipts.Add((index, await executor.RunAsync(attempt, options.Image, grant, token)));
            });
        var ordered = receipts.OrderBy(item => item.Index).Select(item => item.Receipt).ToArray();
        var finalInventory = await counting.ListManagedAsync(options.HostId, null, ct);
        var residue = finalInventory.Containers.Count + finalInventory.Volumes.Count + SecretMountsOnHost();

        // 6. Process baseline with the same gate, cache layout and parallelism.
        var baseline = await RunProcessBaselineAsync(options, ct);

        var containerMeasurement = Measure(ordered.Select(r => (r.Timings.GrantToFirstCommandMs, r.Timings.MaterializeMs,
            r.Timings.CommandMs, (double?)r.Timings.WallMs, r.Cache)).ToArray(), options.Parallel);
        var processMeasurement = Measure(baseline.Select(b => ((double?)b.GrantToFirstCommandMs, (double?)b.MaterializeMs,
            (double?)b.CommandMs, (double?)b.WallMs, b.Cache)).ToArray(), options.Parallel);
        if (options.ImageLayersLocal)
            notes.Add("role image layers were already in this host's content store, so the measured pull is not a cold pull; record a cold pull on a fresh canary host.");
        var evidence = new RolloutEvidence(containerMeasurement, processMeasurement, pullMs, pullMs is not null && !options.ImageLayersLocal, ordered.Length,
            ordered.Count(r => r.CleanupVerified && r.Outcome == "succeeded"), residue, overBudget, deniedBeforeRuntime, resurrections);
        var verdict = WorkContainerRolloutThreshold.Evaluate(evidence);
        var acceptanceChecks = new List<RolloutCheck>
        {
            new("exact SHA guard", "work command never entered", mismatch.Outcome, shaGuard),
            new("process baseline exits", "all zero", $"{baseline.Count(run => run.ExitCode == 0)}/{baseline.Count}",
                baseline.Count == options.Attempts && baseline.All(run => run.ExitCode == 0)),
        };
        var samples = probes.Select(receipt => ReadSample(receipt, counting.Calls)).ToArray();
        if (isolated)
        {
            acceptanceChecks.Add(CheckProbes(samples));
            var measured = ordered.Count(receipt => receipt is { ShaVerified: true, Timings:
                { GrantToFirstCommandMs: >= 0, MaterializeMs: >= 0, CommandMs: >= 0 } });
            acceptanceChecks.Add(new("container gate measurements", "exact SHA and complete timings for every attempt",
                $"{measured}/{options.Attempts}", measured == options.Attempts));
        }
        verdict = new(verdict.Go && acceptanceChecks.All(check => check.Passed), [.. verdict.Checks, .. acceptanceChecks]);
        var report = new
        {
            options.HostId, options.Image, options.Sha, options.Attempts, options.Parallel, options.GrantHalfCores,
            Settings = new { settings.Runtime, settings.ProfileMaxHalfCores, ProfileMaxMemoryMiB = settings.ProfileMaxMemoryBytes >> 20, settings.CacheVersion, settings.Network },
            ShaGuard = new { Passed = shaGuard, mismatch.Outcome, mismatch.ExitCode },
            Evidence = evidence,
            Verdict = verdict,
            ContainerOutcomes = ordered.GroupBy(r => r.Outcome).ToDictionary(g => g.Key, g => g.Count()),
            ProcessBound = baseline.FirstOrDefault()?.Bound,
            Notes = notes,
            Samples = samples,
            PreparationDelta = isolated ? MeasurePreparationDelta(probes[3], probes[4]) : null,
            Containers = ordered,
            Process = baseline,
        };
        await WriteJsonAsync(options, "proof.json", report, ct);
        await File.WriteAllTextAsync(Path.Combine(options.ReportDirectory, "proof.md"),
            Markdown(options, evidence, verdict, shaGuard, baseline.FirstOrDefault()?.Bound, notes)
            + (isolated ? SampleMarkdown(samples) + $"\n{Rollback}\n" : ""), ct);
        output.WriteLine($"work-container proof go={verdict.Go} attempts={ordered.Length} residue={residue} shaGuard={shaGuard}");
        if (isolated) return verdict.Go ? 0 : 1;
        // Acceptance gates the exit code; the performance threshold is a recorded verdict.
        var accepted = evidence.CleanupVerified == evidence.Attempts && residue == 0 && resurrections == 0
                       && deniedBeforeRuntime == overBudget && shaGuard;
        // SM-11: a go verdict that also passed acceptance makes contained mode the default on this host.
        var verdictDirectory = options.VerdictDirectory ?? settings.StateDirectory;
        WorkContainerCanaryVerdict.Record(verdictDirectory, accepted ? verdict : verdict with { Go = false },
            options.HostId, DateTime.UtcNow);
        output.WriteLine($"work-container canary verdict recorded go={verdict.Go && accepted} at {Path.Combine(verdictDirectory, WorkContainerCanaryVerdict.FileName)}");
        return accepted && acceptanceChecks.All(check => check.Passed) ? 0 : 1;
    }

    private const string Readiness = """
        started="$(date +%s%N)"
        if [ -d .git ]; then git status --short; else git --version; fi
        echo "PILOT git-ns $(($(date +%s%N) - started))"
        started="$(date +%s%N)"
        dotnet --info
        echo "PILOT dotnet-ns $(($(date +%s%N) - started))"
        """;

    private const string CheckoutReadiness = "set -eu\n" + Readiness;
    private const string EmptyReadiness = """
        set -eu
        test ! -e /work/repo
        sleep 1
        read -r idle < /sys/fs/cgroup/memory.current
        read -r cpu < /sys/fs/cgroup/cpu.max
        echo "PILOT memory-current $idle"
        echo "PILOT cpu-max $cpu"
        """ + "\n" + Readiness;

    private sealed record ProbeSample(WorkContainerReceipt Receipt, double? CreateMs, double? StartMs,
        double? StartToEntryMs, long? IdleMemoryBytes, string? CpuMax, double? GitMs, double? DotnetMs);

    private static ProbeSample ReadSample(WorkContainerReceipt receipt, IEnumerable<CountingWorkContainerRuntime.Call> calls)
    {
        var create = calls.SingleOrDefault(call => call.Operation == "create" && call.Resource == receipt.ContainerName);
        var start = calls.SingleOrDefault(call => call.Operation == "start" && call.Resource == receipt.ContainerName);
        var raw = receipt.LogPath is { } path && File.Exists(path) ? File.ReadAllText(path) : "";
        var markers = WorkContainerExecutor.ParseMarkers(raw);
        var entry = markers.Materialize ?? markers.FirstCommand;
        string? Value(string name)
        {
            var prefix = $"PILOT {name} ";
            return raw.Split('\n')
                .Select(line => line[(line.IndexOf(' ') + 1)..].TrimEnd('\r'))
                .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
        }
        long? Number(string name) => long.TryParse(Value(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
        return new(receipt, create?.Milliseconds, start?.Milliseconds,
            entry is { } first && start is not null ? (first - start.StartedAtUtc).TotalMilliseconds : null,
            Number("memory-current"), Value("cpu-max"), Number("git-ns") / 1_000_000.0, Number("dotnet-ns") / 1_000_000.0);
    }

    private static RolloutCheck CheckProbes(IReadOnlyList<ProbeSample> samples)
    {
        bool Ready(ProbeSample sample) => sample.Receipt.Outcome == "succeeded" && sample.Receipt.CleanupVerified
            && sample is { CreateMs: >= 0, StartMs: >= 0, StartToEntryMs: >= 0, GitMs: >= 0, DotnetMs: >= 0 }
            && sample.Receipt.Timings.GrantToFirstCommandMs is >= 0;
        static bool TwoCpus(string? max)
            => max?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var quota, var period]
                && long.TryParse(quota, out var q) && long.TryParse(period, out var p) && p > 0 && q / (double)p == 2;
        var empty = samples.Take(2).All(sample => Ready(sample) && sample.IdleMemoryBytes is > 0
            && TwoCpus(sample.CpuMax) && sample.Receipt.Timings.MaterializeMs is null);
        var checkedOut = samples.Skip(2).All(sample => Ready(sample) && sample.Receipt.ShaVerified
            && sample.Receipt.Timings.MaterializeMs is >= 0 && sample.Receipt.AllocatedBytes?.ContainsKey("checkout") == true);
        var prepared = samples.Skip(3).All(sample => sample.Receipt.Timings.PreparationMs is >= 0
            && sample.Receipt.AllocatedBytes?.ContainsKey("prepared") == true
            && sample.Receipt.AllocatedBytes.ContainsKey("dependency-cache"));
        var cacheKeys = WorkContainerLaunchPlanner.SeedNames;
        var cold = cacheKeys.All(key => samples[3].Receipt.Cache.GetValueOrDefault(key) == "miss");
        var warm = cacheKeys.All(key => samples[4].Receipt.Cache.GetValueOrDefault(key) is "hit" or "refresh");
        var passed = empty && checkedOut && prepared && cold && warm && samples[1].Receipt.Timings.ImagePullMs is null;
        return new("startup and preparation samples", "verified empty, checkout, cold and warm preparation evidence",
            $"empty={empty}, checkout={checkedOut}, prepared={prepared}, cold cache={cold}, warm cache={warm}", passed);
    }

    private static object MeasurePreparationDelta(WorkContainerReceipt cold, WorkContainerReceipt warm) => new
    {
        WarmMinusColdMaterializeMs = warm.Timings.MaterializeMs - cold.Timings.MaterializeMs,
        WarmMinusColdPreparationMs = warm.Timings.PreparationMs - cold.Timings.PreparationMs,
        WarmMinusColdFirstCommandMs = warm.Timings.GrantToFirstCommandMs - cold.Timings.GrantToFirstCommandMs,
        WarmMinusColdAllocatedBytes = (cold.AllocatedBytes ?? new Dictionary<string, long>())
            .Where(item => warm.AllocatedBytes?.ContainsKey(item.Key) == true)
            .ToDictionary(item => item.Key, item => warm.AllocatedBytes![item.Key] - item.Value),
    };

    private static string SampleMarkdown(IReadOnlyList<ProbeSample> samples)
    {
        string F(double? value) => value?.ToString("0.0", CultureInfo.InvariantCulture) ?? "n/a";
        var text = new StringBuilder("\n## Startup and preparation samples\n\n");
        text.AppendLine("| Sample | Create ms | Start ms | Start request to first entry ms | Grant to first command ms | Idle bytes | Git ms | .NET ms | Checkout ms | Prepare ms |");
        text.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        string[] names = ["Empty cold", "Empty warm", "Checkout only", "Project cold", "Project warm"];
        for (var index = 0; index < samples.Count; index++)
        {
            var s = samples[index];
            var t = s.Receipt.Timings;
            text.AppendLine($"| {names[index]} | {F(s.CreateMs)} | {F(s.StartMs)} | {F(s.StartToEntryMs)} | {F(t.GrantToFirstCommandMs)} | {s.IdleMemoryBytes?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} | {F(s.GitMs)} | {F(s.DotnetMs)} | {F(t.MaterializeMs)} | {F(t.PreparationMs)} |");
        }
        text.AppendLine();
        var cold = samples[3].Receipt.Timings;
        var warm = samples[4].Receipt.Timings;
        text.AppendLine($"Warm minus cold: checkout {F(warm.MaterializeMs - cold.MaterializeMs)} ms, preparation {F(warm.PreparationMs - cold.PreparationMs)} ms, grant to first command {F(warm.GrantToFirstCommandMs - cold.GrantToFirstCommandMs)} ms.");
        text.AppendLine("See `proof.json` for cache outcomes and allocated bytes, `runtime-timings.json` for launcher round trips, and `state/logs/` for timestamped raw output.");
        return text.ToString();
    }

    private static Task WriteJsonAsync<T>(WorkContainerProofOptions options, string file, T value, CancellationToken ct)
        => File.WriteAllTextAsync(Path.Combine(options.ReportDirectory, file), JsonSerializer.Serialize(value, Json), ct);

    private static async Task<int> ProveReconciliationAsync(
        CountingWorkContainerRuntime runtime, WorkContainerExecutor executor, WorkContainerSettings settings,
        WorkContainerProofOptions options, Func<string, long, string?, IReadOnlyList<string>?, WorkContainerAttempt> attempt,
        Func<HostMemory> readMemory, CancellationToken ct)
    {
        var drillGrant = new WorkContainerGrant(1, 1, 1);
        async Task<string> Leave(WorkContainerAttempt item, bool waitForExit)
        {
            if (options.WarmRepositoryKey is not null)
                item = item with { RepositorySource = "", RepositoryKey = options.RepositoryKey };
            var memory = readMemory();
            var inventory = await runtime.ListManagedAsync(item.HostId, null, ct);
            var limits = WorkContainerAdmissionPolicy.Decide(drillGrant,
                new WorkContainerHostBudget(inventory.ReservedHalfCores, memory.AvailableBytes, memory.TotalBytes), settings).Limits
                ?? throw new InvalidOperationException("The restart drill could not reserve half a core.");
            var activeUids = inventory.Containers.Where(container => container.HoldsGrant && container.Uid > 0)
                .Select(container => container.Uid).ToHashSet();
            var plan = WorkContainerLaunchPlanner.Plan(item, options.Image, limits, settings,
                uid: WorkContainerIdentity.Allocate(item.AttemptId, item.Fence, activeUids));
            using var session = new WorkContainerLauncherSession(settings.Launcher);
            await session.AuthorizeAsync(item, plan, settings.CacheVersion, drillGrant, ct);
            Require(await runtime.CreateVolumeAsync(plan.AttemptVolume, plan.Labels, ct));
            Require(await runtime.PrepareAsync(plan.PrepareArguments, ct));
            Require(await runtime.CreateContainerAsync(plan.CreateArguments, ct));
            Require(await runtime.StartAsync(plan.ContainerName, ct));
            if (waitForExit)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                if (await runtime.WaitAsync(plan.ContainerName, deadline.Token) != 0)
                    throw new InvalidOperationException("The restart drill fixture did not exit successfully.");
            }
            return plan.ContainerName;
        }
        var sleep = (IReadOnlyList<string>)["/bin/sh", "-c", "sleep 120"];
        var fencedAttempt = attempt("restart-fenced", 3, null, sleep);
        var exitedAttempt = attempt("restart-exited", 1, null, ["/bin/sh", "-c", "exit 0"]);
        var liveAttempt = attempt("restart-live", 1, null, sleep);
        var fenced = await Leave(fencedAttempt, false);
        var exited = await Leave(exitedAttempt, true);
        var live = await Leave(liveAttempt, false);
        var before = await runtime.ListManagedAsync(options.HostId, null, ct);
        await WriteJsonAsync(options, "reconcile-before.json", before, ct);
        if (!before.Containers.Any(item => item.Resource.Name == fenced && item.State == "running")
            || !before.Containers.Any(item => item.Resource.Name == exited && item.State == "exited")
            || !before.Containers.Any(item => item.Resource.Name == live && item.State == "running"))
            throw new InvalidOperationException("The restart drill did not create its fenced, exited and live fixtures.");

        var startsBefore = runtime.Starts;
        // After restart authority says: fenced attempt moved to fence 4, exited
        // attempt is still live at fence 1, live attempt is current.
        var actions = await executor.ReconcileAsync(options.HostId,
        [
            new WorkAttemptAuthority(fencedAttempt.AttemptId, fencedAttempt.LeaseId, 4, true, fencedAttempt.AuthorityEpoch),
            new WorkAttemptAuthority(exitedAttempt.AttemptId, exitedAttempt.LeaseId, 1, true, exitedAttempt.AuthorityEpoch),
            new WorkAttemptAuthority(liveAttempt.AttemptId, liveAttempt.LeaseId, 1, true, liveAttempt.AuthorityEpoch),
        ], ct);
        var after = await runtime.ListManagedAsync(options.HostId, null, ct);
        var resurrections = runtime.Starts - startsBefore;
        resurrections += after.Containers.Count(item => item.Resource.Name == fenced || item.Resource.Name == exited);
        var keptLive = after.Containers.Any(item => item.Resource.Name == live && item.State == "running")
            && after.Volumes.Any(item => item.Name == live);
        // The live attempt then loses its lease: a second pass removes it too.
        await executor.ReconcileAsync(options.HostId, [], ct);
        var cleared = await runtime.ListManagedAsync(options.HostId, null, ct);
        resurrections += cleared.Containers.Count + cleared.Volumes.Count;
        await WriteJsonAsync(options, "reconcile.json", actions, ct);
        await WriteJsonAsync(options, "reconcile-after.json", new { AfterRestart = after, AfterLeaseLoss = cleared }, ct);
        if (!keptLive) throw new InvalidOperationException("Reconciliation removed the live current-fence attempt.");
        return resurrections;
    }

    private static async Task<WorkProcessResult> RunBaselineProcessAsync(
        ProcessAttemptExecutor executor, int index, ProcessAttemptWork work, CancellationToken ct)
    {
        var key = new AttemptExecutionKey($"process-baseline-{index:D3}", "process-baseline", 1);
        var choice = new AttemptExecutionChoice(AttemptExecutorKinds.Process, CapabilityProtocol.AttemptContainment,
            ContainmentVerdict.Process.ToString().ToLowerInvariant(), false,
            "process baseline of the work-container proof.", DateTime.UtcNow);
        await executor.SubmitAsync(new AttemptExecutionRequest(AttemptExecutionRoles.Verification, key, choice), work, ct);
        AttemptExecutionStatus status;
        try { status = await executor.WaitAsync(key, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await executor.CancelAsync(key, "proof cancelled", CancellationToken.None);
            throw;
        }
        if (status.State != AttemptExecutionState.Exited)
            throw new InvalidOperationException($"process baseline attempt {index} ended {status.State}: {status.Reason}");
        var result = await executor.CollectResultAsync(key, ct)
            ?? throw new InvalidOperationException($"process baseline attempt {index} has no result.");
        var run = JsonSerializer.Deserialize<WorkProcessResult>(result.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException($"process baseline attempt {index} result is empty.");
        await executor.AcknowledgeAsync(key, result.Digest, ct);
        return run;
    }

    private static async Task<IReadOnlyList<ProcessAttempt>> RunProcessBaselineAsync(WorkContainerProofOptions options, CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), $"work-process-baseline-{Guid.NewGuid():N}");
        var cache = Path.Combine(root, "cache");
        foreach (var name in new[] { "npm", "nuget", "repo" }) Directory.CreateDirectory(Path.Combine(cache, name));
        var mirror = Path.Combine(cache, "repo", options.RepositoryKey + ".git");
        var mirrorGate = new SemaphoreSlim(1, 1);
        var results = new ConcurrentBag<ProcessAttempt>();
        var limits = new WorkContainerLimits(options.GrantHalfCores, 0, WorkerResourceEnvelope.MinimumTasksMax);
        // AGT-5038: the baseline runs through the process executor's execution contract.
        await using var executor = new ProcessAttemptExecutor(Path.Combine(root, "execution"));
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(1, options.Attempts),
                new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, CancellationToken = ct },
                async (index, token) =>
                {
                    var granted = Stopwatch.StartNew();
                    var attempt = Path.Combine(root, $"attempt-{index:D3}");
                    var repo = Path.Combine(attempt, "repo");
                    Directory.CreateDirectory(Path.Combine(attempt, "home"));
                    bool cold;
                    await mirrorGate.WaitAsync(token);
                    try
                    {
                        cold = !(Directory.Exists(mirror)
                                 && (await Git(null, ["-C", mirror, "cat-file", "-e", options.Sha + "^{commit}"], token)).Success);
                        if (cold) Check(await Git(null, ["clone", "--quiet", "--mirror", options.Source, mirror], token));
                    }
                    finally { mirrorGate.Release(); }
                    Check(await Git(null, ["clone", "--quiet", "--shared", "--no-checkout", mirror, repo], token));
                    Check(await Git(null, ["-C", repo, "-c", "advice.detachedHead=false", "checkout", "--quiet", "--detach", options.Sha], token));
                    var head = (await Git(null, ["-C", repo, "rev-parse", "HEAD"], token)).StdOut.Trim();
                    if (head != options.Sha) throw new InvalidOperationException($"baseline HEAD {head} is not {options.Sha}");
                    var cacheState = new Dictionary<string, string>(StringComparer.Ordinal) { ["repo"] = cold ? "miss" : "hit" };
                    foreach (var name in new[] { "npm", "nuget" })
                        cacheState[name] = File.Exists(Path.Combine(cache, name, ".agent-cache")) ? "hit" : "miss";
                    var materialize = granted.Elapsed.TotalMilliseconds;
                    var firstCommand = granted.Elapsed.TotalMilliseconds;
                    var run = await RunBaselineProcessAsync(executor, index, new ProcessAttemptWork(repo, "/bin/sh",
                        ["-c", options.GateScript], limits,
                        new Dictionary<string, string?>
                        {
                            ["HOME"] = Path.Combine(attempt, "home"),
                            ["npm_config_cache"] = Path.Combine(cache, "npm"),
                            ["NUGET_PACKAGES"] = Path.Combine(cache, "nuget"),
                        }), token);
                    if (run.ExitCode == 0)
                        foreach (var name in new[] { "npm", "nuget" })
                            if (Directory.EnumerateFileSystemEntries(Path.Combine(cache, name)).Any())
                                await File.WriteAllTextAsync(Path.Combine(cache, name, ".agent-cache"), "", token);
                    Directory.Delete(attempt, true);
                    results.Add(new ProcessAttempt(index, firstCommand, materialize, run.WallMs, granted.Elapsed.TotalMilliseconds,
                        cold, cacheState, run.ExitCode, run.Bound));
                });
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return results.OrderBy(item => item.Index).ToArray();
    }

    private static ExecutorMeasurement Measure(
        IReadOnlyList<(double? FirstCommand, double? Materialize, double? Command, double? Wall, IReadOnlyDictionary<string, string> Cache)> runs,
        int parallel)
    {
        bool Cold(IReadOnlyDictionary<string, string> cache) => cache.GetValueOrDefault("repo") is "miss" or "quarantined";
        // The first wave of parallel attempts races the cold caches; warm statistics start after it.
        var warm = runs.Skip(parallel).Where(run => !Cold(run.Cache)).ToArray();
        var lookups = warm.SelectMany(run => run.Cache.Values).ToArray();
        return new ExecutorMeasurement(
            LatencySummary.Of(warm.Select(run => run.FirstCommand)),
            LatencySummary.Of(runs.Where(run => Cold(run.Cache)).Select(run => run.Materialize)),
            LatencySummary.Of(runs.Select(run => run.Command)),
            LatencySummary.Of(runs.Select(run => run.Wall)),
            lookups.Length == 0 ? 0 : lookups.Count(value => value is "hit" or "refresh") / (double)lookups.Length);
    }

    private static int SecretMountsOnHost()
        => File.Exists("/proc/mounts")
            ? File.ReadLines("/proc/mounts").Count(line => line.Contains(WorkContainerLaunchPlanner.SecretDirectory, StringComparison.Ordinal)
                                                          || line.Contains("agent-work-", StringComparison.Ordinal))
            : 0;

    private static Task<ProcessResult> Git(string? directory, IReadOnlyList<string> arguments, CancellationToken ct)
        => ProcessRunner.RunAsync("git", arguments, directory, ct: ct);

    private static void Check(ProcessResult result)
    {
        if (!result.Success) throw new InvalidOperationException($"git exited {result.ExitCode}: {result.StdErr.Trim()}");
    }

    private static void Require(WorkRuntimeResult result)
    {
        if (!result.Ok) throw new InvalidOperationException(result.Output);
    }

    private static async Task WaitForAsync(Func<CancellationToken, Task<bool>> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        while (!await condition(deadline.Token)) await Task.Delay(200, deadline.Token);
    }

    private static string Markdown(WorkContainerProofOptions options, RolloutEvidence evidence, RolloutVerdict verdict,
        bool shaGuard, string? processBound, IReadOnlyList<string> notes)
    {
        string F(double? value) => value is { } ms ? ms.ToString("0", CultureInfo.InvariantCulture) : "n/a";
        var text = new StringBuilder();
        text.AppendLine("# DP-S3 work container proof");
        text.AppendLine();
        text.AppendLine($"Host `{options.HostId}`, image `{options.Image}`, exact SHA `{options.Sha}`.");
        text.AppendLine($"{options.Attempts} attempts per executor, parallelism {options.Parallel}, grant {options.GrantHalfCores} half-cores.");
        text.AppendLine($"Process baseline bound: `{processBound ?? "n/a"}`.");
        text.AppendLine();
        text.AppendLine("| Measure (ms) | Container p50 | Container p90 | Process p50 | Process p90 |");
        text.AppendLine("|---|---:|---:|---:|---:|");
        void Row(string name, LatencySummary c, LatencySummary p)
            => text.AppendLine($"| {name} (n={c.Count}/{p.Count}) | {F(c.P50)} | {F(c.P90)} | {F(p.P50)} | {F(p.P90)} |");
        Row("Warm grant to first command", evidence.Container.GrantToFirstCommandWarm, evidence.Process.GrantToFirstCommandWarm);
        Row("Cold repository materialization", evidence.Container.ColdMaterialization, evidence.Process.ColdMaterialization);
        Row("Gate wall (work command)", evidence.Container.GateWall, evidence.Process.GateWall);
        Row("Attempt wall, grant to verified cleanup (informational)", evidence.Container.AttemptWall, evidence.Process.AttemptWall);
        text.AppendLine();
        text.AppendLine($"Image pull: {F(evidence.ImagePullMs)} ms. Warm cache hit rate: container {evidence.Container.WarmCacheHitRate:P1}, process {evidence.Process.WarmCacheHitRate:P1}.");
        text.AppendLine($"Exact-SHA guard stops before the work command: {(shaGuard ? "yes" : "NO")}.");
        text.AppendLine();
        text.AppendLine($"## Go/no-go: {(verdict.Go ? "GO" : "NO-GO")}");
        text.AppendLine();
        text.AppendLine("| Check | Threshold | Measured | Result |");
        text.AppendLine("|---|---|---|---|");
        foreach (var check in verdict.Checks)
            text.AppendLine($"| {check.Name} | {check.Threshold} | {check.Measured} | {(check.Passed ? "pass" : "FAIL")} |");
        if (notes.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("## Notes");
            foreach (var note in notes) text.AppendLine($"- {note}");
        }
        return text.ToString();
    }
}
