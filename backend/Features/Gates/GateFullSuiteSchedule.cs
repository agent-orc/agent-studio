namespace AgentStudio.Gates;

/// <summary>
/// AGT-5342: the processor share of one full-check phase. The host splits its
/// cores into <see cref="Partitions"/> equal parts, one per regular slot and one
/// for the integration lane. The check gets every processor that no other
/// admitted check holds, including the parts of slots it may not borrow and the
/// remainder of the division.
/// </summary>
internal sealed record GateFullCheckShare(
    int Cores, int Partitions, int PerPartition, int Borrowed, int HeldByOthers, int Processors);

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

    /// <summary>Processors a lane needs before the plan opens another lane.</summary>
    internal const int MinimumLaneProcessors = 3;

    /// <summary>A suite's recorded median replaces its declared time from this many green runs on.</summary>
    internal const int MinimumRecordedRuns = 3;

    /// <summary>Expected seconds of a command that no test suite declares.</summary>
    internal const int DefaultWeightSeconds = 60;

    internal const string DeclaredWeight = "declared";
    internal const string RecordedWeight = "recorded";
    internal const string DefaultWeight = "default";

    /// <summary>
    /// The processors of a full-check phase: all cores less the parts that
    /// other admitted checks hold. A check never counts its own part or its
    /// borrowed slots against itself, so a check that starts later still gets
    /// at least its own part.
    /// </summary>
    internal static GateFullCheckShare Share(int cores, int partitions, int borrowed, int heldByOthers)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cores, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(partitions, 1);
        var perPartition = Math.Max(1, cores / partitions);
        var mine = Math.Clamp(1 + Math.Max(0, borrowed), 1, partitions);
        var others = Math.Clamp(heldByOthers, 0, partitions - mine);
        var processors = Math.Clamp(cores - others * perPartition, Math.Min(cores, perPartition), cores);
        return new(cores, partitions, perPartition, mine - 1, others, processors);
    }

    /// <summary>
    /// Lanes for one phase. Without a processor share (hermetic runs) the
    /// granted slot count decides. With a share, each lane needs
    /// <see cref="MinimumLaneProcessors"/>; the plan opens at least three lanes
    /// when the share and the commands allow them, and no more lanes than
    /// shorten the estimated phase, so the remaining processors go to the
    /// longest suites.
    /// </summary>
    internal static int LaneCount(IReadOnlyList<int> weights, int? processors, int slots)
    {
        if (weights.Count == 0) return 1;
        if (processors is not { } share) return Math.Clamp(slots, 1, weights.Count);
        var most = Math.Clamp(share / MinimumLaneProcessors, 1, weights.Count);
        var shortest = Makespan(weights, most);
        var lanes = Enumerable.Range(1, most).First(count => Makespan(weights, count) <= shortest);
        return Math.Max(lanes, Math.Min(3, most));
    }

    /// <summary>The estimated wall time of <paramref name="weights"/> spread over <paramref name="count"/> lanes.</summary>
    internal static long Makespan(IReadOnlyList<int> weights, int count)
        => Lanes(weights, count).Max(lane => lane.Sum(index => (long)Math.Max(1, weights[index])));

    /// <summary>
    /// The expected seconds of one suite: the median of its recorded green
    /// runs once there are <see cref="MinimumRecordedRuns"/>, otherwise its
    /// declared time, otherwise <see cref="DefaultWeightSeconds"/>.
    /// </summary>
    internal static (int Seconds, string Source) SuiteWeight(int? declaredSeconds, IReadOnlyList<double> recordedSeconds)
    {
        var recorded = recordedSeconds.Where(value => double.IsFinite(value) && value >= 0).Order().ToArray();
        if (recorded.Length >= MinimumRecordedRuns)
        {
            var middle = recorded.Length / 2;
            var median = recorded.Length % 2 == 1 ? recorded[middle] : (recorded[middle - 1] + recorded[middle]) / 2;
            return (Math.Max(1, (int)Math.Ceiling(median)), RecordedWeight);
        }
        return declaredSeconds is > 0 ? (declaredSeconds.Value, DeclaredWeight) : (DefaultWeightSeconds, DefaultWeight);
    }
}
