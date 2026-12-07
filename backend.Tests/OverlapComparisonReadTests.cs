using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AgentStudio.Runner;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4792: the overlap comparison set reads task.json only for cards that could block, once.</summary>
public sealed class OverlapComparisonReadTests : IDisposable
{
    private const string Project = "studio";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "overlap-reads-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _reads = new();

    public OverlapComparisonReadTests() => Directory.CreateDirectory(_root);

    /// <summary>Observes the reads of this test's async flow.</summary>
    private void Observe() => PersistedTaskLane.ReadProbe.Value = _reads;

    public void Dispose()
    {
        PersistedTaskLane.ReadProbe.Value = null;
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private TaskInfo Card(string id, string lane, string? persisted = null, string project = Project)
    {
        var folder = Path.Combine(_root, project, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"),
            $"{{\"id\":\"{id}\",\"nested\":{{\"state\":\"ignored\"}},\"state\":\"{persisted ?? lane}\"}}");
        return new TaskInfo
        {
            Id = id, Key = id, TaskKey = id, ProjectName = project, State = lane, FolderPath = folder,
            Title = "backend/Features/Runner/shared.cs",
            Commits = [new TaskCommitInfo { Sha = "delivery-" + id }],
        };
    }

    private static TaskInfo MergeRound(TaskInfo card) => card with
    {
        PendingIntent = new PendingIntent { Prompt = "merge develop" },
    };

    private string[] Reads()
    {
        var reads = _reads.Where(path => path.StartsWith(_root, StringComparison.Ordinal)).ToArray();
        _reads.Clear();
        return reads;
    }

    [Fact]
    public void A_card_that_cannot_block_is_never_read_from_disk()
    {
        Observe();
        var progress = Card("progress", TaskStates.Progress);
        var cards = new[]
        {
            progress,
            Card("fresh-ready", TaskStates.Ready) with { Commits = [] },
            Card("ready-without-intent", TaskStates.Ready),
            Card("backlog", TaskStates.Backlog),
            Card("ncc", TaskStates.CodeNotComplete),
            Card("done", TaskStates.Completed),
            Card("archived", TaskStates.Archive),
            Card("planning", TaskStates.AutoReview) with { Mode = TaskModes.Planning },
            Card("no-branch", TaskStates.HumanReview) with { NoBranchExpected = true },
            Card("fixture", TaskStates.Progress) with { Fixture = true },
            Card("elsewhere", TaskStates.Progress, project: "other"),
            Card("integrated", TaskStates.AutoReview) with
            {
                Integration = new TaskIntegrationStatus { Status = IntegrationStatuses.Integrated },
            },
        };

        var set = OverlapComparisonSet.ForProject(cards, Project, OverlapWindows.InFlight, TaskScopePrediction.Predict);

        Assert.Equal(["progress"], set.Running.Select(r => r.TaskId));
        Assert.Empty(set.InFlight);
        Assert.Equal([Path.Combine(progress.FolderPath, "task.json")], Reads());

        // Under the running window a review card cannot block, so it is never read either.
        var review = Card("review-only", TaskStates.AutoReview);
        Assert.Empty(OverlapComparisonSet.ForProject([review], Project, OverlapWindows.Running, TaskScopePrediction.Predict).Running);
        Assert.Empty(Reads());
    }

    [Fact]
    public void Each_in_flight_task_json_is_read_at_most_once_and_not_again_while_unchanged()
    {
        Observe();
        var cards = Enumerable.Range(0, 10).Select(i => Card($"progress-{i}", TaskStates.Progress))
            .Concat(Enumerable.Range(0, 10).Select(i => Card($"review-{i}", TaskStates.AutoReview)))
            .Concat(Enumerable.Range(0, 10).Select(i => Card($"human-{i}", TaskStates.HumanReview)))
            .Concat(Enumerable.Range(0, 10).Select(i => MergeRound(Card($"round-{i}", TaskStates.Ready))))
            .ToArray();
        var files = cards.Select(card => Path.Combine(card.FolderPath, "task.json")).Order().ToArray();

        var set = OverlapComparisonSet.ForProject(cards, Project, OverlapWindows.InFlight, TaskScopePrediction.Predict);

        Assert.Equal(10, set.Running.Count);
        Assert.Equal(30, set.InFlight.Count);
        Assert.Equal(files, Reads().Order());

        var again = OverlapComparisonSet.ForProject(cards, Project, OverlapWindows.InFlight, TaskScopePrediction.Predict);
        Assert.Equal(set.Running.Select(r => r.TaskId), again.Running.Select(r => r.TaskId));
        Assert.Equal(set.InFlight.Select(r => r.TaskId), again.InFlight.Select(r => r.TaskId));
        Assert.Equal(30, OverlapComparisonSet.Collect(cards, Project,
            set.Running.Select(r => r.TaskId).ToHashSet(StringComparer.OrdinalIgnoreCase), TaskScopePrediction.Predict).Count);
        Assert.Empty(Reads());

        // A changed file is read again, and only that file.
        var touched = Path.Combine(cards[0].FolderPath, "task.json");
        File.SetLastWriteTimeUtc(touched, File.GetLastWriteTimeUtc(touched).AddSeconds(5));
        Assert.Equal(10, OverlapComparisonSet.ForProject(cards, Project, OverlapWindows.InFlight, TaskScopePrediction.Predict).Running.Count);
        Assert.Equal([touched], Reads());
    }

    [Fact]
    public void A_lane_move_or_a_removed_folder_ends_the_block_even_after_a_cached_read()
    {
        var moved = Card("moved", TaskStates.AutoReview);
        var removed = Card("removed", TaskStates.HumanReview);
        var stale = Card("stale", TaskStates.Progress, persisted: TaskStates.Completed);
        var cards = new[] { moved, removed, stale };

        var before = OverlapComparisonSet.ForProject(cards, Project, OverlapWindows.InFlight, TaskScopePrediction.Predict);
        Assert.Empty(before.Running);
        Assert.Equal(["moved", "removed"], before.InFlight.Select(r => r.TaskId));

        // Same length and a new stamp: the lane changed in place.
        var file = Path.Combine(moved.FolderPath, "task.json");
        var stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, File.ReadAllText(file).Replace(TaskStates.AutoReview, "4-auto-reviex"));
        File.SetLastWriteTimeUtc(file, stamp.AddSeconds(1));
        Directory.Delete(removed.FolderPath, recursive: true);

        var after = OverlapComparisonSet.ForProject(cards, Project, OverlapWindows.InFlight, TaskScopePrediction.Predict);
        Assert.Empty(after.Running);
        Assert.Empty(after.InFlight);
        Assert.False(OverlapComparisonSet.IsInFlight(moved));
        Assert.False(OverlapComparisonSet.IsInFlight(removed));
    }

    [Theory]
    [InlineData("{\"state\":null}", false)]
    [InlineData("{\"state\":3}", false)]
    [InlineData("{\"other\":1}", true)]
    [InlineData("﻿{\"state\":\"3-progress\"}", true)]
    [InlineData("{\"state\":\"3-progress\"", false)]
    [InlineData("{\"state\":\"3-progress\"} trailing", false)]
    [InlineData("", false)]
    public void Only_a_matching_or_absent_persisted_state_is_current(string json, bool current)
    {
        var card = Card("card", TaskStates.Progress);
        File.WriteAllText(Path.Combine(card.FolderPath, "task.json"), json);
        Assert.Equal(current, OverlapComparisonSet.IsCurrentCard(card));
    }

    [Fact]
    public void The_capacity_overlap_semantics_hold_against_a_shared_comparison_set()
    {
        var builds = new StrongBox<int>();
        OverlapComparisonSet.BuildProbe.Value = builds;
        try
        {
            var running = Card("running", TaskStates.Progress);
            var ready = Enumerable.Range(0, 5).Select(i => Card($"ready-{i}", TaskStates.Ready) with
            {
                Commits = [], Title = i % 2 == 0 ? "backend/Features/Runner/shared.cs" : $"docs/other-{i}.md",
            }).ToArray();
            var settings = new ProjectSettings { DispatchOverlapWindow = OverlapWindows.InFlight };
            var integration = new Dictionary<string, TaskIntegrationStatus>();
            var all = ready.Append(running).ToArray();

            var comparison = AgentStudio.Operator.CapacityClaimability.Comparison(Project, settings, all, integration);
            var shared = ready.Select(card => AgentStudio.Operator.CapacityClaimability.Overlap(card, settings, comparison)?.Reason).ToArray();
            Assert.Equal(1, builds.Value);
            var perCard = ready.Select(card => AgentStudio.Operator.CapacityClaimability.Overlap(card, settings, all, integration)?.Reason).ToArray();

            Assert.Equal(perCard, shared);
            Assert.Equal([true, false, true, false, true], shared.Select(reason => reason is not null));
        }
        finally { OverlapComparisonSet.BuildProbe.Value = null; }
    }
}
