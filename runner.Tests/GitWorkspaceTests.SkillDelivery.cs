using Xunit;

namespace AgentRunner.Tests;

public sealed partial class GitWorkspaceTests
{
    private const string OwnFile = "backend/Own.cs";
    private const string ForeignFile = "frontend/src/foreign.scss";

    [Theory]
    [InlineData("--ff-only")]
    [InlineData("--no-ff")]
    [InlineData("--no-commit")]
    public async Task Skill_delivery_paths_leave_out_files_of_a_newer_integration_branch(string merge)
    {
        var workspace = await PrepareSkillWorkspaceAsync();
        if (merge != "--ff-only")
            await CommitFileAsync(workspace.RepoPath, OwnFile, "// own", "own change");
        await PublishRemoteCommitAsync("main", "README.md", "foreign edit", "foreign edit");
        await PublishRemoteCommitAsync("main", ForeignFile, ".foreign {}", "foreign file");
        await MergeAsync(workspace, merge, "origin/main");
        if (merge == "--ff-only")
            await CommitFileAsync(workspace.RepoPath, OwnFile, "// own", "own change");
        var openMerge = await RunGitAsync(workspace.RepoPath, "rev-parse", "--verify", "--quiet", "MERGE_HEAD");
        Assert.Equal(merge == "--no-commit", openMerge.Success);

        Assert.Equal([OwnFile], await SkillPathsAsync(workspace));
    }

    [Fact]
    public async Task Skill_delivery_paths_keep_a_file_both_sides_changed_until_it_equals_the_integration_branch()
    {
        var workspace = await PrepareSkillWorkspaceAsync();
        await PublishRemoteCommitAsync("main", ForeignFile, ".foreign {}", "foreign file");
        await MergeAsync(workspace, "--ff-only", "origin/main");
        var file = Path.Combine(workspace.RepoPath, ForeignFile);

        await File.WriteAllTextAsync(file, ".own {}");
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "untracked.txt"), "own");
        Assert.Equal([ForeignFile, "untracked.txt"], await SkillPathsAsync(workspace));

        await File.WriteAllTextAsync(file, ".foreign {}");
        Assert.Equal(["untracked.txt"], await SkillPathsAsync(workspace));
    }

    [Fact]
    public async Task Skill_delivery_paths_use_the_run_base_alone_without_a_tracking_ref()
    {
        var workspace = await PrepareSkillWorkspaceAsync();
        await PublishRemoteCommitAsync("main", ForeignFile, ".foreign {}", "foreign file");
        await MergeAsync(workspace, "--ff-only", "origin/main");
        await CommitFileAsync(workspace.RepoPath, OwnFile, "// own", "own change");
        await GitAsync(workspace.RepoPath, "update-ref", "-d", "refs/remotes/origin/main");

        Assert.Equal([OwnFile, ForeignFile], await SkillPathsAsync(workspace));
    }

    [Fact]
    public async Task Skill_delivery_paths_count_an_open_merge_from_outside_the_integration_branch()
    {
        var workspace = await PrepareSkillWorkspaceAsync();
        await GitAsync(_origin, "branch", "side", "main");
        await PublishRemoteCommitAsync("side", ForeignFile, ".side {}", "side file");
        await MergeAsync(workspace, "--no-commit", "origin/side");

        Assert.Equal([ForeignFile], await SkillPathsAsync(workspace));
    }

    private async Task<GitWorkspace> PrepareSkillWorkspaceAsync()
    {
        await SeedOriginAsync();
        var workspace = new GitWorkspace(PreflightOptions(), "SKILL-PATHS", _ => { }, "PROJ-A", _origin);
        await workspace.PrepareAsync(CancellationToken.None);
        return workspace;
    }

    private static async Task MergeAsync(GitWorkspace workspace, string mode, string source)
    {
        await GitAsync(workspace.RepoPath, "fetch", "origin", "+refs/heads/*:refs/remotes/origin/*");
        string[] merge = mode == "--no-commit" ? ["merge", "--no-ff", mode, source] : ["merge", mode, source];
        await GitAsync(workspace.RepoPath,
            ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", .. merge]);
    }

    private static async Task<string[]> SkillPathsAsync(GitWorkspace workspace)
        => (await workspace.ReadSkillDeliveryPathsAsync(workspace.BaseSha!, CancellationToken.None))
            .Order(StringComparer.Ordinal).ToArray();
}
