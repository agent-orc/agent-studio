using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-3061: the integration role publishes an accepted, fenced result to the
/// integration ref with a real Git remote, never with force.
/// </summary>
public sealed class IntegrationPublisherTests : IDisposable
{
    private readonly TempWorkspace _workspace = new("agent-runner-integration");
    private readonly List<string> _log = [];

    [Fact]
    public async Task Fast_forward_publishes_the_result_and_a_repeat_reports_it_contained()
    {
        var (origin, work) = await RepositoryAsync();
        var result = await CommitAsync(work, "feature.txt", "feature", "Feature");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/one");

        var published = await IntegrationPublisher.PublishAsync(
            Command(origin, "refs/heads/develop", "refs/heads/results/one", result), 1, Path.Combine(_workspace.Path, "state"), _log.Add, default);

        Assert.Equal(IntegrationOutcomeKinds.Integrated, published.Outcome);
        Assert.Equal(result, published.IntegratedSha);
        Assert.Equal(result, await RevParseAsync(origin, "refs/heads/develop"));
        var repeat = await IntegrationPublisher.PublishAsync(
            Command(origin, "refs/heads/develop", "refs/heads/results/one", result), 2, Path.Combine(_workspace.Path, "state"), _log.Add, default);
        Assert.Equal(IntegrationOutcomeKinds.AlreadyIntegrated, repeat.Outcome);
        Assert.False(Directory.EnumerateFileSystemEntries(Path.Combine(_workspace.Path, "state")).Any());
    }

    [Fact]
    public async Task A_moved_integration_ref_is_merged_and_a_conflict_is_reported_without_a_push()
    {
        var (origin, work) = await RepositoryAsync();
        var baseSha = await RevParseAsync(work, "HEAD");
        var result = await CommitAsync(work, "feature.txt", "feature", "Feature");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/two");
        await Git(work, "checkout", "-q", "--detach", baseSha);
        await CommitAsync(work, "other.txt", "other", "Other work");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/develop");
        var moved = await RevParseAsync(origin, "refs/heads/develop");

        var merged = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/two", result), 1, Path.Combine(_workspace.Path, "state"), _log.Add, default);

        Assert.Equal(IntegrationOutcomeKinds.Integrated, merged.Outcome);
        var tip = await RevParseAsync(origin, "refs/heads/develop");
        Assert.Equal(tip, merged.IntegratedSha);
        Assert.True((await Run(origin, "merge-base", "--is-ancestor", result, tip)).Success);
        Assert.True((await Run(origin, "merge-base", "--is-ancestor", moved, tip)).Success);

        await Git(work, "checkout", "-q", "--detach", baseSha);
        var conflicting = await CommitAsync(work, "feature.txt", "conflict", "Conflicting");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/three");
        var conflict = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/three", conflicting), 1, Path.Combine(_workspace.Path, "state"), _log.Add, default);

        Assert.Equal(IntegrationOutcomeKinds.Conflict, conflict.Outcome);
        Assert.Null(conflict.IntegratedSha);
        Assert.Equal(tip, await RevParseAsync(origin, "refs/heads/develop"));
    }

    [Fact]
    public async Task A_merged_integration_carries_the_project_co_author_and_keeps_the_integration_identity()
    {
        var (origin, work) = await RepositoryAsync();
        var baseSha = await RevParseAsync(work, "HEAD");
        var result = await CommitAsync(work, "feature.txt", "feature", "Feature");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/co");
        await Git(work, "checkout", "-q", "--detach", baseSha);
        await CommitAsync(work, "other.txt", "other", "Other work");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/develop");

        var merged = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/co", result) with
            {
                CommitCoAuthor = new CommitCoAuthor("Robin Owner", "4242+robin@users.noreply.github.com"),
            }, 1, Path.Combine(_workspace.Path, "state"), _log.Add, default);

        Assert.Equal(IntegrationOutcomeKinds.Integrated, merged.Outcome);
        var tip = await RevParseAsync(origin, "refs/heads/develop");
        Assert.Equal("Agent Studio Integration <integration@agent-studio.invalid>",
            (await Run(origin, "log", "-1", "--format=%an <%ae>", tip)).StdOut.Trim());
        Assert.Equal("Robin Owner <4242+robin@users.noreply.github.com>",
            (await Run(origin, "log", "-1", "--format=%(trailers:key=Co-authored-by,valueonly)", tip)).StdOut.Trim());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_line_stop_holds_an_unrelated_delivery_and_allows_its_repair()
    {
        var (origin, work) = await RepositoryAsync();
        var baseSha = await RevParseAsync(work, "HEAD");
        var result = await CommitAsync(work, "unrelated.txt", "unrelated", "Delivery");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/stopped");
        var state = PostMergeProjectState.Empty("project") with
        {
            LineStop = "Base suite failed twice",
            Incidents = [new("fingerprint", "repair", "FixForward", DateTimeOffset.UnixEpoch,
                null, null, ["Base.Test"], [])],
        };
        var command = Command(origin, "develop", "refs/heads/results/stopped", result);
        var blocked = await IntegrationPublisher.PublishAsync(command, 1, Path.Combine(_workspace.Path, "state"),
            _log.Add, default, state);
        Assert.Equal(IntegrationOutcomeKinds.BlockedFailingArea, blocked.Outcome);
        Assert.Contains("Base suite failed twice", blocked.Detail);
        Assert.Equal(baseSha, await RevParseAsync(origin, "refs/heads/develop"));
        var repair = await IntegrationPublisher.PublishAsync(command with { TaskId = "repair" }, 2,
            Path.Combine(_workspace.Path, "state"), _log.Add, default, state);
        Assert.Equal(IntegrationOutcomeKinds.Integrated, repair.Outcome);
    }

    [Fact]
    public async Task A_result_ref_that_names_another_sha_is_refused()
    {
        var (origin, work) = await RepositoryAsync();
        await CommitAsync(work, "feature.txt", "feature", "Feature");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/four");

        var refused = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/four", new string('9', 40)),
            1, Path.Combine(_workspace.Path, "state"), _log.Add, default);

        Assert.Equal(IntegrationOutcomeKinds.Failed, refused.Outcome);
        Assert.NotEqual(new string('9', 40), await RevParseAsync(origin, "refs/heads/develop"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task HeldQuarantineHoldsItsCoveringFolderWithGreenDevelopAndAllowsUnrelatedAndExemptCards()
    {
        var (origin, work) = await RepositoryAsync();
        var baseSha = await RevParseAsync(work, "HEAD");
        var overlapping = await CommitAsync(work, "backend/Features/Pipeline/PostMerge/Changed.cs", "broken area", "Overlapping");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/overlap");
        var red = PostMergeProjectState.Empty("prj") with
        {
            Quarantines = [new("quarantine-one", "Product.Tests.Isolated", "repair", DateOnly.MaxValue, null,
                "confirmed twice", "held", "system:post-merge", DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue,
                "fingerprint", [], ["backend/Features/Pipeline/PostMerge"])
                { AttributedRevertCardId = "revert", OwnerExemptCardIds = ["exempt"] }],
        };

        var blocked = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/overlap", overlapping), 1,
            Path.Combine(_workspace.Path, "state"), _log.Add, default, red);
        Assert.Equal(IntegrationOutcomeKinds.BlockedFailingArea, blocked.Outcome);
        Assert.Contains("quarantine-one", blocked.Detail);
        Assert.Contains("Product.Tests.Isolated", blocked.Detail);
        Assert.Contains("backend/Features/Pipeline/PostMerge", blocked.Detail);
        Assert.Equal(baseSha, await RevParseAsync(origin, "refs/heads/develop"));

        await Git(work, "checkout", "-q", "--detach", baseSha);
        var unrelated = await CommitAsync(work, "frontend/safe.ts", "safe", "Unrelated");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/results/unrelated");
        var published = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/unrelated", unrelated), 2,
            Path.Combine(_workspace.Path, "state"), _log.Add, default, red);
        Assert.Equal(IntegrationOutcomeKinds.Integrated, published.Outcome);

        var repair = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/overlap", overlapping) with { TaskId = "repair" }, 3,
            Path.Combine(_workspace.Path, "state"), _log.Add, default, red);
        Assert.Equal(IntegrationOutcomeKinds.Integrated, repair.Outcome);
    }

    [Fact]
    public async Task Runtime_content_cannot_publish_without_a_deployed_reader_receipt()
    {
        var (origin, work) = await RepositoryAsync();
        var baseline = await RevParseAsync(origin, "refs/heads/develop");
        var result = await CommitAsync(work, RuntimeAssetContracts.ReviewPath, "[]", "Review policy");
        await Git(work, "push", origin, "HEAD:refs/heads/results/review-policy");

        var held = await IntegrationPublisher.PublishAsync(
            Command(origin, "develop", "refs/heads/results/review-policy", result), 1,
            Path.Combine(_workspace.Path, "state"), _log.Add, default);

        Assert.Equal(IntegrationOutcomeKinds.RuntimeCompatibilityHeld, held.Outcome);
        Assert.Contains("runtime-compatibility-unavailable", held.Detail);
        Assert.Equal(baseline, await RevParseAsync(origin, "refs/heads/develop"));
        Assert.Equal(result, await RevParseAsync(origin, "refs/heads/results/review-policy"));
    }

    private static IntegrationCommandDto Command(
        string origin, string integrationRef, string resultRef, string resultSha)
        => new("int_test", "prj", "tsk", "orch", "run", "review", "repo", origin, integrationRef,
            resultRef, resultSha, IntegrationCommandStates.Leased, 1, DateTime.UnixEpoch, DateTime.UnixEpoch);

    private async Task<(string Origin, string Work)> RepositoryAsync()
    {
        var origin = Path.Combine(_workspace.Path, "origin.git");
        var work = Path.Combine(_workspace.Path, "work");
        Directory.CreateDirectory(origin);
        Directory.CreateDirectory(work);
        await Git(origin, "init", "-q", "--bare");
        await Git(work, "init", "-q");
        await CommitAsync(work, "README.md", "base", "Base");
        await Git(work, "push", "-q", origin, "HEAD:refs/heads/develop");
        return (origin, work);
    }

    private static async Task<string> CommitAsync(string work, string file, string content, string message)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(work, file))!);
        await File.WriteAllTextAsync(Path.Combine(work, file), content + "\n");
        await Git(work, "add", file);
        await Git(work, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "-m", message);
        return await RevParseAsync(work, "HEAD");
    }

    private static async Task<string> RevParseAsync(string directory, string revision)
        => (await Run(directory, "rev-parse", revision)).StdOut.Trim();

    private static async Task Git(string directory, params string[] args)
    {
        var result = await Run(directory, args);
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr}");
    }

    private static Task<ProcessResult> Run(string directory, params string[] args)
        => ProcessRunner.RunAsync("git", args, directory, ct: CancellationToken.None);

    public void Dispose() => _workspace.Dispose();
}
