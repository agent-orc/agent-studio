using AgentStudio.Git;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static AgentStudio.Tests.WorktreeRepositorySeed;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4784: every commit Studio writes for a project names the project's
/// human co-author in one <c>Co-authored-by</c> trailer. Author and committer
/// stay the agent identities; an empty setting adds nothing.
/// </summary>
public sealed class GitCommitCoAuthorTests : IDisposable
{
    private const string Trailer = "Co-authored-by: Robin Owner <4242+robin@users.noreply.github.com>";
    private static readonly CommitCoAuthor Robin = new("Robin Owner", "4242+robin@users.noreply.github.com");
    private readonly TempWorkspace _workspace = new("git-commit-co-author");

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Integration_merge_carries_the_trailer_once_and_keeps_the_identity()
    {
        var repo = SeedTaskBranch("merge");
        var (git, _) = Build(repo, Robin);

        var result = git.MergeBranchIntoIntegration(repo, "task/1", "develop",
            mergeSubject: "Integrate EXA-1: Task work");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Equal("Integrate EXA-1: Task work\n\n" + Trailer, Message(repo, "develop"));
        Assert.Equal("test <test@example.com>", RunGit(repo, "log -1 --format=\"%an <%ae>\" develop").Out.Trim());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Integration_merge_without_a_setting_keeps_the_message_unchanged()
    {
        var repo = SeedTaskBranch("plain");
        var (git, _) = Build(repo, null);

        var named = git.MergeBranchIntoIntegration(repo, "task/1", "develop", mergeSubject: "Integrate EXA-1: Task work");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, named.Outcome);
        Assert.Equal("Integrate EXA-1: Task work", Message(repo, "develop"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Integration_merge_without_a_subject_gets_one_so_the_trailer_has_a_message()
    {
        var repo = SeedTaskBranch("no-subject");
        var (git, _) = Build(repo, Robin);

        var result = git.MergeBranchIntoIntegration(repo, "task/1", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Equal("Merge task/1\n\n" + Trailer, Message(repo, "develop"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Net_change_commit_extends_its_trailer_block_with_the_co_author()
    {
        var repo = SeedTaskBranch("net-change");
        RunGit(repo, "checkout -q develop");
        Write(repo, "d1.txt", "first integration change");
        RunGit(repo, "checkout -q task/1");
        Assert.Equal(0, RunGit(repo, "merge -q --no-ff --no-edit develop").Code);
        RunGit(repo, "checkout -q develop");
        Write(repo, "d2.txt", "second integration change");
        var (git, _) = Build(repo, Robin);

        var result = git.MergeBranchIntoIntegration(repo, "task/1", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.MergedAfterRebase, result.Outcome);
        var message = Message(repo, "develop");
        Assert.StartsWith("Integrate net change from ", message);
        Assert.EndsWith("\nAgent-Studio-Net-Change-Of: " + RunGit(repo, "rev-parse task/1").Out.Trim() + "\n" + Trailer, message);
        Assert.Equal("Robin Owner <4242+robin@users.noreply.github.com>",
            RunGit(repo, "log -1 --format=%(trailers:key=Co-authored-by,valueonly) develop").Out.Trim());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Train_commit_in_a_linked_worktree_resolves_the_project_and_carries_the_trailer()
    {
        var repo = SeedTaskBranch("train");
        var (git, _) = Build(repo, Robin);
        var worktree = _workspace.Combine("train-worktree");
        Assert.Equal(0, RunGit(repo, $"worktree add -q --detach \"{worktree}\" develop").Code);
        var baseSha = RunGit(repo, "rev-parse develop").Out.Trim();
        var delivery = RunGit(repo, "rev-parse task/1").Out.Trim();

        var merged = git.VirtualMerge(worktree, baseSha, delivery, "Post-merge train: EXA-1");

        Assert.NotNull(merged.Sha);
        Assert.Equal("Post-merge train: EXA-1\n\n" + Trailer, Message(repo, merged.Sha!));
        Assert.Equal("Agent Studio <agent-studio@users.noreply.github.com>",
            RunGit(repo, $"log -1 --format=\"%cn <%ce>\" {merged.Sha}").Out.Trim());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Document_commit_carries_the_trailer_unless_the_studio_identity_is_that_person()
    {
        var repo = CopySeedTo(_workspace.Combine("docs"));
        var (git, settings) = Build(repo, Robin);
        File.WriteAllText(Path.Combine(repo, "decision.md"), "decided");

        var committed = git.CommitPaths(repo, "docs: record decision", ["decision.md"]);

        Assert.True(committed.Success, committed.Error);
        Assert.Equal("docs: record decision\n\n" + Trailer, Message(repo, "HEAD"));
        Assert.Equal("Agent Studio <studio@agent-studio.invalid>",
            RunGit(repo, "log -1 --format=\"%an <%ae>\" HEAD").Out.Trim());

        settings.SetCommitCoAuthor("Fixture", new CommitCoAuthor("Studio", "STUDIO@agent-studio.invalid"));
        File.WriteAllText(Path.Combine(repo, "decision.md"), "revised");
        Assert.True(git.CommitPaths(repo, "docs: revise decision", ["decision.md"]).Success);
        Assert.Equal("docs: revise decision", Message(repo, "HEAD"));
    }

    [Fact]
    public void Wiki_model_attribution_skips_the_human_co_author()
    {
        var repo = CopySeedTo(_workspace.Combine("wiki-model"));
        var (git, _) = Build(repo, Robin);
        File.WriteAllText(Path.Combine(repo, "page.md"), "page");
        Assert.True(git.CommitPaths(repo, "docs: page\n\nCo-authored-by: Claude <noreply@anthropic.com>", ["page.md"]).Success);
        File.WriteAllText(Path.Combine(repo, "human.md"), "human");
        Assert.True(git.CommitPaths(repo, "docs: human page", ["human.md"]).Success);

        Assert.Equal("Claude", git.GetLatestModelForPath(repo, "page.md"));
        Assert.Null(git.GetLatestModelForPath(repo, "human.md"));
    }

    private string SeedTaskBranch(string name)
    {
        var repo = CopySeedTo(_workspace.Combine(name));
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/1");
        Write(repo, "task.txt", "task work");
        RunGit(repo, "checkout -q develop");
        return repo;
    }

    private static void Write(string repo, string file, string content)
    {
        File.WriteAllText(Path.Combine(repo, file), content);
        RunGit(repo, "add -A");
        Assert.Equal(0, RunGit(repo, $"commit -q -m \"add {file}\"").Code);
    }

    private static string Message(string repo, string revision)
        => RunGit(repo, $"log -1 --format=%B {revision}").Out.TrimEnd('\n');

    private (GitService Git, ProjectSettingsService Settings) Build(string repo, CommitCoAuthor? coAuthor)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace.Combine($"settings-{Guid.NewGuid():N}"),
            ["WatchPaths:0:Name"] = "Fixture",
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
            ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
        }).Build();
        Directory.CreateDirectory(config["TaskRepository"]!);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetCommitCoAuthor("Fixture", coAuthor);
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return (new GitService(NullLogger<GitService>.Instance, scanner, config, projectSettings: settings), settings);
    }
}
