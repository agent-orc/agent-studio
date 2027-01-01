using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// End-to-end tests for the AGT-2795 decision card: kind validation on create,
/// the decide/reopen transitions, blocking of dependants, the ADR-style record,
/// and the timeline events.
/// </summary>
public class DecisionCardServiceTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _watchPath;
    private const string Project = "demo";

    public DecisionCardServiceTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "rdo-decision-tests-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    private static DecisionContent SampleContent() => new()
    {
        Question = "Ship with a lock file, or without?",
        Options =
        [
            new DecisionOption { Id = "a", Label = "Lock file", Consequences = "Reproducible installs", Effort = "S", Risk = "Lockfile churn" },
            new DecisionOption { Id = "b", Label = "No lock file", Consequences = "Simpler tree", Effort = "S", Risk = "Version drift" },
        ],
        RecommendedOptionId = "a",
        RecommendationReason = "Reproducibility outweighs churn.",
        Decider = DecisionDeciders.Operator,
    };

    [Fact]
    public void ProseMigration_ConvertsOnlyActivePreparationCard_WithoutChangingItsKeyOrPrompt()
    {
        var h = Build();
        const string prose = "## Decision needed (operator)\n\nOption A, lock file.\n\nOption B, no lock file.";
        var id = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "old-prose", Title = "Stable release contract", WatchPath = _watchPath,
            TargetState = TaskStates.Preparation, PromptMarkdown = prose,
        })!;
        var before = h.Scanner.FindJob(id, _watchPath)!;
        var originalPrompt = File.ReadAllText(Path.Combine(before.FolderPath, "prompt.md"));

        Assert.True(h.Mutations.ConvertJobToDecision(id, SampleContent(), _watchPath));
        var after = h.Scanner.FindJob(id, _watchPath)!;
        Assert.Equal(before.Key, after.Key);
        Assert.Equal(TaskKinds.Decision, after.Kind);
        Assert.True(after.NoBranchExpected);
        Assert.Equal(DecisionStatuses.Pending, after.Decision!.Status);
        Assert.Equal(originalPrompt, File.ReadAllText(Path.Combine(after.FolderPath, "prompt.md")));
        Assert.False(h.Mutations.ConvertJobToDecision(id, SampleContent(), _watchPath));
        Assert.Equal(MoveJobStatus.Failure, h.States.MoveJob(id, TaskStates.Ready, _watchPath).Status);
    }

    [Fact]
    public void ProseMigration_EscalatedConversionWriteFailure_RestoresOriginalLaneAndKind()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var h = Build(writer);
        var id = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "escalated-prose", Title = "Operator decision needed", WatchPath = _watchPath,
            TargetState = TaskStates.Escalated, PromptMarkdown = "## Decision needed (operator)",
        })!;
        var before = h.Scanner.FindJob(id, _watchPath)!;
        var prompt = File.ReadAllText(Path.Combine(before.FolderPath, "prompt.md"));
        writer.ShouldFail = (path, _) => path == Path.Combine(before.FolderPath, "task.json");

        var outcome = h.Mutations.MigrateJobToDecision(id, SampleContent(), h.States, _watchPath);

        Assert.False(outcome.Success);
        Assert.Contains("original lane", outcome.Error);
        var after = h.Scanner.FindJob(id, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, after.State);
        Assert.Equal(TaskKinds.Task, after.Kind);
        Assert.Null(after.Decision);
        Assert.Equal(before.Key, after.Key);
        Assert.Equal(prompt, File.ReadAllText(Path.Combine(after.FolderPath, "prompt.md")));

        writer.ShouldFail = null;
        var retry = h.Mutations.MigrateJobToDecision(id, SampleContent(), h.States, _watchPath);
        Assert.True(retry.Success);
        Assert.Equal(TaskStates.Preparation, h.Scanner.FindJob(id, _watchPath)!.State);
        Assert.Equal(TaskKinds.Decision, h.Scanner.FindJob(id, _watchPath)!.Kind);
    }

    [Fact]
    public void ProseMigration_RollbackPreservesIntegrationRecordAppendedAfterSnapshot()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 12, 0, 0, TimeSpan.Zero));
        var writer = new AfterWriteJsonFileWriter();
        var h = Build(writer);
        const string id = "rollback-record";
        var source = Path.Combine(_watchPath, TaskStates.Escalated, id);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = id, title = "Operator decision needed", state = TaskStates.Escalated,
            kind = TaskKinds.Task, order = 1, agent = "codex", cliType = "codex", taskType = "feature",
        }));
        File.WriteAllText(Path.Combine(source, "prompt.md"), "## Decision needed (operator)");
        h.Scanner.InvalidateCache();
        var before = h.Scanner.FindJob(id, _watchPath)!;
        var jsonPath = Path.Combine(before.FolderPath, "task.json");
        var target = Path.Combine(_watchPath, TaskStates.Preparation, Path.GetFileName(before.FolderPath));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "blocks legacy lane move");
        writer.AfterWrite = path =>
        {
            if (path != jsonPath) return;
            writer.AfterWrite = null;
            Assert.True(h.Mutations.AppendIntegrationRecordOnFolder(before.FolderPath,
                new TaskIntegrationRecord
                {
                    Id = "batch-gate-concurrent", Classification = IntegrationRecordClasses.IntegratedVerified,
                    IntegrationBranch = "develop", IntegrationSha = new string('a', 40),
                    RecordedAtUtc = clock.GetUtcNow().UtcDateTime,
                }).Appended);
        };

        var outcome = h.Mutations.MigrateJobToDecision(id, SampleContent(), h.States, _watchPath);

        Assert.False(outcome.Success);
        var after = h.Scanner.FindJob(id, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, after.State);
        Assert.Equal(TaskKinds.Task, after.Kind);
        Assert.Single(after.IntegrationRecords, record => record.Id == "batch-gate-concurrent");
    }

    private sealed class AfterWriteJsonFileWriter : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _inner = new();
        public Action<string>? AfterWrite { get; set; }
        public void Write(string path, string content)
        {
            _inner.Write(path, content);
            AfterWrite?.Invoke(path);
        }

        public void ReplaceExisting(string path, string content)
        {
            _inner.ReplaceExisting(path, content);
            AfterWrite?.Invoke(path);
        }
    }

    [Fact]
    public void ProseMigration_EscalatedFlatCard_WritesKindAndLaneTogether()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var h = Build(writer);
        var id = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "escalated-atomic", Title = "Operator decision needed", WatchPath = _watchPath,
            TargetState = TaskStates.Escalated, PromptMarkdown = "## Decision needed (operator)",
        })!;
        var before = h.Scanner.FindJob(id, _watchPath)!;
        var jsonPath = Path.Combine(before.FolderPath, "task.json");

        var outcome = h.Mutations.MigrateJobToDecision(id, SampleContent(), h.States, _watchPath);

        Assert.True(outcome.Success);
        Assert.Equal(1, writer.WritesFor(jsonPath));
        var after = h.Scanner.FindJob(id, _watchPath)!;
        Assert.Equal(before.FolderPath, after.FolderPath);
        Assert.Equal(TaskStates.Preparation, after.State);
        Assert.Equal(TaskKinds.Decision, after.Kind);
        Assert.Equal(DecisionStatuses.Pending, after.Decision!.Status);
        var byState = TaskLayoutIndex.ReadByState(_watchPath);
        Assert.Contains(byState[TaskStates.Preparation], location =>
            location.EndsWith('/' + Path.GetFileName(after.FolderPath), StringComparison.Ordinal));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(after.FolderPath);
        Assert.Contains(timeline, item => item.Kind == TimelineEventKinds.LaneChanged
            && item.Details?.GetValueOrDefault("from") == TaskStates.Escalated
            && item.Details?.GetValueOrDefault("to") == TaskStates.Preparation);
    }

    [Fact]
    public void ProseMigration_EscalatedConversionSuccess_MovesToPreparation()
    {
        var h = Build();
        var id = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "escalated-prose", Title = "Operator decision needed", WatchPath = _watchPath,
            TargetState = TaskStates.Escalated, PromptMarkdown = "## Decision needed (operator)",
        })!;

        var outcome = h.Mutations.MigrateJobToDecision(id, SampleContent(), h.States, _watchPath);

        Assert.True(outcome.Success);
        var after = h.Scanner.FindJob(id, _watchPath)!;
        Assert.Equal(TaskStates.Preparation, after.State);
        Assert.Equal(TaskKinds.Decision, after.Kind);
        Assert.Equal(DecisionStatuses.Pending, after.Decision!.Status);
    }

    [Fact]
    public void CreateDecisionCard_PersistsContent_LandsInPreparation_IsNoBranch()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "lockfile-decision",
            Title = "Stable release contract",
            WatchPath = _watchPath,
            Kind = TaskKinds.Decision,
            Decision = SampleContent(),
        });

        Assert.NotNull(jobId);
        var info = h.Scanner.FindJob(jobId!, _watchPath)!;
        Assert.Equal(TaskKinds.Decision, info.Kind);
        Assert.Equal(TaskStates.Preparation, info.State);
        Assert.True(info.NoBranchExpected);
        Assert.NotNull(info.Decision);
        Assert.Equal(DecisionStatuses.Pending, info.Decision!.Status);
        Assert.Equal(2, info.Decision.Options.Count);
        Assert.Equal("a", info.Decision.RecommendedOptionId);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(info.FolderPath);
        Assert.Contains(timeline, e => e.Kind == TimelineEventKinds.DecisionRequested);
        Assert.Contains(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision requested:"));
        var refused = h.States.MoveJob(jobId!, TaskStates.Ready, _watchPath);
        Assert.Equal(MoveJobStatus.Failure, refused.Status);
        Assert.Contains("Decision cards", refused.Message);
        Assert.Equal(MoveJobStatus.Failure,
            h.States.MoveJob(jobId!, TaskStates.Completed, _watchPath).Status);
    }

    [Fact]
    public void CreateDecisionCard_WithMalformedContent_IsRejected()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "bad-decision",
            Title = "Bad",
            WatchPath = _watchPath,
            Kind = TaskKinds.Decision,
            Decision = new DecisionContent { Question = "", Options = [] },
        });
        Assert.Null(jobId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void CreateDecisionCard_RejectsOptionCountOutsideTwoToFour(int count)
    {
        var h = Build();
        var content = SampleContent() with
        {
            Options = Enumerable.Range(0, count)
                .Select(i => new DecisionOption { Id = $"o{i}", Label = $"Option {i}" }).ToList(),
            RecommendedOptionId = null,
        };
        Assert.Null(h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "bad-option-count", Title = "Bad options", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = content,
        }));
    }

    [Fact]
    public void CreateDecisionCard_WithRunnerTargetOrUnknownKind_IsRejected()
    {
        var h = Build();
        Assert.Null(h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "runner-decision", Title = "Invalid lane", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(), TargetState = TaskStates.Ready,
        }));
        Assert.Null(h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "unknown-kind", Title = "Invalid kind", WatchPath = _watchPath,
            Kind = "invented",
        }));
    }

    [Fact]
    public async Task Decide_RecordsChoice_WritesRecord_MovesToCompleted_AndEmitsTimeline()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "decide-me",
            Title = "Stable release contract",
            WatchPath = _watchPath,
            Kind = TaskKinds.Decision,
            Decision = SampleContent(),
        })!;

        var outcome = await h.Decisions.DecideAsync(
            jobId, _watchPath, new DecideCardRequest { OptionId = "b", Rationale = "Team prefers a simpler tree." }, "alice");

        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        Assert.Equal(TaskStates.Completed, outcome.TargetState);

        var info = h.Scanner.FindJob(jobId, _watchPath)!;
        Assert.Equal(TaskStates.Completed, info.State);
        Assert.Equal(DecisionStatuses.Decided, info.Decision!.Status);
        Assert.Equal("b", info.Decision.ChosenOptionId);
        Assert.Equal("Team prefers a simpler tree.", info.Decision.Rationale);
        Assert.Equal("alice", info.Decision.DecidedBy);
        Assert.NotNull(info.Decision.DecidedAt);

        Assert.Equal($"operations/decisions/{info.Key}.md", info.Decision.RecordPath);
        var recordPath = Path.Combine(_watchPath, "docs", info.Decision.RecordPath!.Replace('/', Path.DirectorySeparatorChar));
        var pointer = File.ReadAllText(recordPath);
        var id = Assert.IsType<string>(info.Decision.DecisionId);
        Assert.Equal(id, Assert.Single(info.Decision.History).DecisionId);
        var record = Assert.Single(h.Records.List("card", info.Key!));
        Assert.Equal((id, "b", "Team prefers a simpler tree."), (record.Id, record.Choice, record.Reasons));
        Assert.Empty(record.Versions);
        Assert.Contains("No lock file", record.Options.Select(option => option.Label));
        Assert.Contains($"](/#/decisions/{id})", pointer);
        Assert.DoesNotContain(record.Reasons!, pointer);
        Assert.True(File.Exists(Path.Combine(_workspace, ".metadata", "decision-records.sqlite")));
        Assert.Empty(Directory.GetFiles(_watchPath, "decision-records.sqlite", SearchOption.AllDirectories));

        // decision_decided timeline event.
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(info.FolderPath);
        Assert.Contains(timeline, e => e.Kind == TimelineEventKinds.DecisionDecided);
        Assert.Contains(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision decided:"));
    }

    [Fact]
    public async Task Decide_When_card_link_write_fails_can_retry_without_creating_a_second_record()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var h = Build(writer);
        var id = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = SampleContent() with { DecisionId = "DEC-OTHER-1" },
        })!;
        var pending = h.Scanner.FindJob(id, _watchPath)!;
        Assert.Null(pending.Decision!.DecisionId);
        var request = new DecideCardRequest { OptionId = "a", Rationale = "Use reproducible releases." };
        writer.ShouldFail = (path, _) => path == Path.Combine(pending.FolderPath, "task.json");
        var first = await h.Decisions.DecideAsync(id, _watchPath, request, "alice");
        Assert.Equal(DecisionCardStatus.Conflict, first.Status);
        Assert.Empty(h.Records.List("card", pending.Key!));

        writer.ShouldFail = null;
        var retry = await h.Decisions.DecideAsync(id, _watchPath, request, "alice");
        Assert.Equal(DecisionCardStatus.Success, retry.Status);
        Assert.Equal(retry.Decision!.DecisionId, Assert.Single(h.Records.List("card", pending.Key!)).Id);
    }

    [Fact]
    public async Task Decide_UnknownOption_IsInvalidRequest_AndCardStaysOpen()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "reject-me", Title = "T", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;

        var outcome = await h.Decisions.DecideAsync(
            jobId, _watchPath, new DecideCardRequest { OptionId = "zzz", Rationale = "n/a" }, "alice");

        Assert.Equal(DecisionCardStatus.InvalidRequest, outcome.Status);
        var info = h.Scanner.FindJob(jobId, _watchPath)!;
        Assert.Equal(DecisionStatuses.Pending, info.Decision!.Status);
        Assert.Equal(TaskStates.Preparation, info.State);
    }

    [Fact]
    public async Task Decide_InOwnWords_StoresTheTextAsTheAnswer_AndChoosesNoOption()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "own-words", Title = "Stable release contract", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;
        var request = new DecideCardRequest { OwnAnswer = true, Rationale = " Ask the vendor first. " };

        var outcome = await h.Decisions.DecideAsync(jobId, _watchPath, request, "alice");

        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        var info = h.Scanner.FindJob(jobId, _watchPath)!;
        Assert.Equal(TaskStates.Completed, info.State);
        Assert.Equal((true, null, "Ask the vendor first."),
            (info.Decision!.OwnAnswer, info.Decision.ChosenOptionId, info.Decision.Rationale));
        var entry = Assert.Single(info.Decision.History);
        Assert.Equal((true, null, "Ask the vendor first."), (entry.OwnAnswer, entry.OptionId, entry.Rationale));
        // The decision ledger is where a team member reads the answer.
        var record = Assert.Single(h.Records.List("card", info.Key!));
        Assert.Equal((StudioDecisionStatuses.Decided, null, "Ask the vendor first."), (record.Status, record.Choice, record.Reasons));

        // Another text is refused, and a reopened card has no answer.
        Assert.Equal(DecisionCardStatus.Conflict, (await h.Decisions.DecideAsync(jobId, _watchPath,
            request with { Rationale = "Something else." }, "alice")).Status);
        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.ReopenAsync(jobId, _watchPath,
            new ReopenDecisionRequest { Note = "Changed" }, "alice")).Status);
        var reopened = h.Scanner.FindJob(jobId, _watchPath)!.Decision!;
        Assert.Equal((false, null), (reopened.OwnAnswer, reopened.Rationale));
    }

    [Theory]
    [InlineData("a", "Ask the vendor first.")]
    [InlineData(null, "  ")]
    [InlineData(null, null)]
    public async Task Decide_InOwnWords_NeedsATextAndNoOption(string? option, string? text)
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "own-invalid", Title = "T", WatchPath = _watchPath, Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;

        var outcome = await h.Decisions.DecideAsync(jobId, _watchPath,
            new DecideCardRequest { OwnAnswer = true, OptionId = option, Rationale = text }, "alice");

        Assert.Equal(DecisionCardStatus.InvalidRequest, outcome.Status);
        Assert.Equal(DecisionCardErrorCode.OwnAnswerShape, Assert.Single(outcome.Errors!).Code);
        Assert.Equal(DecisionStatuses.Pending, h.Scanner.FindJob(jobId, _watchPath)!.Decision!.Status);
    }

    [Fact]
    public async Task Decide_RefusesAnotherNamedClient()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "named-decider", Title = "Named decider", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent() with { Decider = "alice" },
        })!;
        var outcome = await h.Decisions.DecideAsync(jobId, _watchPath,
            new DecideCardRequest { OptionId = "a" }, "bob");
        Assert.Equal(DecisionCardStatus.Forbidden, outcome.Status);
        Assert.Equal(DecisionStatuses.Pending, h.Scanner.FindJob(jobId, _watchPath)!.Decision!.Status);
    }

    [Fact]
    public async Task Decide_Twice_IsConflict()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "once", Title = "T", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;

        await h.Decisions.DecideAsync(jobId, _watchPath, new DecideCardRequest { OptionId = "a", Rationale = "r" }, "alice");
        var second = await h.Decisions.DecideAsync(jobId, _watchPath, new DecideCardRequest { OptionId = "b", Rationale = "r" }, "bob");
        Assert.Equal(DecisionCardStatus.Conflict, second.Status);
    }

    [Fact]
    public async Task PendingDecision_BlocksRunnerLane_AndReopenReblocks()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "gate", Title = "Gate decision", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;
        var decisionKey = h.Scanner.FindJob(decisionId, _watchPath)!.Key!;
        var implId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "impl", Title = "Implement the contract", WatchPath = _watchPath,
            TargetState = TaskStates.Preparation,
        })!;
        h.Mutations.SetTaskReferences(implId,
            new TaskReferences { DependsOn = [new TaskDependencyReference(decisionKey)] }, _watchPath);
        var pending = h.Scanner.FindJob(implId, _watchPath)!;
        var waits = h.Scanner.GetReferenceIndex().EvaluateWaitsOn(pending);
        Assert.True(waits.Blocked);
        Assert.True(Assert.Single(waits.Items).PendingDecision);
        var refused = h.States.MoveJob(implId, TaskStates.Ready, _watchPath);
        Assert.Equal(MoveJobStatus.Failure, refused.Status);
        Assert.Contains(decisionKey, refused.Message);

        var decided = await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "a", Rationale = "Reproducibility" }, "alice");
        Assert.Equal(DecisionCardStatus.Success, decided.Status);
        Assert.Equal(TaskStates.Preparation, h.Scanner.FindJob(implId, _watchPath)!.State);
        Assert.Equal(MoveJobStatus.Success, h.States.MoveJob(implId, TaskStates.Ready, _watchPath).Status);
        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.ReopenAsync(decisionId,
            _watchPath, new ReopenDecisionRequest { Note = "Revisit" }, "bob")).Status);
        Assert.True(h.Scanner.GetReferenceIndex().EvaluateWaitsOn(h.Scanner.FindJob(implId, _watchPath)!).Blocked);
        Assert.Equal(MoveJobStatus.Failure, h.States.MoveJob(implId, TaskStates.Progress, _watchPath).Status);
    }

    [Fact]
    public async Task Reopen_ClearsChoice_ReturnsToPreparation_AndEmitsTimeline()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "reopen", Title = "T", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;
        await h.Decisions.DecideAsync(jobId, _watchPath, new DecideCardRequest { OptionId = "a", Rationale = "r" }, "alice");

        var outcome = await h.Decisions.ReopenAsync(jobId, _watchPath, new ReopenDecisionRequest { Note = "Costs changed" }, "bob");

        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        var info = h.Scanner.FindJob(jobId, _watchPath)!;
        Assert.Equal(TaskStates.Preparation, info.State);
        Assert.Equal(DecisionStatuses.Pending, info.Decision!.Status);
        Assert.Null(info.Decision.ChosenOptionId);
        Assert.Equal("Costs changed", info.Decision.ReopenNote);
        Assert.Equal(2, info.Decision.History.Count);
        var record = Assert.Single(h.Records.List("card", info.Key!));
        Assert.Equal(info.Decision.DecisionId, record.Id);
        Assert.Equal("open", record.Status);
        Assert.Collection(record.Timeline, step => Assert.Equal("a", step.Choice),
            step => Assert.Equal("Costs changed", step.Reasons));
        var reminder = DecisionRecordService.Render(new DecisionRecord(info.Key!, info.Title, info.Decision)
        {
            Reminder = new(info.Decision.History[0].At, info.Decision.History[^1].At, [], "orchestrator"),
        });
        Assert.Contains("lifecycleState: review-requested", reminder);
        Assert.Contains($"](/#/decisions/{record.Id})", reminder);
        Assert.DoesNotContain("Costs changed", reminder);

        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(info.FolderPath);
        Assert.Contains(timeline, e => e.Kind == TimelineEventKinds.DecisionReopened);
        Assert.Contains(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision reopened:"));
    }

    [Theory]
    [InlineData(TaskStates.Completed, false)]
    [InlineData(TaskStates.Completed, true)]
    [InlineData(TaskStates.Archive, false)]
    [InlineData(TaskStates.Archive, true)]
    public async Task GenericMove_CannotReopenDecidedCard_OrSkipItsAuditTrail(
        string sourceState, bool operatorOverride)
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "audited-reopen", Title = "Audited reopen", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;
        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.DecideAsync(jobId, _watchPath,
            new DecideCardRequest { OptionId = "a", Rationale = "Initial choice" }, "alice")).Status);
        Assert.Equal(MoveJobStatus.Success, h.States.MoveJob(jobId, sourceState, _watchPath).Status);
        var decided = h.Scanner.FindJob(jobId, _watchPath)!;
        var dependantId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "waiting-work", Title = "Waiting work", WatchPath = _watchPath,
            TargetState = TaskStates.Preparation,
        })!;
        h.Mutations.SetTaskReferences(dependantId,
            new TaskReferences { DependsOn = [new TaskDependencyReference(decided.Key!)] }, _watchPath);
        var dependant = h.Scanner.FindJob(dependantId, _watchPath)!;
        Assert.False(h.Scanner.GetReferenceIndex().EvaluateWaitsOn(dependant).Blocked);
        var recordPath = Path.Combine(_watchPath, "docs", decided.Decision!.RecordPath!.Replace('/', Path.DirectorySeparatorChar));
        var recordBefore = File.ReadAllText(recordPath);
        var timelineLog = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var timelineCount = timelineLog.ReadAll(decided.FolderPath).Count;
        var activityCount = h.ActivityFeed.Read(_watchPath).Count;

        var direct = h.States.MoveJob(jobId, TaskStates.Preparation, _watchPath);
        var generic = await h.Transitions.MoveAsync(jobId, TaskStates.Preparation, _watchPath,
            cause: TimelineActors.Human("alice"), operatorOverride: operatorOverride);

        Assert.Equal(MoveJobStatus.Failure, direct.Status);
        Assert.Equal(MoveJobStatus.Failure, generic.Status);
        Assert.Contains("decision reopen", generic.Message);
        Assert.Equal(sourceState, h.Scanner.FindJob(jobId, _watchPath)!.State);
        Assert.Equal(DecisionStatuses.Decided, h.Scanner.FindJob(jobId, _watchPath)!.Decision!.Status);
        Assert.Single(h.Scanner.FindJob(jobId, _watchPath)!.Decision!.History);
        Assert.False(h.Scanner.GetReferenceIndex().EvaluateWaitsOn(dependant).Blocked);
        Assert.Equal(recordBefore, File.ReadAllText(recordPath));
        Assert.Equal(timelineCount, timelineLog.ReadAll(decided.FolderPath).Count);
        Assert.Equal(activityCount, h.ActivityFeed.Read(_watchPath).Count);

        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.ReopenAsync(jobId, _watchPath,
            new ReopenDecisionRequest { Note = "New evidence" }, "alice")).Status);
        Assert.Equal(TaskStates.Preparation, h.Scanner.FindJob(jobId, _watchPath)!.State);
        Assert.Equal(DecisionStatuses.Pending, h.Scanner.FindJob(jobId, _watchPath)!.Decision!.Status);
        Assert.Equal([decided.Key!],
            DecisionBlockProjection.BlockedBy(h.Scanner.GetReferenceIndex().EvaluateWaitsOn(dependant)));
        Assert.Equal(MoveJobStatus.Failure,
            h.States.MoveJob(dependantId, TaskStates.Ready, _watchPath).Status);
        Assert.Equal(2, h.Scanner.FindJob(jobId, _watchPath)!.Decision!.History.Count);
        Assert.Equal(recordBefore, File.ReadAllText(recordPath));
        var record = h.Records.Read(decided.Decision.DecisionId!)!;
        Assert.Equal(["Initial choice", "New evidence"], record.Timeline.Select(step => step.Reasons));
        Assert.Contains(timelineLog.ReadAll(decided.FolderPath), e => e.Kind == TimelineEventKinds.DecisionReopened);
        Assert.Contains(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision reopened:"));
    }

    [Fact]
    public async Task Reopen_OnOpenCard_IsConflict()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "still-open", Title = "T", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;
        var outcome = await h.Decisions.ReopenAsync(jobId, _watchPath, null, "bob");
        Assert.Equal(DecisionCardStatus.Conflict, outcome.Status);
    }

    [Fact]
    public async Task Reopen_WithoutNote_IsInvalidRequest()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "note-required", Title = "Note required", WatchPath = _watchPath,
            Kind = TaskKinds.Decision, Decision = SampleContent(),
        })!;
        await h.Decisions.DecideAsync(jobId, _watchPath,
            new DecideCardRequest { OptionId = "a" }, "alice");
        var outcome = await h.Decisions.ReopenAsync(jobId, _watchPath,
            new ReopenDecisionRequest(), "alice");
        Assert.Equal(DecisionCardStatus.InvalidRequest, outcome.Status);
    }

    [Fact]
    public async Task Decide_OnNonDecisionCard_IsRejected()
    {
        var h = Build();
        var jobId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "plain", Title = "Plain task", WatchPath = _watchPath,
        })!;
        var outcome = await h.Decisions.DecideAsync(jobId, _watchPath, new DecideCardRequest { OptionId = "a", Rationale = "r" }, "alice");
        Assert.Equal(DecisionCardStatus.NotDecision, outcome.Status);
    }

    // ---- harness ----

    private sealed record Harness(
        TaskScannerService Scanner,
        TaskMutationService Mutations,
        DecisionCardService Decisions,
        TaskStateMachine States,
        TaskTransitionService Transitions,
        OrchestratorLog ActivityFeed, StudioDecisionStore Records);

    private Harness Build(IAtomicJsonFileWriter? fileWriter = null)
    {
        var config = BuildConfig();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        states.EnsureStateFoldersAndMigrate();
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var activityFeed = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance,
            timeline, fileWriter: fileWriter, activityFeed: activityFeed);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var transitions = new TaskTransitionService(
            scanner,
            states,
            mutations,
            new GitService(NullLogger<GitService>.Instance, scanner, config, prompts),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            NullLogger<TaskTransitionService>.Instance);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var docs = new ProjectDocsService(scanner, registry, NullLogger<ProjectDocsService>.Instance);
        var records = new DecisionRecordService(docs);
        var studioDecisions = new StudioDecisionStore(config, registry);
        var decisions = new DecisionCardService(
            scanner, mutations, transitions, timeline, NullLogger<DecisionCardService>.Instance, records, activityFeed, studioDecisions);
        return new Harness(scanner, mutations, decisions, states, transitions, activityFeed, studioDecisions);
    }

    private IConfiguration BuildConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            })
            .Build();
}
