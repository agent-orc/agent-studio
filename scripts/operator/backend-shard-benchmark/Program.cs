using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;

var bin = args[0];
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var path = Path.Combine(bin, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
return Benchmark.Run(args[1..]);

internal static class Benchmark
{
    private const string SuiteId = "backend-routine";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static int Run(string[] args)
    {
        try
        {
            if (args is ["plan", var repository, var timingPath, .. var selectors])
                Write(Plan(repository, timingPath, selectors));
            else if (args is ["watch", var metadata, var trx, .. var command])
                return WatchAsync(JsonSerializer.Deserialize<WatchRequest>(metadata, Json)!, trx, command)
                    .GetAwaiter().GetResult();
            else if (args is ["verdict"])
                Write(Verdict(JsonSerializer.Deserialize<Trial>(Console.In.ReadToEnd(), Json)!));
            else
                throw new ArgumentException("Expected plan, watch or verdict.");
            return 0;
        }
        catch (Exception error) when (error is IOException or ArgumentException or JsonException or InvalidOperationException or Win32Exception)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static object Plan(string repository, string timingPath, string[] selectors)
    {
        var definition = ProjectDefinitionReader.ReadWorkspace(repository).Definition;
        var suite = definition?.TestSuites.SingleOrDefault(item => item.Id == SuiteId)
            ?? throw new InvalidOperationException($"Missing project suite {SuiteId}.");
        var command = GateShardCommand.TryParse(suite.Command)
            ?? throw new InvalidOperationException($"Suite {SuiteId} must be a prebuilt dotnet test command.");
        if (command.BaseFilter is null)
            throw new InvalidOperationException($"Suite {SuiteId} must declare a category filter.");
        var project = Path.GetFullPath(command.TestProject, repository);
        var catalog = GateShardTestCatalog.Classes(Path.GetDirectoryName(project)!);
        IReadOnlyList<string> classes = catalog;
        if (selectors.Length > 0)
        {
            // Nested classes fall through to the complement, just as in the managed gate.
            string Owner(string selector) => catalog.FirstOrDefault(name => selector == name
                || selector.StartsWith(name + ".", StringComparison.Ordinal)
                || selector.StartsWith(name + "+", StringComparison.Ordinal))
                ?? throw new ArgumentException($"No catalog class owns smoke selector {selector}.");
            var selections = selectors.Select(selector => selector.Split('@', 2)).ToArray();
            classes = selections.Select(selection => Owner(selection[0])).Distinct(StringComparer.Ordinal).ToArray();
            var clauses = selections.Select(selection =>
            {
                var name = selection[0];
                var term = catalog.Contains(name)
                    ? $"(FullyQualifiedName~{name}.|FullyQualifiedName~{name}+)"
                    : $"FullyQualifiedName~{name}";
                return selection.Length == 1 ? term : $"({term}&DisplayName~{selection[1]})";
            });
            var smoke = string.Join("|", clauses);
            command = command with { BaseFilter = $"({command.BaseFilter})&({smoke})" };
        }

        // Accept a copy of the gate timing store file or a transported snapshot.
        var timings = timingPath == "-" ? GateShardTimingSnapshot.Empty
            : JsonSerializer.Deserialize<GateShardTimingSnapshot>(File.ReadAllText(timingPath), Json)
              ?? throw new ArgumentException("Missing timing snapshot.");
        if (!timings.IsWithinBounds)
            throw new ArgumentException("Timing snapshot exceeds gate bounds.");

        var layouts = new[] { 1, 2, 4 }.Select(count =>
        {
            var plan = GateShardPlanner.Plan(SuiteId, classes, count, GateShardCountSources.Profile, timings.For(SuiteId));
            return new
            {
                Plan = plan,
                Shards = plan.Shards.Where(plan.Runs)
                    .OrderByDescending(shard => shard.EstimatedMs).ThenBy(shard => shard.Index)
                    .Select(shard => new
                    {
                        shard.Index,
                        shard.Classes,
                        shard.EstimatedMs,
                        Settings = GateShardCommand.RunSettings(GateShardCommand.Filter(command, plan, shard.Index)),
                    }),
            };
        });
        return new { command.CommandWithoutFilter, command.BaseFilter, command.TestProject, TimingDigest = timings.Digest(), Layouts = layouts };
    }

    private sealed record WatchRequest(int Index, int Count, string[] Classes, double EstimatedMs);

    private static async Task<int> WatchAsync(WatchRequest shard, string trx, string[] command)
    {
        // The pinned candidate can expose the gate watcher only to its own tests.
        var type = typeof(GateShardHangPolicy).Assembly.GetType("AgentStudio.Pipeline.GateShardHangWatch", throwOnError: true)!;
        var watch = Activator.CreateInstance(type, SuiteId, shard.Index, shard.Count, shard.Classes,
            GateShardHangPolicy.IdleBound(shard.EstimatedMs), GateShardHangPolicy.CompletedGrace)!;
        var observe = type.GetMethod("Observe")!.CreateDelegate<Action<string>>(watch);
        var check = type.GetMethod("Check")!.CreateDelegate<Func<string, string, GateShardHangEvidence?>>(watch);

        var launch = new ProcessStartInfo(command[0])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in command.Skip(1))
            launch.ArgumentList.Add(argument);
        using var process = Process.Start(launch) ?? throw new InvalidOperationException("Test command did not start.");
        var exit = Task.WhenAll(process.WaitForExitAsync(),
            ForwardAsync(process.StandardOutput, observe), ForwardAsync(process.StandardError, observe));
        var directory = Path.GetDirectoryName(trx)!;
        var prefix = Path.GetFileNameWithoutExtension(trx);
        while (!exit.IsCompleted)
        {
            if (check(directory, prefix) is { } hang)
            {
                // The Python scheduler owns the process group and kills any remaining children.
                File.WriteAllText(Path.ChangeExtension(trx, ".hang"), hang.Summary());
                return 1;
            }
            await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(1)));
        }
        await exit;
        return process.ExitCode;
    }

    private static async Task ForwardAsync(StreamReader reader, Action<string> observe)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            observe(line);
            Console.WriteLine(line);
        }
    }

    private sealed record Observation(int Index, int? ExitCode, long DurationMs, string? Problem,
        string Log, GateTestCounts Tests, string[] Classes, string[] FailedTests);

    private sealed record Trial(GateShardPlan Plan, Observation[] Shards);

    private static object Verdict(Trial trial)
    {
        var plan = trial.Plan;
        var shards = plan.Shards.Select(shard =>
        {
            var result = trial.Shards.SingleOrDefault(item => item.Index == shard.Index);
            var outcome = GateShardOutcomes.Empty;
            var kind = BuildTestGateFailureKind.None;
            var detail = result?.Problem;
            if (plan.Runs(shard))
            {
                var report = result is null ? null : new GateTestReport(result.Tests, result.FailedTests)
                {
                    Classes = result.Classes,
                };
                if (result is null)
                    detail = "Shard did not start.";
                else if (detail is null)
                {
                    detail = GateShardRunChecks.Abort(report, File.ReadAllText(result.Log));
                    var foreign = GateShardRunChecks.ForeignClasses(plan, shard.Index, report!);
                    if (foreign.Count > 0)
                        detail ??= $"{GateShardDetails.ShardFilterNotApplied}: {string.Join(", ", foreign)}";
                }
                (outcome, kind) = detail is not null
                    ? (GateShardOutcomes.Infrastructure, BuildTestGateFailureKind.Environment)
                    : result!.Tests.Failed > 0
                        ? (GateShardOutcomes.Failed, BuildTestGateFailureKind.Code)
                        : (GateShardOutcomes.Passed, BuildTestGateFailureKind.None);
            }
            return new GateShardEvidence(shard.Index, Environment.MachineName, 0,
                shard.Classes.Count, shard.EstimatedMs, result?.DurationMs ?? 0, result?.ExitCode,
                outcome, result?.Tests ?? GateTestCounts.None, result?.FailedTests ?? [])
            {
                Detail = detail,
                FailureKind = kind,
            };
        }).ToArray();
        return new { FailureKind = GateShardVerdictPolicy.MergeShards(shards).ToString(), Shards = shards };
    }

    private static void Write(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));
}
