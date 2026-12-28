namespace AgentStudio.MorningRound;

/// <summary>What one source said: its facts, or in plain words why there are none.</summary>
internal sealed record RoundReading<T>(DateTime AtUtc, T? Facts, string? Problem) where T : class;

/// <summary>Nothing is measured for a source. The message is shown on the board, so it is written in plain words.</summary>
internal sealed class RoundNotMeasuredException(string reason) : Exception(reason);

internal sealed record WaitingQuestion(string Label, string Title, DateTime WaitingSinceUtc, DateTime? DueUtc);
/// <summary><paramref name="Unread"/> counts the sources of the list that could not be read.</summary>
internal sealed record QuestionFacts(IReadOnlyList<WaitingQuestion> Items, int Unread);

/// <summary>The state of every goal of the project, computed where the goal service computes one.</summary>
internal sealed record GoalFacts(IReadOnlyList<string> States);

/// <summary>A finished deploy run. <paramref name="Cards"/> is null when its release is not stored.</summary>
internal sealed record DeployRun(string EnvironmentId, bool Production, bool Succeeded, DateTime CreatedAtUtc,
    DateTime? StartedAtUtc, DateTime? FinishedAtUtc, int? Cards)
{
    internal double? Minutes => FinishedAtUtc is { } end && StartedAtUtc is { } start && end >= start ? (end - start).TotalMinutes : null;
}

/// <summary>The succeeded and failed deploy runs, newest first.</summary>
internal sealed record DeployFacts(IReadOnlyList<DeployRun> Runs);

/// <summary>What is known about the release that waits; null where Studio has no record.</summary>
internal sealed record WaitingRelease(string Name, bool? ChecksGreen, string? WayBack, bool? WayBackReady, bool? DataCompatible);
/// <summary><paramref name="Release"/> is null when none waits.</summary>
internal sealed record ReleaseFacts(WaitingRelease? Release);

/// <summary>One card that waits for a deploy; <paramref name="Flags"/> is null when its change was not classified.</summary>
internal sealed record UndeployedCard(bool Quick, IReadOnlyList<string>? Flags);
internal sealed record NextReleaseFacts(IReadOnlyList<UndeployedCard> Cards);

/// <summary>A declared environment with its observed state, <c>unknown</c> without an observation.</summary>
internal sealed record ObservedSystem(string Name, string State);
internal sealed record SystemFacts(IReadOnlyList<ObservedSystem> Systems);

internal sealed record HostSample(DateTime AtUtc, double? Cpu, double? DiskUsed);
/// <summary>The samples of one server, oldest first, in percent.</summary>
internal sealed record HostSeries(string Name, IReadOnlyList<HostSample> Samples);
internal sealed record HostFacts(IReadOnlyList<HostSeries> Hosts);

/// <summary>A finished review. <paramref name="Writing"/> is the time from the end of the check to the stored result.</summary>
internal sealed record ReviewCheck(string CardKey, string? Host, DateTime FinishedAtUtc, TimeSpan Checking, TimeSpan? Writing);
internal sealed record CheckFacts(IReadOnlyList<ReviewCheck> Checks);

internal sealed record BugDay(DateOnly Date, int Open, int Opened);
/// <summary>Eight UTC days, oldest first.</summary>
internal sealed record BugFacts(IReadOnlyList<BugDay> Days);

/// <summary>A full test run after a merge; <paramref name="Failed"/> names the tests that were red in it.</summary>
internal sealed record FullTestRun(DateTime AtUtc, bool Green, IReadOnlyList<string> Unstable, IReadOnlyList<string> Failed);
internal sealed record UnstableTest(string Name, DateTime AtUtc);
internal sealed record TestRunFacts(IReadOnlyList<FullTestRun> Runs, IReadOnlyList<UnstableTest> Unstable);

/// <summary>The test counts of the full gate runs, oldest first.</summary>
internal sealed record TestCountFacts(IReadOnlyList<GateTestCountReceipt> Runs);

internal sealed record WaitingCard(string Key, DateTime SinceUtc, bool NeedsOwner);
/// <summary><paramref name="Mornings"/> has the cards in review at seven o'clock per day, oldest first.</summary>
internal sealed record QueueFacts(IReadOnlyList<WaitingCard> Waiting, IReadOnlyList<(DateOnly Day, int Cards)> Mornings);

/// <summary>The wait before the review of the cards completed in seven days, as the cycle time page reports it.</summary>
internal sealed record ReviewWaitFacts(int Cards, TimeSpan? Median, IReadOnlyDictionary<string, TimeSpan> ByCard);

internal sealed record QuotaReading(DateTime AtUtc, double Used, DateTime? ResetUtc);
/// <summary>The week quota of a subscription. <paramref name="Expected"/> is the calculated use at the reset.</summary>
internal sealed record WeekQuota(string Cli, string? SubscriptionKey, string Name, double Used, DateTime? FetchedAtUtc,
    bool Outdated, DateTime? StartUtc, DateTime? ResetUtc, double? Expected, IReadOnlyList<QuotaReading> Readings)
{
    internal string Id => $"{Cli}/{SubscriptionKey}";
}
/// <summary>The subscriptions with a trusted week quota, the most used one first.</summary>
internal sealed record QuotaFacts(IReadOnlyList<WeekQuota> Subscriptions);

/// <summary>Tokens of the week by the kind of work.</summary>
internal sealed record QuotaSplitFacts(double UsedPercent, long Checks, long Coding, long Reports, long Other);

/// <summary>The staffed roles with the instance that fills them.</summary>
internal sealed record StaffFacts(IReadOnlyDictionary<string, string> InstanceByRole);

/// <summary>Everything one answer of the board is computed from.</summary>
internal sealed record RoundBoardFacts(
    RoundReading<QuestionFacts> Questions, RoundReading<GoalFacts> Goals, RoundReading<DeployFacts> Deploys,
    RoundReading<ReleaseFacts> Release, RoundReading<NextReleaseFacts> NextRelease, RoundReading<SystemFacts> Systems,
    RoundReading<HostFacts> Hosts, RoundReading<CheckFacts> Checks, RoundReading<BugFacts> Bugs,
    RoundReading<TestRunFacts> TestRuns, RoundReading<TestCountFacts> TestCounts, RoundReading<QueueFacts> Queue,
    RoundReading<ReviewWaitFacts> ReviewWaits, RoundReading<QuotaFacts> Quota, RoundReading<QuotaSplitFacts> QuotaSplit,
    RoundReading<StaffFacts> Staff);
