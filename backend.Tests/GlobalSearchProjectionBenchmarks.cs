// clock-independent: The date only fixes relative task ranking in the replay.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

[Trait("Category", "MachineBound")]
public sealed class GlobalSearchProjectionBenchmarks
{
    [SkippableTheory]
    [InlineData(1_500)]
    [InlineData(7_500)]
    [InlineData(30_000)]
    public void Mixed_task_search_replay(int count)
    {
        var output = Environment.GetEnvironmentVariable("TASK_SEARCH_REPLAY_OUT");
        Skip.If(string.IsNullOrWhiteSpace(output), "Set TASK_SEARCH_REPLAY_OUT to the results directory.");
        var root = Directory.CreateTempSubdirectory("task-search-replay-").FullName;
        try
        {
            string[] projects = ["Alpha", "Beta", "Gamma", "Delta"];
            var files = new GlobalSearchProjectionTests.SearchFixture(root, projects);
            var cards = Seed(root, projects, count);
            var loadStart = ReadLoad();
            using var process = Process.GetCurrentProcess();
            var databasePath = Path.Combine(root, "search.db");
            var cpu = process.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();
            using var projection = new TaskSearchProjectionPrototype(databasePath, cards, files.Indexes);
            var rebuild = new { elapsedMs = Elapsed(start), cpuMs = CpuSince(cpu), bytes = new FileInfo(databasePath).Length };

            // One modeled hour uses the R1 volume of 60 queries. The sequence
            // covers both starts of a palette search and more selective terms.
            (string Kind, string Term)[] mix =
            [
                ("short", "pr"), ("common", "pro"), ("common", "proj"),
                ("common", "projection"), ("common", "ask"), ("common", "review"),
                ("key", $"PERF-{count}"), ("normalized key", "perf " + count),
                ("sparse prompt", "boltx"), ("sparse status", "flap%"),
                ("punctuation", "re:" + '"'), ("diacritics", "CAFÉ"),
                ("short", "pe"), ("short", "ta"), ("miss", "no-matching-text"),
                ("common", "ion"), ("common", "workspace"), ("sparse prompt", "ult window"),
                ("key", $"PERF-{count / 2}"), ("sparse status", "flap%"),
            ];

            var coldBaseline = MeasureColdBaseline();
            var comparisons = 0;
            foreach (var (_, term) in mix) Compare(term);
            var baseline = new List<Sample>();
            var candidate = new List<Sample>();
            var shadow = new List<Sample>();
            const int rounds = 12;
            var cpuTotals = new double[3];
            for (var round = 0; round < rounds; round++)
            {
                // Rotate execution order so a scheduling spike does not
                // consistently favor one reader.
                for (var offset = 0; offset < 3; offset++)
                {
                    var mode = (round + offset) % 3;
                    var destination = mode == 0 ? baseline : mode == 1 ? candidate : shadow;
                    cpu = process.TotalProcessorTime;
                    foreach (var (kind, term) in mix)
                    {
                        start = Stopwatch.GetTimestamp();
                        if (mode == 0)
                        {
                            Read(cards, term);
                            destination.Add(new Sample(kind, Elapsed(start), null));
                            continue;
                        }

                        var subset = projection.Candidates(cards, term);
                        if (mode == 1) Read(subset ?? (IEnumerable<TaskInfo>)cards, term);
                        else
                        {
                            var expected = Read(cards, term);
                            if (subset != null)
                                Assert.Equal(expected, Read(subset, term));
                            comparisons++;
                        }
                        destination.Add(new Sample(kind, Elapsed(start), subset?.Count));
                    }
                    cpuTotals[mode] += CpuSince(cpu);
                }
            }

            var updates = new List<double>();
            cpu = process.TotalProcessorTime;
            for (var i = 0; i < 24; i++)
            {
                var old = cards[^1];
                var term = $"fresh-{i:D2}-change";
                start = Stopwatch.GetTimestamp();
                File.WriteAllText(Path.Combine(old.FolderPath, "status.md"), term);
                cards = projection.Replace(cards.Count - 1, old with { LastActivity = old.LastActivity.AddSeconds(1) }, files.Indexes);
                updates.Add(Elapsed(start));
            }
            var updateCpu = CpuSince(cpu) / updates.Count;
            const string finalTerm = "fresh-23-change";
            Assert.Equal(finalTerm, Assert.Single(Read(
                Assert.IsType<List<TaskInfo>>(projection.Candidates(cards, finalTerm)), finalTerm)).Subtitle);
            Compare(finalTerm);
            Assert.Empty(Read(Assert.IsType<List<TaskInfo>>(projection.Candidates(cards, "fresh-22-change")), "fresh-22-change"));
            Compare("fresh-22-change");

            Directory.CreateDirectory(output!);
            File.WriteAllText(Path.Combine(output!, $"task-search-{count}.json"), JsonSerializer.Serialize(new
            {
                count, queries = mix.Select(query => new { query.Kind, query.Term }), comparisons, loadStart, loadEnd = ReadLoad(),
                runtime = Environment.Version.ToString(), logicalProcessors = Environment.ProcessorCount,
                coldBaseline, rebuild, updates = new { samples = updates.Count, p95Ms = P95(updates), cpuMsPerUpdate = updateCpu },
                finalBytes = new FileInfo(databasePath).Length,
                baseline = Summarize(baseline, cpuTotals[0]), candidate = Summarize(candidate, cpuTotals[1]),
                shadow = Summarize(shadow, cpuTotals[2]),
            }, new JsonSerializerOptions { WriteIndented = true }));

            object MeasureColdBaseline()
            {
                var cold = new GlobalSearchProjectionTests.SearchFixture(root, projects);
                var before = process.TotalProcessorTime;
                var timestamp = Stopwatch.GetTimestamp();
                var result = cold.Service.MatchTaskCards(cards, $"PERF-{count}", 20, cold.Colors);
                var metrics = new { elapsedMs = Elapsed(timestamp), cpuMs = CpuSince(before) };
                Assert.Equal($"PERF-{count}", result[0].ReferenceKey);
                return metrics;
            }

            void Compare(string term)
            {
                var expected = Read(cards, term);
                var subset = projection.Candidates(cards, term);
                Assert.Equal(expected, Read(subset ?? (IEnumerable<TaskInfo>)cards, term));
                comparisons++;
            }

            List<AgentStudio.Search.GlobalSearchItem> Read(IEnumerable<TaskInfo> source, string term) =>
                files.Service.MatchTaskCards(source, term, 20, files.Colors);

            double CpuSince(TimeSpan before) => (process.TotalProcessorTime - before).TotalMilliseconds;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ImmutableList<TaskInfo> Seed(string root, string[] projects, int count)
    {
        var cards = ImmutableList.CreateBuilder<TaskInfo>();
        string[] topics = ["workspace search", "review evidence", "build tests", "task identity", "archive board"];
        var stamp = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var row = 1; row <= count; row++)
        {
            var project = projects[(row - 1) % projects.Length];
            var key = $"PERF-{row}";
            var folder = Path.Combine(root, project, key);
            Directory.CreateDirectory(folder);
            var topic = topics[row % topics.Length];
            var body = string.Concat(Enumerable.Repeat(
                $"Review the {topic} projection. Preserve task identity and published mutation ordering.\n", 36));
            if (row % 257 == 0) body += "Fault window: boltx threshold.\n";
            if (row % 997 == 0) body += "Café follow-up.\n";
            var status = row % 311 == 0 ? "Confirmed flap% and re:\"quote\"." : "Scoped checks passed.";
            File.WriteAllText(Path.Combine(folder, "prompt.md"), body);
            File.WriteAllText(Path.Combine(folder, "status.md"), status);
            cards.Add(new TaskInfo
            {
                Key = key, TaskKey = project + "/" + key, ProjectName = project, FolderPath = folder,
                Title = $"Improve {topic} projection {row}", LastActivity = stamp.AddSeconds(row / 4),
                State = row <= count * 85 / 100 ? TaskStates.Archive : TaskStates.Ready,
            });
        }
        return cards.ToImmutable();
    }

    private static object Summarize(List<Sample> samples, double cpuMs) => new
    {
        count = samples.Count, p95Ms = P95(samples.Select(sample => sample.ElapsedMs)),
        cpuMsPerQuery = cpuMs / samples.Count,
        groups = samples.GroupBy(sample => sample.Kind).Select(group => new
        {
            kind = group.Key, count = group.Count(), p95Ms = P95(group.Select(sample => sample.ElapsedMs)),
            ftsQueries = group.Count(sample => sample.Candidates != null),
            meanCandidates = group.Average(sample => sample.Candidates),
        }),
    };

    private static double P95(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1];
    }

    private static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    private static string? ReadLoad() =>
        File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Trim() : null;

    private sealed record Sample(string Kind, double ElapsedMs, int? Candidates);
}
