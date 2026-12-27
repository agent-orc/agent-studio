namespace AgentStudio.Gates;

/// <summary>
/// The processors and lanes of one full-check phase (AGT-5342). The host is
/// split into <c>slots + 1</c> equal shares (the regular slots and the
/// integration lane). The full check gets every processor that no other
/// admitted check holds: its own share, the slots it borrowed, free slots it
/// may not borrow, and the rest of the division.
/// </summary>
internal sealed record GateFullCheckShare(
    int Cores, int PerSlot, int Borrowed, int HeldByOthers, int Processors, int Lanes, int LaneMinimum)
{
    public string Describe()
        => $"cores={Cores} per-slot={PerSlot} borrowed-slots={Borrowed} held-by-other-checks={HeldByOthers} " +
           $"processors={Processors} lanes={Lanes}";
}

/// <summary>A suite's expected duration and where it came from.</summary>
internal sealed record GateSuiteEstimate(int Seconds, string Source)
{
    public const string Declared = "declared";
    public const string RecordedMedian = "recorded-median";
    public const string Default = "default";
}

/// <summary>AGT-5442: how one check runs its phases.</summary>
/// <param name="ParallelGroups">Phases use the declared parallel groups and the host share.</param>
/// <param name="FullSuiteRules">Suite durations, omitted covered guards and no contention extension apply.</param>
internal readonly record struct GatePhaseRules(bool ParallelGroups, bool FullSuiteRules);

/// <summary>Only adjacent, explicitly independent commands of the same kind
/// share a gate phase. All other commands retain their order.</summary>
internal static class GateFullSuiteSchedule
{
    /// <summary>A share that gives each lane this many processors runs at least <see cref="MinimumLanes"/> lanes.</summary>
    internal const int MinimumLaneProcessors = 3;

    internal const int MinimumLanes = 3;

    /// <summary>A suite needs this many recorded runs before its median replaces the declared time.</summary>
    internal const int MinimumRecords = 3;

    /// <summary>How many recent runs of a suite the median reads.</summary>
    internal const int RecordWindow = 10;

    /// <summary>
    /// The share of a full check that holds one share of its own and borrowed
    /// <paramref name="borrowed"/> free slots, while other admitted checks hold
    /// <paramref name="heldByOthers"/> shares. A check that starts later keeps
    /// its own share: the full check never locks a slot it did not borrow, and
    /// the next phase counts the later check as held.
    /// </summary>
    internal static GateFullCheckShare Share(int cores, int slots, int borrowed, int heldByOthers)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cores, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(slots, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(borrowed);
        ArgumentOutOfRangeException.ThrowIfNegative(heldByOthers);
        var perSlot = Math.Max(1, cores / (slots + 1));
        var processors = Math.Clamp(cores - perSlot * heldByOthers, Math.Min(cores, perSlot), cores);
        // One lane per slot's worth of processors; with three or more, leave
        // one share to accelerate the longest lane (the rule before AGT-5342).
        var worth = processors / perSlot;
        var lanes = worth >= 3 ? worth - 1 : worth;
        lanes = Math.Max(lanes, processors >= MinimumLanes * MinimumLaneProcessors
            ? MinimumLanes
            : processors / MinimumLaneProcessors);
        lanes = Math.Clamp(lanes, 1, processors);
        return new GateFullCheckShare(cores, perSlot, borrowed, heldByOthers, processors, lanes,
            Math.Max(1, Math.Min(perSlot, processors / lanes)));
    }

    /// <summary>
    /// The recorded median of a suite when it has <see cref="MinimumRecords"/>
    /// recent runs, otherwise the declared time, otherwise one minute.
    /// </summary>
    internal static GateSuiteEstimate Estimate(int? declaredSeconds, IReadOnlyList<double>? recordedSeconds)
    {
        var window = (recordedSeconds ?? []).Where(value => double.IsFinite(value) && value >= 0)
            .TakeLast(RecordWindow).Order().ToArray();
        if (window.Length >= MinimumRecords)
        {
            var middle = window.Length / 2;
            var median = window.Length % 2 == 1 ? window[middle] : (window[middle - 1] + window[middle]) / 2;
            return new((int)Math.Clamp(Math.Round(median), 1, int.MaxValue), GateSuiteEstimate.RecordedMedian);
        }
        return declaredSeconds is { } declared
            ? new(declared, GateSuiteEstimate.Declared)
            : new(60, GateSuiteEstimate.Default);
    }

    /// <summary>
    /// The levels full, compile-only and build-only use declared parallel groups; the
    /// full-suite rules stay with full. A narrow check and a part of a run
    /// sharded across hosts keep one command per phase.
    /// </summary>
    internal static GatePhaseRules PhaseRules(
        string? level, bool narrowCheck, bool hostPart, IReadOnlyList<VerifyCommand> commands)
    {
        var parallel = level is TestExecutionLevels.Full or TestExecutionLevels.CompileOnly or TestExecutionLevels.BuildOnly
            && !narrowCheck && !hostPart
            && commands.Any(command => command.Stage?.ParallelGroup is not null);
        return new(parallel, parallel && level == TestExecutionLevels.Full);
    }

    /// <param name="commands">The commands in their declared order.</param>
    /// <param name="parallel">Whether declared parallel groups form shared phases.</param>
    /// <param name="buildsOnly">Only build groups share a phase; lint and tests keep one command per phase.</param>
    internal static IEnumerable<IReadOnlyList<VerifyCommand>> Groups(
        IReadOnlyList<VerifyCommand> commands, bool parallel, bool buildsOnly = false)
    {
        for (var start = 0; start < commands.Count;)
        {
            var first = commands[start];
            var end = start + 1;
            if (parallel && (!buildsOnly || first.Kind == VerifyCommandKind.Build)
                && first.Stage?.ParallelGroup is { } group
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

    /// <summary>The modelled wall time of a phase: the longest lane's sum of estimates.</summary>
    internal static long ModelledMs(IReadOnlyList<IReadOnlyList<int>> lanes, IReadOnlyList<int> weights)
        => lanes.Select(lane => lane.Sum(item => (long)Math.Max(1, weights[item])) * 1000).DefaultIfEmpty(0).Max();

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
