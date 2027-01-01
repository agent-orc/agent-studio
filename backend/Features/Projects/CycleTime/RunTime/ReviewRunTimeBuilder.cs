using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

/// <summary>
/// Builds the run-time breakdown of one review attempt from its settled report
/// (<c>report.commands[]</c>). Wall time spans the first command start to the
/// last command finish. Tool commands go through the classifier, agent aspects
/// are model time, the preparation phase is preparation. <see cref="RunTimeBreakdown.Categories"/>
/// gives every instant to one category (tools first, aspects last) and the
/// uncovered rest to <see cref="RunTimeCategories.Other"/>;
/// <see cref="RunTimeBreakdown.CategorySums"/> keeps the summed durations of
/// commands that ran in parallel.
/// </summary>
public static class ReviewRunTimeBuilder
{
    public static RunTimeBreakdown Build(
        string attemptId,
        string taskKey,
        string watchPath,
        Contract.ReviewReportRequest report,
        Func<string?, DateTime, DateTime, (double? Load1, int? Cores)>? load,
        DateTime computedAt)
    {
        var commands = report.Commands
            .Where(c => c.StartedAt != default && c.FinishedAt != default)
            .Select(c => (Command: c, Start: Utc(c.StartedAt), End: Utc(c.FinishedAt) < Utc(c.StartedAt) ? Utc(c.StartedAt) : Utc(c.FinishedAt)))
            .ToList();
        var host = commands.Select(c => c.Command.HostId).FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))
                   ?? Blank(report.Environment.HostId);
        var usage = report.WorkerResources;
        var cpu = usage?.CpuSeconds is > 0 and < double.PositiveInfinity ? usage.CpuSeconds : null;
        var memory = usage?.MemoryPeakBytes is > 0 ? usage.MemoryPeakBytes : null;
        var method = (cpu is not null || memory is not null) && usage?.Method is "cgroup" or "process-tree"
            ? usage.Method : null;
        if (commands.Count == 0)
        {
            return new RunTimeBreakdown
            {
                Kind = RunTimeAttemptKinds.Review, AttemptId = attemptId, TaskKey = taskKey, WatchPath = watchPath,
                StartedAt = computedAt, FinishedAt = computedAt, Finished = true, Host = host, RunnerId = Blank(report.ExecutorId),
                Outcome = report.Outcome, ComputedAt = computedAt,
                CpuSeconds = cpu, MemoryPeakBytes = memory, MeasurementMethod = method,
            };
        }

        var start = commands.Min(c => c.Start);
        var end = commands.Max(c => c.End);
        var spans = new List<RunTimeSpan>();
        var sums = new Dictionary<string, double>(StringComparer.Ordinal);
        var checks = new List<RunTimeCheck>();
        var aspects = new List<RunTimeAspect>();
        var tools = new List<(DateTime Start, DateTime End)>();
        var agents = new List<(DateTime Start, DateTime End)>();
        foreach (var (command, from, to) in commands)
        {
            var text = string.Join(' ', new[] { command.FileName }.Concat(command.Arguments ?? []));
            var classified = RunTimeClassifier.ClassifyReview(command.ExecutionKind, command.Phase, text);
            var seconds = (to - from).TotalSeconds;
            spans.Add(new RunTimeSpan(from, to, classified.Category));
            sums[classified.Category] = sums.GetValueOrDefault(classified.Category) + seconds;
            if (classified.Category == RunTimeCategories.Model)
            {
                agents.Add((from, to));
                aspects.Add(new RunTimeAspect(command.Aspect, Blank(command.Model), Math.Round(seconds, 1)));
                continue;
            }
            tools.Add((from, to));
            if (!classified.IsCheck) continue;
            var timedOut = command.ExitCode is { } code && CodingRunTimeBuilder.TimeoutExitCodes.Contains(code)
                           || command.ExitCode is null && !string.IsNullOrWhiteSpace(command.Signal);
            var observed = load?.Invoke(Blank(command.HostId) ?? host, from, to);
            checks.Add(new RunTimeCheck(classified.Name, classified.Category, from, Math.Round(seconds, 1),
                command.ExitCode, timedOut, Finished: true)
            {
                Load1 = observed?.Load1 is { } l ? Math.Round(l, 2) : null,
                CpuCores = observed?.Cores,
            });
        }

        var categories = RunTimeIntervals.Attribute([(start, end)], spans, RunTimeCategories.Other);
        return new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Review,
            AttemptId = attemptId,
            TaskKey = taskKey,
            WatchPath = watchPath,
            StartedAt = start,
            FinishedAt = end,
            Finished = true,
            Host = host,
            RunnerId = Blank(report.ExecutorId),
            CpuSeconds = cpu,
            MemoryPeakBytes = memory,
            MeasurementMethod = method,
            Model = aspects.Select(a => a.Model).FirstOrDefault(m => m is not null),
            Outcome = report.Outcome,
            WallSeconds = Math.Round((end - start).TotalSeconds, 1),
            Categories = categories.ToDictionary(p => p.Key, p => Math.Round(p.Value, 1), StringComparer.Ordinal),
            CategorySums = sums.ToDictionary(p => p.Key, p => Math.Round(p.Value, 1), StringComparer.Ordinal),
            HasCommandEvents = true,
            CommandCount = tools.Count,
            CommandUnionSeconds = Math.Round(RunTimeIntervals.UnionSeconds(tools), 1),
            CommandSumSeconds = Math.Round(tools.Sum(t => (t.End - t.Start).TotalSeconds), 1),
            AspectUnionSeconds = Math.Round(RunTimeIntervals.UnionSeconds(agents), 1),
            Aspects = aspects,
            Checks = checks,
            ComputedAt = computedAt,
        };
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
