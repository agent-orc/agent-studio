using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5873 - which integrated cards a delivery-chain pass may return to Auto Review.</summary>
public sealed partial class GateFailureRouterTests
{
    [Fact]
    public async Task DeliveryReconciler_RestartKeepsCardsIntegratedByMergeAndAfterRebase()
    {
        var before = Build();
        var cards = new List<(string Id, string Lane)>();
        foreach (var lane in new[] { TaskStates.HumanReview, TaskStates.Completed })
            foreach (var outcome in new[] { MergeIntoIntegrationOutcome.Merged, MergeIntoIntegrationOutcome.MergedAfterRebase })
                cards.Add((IntegrateCard(before, lane, outcome), lane));

        var log = new LevelLogger();
        var restarted = Build(reconcileLogger: log);

        Assert.Equal(0, await restarted.Reconciler.RunOnceAsync());
        Assert.All(cards, card => Assert.Equal(card.Lane, Card(restarted, card.Id).State));
        var summary = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, summary.Level);
        Assert.Contains("planned=0 ", summary.Message);
        Assert.Contains("completedReopens=0 ", summary.Message);
    }

    [Fact]
    public async Task DeliveryReconciler_KeepsFourRecordedIntegrationsAndNamesThemInOneWarning()
    {
        var log = new LevelLogger();
        var stack = Build(reconcileLogger: log);
        var ids = Enumerable.Range(1, DeliveryChainReconciler.MaxStaleVerdictReturnsPerPass + 1)
            .Select(index => SeedUnreachableDelivery(stack, $"recorded-{index}", recorded: true)).ToArray();
        var unrecorded = SeedUnreachableDelivery(stack, "unrecorded", recorded: false);

        await stack.Reconciler.RunOnceAsync();

        Assert.All(ids, id => Assert.Equal(TaskStates.HumanReview, Card(stack, id).State));
        var warning = Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.StartsWith("delivery-chain-stale-verdict-return-limit", StringComparison.Ordinal));
        Assert.Contains("count=4 ", warning.Message);
        Assert.All(ids, id => Assert.Contains(Card(stack, id).Key!, warning.Message));

        // The limit protects recorded integrations only.
        Assert.Equal(TaskStates.AutoReview, Card(stack, unrecorded).State);
        Assert.DoesNotContain(Card(stack, unrecorded).Key!, warning.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(DeliveryChainReconciler.MaxStaleVerdictReturnsPerPass)]
    public async Task DeliveryReconciler_ReturnsRecordedIntegrationsUpToTheLimit(int count)
    {
        var log = new LevelLogger();
        var stack = Build(reconcileLogger: log);
        var ids = Enumerable.Range(1, count)
            .Select(index => SeedUnreachableDelivery(stack, $"recorded-{index}", recorded: true)).ToArray();

        await stack.Reconciler.RunOnceAsync();

        Assert.All(ids, id => Assert.Equal(TaskStates.AutoReview, Card(stack, id).State));
        Assert.DoesNotContain(log.Entries, entry =>
            entry.Message.StartsWith("delivery-chain-stale-verdict-return-limit", StringComparison.Ordinal));
    }

    /// <summary>Integrates a delivery with the real merge and the real attribution writer.</summary>
    private string IntegrateCard(Stack stack, string lane, MergeIntoIntegrationOutcome expected)
    {
        var id = $"{expected}-{lane}".ToLowerInvariant();
        var branch = "task/" + id;
        string Write(string file)
        {
            File.WriteAllText(Path.Combine(_repo, $"{id}-{file}.txt"), file);
            Git(_repo, "add", "-A");
            Git(_repo, "commit", "-q", "-m", $"feat: {id} {file}");
            return Git(_repo, "rev-parse", "HEAD");
        }

        Git(_repo, "checkout", "-q", "-b", branch, "develop");
        var folder = SeedDeliveredCard(id, lane);
        var result = Write("round-1");
        Assert.True(stack.Mutations.SetRemoteCommitAttributionOnFolder(folder, $"{id}-run-1", "runner", result,
            [Attributed(result)]));
        var run = $"{id}-run-1";
        if (expected == MergeIntoIntegrationOutcome.MergedAfterRebase)
        {
            Git(_repo, "checkout", "-q", "develop");
            Write("earlier");
            Git(_repo, "checkout", "-q", branch);
            Git(_repo, "merge", "-q", "--no-ff", "develop", "-m", "Merge develop into delivery");
            result = Git(_repo, "rev-parse", "HEAD");
            run = $"{id}-run-2";
            Assert.True(stack.Mutations.SetRemoteCommitAttributionOnFolder(folder, run, "runner", result,
                [Attributed(result)]));
        }
        Git(_repo, "checkout", "-q", "develop");
        Write("later");

        var git = new GitService(NullLogger<GitService>.Instance, stack.Scanner, stack.Configuration);
        var merged = git.MergeBranchIntoIntegration(_repo, branch, "develop");
        Assert.Equal(expected, merged.Outcome);
        if (merged.RebasedCommits.Count > 0)
            Assert.True(stack.Mutations.RecordMechanicalRebaseOnFolder(folder, merged.RebasedCommits));
        WriteSubject(folder, id, run, result);
        if (lane == TaskStates.Completed)
            Assert.True(TaskJsonFile.UpdateField(folder, "completionClaim", new TaskCompletionClaim
            {
                Basis = CompletionClaimBases.IntegratedDelivery, IntegrationBranch = "develop",
                ResultSha = result, DeliveryEpoch = run,
            }, NullLogger.Instance));
        return id;
    }

    /// <summary>A Human Review card whose delivery is not on develop, with or without a recorded integration.</summary>
    private string SeedUnreachableDelivery(Stack stack, string id, bool recorded)
    {
        Git(_repo, "checkout", "-q", "-b", "task/" + id, "develop");
        Git(_repo, "commit", "-q", "--allow-empty", "-m", "feat: " + id);
        var sha = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "develop");
        var folder = SeedDeliveredCard(id, TaskStates.HumanReview);
        Assert.True(stack.Mutations.SetRemoteCommitAttributionOnFolder(folder, id + "-run", "runner", sha,
            [Attributed(sha)]));
        WriteSubject(folder, id, id + "-run", sha);
        if (!recorded) return id;
        stack.Pipeline.Begin(folder, PipelineCatalogue.Standard, Project, id);
        stack.Pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId, Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed, Verdict = "merged-after-rebase",
            StartedAt = Now.UtcDateTime.AddMinutes(-2), CompletedAt = Now.UtcDateTime.AddMinutes(-1),
        });
        return id;
    }

    private string SeedDeliveredCard(string id, string lane)
    {
        var folder = Path.Combine(_watchPath, lane, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = "KEY-" + id, title = id, state = lane, ownerClientId = DefaultClientIdentity.Id,
            projectName = Project, mode = TaskModes.Coding, requiresIntegration = true,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return folder;
    }

    private void WriteSubject(string folder, string id, string run, string sha)
        => ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = "KEY-" + id, RunAttemptId = run, Project = Project, Repository = _repo, ResultSha = sha,
            AttemptChainId = "chain-" + id, IntegrationBranch = "develop", CompletedAtUtc = Now.AddMinutes(-5),
        });

    private static TaskCommitInfo Attributed(string sha)
        => new() { Sha = sha, ShortSha = sha[..8], Message = "delivery", FilesChanged = 1, At = Now.UtcDateTime };

    private sealed class LevelLogger : ILogger<DeliveryChainReconciler>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((level, formatter(state, exception)));
    }
}
