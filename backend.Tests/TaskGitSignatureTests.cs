using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskGitSignatureTests
{
    [Fact]
    public void RepeatedReadsReuseTheComputedSignature()
    {
        var task = new TaskInfo { Commits = [new TaskCommitInfo { Sha = "abc123" }] };
        var signature = TaskGitSignature.For(task);

        // Computing the hex digest produces a new string on every call.
        Assert.Same(signature, TaskGitSignature.For(task));
        Assert.Same(signature, TaskGitSignature.For(task));
    }

    [Fact]
    public void SignatureMatchesThePersistedFormat()
    {
        var task = new TaskInfo
        {
            Id = "card",
            TaskKey = "project/card",
            WatchPath = "/repo",
            FolderPath = "/tasks/card",
        };

        Assert.Equal("207FAF2D6F72EFC5443B1A79BCD4647B87EE8274CDBE88958EEAED1D8B21E8F3",
            TaskGitSignature.For(task));
        Assert.Equal(TaskGitSignature.For(task), TaskGitSignature.For(task with { Title = "Renamed" }));
    }

    [Fact]
    public void ChangingEachGitFactChangesTheSignature()
    {
        var task = new TaskInfo { Id = "card", TaskKey = "project/card" };
        var signature = TaskGitSignature.For(task);
        var commit = new TaskCommitInfo { Sha = "abc123" };
        var versions = new (string Field, TaskInfo Snapshot)[]
        {
            (nameof(TaskInfo.Id), task with { Id = "moved-card" }),
            (nameof(TaskInfo.TaskKey), task with { TaskKey = "project/moved-card" }),
            (nameof(TaskInfo.State), task with { State = TaskStates.AutoReview }),
            (nameof(TaskInfo.WatchPath), task with { WatchPath = "/repo" }),
            (nameof(TaskInfo.FolderPath), task with { FolderPath = "/tasks/card" }),
            (nameof(TaskInfo.IntegrationBranch), task with { IntegrationBranch = "refs/heads/main" }),
            (nameof(TaskInfo.NoBranchExpected), task with { NoBranchExpected = true }),
            (nameof(TaskInfo.Commits), task with { Commits = [commit] }),
            (nameof(TaskInfo.Commit), task with { Commit = commit }),
            (nameof(TaskInfo.IntegrationRecords), task with { IntegrationRecords = [new() { Id = "accepted" }] }),
            (nameof(TaskInfo.Provenance), task with { Provenance = new TaskProvenance { Branch = "task/card" } }),
        };

        foreach (var (field, snapshot) in versions)
            Assert.True(signature != TaskGitSignature.For(snapshot), $"Changing {field} should change the signature.");

        Assert.Same(signature, TaskGitSignature.For(task));
    }
}
