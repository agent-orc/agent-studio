namespace AgentStudio.Gates;

/// <summary>Only adjacent, explicitly independent commands of the same kind
/// share a full-gate phase. All other commands retain their order.</summary>
internal static class GateFullSuiteSchedule
{
    internal static IEnumerable<IReadOnlyList<VerifyCommand>> Groups(
        IReadOnlyList<VerifyCommand> commands, bool parallel)
    {
        for (var start = 0; start < commands.Count;)
        {
            var first = commands[start];
            var end = start + 1;
            if (parallel && first.Stage?.ParallelGroup is { } group
                && !GuardFirstGatePlan.IsGuardStep(first))
            {
                while (end < commands.Count && commands[end].Kind == first.Kind
                    && commands[end].Stage?.ParallelGroup == group
                    && !GuardFirstGatePlan.IsGuardStep(commands[end]))
                    end++;
            }
            yield return commands.Skip(start).Take(end - start).ToArray();
            start = end;
        }
    }

    /// <summary>Distribute independent commands by expected duration so a
    /// short command can finish and start another while a longer lane runs.</summary>
    internal static IReadOnlyList<IReadOnlyList<int>> Lanes(IReadOnlyList<int> weights, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, weights.Count);
        var lanes = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        var loads = new long[count];
        foreach (var index in Enumerable.Range(0, weights.Count).OrderByDescending(index => weights[index]))
        {
            var lane = Enumerable.Range(0, count).MinBy(index => loads[index]);
            lanes[lane].Add(index);
            loads[lane] += Math.Max(1, weights[index]);
        }
        return lanes;
    }

    /// <summary>Give each lane at least its baseline allocation and put the
    /// remaining processors beside the longest estimated work.</summary>
    internal static int[] Allocate(int processors, IReadOnlyList<int> weights, int minimum = 1)
    {
        if (weights.Count == 0) return [];
        ArgumentOutOfRangeException.ThrowIfLessThan(minimum, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(processors, weights.Count * minimum);
        var allocation = Enumerable.Repeat(minimum, weights.Count).ToArray();
        for (var remaining = processors - weights.Count * minimum; remaining > 0; remaining--)
        {
            var next = Enumerable.Range(0, weights.Count)
                .MaxBy(index => Math.Max(1, weights[index]) / (double)allocation[index]);
            allocation[next]++;
        }
        return allocation;
    }
}
