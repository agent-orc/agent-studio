using AgentStudio.DecisionRecords;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.Infrastructure.Persistence;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Dossier decision-cards, apply step and creation paths: the two apply
/// outcomes (linked implementation card, cards from the chosen option), the
/// decision cards raised by a blocked card and by Dossier promotion, and the
/// overdue reminder. Runner and failure-intervention wiring are covered in
/// <see cref="ReviewDecisionOrchestratorTests"/> and <see cref="FailureInterventionTests"/>.
/// </summary>
public sealed class DecisionCardApplyTests : IDisposable
{
    private const string Project = "demo";
    private readonly string _workspace;
    private readonly string _watchPath;

    public DecisionCardApplyTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "decision-apply-tests-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    private static DecisionContent LockFileDecision(params string[] appliesTo) => new()
    {
        Question = "Ship the Stable release with a lock file?",
        Options =
        [
            new DecisionOption { Id = "a", Label = "Lock file", Consequences = "Reproducible installs" },
            new DecisionOption
            {
                Id = "b", Label = "No lock file", Consequences = "Identity without a lock file",
                Requirements =
                [
                    new ConceptImplementationTask
                    {
                        Title = "Release identity without lock file",
                        Summary = "People summary: the release name comes from the manifest.",
                        PromptMarkdown = "Derive the release identity from the manifest instead of the lock file.",
                    },
                    new ConceptImplementationTask
                    {
                        Title = "Drop the lock file from the release gate",
                        PromptMarkdown = "Remove the lock file check from the Stable release preflight.",
                    },
                ],
            },
        ],
        RecommendedOptionId = "a",
        RecommendationReason = "Reproducibility outweighs churn.",
        AppliesTo = [.. appliesTo],
    };

    // ---- pure apply policy ----

    [Theory]
    [InlineData(TaskStates.Backlog, DecisionLinkedCardAction.AppendAndMove)]
    [InlineData(TaskStates.Preparation, DecisionLinkedCardAction.AppendAndMove)]
    [InlineData(TaskStates.OrchestratorPrep, DecisionLinkedCardAction.AppendAndMove)]
    [InlineData(TaskStates.Escalated, DecisionLinkedCardAction.AppendAndMove)]
    [InlineData(TaskStates.Ready, DecisionLinkedCardAction.AppendOnly)]
    [InlineData(TaskStates.Progress, DecisionLinkedCardAction.Skip)]
    [InlineData(TaskStates.AutoReview, DecisionLinkedCardAction.Skip)]
    [InlineData(TaskStates.Completed, DecisionLinkedCardAction.Skip)]
    [InlineData(null, DecisionLinkedCardAction.Missing)]
    public void ApplyPolicy_LinkedCard_ActionFollowsItsLane(string? state, DecisionLinkedCardAction expected)
    {
        var decided = LockFileDecision("AGT-9") with { Status = DecisionStatuses.Decided, ChosenOptionId = "b" };

        var plan = DecisionApplyPolicy.Plan(decided, [new DecisionLinkedCardFact("AGT-9", state)]);

        Assert.Equal(DecisionApplyOutcomes.LinkedCards, plan.Outcome);
        Assert.Equal(expected, Assert.Single(plan.LinkedCards).Action);
        Assert.Empty(plan.Requirements);
    }

    [Theory]
    [InlineData("b", DecisionApplyOutcomes.CreatedCards, 2)]
    [InlineData("a", DecisionApplyOutcomes.Nothing, 0)]
    public void ApplyPolicy_NoLinkedCard_CreatesFromChosenRequirements(string chosen, string outcome, int count)
    {
        var decided = LockFileDecision() with { Status = DecisionStatuses.Decided, ChosenOptionId = chosen };

        var plan = DecisionApplyPolicy.Plan(decided, []);

        Assert.Equal(outcome, plan.Outcome);
        Assert.Equal(count, plan.Requirements.Count);
    }

    [Fact]
    public void PromptBlock_CarriesQuestionChoiceRationaleAndRecord_AndAppendsOnce()
    {
        var at = new DateTime(2026, 9, 29, 10, 0, 0, DateTimeKind.Utc);
        var decided = LockFileDecision() with
        {
            Status = DecisionStatuses.Decided, ChosenOptionId = "b", Rationale = "Fewer moving parts.",
            DecidedBy = "alice", DecidedAt = at, RecordPath = "operations/decisions/AGT-1.md",
            History = [new DecisionHistoryEntry(DecisionStatuses.Decided, "b", "Fewer moving parts.", "alice", at, null)],
        };

        var block = DecisionPromptBlock.Render("AGT-1", "Stable release contract", decided);
        var marker = DecisionPromptBlock.Marker("AGT-1", decided);
        var once = DecisionPromptBlock.Append("# Work\n\nDo it.\n", block, marker, "AGT-1");
        var twice = DecisionPromptBlock.Append(once, block, marker, "AGT-1");

        Assert.Contains("- Question: Ship the Stable release with a lock file?", block);
        Assert.Contains("- Chosen option: b · No lock file", block);
        Assert.Contains("- Rationale: Fewer moving parts.", block);
        Assert.Contains("project wiki `operations/decisions/AGT-1.md`", block);
        Assert.StartsWith("# Work", once);
        Assert.Equal(once, twice);
        Assert.Equal(1, CountOf(twice, marker));
    }

    [Fact]
    public void PromptBlock_RechoiceAtSameInstant_ReplacesPreviousChoice()
    {
        var at = new DateTime(2026, 10, 3, 1, 0, 0, DateTimeKind.Utc);
        var firstEntry = new DecisionHistoryEntry(DecisionStatuses.Decided, "a", "Use the lock file.", "alice", at, null);
        var first = LockFileDecision() with
        {
            Status = DecisionStatuses.Decided, ChosenOptionId = "a", Rationale = firstEntry.Rationale,
            DecidedAt = at, History = [firstEntry],
        };
        var second = first with
        {
            ChosenOptionId = "b", Rationale = "Use the manifest.",
            History = [firstEntry,
                new DecisionHistoryEntry(DecisionStatuses.Reopened, null, null, "alice", at, "Revisit"),
                new DecisionHistoryEntry(DecisionStatuses.Decided, "b", "Use the manifest.", "alice", at, null)],
        };
        var firstMarker = DecisionPromptBlock.Marker("AGT-1", first);
        var secondMarker = DecisionPromptBlock.Marker("AGT-1", second);
        Assert.NotEqual(firstMarker, secondMarker);

        var original = DecisionPromptBlock.Append("# Work\n\nDo it.\n",
            DecisionPromptBlock.Render("AGT-1", "Release contract", first), firstMarker, "AGT-1");
        var updated = DecisionPromptBlock.Append(original,
            DecisionPromptBlock.Render("AGT-1", "Release contract", second), secondMarker, "AGT-1");

        Assert.StartsWith("# Work\n\nDo it.", updated);
        Assert.DoesNotContain(firstMarker, updated);
        Assert.DoesNotContain("- Chosen option: a · Lock file", updated);
        Assert.Contains("- Chosen option: b · No lock file", updated);
        Assert.Contains("- Rationale: Use the manifest.", updated);
        Assert.Equal(1, CountOf(updated, "## Decision AGT-1:"));
        Assert.Equal(updated, DecisionPromptBlock.Append(updated,
            DecisionPromptBlock.Render("AGT-1", "Release contract", second), secondMarker, "AGT-1"));

        var legacy = original.Replace(firstMarker,
            "<!-- agent-studio:decision-apply AGT-1 2026-10-03T01:00:00Z -->");
        var upgraded = DecisionPromptBlock.Append(legacy,
            DecisionPromptBlock.Render("AGT-1", "Release contract", second), secondMarker, "AGT-1");
        Assert.DoesNotContain("- Chosen option: a · Lock file", upgraded);
        Assert.Equal(1, CountOf(upgraded, "## Decision AGT-1:"));
    }

    // ---- apply on decide: linked implementation card ----

    [Fact]
    public async Task Decide_WithLinkedCard_AppendsDecisionBlock_MovesItToReady_AndRecordLinksIt()
    {
        var h = Build();
        var implId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release gate", WatchPath = _watchPath, TargetState = TaskStates.Preparation,
            PromptMarkdown = "# Stable release gate\n\nImplement the release contract.\n",
        })!;
        var impl = h.Scanner.FindJob(implId, _watchPath)!;
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(impl.Key!),
            Dossier = new TaskDossier { Path = "docs/operations/release/index.html", ImplementationIndex = 0 },
        })!;
        var decisionKey = h.Scanner.FindJob(decisionId, _watchPath)!.Key!;
        h.Mutations.SetTaskReferences(implId,
            new TaskReferences { DependsOn = [new TaskDependencyReference(decisionKey)] }, _watchPath);
        Assert.Equal(MoveJobStatus.Failure, h.States.MoveJob(implId, TaskStates.Ready, _watchPath).Status);

        var outcome = await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "b", Rationale = "Fewer moving parts." }, "alice");

        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        var moved = h.Scanner.FindJob(implId, _watchPath)!;
        Assert.Equal(TaskStates.Ready, moved.State);
        Assert.Equal("docs/operations/release/index.html", moved.Dossier?.Path);
        Assert.Equal(decisionKey, moved.Dossier?.Decision);
        Assert.Equal(0, moved.Dossier?.ImplementationIndex);
        var prompt = File.ReadAllText(Path.Combine(moved.FolderPath, "prompt.md"));
        Assert.StartsWith("# Stable release gate", prompt);
        Assert.Contains($"## Decision {decisionKey}: Stable release contract", prompt);
        Assert.Contains("- Question: Ship the Stable release with a lock file?", prompt);
        Assert.Contains("- Chosen option: b · No lock file", prompt);
        Assert.Contains("- Rationale: Fewer moving parts.", prompt);
        Assert.Contains($"operations/decisions/{decisionKey}.md", prompt);

        var decision = h.Scanner.FindJob(decisionId, _watchPath)!.Decision!;
        var entry = decision.History[^1];
        Assert.Equal(DecisionApplyOutcomes.LinkedCards, entry.ApplyOutcome);
        Assert.Equal([impl.Key!], entry.AppliedTaskKeys);
        var record = ReadRecord(decisionKey);
        Assert.Contains($"](/#/decisions/{decision.DecisionId})", record);
        Assert.Contains(h.ActivityFeed.Read(_watchPath),
            e => e.Summary == $"Decision applied: {decisionKey} updated {impl.Key}");
        Assert.Contains(new TimelineLog(NullLogger<TimelineLog>.Instance)
            .ReadAll(h.Scanner.FindJob(decisionId, _watchPath)!.FolderPath),
            e => e.Kind == TimelineEventKinds.DecisionApplied);
    }

    [Fact]
    public async Task Reopen_ThenChooseAgain_UpdatesLinkedCardPromptToCurrentChoice()
    {
        var h = Build();
        var implId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release gate", WatchPath = _watchPath, TargetState = TaskStates.Preparation,
            PromptMarkdown = "# Stable release gate\n\nImplement the release contract.\n",
        })!;
        var impl = h.Scanner.FindJob(implId, _watchPath)!;
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(impl.Key!),
        })!;

        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "a", Rationale = "Keep installs reproducible." }, "alice")).Status);
        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.ReopenAsync(decisionId, _watchPath,
            new ReopenDecisionRequest { Note = "The release contract changed." }, "alice")).Status);
        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "b", Rationale = "Use the manifest instead." }, "alice")).Status);

        var prompt = File.ReadAllText(Path.Combine(impl.FolderPath, "prompt.md"));
        Assert.DoesNotContain("- Chosen option: a · Lock file", prompt);
        Assert.Contains("- Chosen option: b · No lock file", prompt);
        Assert.Contains("- Rationale: Use the manifest instead.", prompt);
        Assert.Equal(1, CountOf(prompt, $"## Decision {h.Scanner.FindJob(decisionId, _watchPath)!.Key}:"));
        Assert.Equal(TaskStates.Ready, h.Scanner.FindJob(implId, _watchPath)!.State);
    }

    [Fact]
    public async Task An_own_answer_reaches_the_linked_card_and_a_later_choice_replaces_it()
    {
        var h = Build();
        var implId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release gate", WatchPath = _watchPath, TargetState = TaskStates.Preparation,
            PromptMarkdown = "# Stable release gate\n\nImplement the release contract.\n",
        })!;
        var impl = h.Scanner.FindJob(implId, _watchPath)!;
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(impl.Key!),
        })!;

        var own = await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OwnAnswer = true, Rationale = "Ship both.\nDrop one in January." }, "alice");

        Assert.Equal(DecisionApplyOutcomes.LinkedCards, own.Decision!.History[^1].ApplyOutcome);
        Assert.Equal(TaskStates.Ready, h.Scanner.FindJob(implId, _watchPath)!.State);
        var prompt = File.ReadAllText(Path.Combine(h.Scanner.FindJob(implId, _watchPath)!.FolderPath, "prompt.md"));
        Assert.Contains("- Answer in the decider's own words:\n\n  > Ship both.\n  > Drop one in January.\n", prompt);
        Assert.Contains("Plan the work from this answer; no listed option was chosen.", prompt);
        Assert.DoesNotContain("Chosen option", prompt);

        await h.Decisions.ReopenAsync(decisionId, _watchPath, new ReopenDecisionRequest { Note = "Changed" }, "alice");
        await h.Decisions.DecideAsync(decisionId, _watchPath, new DecideCardRequest { OptionId = "a" }, "alice");

        prompt = File.ReadAllText(Path.Combine(h.Scanner.FindJob(implId, _watchPath)!.FolderPath, "prompt.md"));
        Assert.Contains("- Chosen option: a · Lock file", prompt);
        Assert.DoesNotContain("Ship both.", prompt);
    }

    [Fact]
    public async Task Decide_WithLinkedCardAlreadyRunning_LeavesItUntouched_AndSaysSo()
    {
        var h = Build();
        var implId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Already running", WatchPath = _watchPath, TargetState = TaskStates.Progress,
            PromptMarkdown = "Original prompt.\n",
        })!;
        var impl = h.Scanner.FindJob(implId, _watchPath)!;
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Late decision", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(impl.Key!),
        })!;

        await h.Decisions.DecideAsync(decisionId, _watchPath, new DecideCardRequest { OptionId = "a" }, "alice");

        var after = h.Scanner.FindJob(implId, _watchPath)!;
        Assert.Equal(TaskStates.Progress, after.State);
        Assert.Equal("Original prompt.\n", File.ReadAllText(Path.Combine(after.FolderPath, "prompt.md")));
        Assert.Equal(DecisionApplyOutcomes.Failed,
            h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.History[^1].ApplyOutcome);
        Assert.Contains(h.ActivityFeed.Read(_watchPath), e =>
            e.Kind == OrchestratorLogKinds.Alert && e.Reasoning!.Contains("already in 3-progress"));
    }

    // ---- apply on decide: cards from the chosen option ----

    [Fact]
    public async Task MigratedAgt2792_OptionA_CreatesReadyImplementationWithDecisionReference()
    {
        var h = Build();
        var id = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Id = "agt-2792-prose", Title = "Stable release contract", WatchPath = _watchPath,
            TargetState = TaskStates.Preparation,
            PromptMarkdown = "## Decision needed (operator)\nOption A, lock file. Option B, no lock file.",
        })!;
        var old = h.Scanner.FindJob(id, _watchPath)!;
        var content = LockFileDecision() with
        {
            Options =
            [
                new DecisionOption
                {
                    Id = "a", Label = "Lock file",
                    Consequences = "Locked restore, committed lock, and dependency-update cost",
                    Requirements = [new ConceptImplementationTask
                    {
                        Title = "Implement Stable release lock identity",
                        PromptMarkdown = "Commit backend/packages.lock.json, restore with --locked-mode, and prove the first tagged release.",
                    }],
                },
                new DecisionOption { Id = "b", Label = "No lock file",
                    Consequences = "Derive identity from package metadata and update validation." },
            ],
        };
        Assert.True(h.Mutations.ConvertJobToDecision(id, content, _watchPath));

        var decided = await h.Decisions.DecideAsync(id, _watchPath,
            new DecideCardRequest { OptionId = "a", Rationale = "The locked restore probe passed." }, "operator");

        Assert.Equal(DecisionCardStatus.Success, decided.Status);
        var record = h.Scanner.FindJob(id, _watchPath)!;
        Assert.Equal(old.Key, record.Key);
        Assert.Equal(DecisionStatuses.Decided, record.Decision!.Status);
        Assert.Equal("a", record.Decision.ChosenOptionId);
        Assert.Equal("The locked restore probe passed.", record.Decision.Rationale);
        var implementation = h.Scanner.FindJob(Assert.Single(record.Decision.History[^1].AppliedTaskKeys), _watchPath)!;
        Assert.Equal(TaskStates.Ready, implementation.State);
        Assert.Contains(record.Key!, implementation.References.RelatedTo);
        var prompt = File.ReadAllText(Path.Combine(implementation.FolderPath, "prompt.md"));
        Assert.Contains($"## Decision {record.Key}", prompt);
        Assert.Contains("backend/packages.lock.json", prompt);
    }

    [Fact]
    public async Task Decide_WithoutLinkedCard_CreatesReadyCardsFromChosenOption_ThroughPromotionLedger()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
            Dossier = new TaskDossier { Path = "docs/operations/release/index.html", ImplementationIndex = 0 },
        })!;
        var decisionCard = h.Scanner.FindJob(decisionId, _watchPath)!;

        var outcome = await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "b", Rationale = "Fewer moving parts." }, "alice");

        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        var entry = h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.History[^1];
        Assert.Equal(DecisionApplyOutcomes.CreatedCards, entry.ApplyOutcome);
        Assert.Equal(2, entry.AppliedTaskKeys.Count);
        var created = entry.AppliedTaskKeys.Select(key => h.Scanner.FindJob(key, _watchPath)!).ToList();
        Assert.Equal(["Release identity without lock file", "Drop the lock file from the release gate"],
            created.Select(card => card.Title));
        Assert.All(created, card =>
        {
            Assert.Equal(TaskStates.Ready, card.State);
            Assert.Equal(TaskKinds.Task, card.Kind);
            Assert.Equal(TaskAcceptanceDeliveryModes.BoundedSlice, card.AcceptanceScope!.DeliveryMode);
            Assert.Contains(decisionCard.Key!, card.References.RelatedTo);
            Assert.Equal("docs/operations/release/index.html", card.Dossier?.Path);
            Assert.Equal(decisionCard.Key, card.Dossier?.Decision);
            Assert.Equal(0, card.Dossier?.ImplementationIndex);
            var prompt = File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md"));
            Assert.Contains($"## Decision {decisionCard.Key}", prompt);
            Assert.Contains("- Chosen option: b · No lock file", prompt);
        });
        Assert.Contains("Derive the release identity",
            File.ReadAllText(Path.Combine(created[0].FolderPath, "prompt.md")));
        Assert.Equal("People summary: the release name comes from the manifest.", created[0].Summary);
        Assert.Null(created[1].Summary);
        var ledger = AgentStudio.Pipeline.SpawnedTaskLedger.Read(
            h.Scanner.FindJob(decisionId, _watchPath)!.FolderPath);
        Assert.Equal(2, ledger.Count);
        Assert.All(ledger, row => Assert.StartsWith($"decision-apply:{decisionCard.Key}:", row.Reason));
        var record = ReadRecord(decisionCard.Key!);
        Assert.Contains($"](/#/decisions/{entry.DecisionId})", record);
    }

    [Fact]
    public async Task Decide_WhenApplyOutcomeWriteFails_ReportsConflict_ThenRetriesWithoutDuplicateCards()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var h = Build(writer);
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var decisionCard = h.Scanner.FindJob(decisionId, _watchPath)!;
        var decisionKey = decisionCard.Key!;
        var decisionFolder = Path.GetFileName(decisionCard.FolderPath);
        var writes = 0;
        // The decision's own task.json: the recorded choice, then the apply outcome.
        // The folder name survives the lane move to the completed lane.
        writer.ShouldFail = (path, _) =>
        {
            if (!path.EndsWith("task.json", StringComparison.Ordinal)
                || Path.GetFileName(Path.GetDirectoryName(path)) != decisionFolder) return false;
            return ++writes == 2;
        };

        var first = await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "b", Rationale = "Use the manifest." }, "alice");

        Assert.Equal(DecisionCardStatus.Conflict, first.Status);
        Assert.Equal(2, writes);
        var incomplete = h.Scanner.FindJob(decisionId, _watchPath)!;
        Assert.Equal(TaskStates.Completed, incomplete.State);
        Assert.Null(incomplete.Decision!.History[^1].ApplyOutcome);
        Assert.Equal(2, AgentStudio.Pipeline.SpawnedTaskLedger.Read(incomplete.FolderPath).Count);
        var pointer = ReadRecord(decisionKey);
        Assert.Contains($"](/#/decisions/{incomplete.Decision.DecisionId})", pointer);

        var retry = await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "b", Rationale = "Use the manifest." }, "alice");

        Assert.Equal(DecisionCardStatus.Success, retry.Status);
        var completed = h.Scanner.FindJob(decisionId, _watchPath)!.Decision!;
        Assert.Single(completed.History);
        Assert.Equal(DecisionApplyOutcomes.CreatedCards, completed.History[^1].ApplyOutcome);
        Assert.Equal(2, completed.History[^1].AppliedTaskKeys.Count);
        Assert.Equal(2, AgentStudio.Pipeline.SpawnedTaskLedger.Read(incomplete.FolderPath).Count);
        Assert.Equal(3, h.Scanner.ScanAllJobs().Count);
        Assert.Equal(incomplete.Decision.DecisionId, completed.DecisionId);
        Assert.Equal(pointer, ReadRecord(decisionKey));
    }

    [Fact]
    public void ApplyPolicy_NoResolvableLink_FallsBackToRequirements()
    {
        // The service passes the linked cards without the decision's own key.
        var decided = LockFileDecision("AGT-1") with { Status = DecisionStatuses.Decided, ChosenOptionId = "b" };

        var plan = DecisionApplyPolicy.Plan(decided, []);

        Assert.Equal(DecisionApplyOutcomes.CreatedCards, plan.Outcome);
        Assert.Equal(2, plan.Requirements.Count);
    }

    [Fact]
    public async Task Decide_AppliesToNamingOnlyTheDecisionItself_CreatesCardsFromTheChosenOption()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var decisionCard = h.Scanner.FindJob(decisionId, _watchPath)!;
        Assert.True(h.Mutations.SetDecisionContent(decisionId,
            decisionCard.Decision! with { AppliesTo = [decisionCard.Key!, " "] }, _watchPath));

        await h.Decisions.DecideAsync(decisionId, _watchPath, new DecideCardRequest { OptionId = "b" }, "alice");

        var entry = h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.History[^1];
        Assert.Equal(DecisionApplyOutcomes.CreatedCards, entry.ApplyOutcome);
        Assert.Equal(2, entry.AppliedTaskKeys.Count);
    }

    [Fact]
    public async Task Decide_OptionWithoutRequirements_RecordsNothingToApply()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var before = h.Scanner.ScanAllJobs().Count;

        await h.Decisions.DecideAsync(decisionId, _watchPath, new DecideCardRequest { OptionId = "a" }, "alice");

        Assert.Equal(before, h.Scanner.ScanAllJobs().Count);
        Assert.Equal(DecisionApplyOutcomes.Nothing,
            h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.History[^1].ApplyOutcome);
    }

    [Fact]
    public void CreateDecision_RejectsRequirementWithoutPrompt()
    {
        var content = LockFileDecision() with
        {
            Options =
            [
                new DecisionOption { Id = "a", Label = "A" },
                new DecisionOption { Id = "b", Label = "B", Requirements = [new ConceptImplementationTask { Title = "No prompt" }] },
            ],
            RecommendedOptionId = null, RecommendationReason = null,
        };
        Assert.Contains(DecisionCardPolicy.ValidateContent(content),
            error => error.Code == DecisionCardErrorCode.RequirementShape);
    }

    // ---- creation path shared by the runner and failure intervention ----

    [Fact]
    public async Task Request_ForBlockedCard_LinksDependant_BlocksClaim_AndDecideReturnsItToReady()
    {
        var h = Build();
        var originId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Blocked release card", WatchPath = _watchPath, TargetState = TaskStates.Escalated,
            PromptMarkdown = "Ship the release.\n",
        })!;
        var origin = h.Scanner.FindJob(originId, _watchPath)!;

        var first = h.Requests.Request(new DecisionCardRequest
        {
            Title = "Decision: Blocked release card", WatchPath = _watchPath,
            Content = LockFileDecision(), BlockedCard = origin,
        })!;
        var again = h.Requests.Request(new DecisionCardRequest
        {
            Title = "Decision: Blocked release card", WatchPath = _watchPath,
            Content = LockFileDecision(), BlockedCard = origin,
        })!;

        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Equal(first.Key, again.Key);
        var decision = h.Scanner.FindJob(first.JobId, _watchPath)!;
        Assert.Equal(TaskKinds.Decision, decision.Kind);
        Assert.Equal(TaskStates.Preparation, decision.State);
        Assert.Equal(TimelineActors.Orchestrator, decision.CreationSource);
        Assert.Equal([origin.Key!], decision.Decision!.Dependants);
        Assert.Equal([origin.Key!], decision.Decision.AppliesTo);
        var waiting = h.Scanner.FindJob(originId, _watchPath)!;
        Assert.Contains(waiting.References.DependsOn, edge => edge.Key == first.Key);
        var refused = h.States.MoveJob(originId, TaskStates.Ready, _watchPath);
        Assert.Equal(MoveJobStatus.Failure, refused.Status);
        Assert.Contains($"blocked by pending decision {first.Key}", refused.Message);

        await h.Decisions.DecideAsync(first.JobId, _watchPath, new DecideCardRequest { OptionId = "a" }, "operator");

        var resumed = h.Scanner.FindJob(originId, _watchPath)!;
        Assert.Equal(TaskStates.Ready, resumed.State);
        Assert.Contains("- Chosen option: a · Lock file", File.ReadAllText(Path.Combine(resumed.FolderPath, "prompt.md")));
    }

    [Fact]
    public void Request_WhenDependencyWriteFails_ReportsNoCard_ThenRetryReusesItAndWritesTheEdge()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var h = Build(writer);
        var originId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Blocked release card", WatchPath = _watchPath, TargetState = TaskStates.Escalated,
        })!;
        var origin = h.Scanner.FindJob(originId, _watchPath)!;
        var originJson = Path.Combine(origin.FolderPath, "task.json");
        writer.ShouldFail = (path, _) => string.Equals(path, originJson, StringComparison.OrdinalIgnoreCase);
        var request = new DecisionCardRequest
        {
            Title = "Decision: Blocked release card", WatchPath = _watchPath,
            Content = LockFileDecision(), BlockedCard = origin,
        };

        Assert.Null(h.Requests.Request(request));

        // The decision exists and names the card, but the card is not held yet.
        var orphan = Assert.Single(h.Scanner.ScanAllJobs(), card => TaskKinds.IsDecision(card.Kind));
        Assert.Equal([origin.Key!], orphan.Decision!.AppliesTo);
        Assert.Empty(h.Scanner.FindJob(originId, _watchPath)!.References.DependsOn);

        writer.ShouldFail = null;
        var retry = h.Requests.Request(request)!;

        Assert.False(retry.Created);
        Assert.Equal(orphan.Key, retry.Key);
        Assert.Single(h.Scanner.ScanAllJobs(), card => TaskKinds.IsDecision(card.Kind));
        Assert.Contains(h.Scanner.FindJob(originId, _watchPath)!.References.DependsOn, edge => edge.Key == orphan.Key);
        var refused = h.States.MoveJob(originId, TaskStates.Ready, _watchPath);
        Assert.Equal(MoveJobStatus.Failure, refused.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Decide_WhenLinkedCardMoveIsRefused_RecordsFailedApply_ThenSameAnswerFinishesTheMove(bool ownAnswer)
    {
        var answer = new DecideCardRequest { OptionId = ownAnswer ? null : "a", OwnAnswer = ownAnswer, Rationale = "Keep installs reproducible." };
        var h = Build();
        var implId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release gate", WatchPath = _watchPath, TargetState = TaskStates.Preparation,
            PromptMarkdown = "# Stable release gate\n\nImplement the release contract.\n",
        })!;
        var impl = h.Scanner.FindJob(implId, _watchPath)!;
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(impl.Key!),
        })!;
        var decisionKey = h.Scanner.FindJob(decisionId, _watchPath)!.Key!;
        // A second open decision holds the card, so the move to Ready is refused.
        var otherId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Release channel", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision() with { Question = "Which release channel?" },
        })!;
        var otherKey = h.Scanner.FindJob(otherId, _watchPath)!.Key!;
        h.Mutations.SetTaskReferences(implId,
            new TaskReferences { DependsOn = [new TaskDependencyReference(otherKey)] }, _watchPath);

        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.DecideAsync(decisionId, _watchPath, answer, "alice")).Status);

        var held = h.Scanner.FindJob(implId, _watchPath)!;
        Assert.Equal(TaskStates.Preparation, held.State);
        var first = h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.History[^1];
        Assert.Equal(DecisionApplyOutcomes.Failed, first.ApplyOutcome);
        Assert.Empty(first.AppliedTaskKeys);

        Assert.Equal(DecisionCardStatus.Success, (await h.Decisions.DecideAsync(otherId, _watchPath,
            new DecideCardRequest { OptionId = "a", Rationale = "Stable only." }, "alice")).Status);
        if (ownAnswer)
            Assert.Equal(DecisionCardStatus.Conflict, (await h.Decisions.DecideAsync(decisionId, _watchPath,
                answer with { Rationale = "Another text." }, "alice")).Status);
        var resumed = await h.Decisions.DecideAsync(decisionId, _watchPath, answer, "alice");

        Assert.Equal(DecisionCardStatus.Success, resumed.Status);
        var moved = h.Scanner.FindJob(implId, _watchPath)!;
        Assert.Equal(TaskStates.Ready, moved.State);
        Assert.Equal(1, CountOf(File.ReadAllText(Path.Combine(moved.FolderPath, "prompt.md")),
            $"## Decision {decisionKey}:"));
        var decision = h.Scanner.FindJob(decisionId, _watchPath)!.Decision!;
        Assert.Single(decision.History, entry => entry.Status == DecisionStatuses.Decided);
        Assert.Equal(DecisionApplyOutcomes.LinkedCards, decision.History[^1].ApplyOutcome);
        Assert.Equal([impl.Key!], decision.History[^1].AppliedTaskKeys);
    }

    [Fact]
    public void Sweep_RepairsDependencyEdge_ThatAFailedBlockedRequestLeftBehind()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var h = Build(writer);
        var originId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Blocked release card", WatchPath = _watchPath, TargetState = TaskStates.Escalated,
        })!;
        var origin = h.Scanner.FindJob(originId, _watchPath)!;
        var originJson = Path.Combine(origin.FolderPath, "task.json");
        writer.ShouldFail = (path, _) => string.Equals(path, originJson, StringComparison.OrdinalIgnoreCase);
        Assert.Null(h.Requests.Request(new DecisionCardRequest
        {
            Title = "Decision: Blocked release card", WatchPath = _watchPath,
            Content = LockFileDecision(), BlockedCard = origin,
        }));
        var orphan = Assert.Single(h.Scanner.ScanAllJobs(), card => TaskKinds.IsDecision(card.Kind));
        Assert.Empty(h.Scanner.FindJob(originId, _watchPath)!.References.DependsOn);

        // No further Blocked request comes for an escalated card; the sweep retries the edge.
        var clock = new FakeTimeProvider(new DateTimeOffset(orphan.CreatedAt.ToUniversalTime()));
        h.Reminders(clock).Sweep();
        Assert.Empty(h.Scanner.FindJob(originId, _watchPath)!.References.DependsOn);

        writer.ShouldFail = null;
        h.Reminders(clock).Sweep();

        Assert.Contains(h.Scanner.FindJob(originId, _watchPath)!.References.DependsOn, edge => edge.Key == orphan.Key);
        Assert.Equal(MoveJobStatus.Failure, h.States.MoveJob(originId, TaskStates.Ready, _watchPath).Status);
        Assert.Single(h.Scanner.ScanAllJobs(), card => TaskKinds.IsDecision(card.Kind));
    }

    [Fact]
    public void SetTaskReferences_FailedWrite_ReturnsFalse()
    {
        var writer = new ControllableAtomicJsonFileWriter();
        var h = Build(writer);
        var id = h.Mutations.CreateJob(new CreateTaskRequest { Title = "Card", WatchPath = _watchPath })!;
        var card = h.Scanner.FindJob(id, _watchPath)!;
        writer.ShouldFail = (path, _) => path.EndsWith("task.json", StringComparison.Ordinal);

        Assert.False(h.Mutations.SetTaskReferences(id,
            new TaskReferences { DependsOn = [new TaskDependencyReference("AGT-1")] }, _watchPath));
        Assert.Empty(h.Scanner.FindJob(id, _watchPath)!.References.DependsOn);
    }

    [Fact]
    public async Task Attach_ToADecisionTakenAfterTheRead_DoesNotOverwriteItOrHoldTheCard()
    {
        var h = Build();
        var firstId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "First blocked card", WatchPath = _watchPath, TargetState = TaskStates.Escalated,
        })!;
        var secondId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Second blocked card", WatchPath = _watchPath, TargetState = TaskStates.Escalated,
        })!;
        var raised = h.Requests.Request(new DecisionCardRequest
        {
            Title = "Decision", WatchPath = _watchPath, Content = LockFileDecision(),
            BlockedCard = h.Scanner.FindJob(firstId, _watchPath),
        })!;
        var stale = h.Scanner.FindJob(raised.JobId, _watchPath)!;
        await h.Decisions.DecideAsync(raised.JobId, _watchPath, new DecideCardRequest { OptionId = "a" }, "operator");

        Assert.False(h.Requests.Attach(stale, h.Scanner.FindJob(secondId, _watchPath)!));

        var decided = h.Scanner.FindJob(raised.JobId, _watchPath)!.Decision!;
        Assert.Equal(DecisionStatuses.Decided, decided.Status);
        Assert.Equal("a", decided.ChosenOptionId);
        Assert.DoesNotContain(h.Scanner.FindJob(secondId, _watchPath)!.Key!, decided.AppliesTo);
        Assert.Empty(h.Scanner.FindJob(secondId, _watchPath)!.References.DependsOn);
    }

    [Fact]
    public async Task Decide_WhenApplyFeedLineCannotBeWritten_KeepsThePersistedApplyOutcome()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var feedFolder = Path.Combine(_watchPath, ".orchestrator");
        if (Directory.Exists(feedFolder)) Directory.Delete(feedFolder, recursive: true);
        File.WriteAllText(feedFolder, "A file at the feed directory path blocks append.");

        var outcome = await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "b", Rationale = "Use the manifest." }, "alice");

        Assert.Equal(DecisionCardStatus.Success, outcome.Status);
        var stored = h.Scanner.FindJob(decisionId, _watchPath)!.Decision!;
        Assert.Equal(DecisionApplyOutcomes.CreatedCards, stored.History[^1].ApplyOutcome);
        Assert.Equal(2, stored.History[^1].AppliedTaskKeys.Count);
    }

    // ---- creation path: Dossier promotion ----

    [Fact]
    public void DossierPromotion_DecisionItem_CreatesDecisionCardWithOptions_Idempotently()
    {
        var h = Build();
        var sourceId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Release concept", WatchPath = _watchPath, Mode = TaskModes.Concept,
        })!;
        var source = h.Scanner.FindJob(sourceId, _watchPath)!;
        var plan = new PromoteConceptResponse
        {
            Source = new ConceptSourceDocument { RepoRelativePath = "docs/release/index.html", Title = "Release" },
            Items =
            [
                new ConceptImplementationTask { Title = "Implement release API", PromptMarkdown = "Add the release endpoint." },
                new ConceptImplementationTask
                {
                    Title = "Lock file or not", PromptMarkdown = "Surfaced in §4.", Decision = LockFileDecision(),
                },
            ],
        };
        var dossierFolder = AgentStudio.Concept.ConceptWorkbenchContract.CreateScaffold(
            _watchPath, "release", "Release", "Release implementation plan.", source.Key!);
        var descriptorPath = Path.Combine(dossierFolder, "workbench.json");

        var first = h.Promotion.Promote(source, plan, new PromoteConceptRequest());
        var repeated = h.Promotion.Promote(source, plan, new PromoteConceptRequest());

        Assert.Equal(first.Created.Select(c => c.JobId), repeated.Created.Select(c => c.JobId));
        var coding = h.Scanner.FindJob(first.Created[0].JobId, _watchPath)!;
        Assert.Equal(TaskKinds.Task, coding.Kind);
        var decision = h.Scanner.FindJob(first.Created[1].JobId, _watchPath)!;
        Assert.Equal(TaskKinds.Decision, decision.Kind);
        Assert.Equal(TaskStates.Preparation, decision.State);
        Assert.Equal("Ship the Stable release with a lock file?", decision.Decision!.Question);
        Assert.Equal(["a", "b"], decision.Decision.Options.Select(o => o.Id));
        Assert.Equal(2, decision.Decision.Options[1].Requirements.Count);
        Assert.Contains(source.Key!, decision.References.RelatedTo);
        Assert.Contains("docs/release/index.html", File.ReadAllText(Path.Combine(decision.FolderPath, "prompt.md")));
        Assert.DoesNotContain("\"status\": \"decided\"", File.ReadAllText(descriptorPath));
    }

    // ---- reminder ----

    [Fact]
    public void ReminderPolicy_DefaultsToThreeDays_HonoursDueDate_AndRemindsOncePerCycle()
    {
        var requested = new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);
        var pending = LockFileDecision();

        Assert.Equal(requested.AddDays(3), DecisionReminderPolicy.DueAt(pending, requested));
        Assert.False(DecisionReminderPolicy.IsDue(pending, requested, requested.AddDays(3).AddMinutes(-1)));
        Assert.True(DecisionReminderPolicy.IsDue(pending, requested, requested.AddDays(3)));

        var explicitDue = pending with { DueDate = requested.AddDays(1) };
        Assert.True(DecisionReminderPolicy.IsDue(explicitDue, requested, requested.AddDays(1)));
        Assert.False(DecisionReminderPolicy.IsDue(explicitDue with { RemindedAt = requested.AddDays(1) },
            requested, requested.AddDays(5)));
        Assert.False(DecisionReminderPolicy.IsDue(pending with { Status = DecisionStatuses.Decided },
            requested, requested.AddDays(9)));

        var reopenedAt = requested.AddDays(10);
        var reopened = DecisionCardPolicy.Reopen(explicitDue with
        {
            Status = DecisionStatuses.Decided, RemindedAt = requested.AddDays(1),
            History = [new DecisionHistoryEntry(DecisionStatuses.Reopened, null, null, "bob", reopenedAt, "Revisit")],
        }, "Revisit");
        Assert.Null(reopened.RemindedAt);
        Assert.Equal(reopenedAt.AddDays(3), DecisionReminderPolicy.DueAt(reopened, requested));
    }

    [Fact]
    public void ReminderPolicy_BlockedCards_NamesDeclaredAndDependingCards_ButNotFinishedOnes()
    {
        var content = LockFileDecision("AGT-2") with { Dependants = ["AGT-3", "AGT-4"] };
        var blocked = DecisionReminderPolicy.BlockedCards(content,
        [
            new DecisionWaitingCard("AGT-2", TaskStates.Escalated, false),
            new DecisionWaitingCard("AGT-4", TaskStates.Completed, true),
            new DecisionWaitingCard("AGT-5", TaskStates.Preparation, true),
            new DecisionWaitingCard("AGT-6", TaskStates.Preparation, false),
        ]);
        Assert.Equal(["AGT-3", "AGT-2", "AGT-5"], blocked);
    }

    [Fact]
    public void ReminderSweep_OverdueDecision_PostsInboxEntryAndFeedLine_NamingBlockedCards_Once()
    {
        var h = Build();
        var implId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release gate", WatchPath = _watchPath, TargetState = TaskStates.Preparation,
        })!;
        var impl = h.Scanner.FindJob(implId, _watchPath)!;
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision() with { Decider = "role:owner" },
        })!;
        var decision = h.Scanner.FindJob(decisionId, _watchPath)!;
        h.Mutations.SetTaskReferences(implId,
            new TaskReferences { DependsOn = [new TaskDependencyReference(decision.Key!)] }, _watchPath);

        var clock = new FakeTimeProvider(new DateTimeOffset(decision.CreatedAt.ToUniversalTime().AddDays(2)));
        var sweep = h.Reminders(clock);
        Assert.Empty(sweep.Sweep());

        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        var reminder = Assert.Single(sweep.Sweep());
        Assert.Equal(decision.Key, reminder.Key);
        Assert.Equal([impl.Key!], reminder.BlockedCards);

        var feed = Assert.Single(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision overdue:"));
        Assert.Equal(OrchestratorLogKinds.Alert, feed.Kind);
        Assert.Equal(OrchestratorLogTopics.DecisionCard, feed.Topic);
        Assert.Contains($"{decision.Key} waits on role:owner", feed.Summary);
        Assert.EndsWith($"blocks {impl.Key}", feed.Summary);

        var inbox = ReadRecord(decision.Key!);
        Assert.StartsWith("---\nlifecycleSchema: wiki-page-lifecycle/v1\npageKind: decision\nlifecycleState: review-requested\n", inbox);
        Assert.Contains("lifecycleHistory:\n  - state: review-requested\n    editedBy: orchestrator\n", inbox);
        Assert.Contains($"- Blocked cards: {impl.Key}", inbox);
        Assert.Contains("## Question", inbox);

        var stamped = h.Scanner.FindJob(decisionId, _watchPath)!;
        Assert.NotNull(stamped.Decision!.RemindedAt);
        Assert.Equal(TaskStates.Preparation, stamped.State);
        Assert.Contains(new TimelineLog(NullLogger<TimelineLog>.Instance).ReadAll(stamped.FolderPath),
            e => e.Kind == TimelineEventKinds.DecisionReminded && e.Details!["blockedCards"] == impl.Key);

        clock.Advance(TimeSpan.FromDays(2));
        Assert.Empty(sweep.Sweep());
        Assert.Single(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision overdue:"));
    }

    [Fact]
    public void ReminderSweep_FailedInboxWrite_LeavesDecisionDueAndRetriesOnNextSweep()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var card = h.Scanner.FindJob(decisionId, _watchPath)!;
        var recordPath = Path.Combine(_watchPath, "docs", "operations", "decisions", card.Key + ".md");
        Assert.False(File.Exists(recordPath));
        Directory.CreateDirectory(recordPath); // A directory at the page path makes the wiki write fail.
        var clock = new FakeTimeProvider(new DateTimeOffset(card.CreatedAt.ToUniversalTime().AddDays(4)));
        var sweep = h.Reminders(clock);

        Assert.Empty(sweep.Sweep());
        Assert.Null(h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.RemindedAt);
        Assert.DoesNotContain(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision overdue:"));

        Directory.Delete(recordPath);
        var reminder = Assert.Single(sweep.Sweep());
        Assert.Equal(card.Key, reminder.Key);
        Assert.StartsWith("---\nlifecycleSchema: wiki-page-lifecycle/v1", ReadRecord(card.Key!));
        Assert.NotNull(h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.RemindedAt);
        Assert.Single(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision overdue:"));
        Assert.Empty(sweep.Sweep());
    }

    [Fact]
    public void ReminderSweep_FailedFeedAppend_LeavesDecisionDueAndRetriesOnNextSweep()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var card = h.Scanner.FindJob(decisionId, _watchPath)!;
        var clock = new FakeTimeProvider(new DateTimeOffset(card.CreatedAt.ToUniversalTime().AddDays(4)));
        var sweep = h.Reminders(clock);
        var feedFolder = Path.Combine(_watchPath, ".orchestrator");
        var savedFeedFolder = Path.Combine(_watchPath, ".orchestrator-saved");
        Directory.CreateDirectory(feedFolder);
        Directory.Move(feedFolder, savedFeedFolder);
        File.WriteAllText(feedFolder, "A file at the feed directory path blocks append.");

        Assert.Empty(sweep.Sweep());
        Assert.Null(h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.RemindedAt);
        Assert.Contains("lifecycleState: review-requested", ReadRecord(card.Key!));

        File.Delete(feedFolder);
        Directory.Move(savedFeedFolder, feedFolder);
        Assert.Single(sweep.Sweep());
        Assert.NotNull(h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.RemindedAt);
        Assert.Single(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision overdue:"));
        Assert.Empty(sweep.Sweep());
    }

    [Fact]
    public void ReminderSweep_FeedAlreadyPostedBeforeStamp_DoesNotPostItAgain()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var card = h.Scanner.FindJob(decisionId, _watchPath)!;
        var dueAt = DecisionReminderPolicy.DueAt(card.Decision!, card.CreatedAt);
        var summary = $"Decision overdue: {card.Key} waits on operator since {dueAt:yyyy-MM-dd}; blocks no recorded cards";
        Assert.True(h.ActivityFeed.Append(_watchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Alert,
            Topic = OrchestratorLogTopics.DecisionCard,
            JobId = decisionId,
            Summary = summary,
        }));

        var clock = new FakeTimeProvider(new DateTimeOffset(dueAt.AddMinutes(1)));
        Assert.Single(h.Reminders(clock).Sweep());
        Assert.NotNull(h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.RemindedAt);
        Assert.Single(h.ActivityFeed.Read(_watchPath), e => e.Summary == summary);
    }

    [Fact]
    public async Task ReminderSweep_DecidedRecordLeavesTheInbox()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var decision = h.Scanner.FindJob(decisionId, _watchPath)!;
        var clock = new FakeTimeProvider(new DateTimeOffset(decision.CreatedAt.ToUniversalTime().AddDays(4)));
        Assert.Single(h.Reminders(clock).Sweep());

        await h.Decisions.DecideAsync(decisionId, _watchPath, new DecideCardRequest { OptionId = "a" }, "alice");

        var record = ReadRecord(decision.Key!);
        Assert.StartsWith("# Decision", record);
        Assert.DoesNotContain("lifecycleState", record);
        Assert.Empty(h.Reminders(clock).Sweep());
    }

    [Fact]
    public async Task ReminderSweep_StaleScan_DoesNotOverwriteADecisionTakenAfterTheScan()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var decision = h.Scanner.FindJob(decisionId, _watchPath)!;
        var now = decision.CreatedAt.ToUniversalTime().AddDays(4);
        var sweep = h.Reminders(new FakeTimeProvider(new DateTimeOffset(now)));

        // The sweep scanned the card while it was pending and overdue ...
        var scan = h.Scanner.ScanAllAutomationJobs();
        var scanned = scan.Single(card => card.Id == decisionId);
        Assert.True(DecisionReminderPolicy.IsDue(scanned.Decision!, scanned.CreatedAt, now));
        // ... and the operator decides before the sweep reaches it.
        await h.Decisions.DecideAsync(decisionId, _watchPath,
            new DecideCardRequest { OptionId = "a", Rationale = "Reproducible." }, "alice");

        Assert.Null(sweep.RemindIfStillDue(scanned, scan, now));

        var stored = h.Scanner.FindJob(decisionId, _watchPath)!;
        Assert.Equal(TaskStates.Completed, stored.State);
        Assert.Equal(DecisionStatuses.Decided, stored.Decision!.Status);
        Assert.Equal("a", stored.Decision.ChosenOptionId);
        Assert.Equal("Reproducible.", stored.Decision.Rationale);
        Assert.Null(stored.Decision.RemindedAt);
        Assert.DoesNotContain("lifecycleState", ReadRecord(decision.Key!));
        Assert.DoesNotContain(h.ActivityFeed.Read(_watchPath), e => e.Summary.StartsWith("Decision overdue:"));
    }

    [Fact]
    public async Task ReminderSweep_WaitsForAnInFlightDecide_ThenSeesTheDecision()
    {
        var h = Build();
        var decisionId = h.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Stable release contract", WatchPath = _watchPath, Kind = TaskKinds.Decision,
            Decision = LockFileDecision(),
        })!;
        var decision = h.Scanner.FindJob(decisionId, _watchPath)!;
        var now = decision.CreatedAt.ToUniversalTime().AddDays(4);
        var sweep = h.Reminders(new FakeTimeProvider(new DateTimeOffset(now)));
        var scan = h.Scanner.ScanAllAutomationJobs();
        var scanned = scan.Single(card => card.Id == decisionId);

        // Hold the gate as a decide in flight would; the reminder must wait for it.
        await DecisionCardService.WriteGate.WaitAsync();
        var reminder = Task.Run(() => sweep.RemindIfStillDue(scanned, scan, now));
        await Task.Delay(100);
        Assert.False(reminder.IsCompleted);
        DecisionCardService.WriteGate.Release();
        Assert.NotNull(await reminder);

        await h.Decisions.DecideAsync(decisionId, _watchPath, new DecideCardRequest { OptionId = "a" }, "alice");
        Assert.Equal(DecisionStatuses.Decided, h.Scanner.FindJob(decisionId, _watchPath)!.Decision!.Status);
    }

    // ---- harness ----

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private string ReadRecord(string key) => File.ReadAllText(Path.Combine(
        _watchPath, "docs", "operations", "decisions", key + ".md")).Replace("\r\n", "\n");

    private sealed record Harness(
        TaskScannerService Scanner,
        TaskMutationService Mutations,
        DecisionCardService Decisions,
        DecisionCardRequests Requests,
        AgentStudio.Concept.ConceptPromotionService Promotion,
        TaskStateMachine States,
        OrchestratorLog ActivityFeed,
        Func<TimeProvider, DecisionReminderSweep> Reminders);

    private Harness Build(IAtomicJsonFileWriter? fileWriter = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        states.EnsureStateFoldersAndMigrate();
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var activityFeed = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            registry,
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance,
            timeline, fileWriter: fileWriter, activityFeed: activityFeed);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var transitions = new TaskTransitionService(
            scanner, states, mutations,
            new GitService(NullLogger<GitService>.Instance, scanner, config, prompts),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            NullLogger<TaskTransitionService>.Instance);
        var docs = new ProjectDocsService(scanner, registry, NullLogger<ProjectDocsService>.Instance);
        var records = new DecisionRecordService(docs);
        var promotion = new AgentStudio.Concept.ConceptPromotionService(
            scanner, mutations,
            new AgentStudio.Git.ManagedRepositoryMutationService(
                new GitService(NullLogger<GitService>.Instance, scanner, config, prompts)),
            new AgentStudio.Docs.WorkbenchChangeNotifier(
                NullLogger<AgentStudio.Docs.WorkbenchChangeNotifier>.Instance),
            NullLogger<AgentStudio.Concept.ConceptPromotionService>.Instance);
        var apply = new DecisionApplyService(scanner, mutations, transitions, promotion,
            NullLogger<DecisionApplyService>.Instance);
        var decisions = new DecisionCardService(scanner, mutations, transitions, timeline,
            NullLogger<DecisionCardService>.Instance, records, activityFeed, new StudioDecisionStore(config, registry), apply);
        var requests = new DecisionCardRequests(scanner, mutations, NullLogger<DecisionCardRequests>.Instance);
        return new Harness(scanner, mutations, decisions, requests, promotion, states, activityFeed,
            clock => new DecisionReminderSweep(scanner, mutations, records, activityFeed, timeline,
                NullLogger<DecisionReminderSweep>.Instance, clock, requests));
    }
}
