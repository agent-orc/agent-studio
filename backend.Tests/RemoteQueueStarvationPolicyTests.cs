using Xunit;
using Microsoft.Extensions.Logging;

namespace AgentStudio.Tests;

public sealed class RemoteQueueStarvationPolicyTests
{
    private static readonly DateTime Now = new(2026, 8, 8, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void An_exhausted_host_heartbeat_explains_starvation_even_with_zero_free_slots()
    {
        var task = ReadyTask(31);
        var hold = new AgentStudio.TaskServer.Contracts.RunnerClaimHoldDto("envelope-budget-exhausted",
            "envelope budget exhausted (12 cores, 12 declared review slots)", Now.AddMinutes(-3), Now);
        var snapshot = RemoteQueueStarvationPolicy.Evaluate(Now, TimeSpan.FromMinutes(30),
            [task], _ => RemoteSettings(), TaskReferenceIndex.Build([task]), [Runner(0, 0)],
            claimHoldForRunner: _ => hold);

        Assert.True(snapshot.Active);
        Assert.Equal(0, snapshot.AvailableSlots);
        var cause = RemoteQueueStarvationCauses.Describe(snapshot.Items);
        Assert.Contains("Runner 01 envelope-budget-exhausted since", cause);
        Assert.Contains(hold.Reason, cause);
        Assert.DoesNotContain(RemoteQueueStarvationCauses.NoRefusalRecorded, cause);
    }

    [Fact]
    public void A_disk_hold_projects_the_recorded_cause_and_host_measurements()
    {
        var rejection = new RemoteDispatchRejection
        {
            Code = "host-disk-pressure",
            Reason = "disk pressure on the run host, 23 GB free, of which 71 GB preparation copies",
        };
        var task = ReadyTask(3) with { RemoteDispatchRejection = rejection };
        var snapshot = RemoteQueueStarvationPolicy.Evaluate(Now, TimeSpan.FromMinutes(30),
            [task], _ => RemoteSettings(), TaskReferenceIndex.Build([task]), [Runner(2, 0)]);
        var item = Assert.Single(snapshot.Items);
        Assert.Equal(rejection.Reason, AgentStudio.Tasks.CardWaitingReason.Select(task));
        Assert.Equal(rejection.Code, item.BlockReasonCode);
        Assert.Equal(rejection.Reason, item.BlockReason);
    }

    [Fact]
    public void A_pending_completion_is_the_named_cause_on_the_card_and_the_starvation_line()
    {
        // AGT-4774: AGT-4745 waited behind its own pending completion while
        // the watchdog and the card had nothing to say about it.
        var rejection = new RemoteDispatchRejection
        {
            Code = RemoteDispatchRejection.CompletionPendingCode,
            Reason = "Earlier run attempt run_6a655e75 owns a pending completion since 2026-12-06T22:10:49.0000000Z; "
                + "the card waits until the server acknowledges that completion.",
            RejectedAtUtc = Now,
        };
        var task = ReadyTask(3) with { RemoteDispatchRejection = rejection };
        var snapshot = RemoteQueueStarvationPolicy.Evaluate(Now, TimeSpan.FromMinutes(30),
            [task], _ => RemoteSettings(), TaskReferenceIndex.Build([task]), [Runner(7, 0)]);

        var item = Assert.Single(snapshot.Items);
        Assert.True(snapshot.Active);
        Assert.Equal(RemoteDispatchRejection.CompletionPendingCode, item.BlockReasonCode);
        Assert.Contains($"{task.Key ?? task.TaskKey ?? task.Id}: completion-pending: Earlier run attempt run_6a655e75",
            RemoteQueueStarvationCauses.Describe(snapshot.Items));
        Assert.Equal($"completion pending: {rejection.Reason}", AgentStudio.Tasks.CardWaitingReason.Select(task));
        Assert.Null(AgentStudio.Tasks.CardWaitingReason.Select(task with
        {
            RemoteDispatchRejection = rejection with { RejectedAtUtc = task.EnteredLaneAt.AddSeconds(-1) },
        }));
    }

    [Fact]
    public void LocalCodingDenial_IsImmediatelyVisibleWithoutRemoteCapacity()
    {
        var task = ReadyTask(1) with { Mode = TaskModes.Coding };
        var settings = RemoteSettings() with { ExecutionLocation = ExecutionLocations.Local };
        var snapshot = RemoteQueueStarvationPolicy.Evaluate(
            Now, TimeSpan.FromMinutes(30), [task], _ => settings,
            TaskReferenceIndex.Build([task]), []);

        Assert.True(snapshot.Active);
        Assert.Equal(1, snapshot.WaitingTaskCount);
        Assert.Equal(RemoteExecutionRequirement.Code, Assert.Single(snapshot.Items).BlockReasonCode);
        Assert.Contains("local agent execution is disabled", snapshot.Items[0].BlockReason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ReadOnlyLocalPlacement_IsBlockedOnlyInNetworkedProfile(bool networked, bool blocked)
    {
        var task = ReadyTask(1) with { Mode = TaskModes.Research };
        var settings = RemoteSettings() with { ExecutionLocation = ExecutionLocations.Local };
        var snapshot = RemoteQueueStarvationPolicy.Evaluate(
            Now, TimeSpan.FromMinutes(30), [task], _ => settings,
            TaskReferenceIndex.Build([task]), [], denyAllLocalRuns: networked);

        Assert.Equal(blocked, snapshot.Items.Any(item => item.BlockReasonCode == RemoteExecutionRequirement.Code));
    }

    [Theory]
    [InlineData(31, 2, 0, 2, true)]
    [InlineData(30, 2, 0, 2, true)]
    [InlineData(29, 2, 0, 2, false)]
    [InlineData(31, 0, 0, 0, false)]
    [InlineData(31, 2, 3, 0, false)]
    public void Evaluate_RequiresOldRemoteReadyWorkAndFreshFreeCapacity(
        int waitingMinutes,
        int availableSlots,
        int runnerAgeMinutes,
        int expectedAvailableSlots,
        bool expectedActive)
    {
        var task = ReadyTask(waitingMinutes);
        var snapshot = RemoteQueueStarvationPolicy.Evaluate(
            Now,
            TimeSpan.FromMinutes(30),
            [task],
            _ => RemoteSettings(),
            TaskReferenceIndex.Build([task]),
            [Runner(availableSlots, runnerAgeMinutes)]);

        Assert.Equal(expectedActive, snapshot.Active);
        Assert.Equal(expectedAvailableSlots, snapshot.AvailableSlots);
        Assert.Equal(waitingMinutes >= 30 ? 1 : 0, snapshot.WaitingTaskCount);
    }

    [Fact]
    public void Evaluate_SuppressesAlarmWhileSerialQueueClaimsKeepProgressing()
    {
        var task = ReadyTask(90);

        var snapshot = RemoteQueueStarvationPolicy.Evaluate(
            Now,
            TimeSpan.FromMinutes(30),
            [task],
            _ => RemoteSettings(),
            TaskReferenceIndex.Build([task]),
            [Runner(2, 0, lastClaimMinutesAgo: 1)]);

        Assert.False(snapshot.Active);
        Assert.False(snapshot.ClaimProgressStalled);
        Assert.Equal(Now.AddMinutes(-1), snapshot.LastSuccessfulClaimAt);
        Assert.Empty(snapshot.Items);
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    public void Evaluate_DebouncesMissingClaimProgressUntilThreshold(
        int lastClaimMinutesAgo,
        bool expectedActive)
    {
        var task = ReadyTask(90);

        var snapshot = RemoteQueueStarvationPolicy.Evaluate(
            Now,
            TimeSpan.FromMinutes(30),
            [task],
            _ => RemoteSettings(),
            TaskReferenceIndex.Build([task]),
            [Runner(2, 0, lastClaimMinutesAgo)]);

        Assert.Equal(expectedActive, snapshot.Active);
        Assert.Equal(expectedActive, snapshot.ClaimProgressStalled);
        Assert.Equal(expectedActive ? 1 : 0, snapshot.WaitingTaskCount);
    }

    [Fact]
    public void Evaluate_ActivatesForRecordedRejectionEvenWhileOtherClaimsProgress()
    {
        var rejection = new RemoteDispatchRejection
        {
            Code = "future-admission-rule",
            RunnerId = "runner-01",
            RunnerName = "Runner 01",
            Reason = "future admission rule refused the card",
            RejectedAtUtc = Now.AddMinutes(-4),
        };
        var task = ReadyTask(4) with { RemoteDispatchRejection = rejection };

        var snapshot = RemoteQueueStarvationPolicy.Evaluate(
            Now,
            TimeSpan.FromMinutes(30),
            [task],
            _ => RemoteSettings(),
            TaskReferenceIndex.Build([task]),
            [Runner(1, 0, lastClaimMinutesAgo: 1)]);

        Assert.True(snapshot.Active);
        Assert.False(snapshot.ClaimProgressStalled);
        Assert.True(snapshot.HasRejections);
        Assert.Equal(rejection, Assert.Single(snapshot.Items).LastRejection);
    }

    [Fact]
    public void Evaluate_CountsBuildProfileGateBlockedCardsImmediately()
    {
        var task = ReadyTask(1);
        var blocked = RemoteSettings() with
        {
            BuildProfile = new BuildProfile { Status = BuildProfileStatuses.Declared },
        };

        var snapshot = RemoteQueueStarvationPolicy.Evaluate(
            Now,
            TimeSpan.FromMinutes(30),
            [task],
            _ => blocked,
            TaskReferenceIndex.Build([task]),
            [Runner(0, 0, lastClaimMinutesAgo: 1)]);

        Assert.True(snapshot.Active);
        Assert.Equal(0, snapshot.AvailableSlots);
        Assert.Equal(1, snapshot.BuildProfileGateBlockedTaskCount);
        var item = Assert.Single(snapshot.Items);
        Assert.Equal("build-profile-gate", item.BlockReasonCode);
        Assert.Contains("not yet validated", item.BlockReason);
    }

    [Fact]
    public void Visibility_ProviderLimitOverridesStalledAndKeepsOtherCliCapacityDistinct()
    {
        var limit = new ProviderLimitStatus(
            "claude",
            Now,
            Now.AddHours(2),
            $"claude: limited until {Now.AddHours(2):O}",
            true);
        var projected = RemoteQueueStarvationVisibility.Project(
            new RemoteQueueStarvationSnapshot { AvailableSlots = 4, Signal = "stalled" },
            [new RemoteQueueStarvationItem { TaskKey = "AGT-1", EnteredLaneAt = Now.AddHours(-1) }],
            [new ProjectRunnerStatus { ProjectName = "demo", ProviderLimits = [limit] }]);

        Assert.True(projected.Active);
        Assert.Equal("limited", projected.Signal);
        Assert.Equal(limit, Assert.Single(projected.ProviderLimits));
        Assert.Empty(projected.PickupPauses);
    }

    [Fact]
    public void Visibility_InfraBreakerPauseCarriesReasonWhileManualPauseStaysManual()
    {
        const string reason = "pickup paused: infra breaker, 3 failures cliType=claude at 2026-08-23T22:10:00Z";
        var projected = RemoteQueueStarvationVisibility.Project(
            new RemoteQueueStarvationSnapshot(),
            [],
            [
                new ProjectRunnerStatus
                {
                    ProjectName = "breaker-project",
                    Mode = "paused",
                    ModeSource = "circuit-breaker",
                    ModeReason = reason,
                },
                new ProjectRunnerStatus
                {
                    ProjectName = "operator-project",
                    Mode = "paused",
                    ModeSource = "user",
                    ModeReason = "api-toggle",
                },
            ]);

        Assert.True(projected.Active);
        Assert.Equal("paused", projected.Signal);
        var pause = Assert.Single(projected.PickupPauses);
        Assert.Equal("breaker-project", pause.ProjectName);
        Assert.Equal(reason, pause.Reason);
    }

    [Fact]
    public void Watchdog_LogsWarningOnceForAnAcuteQueueAndRecoveryWhenItClears()
    {
        var logger = new CapturingLogger();
        var watchdog = new RemoteQueueStarvationWatchdog(
            null!,
            null!,
            null!,
            new ConfigurationBuilder().Build(),
            logger);
        var acute = new RemoteQueueStarvationSnapshot
        {
            Active = true,
            WaitingTaskCount = 1,
            AvailableSlots = 2,
            OldestEnteredLaneAt = Now.AddMinutes(-40),
            ObservedAt = Now,
            Items = [new RemoteQueueStarvationItem { TaskKey = "AGT-1" }],
        };

        watchdog.PublishLogTransition(new RemoteQueueStarvationSnapshot(), acute, Now);
        watchdog.PublishLogTransition(acute, acute, Now.AddMinutes(1));
        watchdog.PublishLogTransition(acute, new RemoteQueueStarvationSnapshot(), Now.AddMinutes(2));

        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Information
            && entry.Message.Contains("recovered", StringComparison.Ordinal));
    }

    // AGT-4692: rejected cards used to leave `causes=` empty, so a quota stall
    // read as a dead runner. Every waiting card now names its cause.
    [Fact]
    public void Watchdog_NamesTheCauseOfEveryRejectedCard()
    {
        var logger = new CapturingLogger();
        var watchdog = new RemoteQueueStarvationWatchdog(null!, null!, null!, new ConfigurationBuilder().Build(), logger);
        var quota = new RemoteDispatchRejection
        {
            Code = RemoteDispatchRejection.QuotaAdmissionCode,
            RunnerId = "runner_d9a38223",
            Reason = "waiting: no accepted fallback on the claiming host",
            QuotaCliType = "codex",
            QuotaWindow = "Weekly",
        };
        var acute = new RemoteQueueStarvationSnapshot
        {
            Active = true,
            WaitingTaskCount = 4,
            AvailableSlots = 4,
            ObservedAt = Now,
            Items =
            [
                new RemoteQueueStarvationItem { TaskKey = "AGT-1", LastRejection = quota },
                new RemoteQueueStarvationItem { TaskKey = "AGT-2", LastRejection = quota with { QuotaWindow = null } },
                new RemoteQueueStarvationItem
                {
                    TaskKey = "AGT-3",
                    LastRejection = new RemoteDispatchRejection { Code = "capability-mismatch", Reason = "missing cli:codex" },
                },
                new RemoteQueueStarvationItem { TaskKey = "AGT-4" },
            ],
        };

        watchdog.PublishLogTransition(new RemoteQueueStarvationSnapshot(), acute, Now);

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning).Message;
        Assert.Contains("rejectedTasks=3", warning, StringComparison.Ordinal);
        Assert.Contains("AGT-1: quota-wait codex Weekly (waiting: no accepted fallback on the claiming host)", warning, StringComparison.Ordinal);
        Assert.Contains("AGT-2: quota-wait codex (", warning, StringComparison.Ordinal);
        Assert.Contains("AGT-3: capability-mismatch: missing cli:codex", warning, StringComparison.Ordinal);
        Assert.Contains($"AGT-4: {RemoteQueueStarvationCauses.NoRefusalRecorded}", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("causes= ", warning, StringComparison.Ordinal);
    }

    // AGT-4815: on 8 December the starvation record named only AGT-4797 while
    // AGT-4813 and AGT-4814 waited claimable behind two refused head cards.
    [Fact]
    public void Evaluate_names_the_skipped_cards_while_a_claimable_card_waits_behind_them()
    {
        var (tasks, references) = PassedOverLane(claimableWaitingMinutes: 5);

        var snapshot = RemoteQueueStarvationPolicy.Evaluate(Now, TimeSpan.FromMinutes(30), tasks,
            _ => RemoteSettings(), references, [Runner(16, 0, lastClaimMinutesAgo: 1)]);

        Assert.True(snapshot.Active);
        Assert.False(snapshot.ClaimProgressStalled);
        Assert.Equal(["AGT-4797", "AGT-4791"], snapshot.ClaimSkippedTaskKeys);
        var claimable = Assert.Single(snapshot.Items, item => item.TaskKey == "AGT-4813");
        Assert.False(claimable.ClaimSkipped);
        Assert.Equal(["AGT-4797", "AGT-4791"], claimable.WaitsBehind);
        Assert.False(Assert.Single(snapshot.Items, item => item.TaskKey == "AGT-4800").ClaimSkipped);
        var causes = RemoteQueueStarvationCauses.Describe(snapshot.Items);
        Assert.Contains("AGT-4797: skipped by the claim, linked-integration-conflict: The linked integration conflict is owned by card repair-integration-delivery-for-agt-4797.",
            causes, StringComparison.Ordinal);
        Assert.Contains("AGT-4791: skipped by the claim, lease-acquire-refused: Lease acquire refused: Held:",
            causes, StringComparison.Ordinal);
        Assert.Contains("AGT-4813: claimable, not offered while the claim skips AGT-4797, AGT-4791",
            causes, StringComparison.Ordinal);

        var logger = new CapturingLogger();
        var watchdog = new RemoteQueueStarvationWatchdog(null!, null!, null!, new ConfigurationBuilder().Build(), logger);
        watchdog.PublishLogTransition(new RemoteQueueStarvationSnapshot(), snapshot, Now);
        Assert.Contains("skippedTasks=AGT-4797,AGT-4791",
            Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(16, 1)]
    [InlineData(0, 5)]
    public void Evaluate_does_not_mark_skipped_cards_without_free_slots_or_a_waiting_claimable_card(
        int availableSlots, int claimableWaitingMinutes)
    {
        var (tasks, references) = PassedOverLane(claimableWaitingMinutes);

        var snapshot = RemoteQueueStarvationPolicy.Evaluate(Now, TimeSpan.FromMinutes(30), tasks,
            _ => RemoteSettings(), references, [Runner(availableSlots, 0, lastClaimMinutesAgo: 1)]);

        Assert.Empty(snapshot.ClaimSkippedTaskKeys);
        Assert.All(snapshot.Items, item => Assert.False(item.ClaimSkipped));
        Assert.DoesNotContain(snapshot.Items, item => item.TaskKey == "AGT-4813");
        Assert.Equal(["AGT-4791", "AGT-4797", "AGT-4800"], snapshot.Items.Select(item => item.TaskKey).Order(StringComparer.Ordinal));
    }

    // AGT-5675: SCH-1 waited from 28 December with "no claim refusal recorded".
    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void A_project_no_assigned_runner_allows_is_the_named_cause_at_once(int availableSlots)
    {
        var task = ReadyTask(1);
        var binding = new RunnerBindingBlock("demo", [new("runner-01", "hosting-01-coding")]);
        var snapshot = RemoteQueueStarvationPolicy.Evaluate(Now, TimeSpan.FromMinutes(30), [task],
            _ => RemoteSettings(), TaskReferenceIndex.Build([task]), [Runner(availableSlots, 0, lastClaimMinutesAgo: 1)],
            bindingBlockForProject: project => project == "demo" ? binding : null);
        var logger = new CapturingLogger();
        new RemoteQueueStarvationWatchdog(null!, null!, null!, new ConfigurationBuilder().Build(), logger)
            .PublishLogTransition(new RemoteQueueStarvationSnapshot(), snapshot, Now);

        Assert.True(snapshot.Active);
        Assert.Equal(PickupHoldMechanisms.RunnerProjectBinding, Assert.Single(snapshot.Items).BlockReasonCode);
        Assert.True(RemoteQueueStarvationVisibility.Project(snapshot, snapshot.Items, []).Active);
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning).Message;
        Assert.Contains($"AGT-1: {binding.Reason}", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(RemoteQueueStarvationCauses.NoRefusalRecorded, warning, StringComparison.Ordinal);
    }

    private static (TaskInfo[] Tasks, TaskReferenceIndex References) PassedOverLane(int claimableWaitingMinutes)
    {
        TaskInfo Card(string key, int order, int waitingMinutes, RemoteDispatchRejection? rejection = null)
            => ReadyTask(waitingMinutes) with { Id = key.ToLowerInvariant(), Key = key, Order = order, RemoteDispatchRejection = rejection };
        TaskInfo[] tasks =
        [
            Card("AGT-4797", 10, 400, new RemoteDispatchRejection
            {
                Code = "linked-integration-conflict",
                Reason = "The linked integration conflict is owned by card repair-integration-delivery-for-agt-4797.",
            }),
            Card("AGT-4791", 20, 25, new RemoteDispatchRejection
            {
                Code = "lease-acquire-refused",
                Reason = "Lease acquire refused: Held: The linked integration conflict is waiting for its fenced resolution.",
            }),
            // A transient refusal is not skipped as durable.
            Card("AGT-4800", 30, 3, new RemoteDispatchRejection
            {
                Code = "lease-acquire-refused", Reason = "Lease acquire refused: Invalid: TaskKey and RunnerId are required.",
            }),
            Card("AGT-4813", 620, claimableWaitingMinutes),
        ];
        return (tasks, TaskReferenceIndex.Build(tasks));
    }

    private static TaskInfo ReadyTask(int waitingMinutes) => new()
    {
        Id = "task-1",
        Key = "AGT-1",
        Title = "Waiting task",
        ProjectName = "demo",
        State = TaskStates.Ready,
        Agent = AgentTypes.Codex,
        EnteredLaneAt = Now.AddMinutes(-waitingMinutes),
        CreatedAt = Now.AddHours(-1),
    };

    private static ProjectSettings RemoteSettings() => new()
    {
        PickupMode = PickupModes.Auto,
        ExecutionLocation = "runner-01",
    };

    private static ClientIdentity Runner(
        int availableSlots,
        int ageMinutes,
        int? lastClaimMinutesAgo = null) => new()
    {
        Id = "runner-01",
        DisplayName = "Runner 01",
        Kind = ClientIdentityKind.Service,
        LastSeenAt = Now.AddMinutes(-ageMinutes),
        RunnerDaemonState = "running",
        RunnerAvailableSlots = availableSlots,
        RunnerLastClaimAt = lastClaimMinutesAgo is { } minutes
            ? Now.AddMinutes(-minutes)
            : null,
    };

    private sealed class CapturingLogger : ILogger<RemoteQueueStarvationWatchdog>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
