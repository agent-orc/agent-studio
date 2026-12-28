namespace AgentStudio.MorningRound;

/// <summary>Reads the servers, the reviews and the review queue.</summary>
internal sealed class RoundWorkSource(OperatorPressureReader inventory, ClientIdentityStore clients, PullGateStore pullGates,
    SshGateHostProbe sshGate, HostTelemetryStore telemetry, RunTimeStore runTimes, AttemptAuthorityService attempts,
    TaskScannerService scanner, TimelineLog timeline, ProjectCycleTimeService cycleTime)
{
    /// <summary>The comparison names last week, so the reviews of its day belong to the facts.</summary>
    private const int ReviewDays = 8;
    private const int Mornings = 8;

    internal async Task<HostFacts> Hosts(RoundClock clock)
    {
        // One server can run several executors, and each of them reports the readings of the whole server.
        var ids = new Dictionary<string, string>(StringComparer.Ordinal) { ["api-host"] = "Studio server" };
        foreach (var host in pullGates.Hosts()) ids[host.Id] = host.Name;
        if (sshGate.Host is { Length: > 0 } gate) ids["gate-ssh:" + gate] = gate;
        foreach (var client in clients.ListPublished().Where(client => client.RunnerDaemonState is not null && client.Kind != ClientIdentityKind.Retired))
            ids[client.Id] = client.DisplayName;
        foreach (var host in await inventory.ReadHostInventoryAsync(CancellationToken.None) ?? [])
            ids[host.RunnerId] = string.IsNullOrWhiteSpace(host.HostId) ? host.Name : host.HostId;
        var since = clock.Utc(clock.Today.AddDays(-7));
        var hosts = ids.GroupBy(row => row.Value, row => row.Key, StringComparer.OrdinalIgnoreCase).Select(server => new HostSeries(server.Key,
            [
                .. server.SelectMany(id => telemetry.History(id)).Where(sample => sample.Timestamp >= since && sample.Timestamp <= clock.NowUtc)
                    .Select(sample => new HostSample(sample.Timestamp, sample.CpuPercent, FullestDisk(sample))).OrderBy(sample => sample.AtUtc),
            ])).Where(host => host.Samples.Count > 0).OrderBy(host => host.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return hosts.Length == 0 ? throw new RoundNotMeasuredException("No server has sent a reading in the last seven days.") : new(hosts);
    }

    private static double? FullestDisk(HostTelemetrySample sample) => sample.Filesystems?.Where(disk => disk.TotalBytes > 0)
        .Max(disk => (double?)(100d * (disk.TotalBytes - disk.FreeBytes) / disk.TotalBytes));

    internal CheckFacts Checks(ProjectRecord project, RoundClock clock)
    {
        // The authority keeps the last attempt of a card, so only that one has the time its result was stored.
        var results = attempts.ReadBoardReviewActivity().Values.Where(review => review is { AttemptId: not null, TerminalAt: not null })
            .GroupBy(review => review.AttemptId!, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().TerminalAt!.Value);
        var checks = runTimes.Read(clock.Utc(clock.Today.AddDays(-ReviewDays)), clock.NowUtc)
            .Where(run => run is { Kind: RunTimeAttemptKinds.Review, Finished: true, FinishedAt: not null }
                && WatchPathComparison.PathsEqual(run.WatchPath, project.StorageLocation))
            .Select(run =>
            {
                var finished = RoundTeamSource.Utc(run.FinishedAt!.Value);
                TimeSpan? writing = results.TryGetValue(run.AttemptId, out var stored) && RoundTeamSource.Utc(stored) >= finished
                    ? RoundTeamSource.Utc(stored) - finished : null;
                return new ReviewCheck(run.TaskKey, string.IsNullOrWhiteSpace(run.Host) ? null : run.Host, finished,
                    TimeSpan.FromSeconds(run.WallSeconds), writing);
            }).OrderBy(check => check.FinishedAtUtc).ToArray();
        return checks.Length == 0 ? throw new RoundNotMeasuredException("No finished review of the last week is stored.") : new(checks);
    }

    internal ReviewWaitFacts ReviewWaits(ProjectRecord project, RoundClock clock)
    {
        var answer = cycleTime.Build(project.DisplayName, ProjectCycleTimeService.DefaultWindow, clock.NowUtc)
            ?? throw new RoundNotMeasuredException("The project has no board.");
        var stage = answer.Aggregates.First(row => row.Stage == CycleTimeStages.ReviewWait);
        return new(stage.Count, stage.P50 is { } median ? TimeSpan.FromSeconds(median) : null,
            answer.Tasks.Where(task => task.Stages is not null).GroupBy(task => task.TaskKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => TimeSpan.FromSeconds(group.First().Stages!.ReviewWait), StringComparer.OrdinalIgnoreCase));
    }

    internal QueueFacts Queue(ProjectRecord project, RoundClock clock)
    {
        var days = clock.LastDays(Mornings).Select(day => (Day: day, At: clock.Utc(day, RoundClock.MorningHour))).ToArray();
        // Before seven the morning of today is still to come, and the last eight end with yesterday.
        if (days[^1].At > clock.NowUtc)
            days = [.. days.Select(morning => morning.Day.AddDays(-1)).Select(day => (day, clock.Utc(day, RoundClock.MorningHour)))];
        var cards = scanner.ScanAutomationJobsWithArchive(project.StorageLocation).Where(card => !RetiredContainerTask.IsRetired(card)).ToArray();
        var counts = new int[days.Length];
        // A card that was in review on one of the mornings is there still or has entered its lane since then.
        foreach (var card in cards.Where(card => InReview(card.State) || RoundTeamSource.Utc(card.EnteredLaneAt) >= days[0].At))
        {
            var stays = Lanes(card);
            for (var index = 0; index < days.Length; index++)
                if (stays.LastOrDefault(stay => stay.FromUtc <= days[index].At).Lane is { } lane && InReview(lane)) counts[index]++;
        }
        var reviews = attempts.ReadBoardReviewActivity();
        bool Checked(TaskInfo card) => new[] { card.TaskKey, card.Key, card.Id }.Any(key => !string.IsNullOrEmpty(key)
            && reviews.TryGetValue(key, out var review) && review.State == AttemptLifecycleState.Leased && review.LeaseExpiresAt > clock.NowUtc);
        return new([.. cards.Where(card => InReview(card.State) && (NeedsOwner(card.State) || !Checked(card))).Select(card =>
                new WaitingCard(string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key, RoundTeamSource.Utc(card.EnteredLaneAt), NeedsOwner(card.State)))],
            [.. days.Select((morning, index) => (morning.Day, counts[index]))]);
    }

    private static bool InReview(string lane) => lane == TaskStates.AutoReview || NeedsOwner(lane);

    private static bool NeedsOwner(string lane) => lane is TaskStates.HumanReview or TaskStates.Escalated;

    /// <summary>The lanes of a card from its creation on. The current lane closes a ledger that lacks the last move.</summary>
    private IReadOnlyList<(DateTime FromUtc, string? Lane)> Lanes(TaskInfo card)
    {
        var history = timeline.ReadLaneHistory(card.FolderPath).Where(row => row.Ts != default).ToArray();
        var moves = history.Where(row => row.Kind == TimelineEventKinds.LaneChanged && LaneChangeCauses.Level(row.Details?.GetValueOrDefault("to")) >= 0)
            .Select(row => (FromUtc: RoundTeamSource.Utc(row.Ts), Lane: (string?)row.Details!["to"])).OrderBy(row => row.FromUtc).ToList();
        var first = history.FirstOrDefault(row => row.Kind == TimelineEventKinds.PromptCreated)?.Details?.GetValueOrDefault("targetState")
            ?? history.FirstOrDefault(row => row.Kind == TimelineEventKinds.LaneChanged)?.Details?.GetValueOrDefault("from");
        var entered = RoundTeamSource.Utc(card.EnteredLaneAt);
        var stays = new List<(DateTime FromUtc, string? Lane)> { (RoundTeamSource.Utc(card.CreatedAt), first) };
        stays.AddRange(moves);
        if (stays[^1].Lane != card.State && entered >= stays[^1].FromUtc) stays.Add((entered, card.State));
        return stays;
    }
}
