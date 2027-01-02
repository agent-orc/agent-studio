using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Projects;
using AgentStudio.Shared;
using AgentStudio.Tags;
using AgentStudio.Tasks;
using AgentStudio.Watcher;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5320: the lane-vs-integration contradiction detector reports an
/// accepted no-branch card only when it delivered something, closes its own
/// cases once they stop applying, and collapses many cards into one draft.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class WatcherContradictionClearingTests : IDisposable
{
    private const string Project = "Fixture";
    private static readonly DateTime Now = new(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _root;
    private readonly string _watchPath;

    public WatcherContradictionClearingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "watcher-contradiction-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "project-store");
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void AcceptedCardWithoutBranchOrCommit_IsNoFinding()
    {
        var card = Accepted("e2e-accept-0-1780002157211-9122");

        Assert.Empty(TaskLaneIntegrationContradictionProbe.Observe([card], Now));
    }

    [Fact]
    public void AcceptedCardWithResultReferenceNotOnTarget_IsReportedAsBefore()
    {
        var card = Accepted("AGT-1") with { CompletionClaim = new TaskCompletionClaim { ResultSha = "abc123" } };
        var withRef = Accepted("AGT-2") with
        {
            Integration = new TaskIntegrationStatus { Status = IntegrationStatuses.NoBranch, DeliveryRef = "refs/heads/task/agt-2" },
        };
        var withCommit = Accepted("AGT-3") with { Commits = [new TaskCommitInfo { Sha = "def456" }] };

        var observations = TaskLaneIntegrationContradictionProbe.Observe([card, withRef, withCommit], Now);

        Assert.Equal(3, observations.Count);
        var first = observations.Single(o => o.AffectedCards.Single() == "AGT-1");
        Assert.Equal(WatcherDetectorClasses.Contradiction, first.DetectorClass);
        Assert.Equal("AGT-1:no-branch", first.FingerprintKey);
        Assert.Equal($"AGT-1 sits in {TaskStates.Completed} but integration status is 'no-branch': the lane projection and Git-proven integration truth disagree.", first.Summary);
    }

    [Fact]
    public async Task EightCardsWithOneCause_GiveOneDraft()
    {
        var cards = Enumerable.Range(1, 8)
            .Select(i => Accepted($"AGT-{i}") with { Commits = [new TaskCommitInfo { Sha = $"sha{i}" }] })
            .ToList();
        var observation = Assert.Single(TaskLaneIntegrationContradictionProbe.Observe(cards, Now));
        Assert.Equal(8, observation.AffectedCards.Count);

        var stack = Build();
        var probe = new ContradictionProbe { Observations = [observation] };
        var sweep = stack.Sweep(probe);
        await sweep.RunOnceAsync(stack.Options);
        var second = await sweep.RunOnceAsync(stack.Options);

        Assert.Equal(1, second.ProposalsCreated);
        var proposal = Assert.Single(stack.Proposals.All(_root));
        Assert.Contains("AGT-8", Assert.Single(stack.Cases.All(_root)).LastSummary);
        Assert.NotNull(stack.Scanner.FindJob(proposal.JobId!, _watchPath));
    }

    [Fact]
    public async Task RepeatedObservationAfterRestart_DraftsOnceUsingLatestEvidence()
    {
        var first = Finding("AGT-1");
        var probe = new ContradictionProbe { Observations = [first] };
        var initial = Build();
        await initial.Sweep(probe).RunOnceAsync(initial.Options);

        var restarted = Build();
        probe.Observations = [first, first with { Summary = "Updated evidence" }];
        var run = await restarted.Sweep(probe).RunOnceAsync(restarted.Options);

        var finding = Assert.Single(restarted.Cases.All(_root));
        Assert.Equal(1, run.ProposalsCreated);
        Assert.Equal(1, run.AnalysisCalls);
        Assert.Equal(2, finding.SweepCount);
        Assert.Equal(3, finding.OccurrenceCount);
        var proposal = Assert.Single(restarted.Proposals.All(_root));
        Assert.Equal(proposal.Id, finding.ProposalId);
        Assert.Contains("Updated evidence", proposal.Title);
    }

    [Fact]
    public async Task GroupedContradiction_AfterCardMoves_DraftNamesOnlyRemainingCards()
    {
        var cards = Enumerable.Range(1, 7)
            .Select(i => Accepted($"AGT-{i}") with { Commits = [new TaskCommitInfo { Sha = $"sha{i}" }] })
            .ToList();
        var stack = Build();
        var probe = new ContradictionProbe { Observations = TaskLaneIntegrationContradictionProbe.Observe(cards, Now) };
        var sweep = stack.Sweep(probe);
        await sweep.RunOnceAsync(stack.Options);

        cards[0] = cards[0] with { State = TaskStates.Archive };
        probe.Observations = TaskLaneIntegrationContradictionProbe.Observe(cards, Now.AddMinutes(5));
        await sweep.RunOnceAsync(stack.Options);

        var draft = Assert.Single(stack.Proposals.All(_root));
        var job = stack.Scanner.FindJob(draft.JobId!, _watchPath)!;
        var prompt = File.ReadAllText(Path.Combine(job.FolderPath, "prompt.md"));
        Assert.Contains("AGT-7", prompt);
        Assert.DoesNotContain("AGT-1", prompt);
    }

    [Fact]
    public async Task ClearedContradiction_AfterDraftDeletion_WithdrawsWithoutRecreatingCard()
    {
        var stack = Build();
        var probe = new ContradictionProbe { Observations = [Finding("AGT-7")] };
        var sweep = stack.Sweep(probe);
        await sweep.RunOnceAsync(stack.Options);
        await sweep.RunOnceAsync(stack.Options);
        var proposal = Assert.Single(stack.Proposals.All(_root));
        var states = new TaskStateMachine(stack.Scanner, NullLogger<TaskStateMachine>.Instance);
        Assert.True(states.DeleteJob(proposal.JobId!, _watchPath));

        probe.Observations = [];
        var restarted = Build();
        await restarted.Sweep(probe).RunOnceAsync(restarted.Options);

        Assert.Null(restarted.Scanner.FindJob(proposal.JobId!, _watchPath));
        Assert.Null(Assert.Single(restarted.Cases.All(_root)).ProposalId);
        Assert.Equal(WatcherProposalOutcomes.Withdrawn, Assert.Single(restarted.Proposals.All(_root)).Decision!.Outcome);
    }

    [Fact]
    public async Task ClearedContradiction_DuringRejection_PreservesOperatorDecision()
    {
        var stack = Build();
        var probe = new ContradictionProbe { Observations = [Finding("AGT-7")] };
        var sweep = stack.Sweep(probe);
        await sweep.RunOnceAsync(stack.Options);
        await sweep.RunOnceAsync(stack.Options);
        var proposal = Assert.Single(stack.Proposals.All(_root));
        var cleared = Assert.Single(stack.Engine.ResolveClearedCases(_root, [], Now));

        // Pause the decision endpoint between archiving the draft and recording the rejection.
        await stack.Proposals.DecisionGate.WaitAsync();
        Task<WatcherCase> withdrawal;
        try
        {
            var moved = await stack.Transitions.MoveAsync(proposal.JobId!, TaskStates.Archive, _watchPath,
                cause: "watcher-proposal-decided", reason: "Known issue");
            Assert.Equal(MoveJobStatus.Success, moved.Status);
            withdrawal = stack.Drafting.WithdrawUntouchedDraftAsync(_root, cleared, Now);
            stack.Proposals.SaveDurably(_root, proposal with
            {
                Decision = new WatcherProposalDecisionRecord { Outcome = WatcherProposalOutcomes.Rejected, Reason = "Known issue" },
            });
        }
        finally
        {
            stack.Proposals.DecisionGate.Release();
        }

        Assert.Equal(proposal.Id, (await withdrawal).ProposalId);
        Assert.Equal(WatcherProposalOutcomes.Rejected, stack.Proposals.FindById(_root, proposal.Id)!.Decision!.Outcome);
    }

    [Fact]
    public async Task OpenCaseThatNoLongerApplies_ClosesAndWithdrawsUntouchedDraft()
    {
        var stack = Build();
        var probe = new ContradictionProbe { Observations = [Finding("AGT-7")] };
        var sweep = stack.Sweep(probe);
        await sweep.RunOnceAsync(stack.Options);
        await sweep.RunOnceAsync(stack.Options);
        var proposal = Assert.Single(stack.Proposals.All(_root));
        Assert.Equal(TaskStates.Preparation, stack.Scanner.FindJob(proposal.JobId!, _watchPath)!.State);

        probe.Observations = [];
        await sweep.RunOnceAsync(stack.Options);

        var closed = Assert.Single(stack.Cases.All(_root));
        Assert.Equal(WatcherCaseStates.Resolved, closed.State);
        Assert.NotNull(closed.ClearedReason);
        Assert.Null(closed.ProposalId);
        Assert.Equal(TaskStates.Archive, stack.Scanner.FindJob(proposal.JobId!, _watchPath)!.State);
        Assert.Equal(WatcherProposalOutcomes.Withdrawn, stack.Proposals.FindById(_root, proposal.Id)!.Decision!.Outcome);

        // The same finding later returns: the case reopens as a new episode, so it
        // must persist for the configured sweeps before it drafts again (AGT-5339).
        probe.Observations = [Finding("AGT-7")];
        await sweep.RunOnceAsync(stack.Options);
        Assert.Equal(WatcherCaseStates.Open, Assert.Single(stack.Cases.All(_root)).State);
        await sweep.RunOnceAsync(stack.Options);
        var reopened = Assert.Single(stack.Cases.All(_root));
        Assert.Equal(WatcherCaseStates.DecisionRequired, reopened.State);
        Assert.NotEqual(proposal.Id, reopened.ProposalId);
    }

    [Fact]
    public async Task ClosedCase_KeepsDraftThatAPersonEdited()
    {
        var stack = Build();
        var probe = new ContradictionProbe { Observations = [Finding("AGT-9")] };
        var sweep = stack.Sweep(probe);
        await sweep.RunOnceAsync(stack.Options);
        await sweep.RunOnceAsync(stack.Options);
        var proposal = Assert.Single(stack.Proposals.All(_root));
        var job = stack.Scanner.FindJob(proposal.JobId!, _watchPath)!;
        Assert.True(stack.Mutations.UpdateJobFile(job.Id, "prompt.md", "Edited by a person.", _watchPath, "human:ops@example.com"));

        probe.Observations = [];
        await sweep.RunOnceAsync(stack.Options);

        var closed = Assert.Single(stack.Cases.All(_root));
        Assert.Equal(WatcherCaseStates.Resolved, closed.State);
        Assert.Equal(proposal.Id, closed.ProposalId);
        Assert.Equal(TaskStates.Preparation, stack.Scanner.FindJob(proposal.JobId!, _watchPath)!.State);
        Assert.Null(stack.Proposals.FindById(_root, proposal.Id)!.Decision);
    }

    [Theory]
    [InlineData(TaskStates.Preparation, "Title", null, "system", true)]
    [InlineData(TaskStates.Ready, "Title", null, "system", false)]
    [InlineData(TaskStates.Preparation, "Renamed", null, "system", false)]
    [InlineData(TaskStates.Preparation, "Title", TimelineEventKinds.BriefChanged, "system", false)]
    [InlineData(TaskStates.Preparation, "Title", TimelineEventKinds.PromptCreated, "human:ops@example.com", true)]
    [InlineData(TaskStates.Preparation, "Title", TimelineEventKinds.WatcherCaseLinked, "human:ops@example.com", false)]
    public void DraftWithdrawalPolicy_KeepsTouchedDrafts(string lane, string title, string? kind, string actor, bool untouched)
    {
        var timeline = kind is null ? [] : new[] { (kind, actor) };

        Assert.Equal(untouched, WatcherDraftWithdrawalPolicy.IsUntouched(lane, title, "Title", timeline));
    }

    private static TaskInfo Accepted(string id) => new()
    {
        Id = id,
        Title = id,
        State = TaskStates.Completed,
        ProjectName = Project,
        Integration = new TaskIntegrationStatus { Status = IntegrationStatuses.NoBranch },
    };

    private static WatcherSignalObservation Finding(string cardId)
        => TaskLaneIntegrationContradictionProbe.Observe(
            [Accepted(cardId) with { Commits = [new TaskCommitInfo { Sha = "abc" }] }], Now).Single();

    private Stack Build()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _watchPath,
            ["TaskRepository"] = _root,
            ["Watcher:Enabled"] = "true",
            ["Watcher:PersistenceSweepsBeforeProposal"] = "2",
        }).Build();
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(configuration, NullLogger<ClientIdentityStore>.Instance),
            new AgentStudio.Registry.ProjectRegistry(configuration, NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance, timeline: timeline);
        var transitions = new TaskTransitionService(scanner,
            new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance), mutations,
            new GitService(NullLogger<GitService>.Instance, scanner, configuration),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration),
            NullLogger<TaskTransitionService>.Instance, timeline: timeline, configuration: configuration);
        var cases = new WatcherCaseStore(NullLogger<WatcherCaseStore>.Instance);
        var proposals = new WatcherProposalStore(NullLogger<WatcherProposalStore>.Instance);
        var contingent = new WatcherContingentService(NullLogger<WatcherContingentService>.Instance);
        var engine = new WatcherCaseEngine(cases, new WatcherSuppressionStore(NullLogger<WatcherSuppressionStore>.Instance));
        var drafting = new WatcherProposalDraftingService(mutations, scanner, timeline, proposals, contingent,
            new TagRegistryService(NullLogger<TagRegistryService>.Instance, configuration), new ModelRoutingPolicyRegistry(),
            NullLogger<WatcherProposalDraftingService>.Instance, transitions);
        var analysis = new WatcherAnalysisService(configuration,
            new AgentStudio.Prompts.RuntimePromptService(configuration, NullLogger<AgentStudio.Prompts.RuntimePromptService>.Instance),
            NullLogger<WatcherAnalysisService>.Instance);
        var activity = new WatcherActivityProjector(new OrchestratorLog(NullLogger<OrchestratorLog>.Instance), scanner,
            configuration, NullLogger<WatcherActivityProjector>.Instance);
        return new Stack(configuration, scanner, mutations, transitions, cases, proposals, engine, drafting, analysis, activity,
            contingent, WatcherOptions.FromConfiguration(configuration));
    }

    private sealed record Stack(
        IConfiguration Configuration,
        TaskScannerService Scanner,
        TaskMutationService Mutations,
        TaskTransitionService Transitions,
        WatcherCaseStore Cases,
        WatcherProposalStore Proposals,
        WatcherCaseEngine Engine,
        WatcherProposalDraftingService Drafting,
        WatcherAnalysisService Analysis,
        WatcherActivityProjector Activity,
        WatcherContingentService Contingent,
        WatcherOptions Options)
    {
        public WatcherHostedService Sweep(IWatcherSignalProbe probe) => new(
            [probe], Engine, Cases, new WatcherEvidencePackBuilder(), Analysis, Drafting, Activity, Contingent,
            Scanner, Configuration, NullLogger<WatcherHostedService>.Instance);
    }

    /// <summary>Stands in for the live detector under its name, so the sweep treats it as the contradiction probe.</summary>
    private sealed class ContradictionProbe : IWatcherSignalProbe
    {
        public IReadOnlyList<WatcherSignalObservation> Observations { get; set; } = [];
        public string Name => TaskLaneIntegrationContradictionProbe.ProbeName;
        public IReadOnlyList<WatcherSignalObservation> Collect(string workspaceRoot, DateTime nowUtc) => Observations;
    }
}
