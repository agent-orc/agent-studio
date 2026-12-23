using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5334: a review whose worker is relaunched resumes from its checkpoint
/// in the kept workspace and ends with the verdict of an uninterrupted review.
/// Own port range 27100-27129 so the class runs beside the other split classes.
/// </summary>
public sealed class RemoteReviewWorkspaceResumeTests : RemoteReviewWorkspaceTests
{
    // A checkpoint exists only once a step completed; a worker that dies
    // after the preparation and before the first step starts the plan anew.
    [Theory]
    [InlineData("verify-1")]
    [InlineData("aspect-1")]
    public async Task Resumed_attempt_with_preparation_reports_each_step_once(string stopAfter)
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var fakeCodex = await PassingCodexAsync("resume-preparation-codex.sh", null);
        var preparation = new ReviewPreparationCommandDto("prepare-1", PosixShell.RequirePath(),
            ["-c", "printf prepared"]);
        ReviewCommandDto[] commands =
        [
            new("verify-1", "build-tests", PosixShell.RequirePath(), ["-c", "exit 0"]),
            new("verify-2", "build-tests", PosixShell.RequirePath(), ["-c", "exit 0"]),
            AspectCommand("aspect-1"),
            AspectCommand("aspect-2"),
        ];
        RemoteReviewWorkspace CreateWorkspace() => Workspace("attempt-resume-preparation", sha, commands, 27100,
            integrationRef: "refs/heads/main", preparation: [preparation], codexCliBin: fakeCodex,
            reviewAspectParallelism: 1, deliveryRange: new(sha)).Workspace;
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(null!, default);
        ReviewExecutionCheckpoint? saved = null;
        await Assert.ThrowsAsync<StopAfterCheckpointException>(() => workspace.ExecutePlanAsync(
            default, resume: null, checkpoint: (progress, _) =>
            {
                saved = progress;
                if (progress.CompletedStepIds.Contains(stopAfter)) throw new StopAfterCheckpointException();
                return Task.CompletedTask;
            }));
        Assert.Contains(saved!.Commands!, item => item.Phase == "preparation" && item.StepId == "prepare-1");

        var restarted = CreateWorkspace();
        await restarted.AdoptPreparedAsync(default, relaunched: true);
        var evidence = await restarted.ExecutePlanAsync(default, saved, checkpoint: null);

        Assert.Equal("Pass", evidence.Outcome);
        var keys = evidence.Commands.Select(item => $"{item.Phase}|{item.WorkspaceRole}|{item.StepId}").ToArray();
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Single(evidence.Commands, item => item.Phase == "preparation" && item.StepId == "prepare-1");
        Assert.Equal(evidence.Artifacts.Count, evidence.Artifacts.Select(item => item.Name).Distinct().Count());
        Assert.Equal(["build-tests", "build-tests", "aspect-1", "aspect-2"], evidence.Verdicts.Select(item => item.Aspect));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Relaunched_worker_measures_a_baseline_over_the_worktree_its_predecessor_left()
    {
        if (OperatingSystem.IsWindows()) return;
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        ReviewCommandDto[] commands =
        [
            new("verify-1", "build-tests", PosixShell.RequirePath(), ["-c", "exit 0"]),
            BaselineCommand("if grep -q subject product.txt; then "
                + "printf '  Failed Product.NewFailure [1 ms]\\n'; exit 1; fi; exit 0"),
        ];
        RemoteReviewWorkspace CreateWorkspace() => Workspace("attempt-resume-baseline", subjectSha, commands, 27110,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main").Workspace;
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(null!, default);
        ReviewExecutionCheckpoint? afterFirstStep = null;
        var uninterrupted = await workspace.ExecutePlanAsync(default, resume: null, checkpoint: (progress, _) =>
        {
            afterFirstStep ??= progress;
            return Task.CompletedTask;
        });
        Assert.Equal("ProductFailure", uninterrupted.Outcome);
        Assert.Equal(["verify-1"], afterFirstStep!.CompletedStepIds);

        // The worker died during verify-2's baseline run: its worktree stays
        // and no baseline result reached the cache.
        var role = Assert.Single(uninterrupted.Commands, item => item.StepId == "verify-2"
            && item.Phase == "verification" && item.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)).WorkspaceRole;
        var leftover = Path.Combine(workspace.AttemptRoot, role);
        if (!Directory.Exists(leftover))
            Assert.True((await GitAsync(workspace.RepositoryPath, "worktree", "add", "--detach", leftover, baselineSha)).Success);
        Directory.Delete(workspace.BaselineCacheRoot, recursive: true);

        var restarted = CreateWorkspace();
        await restarted.AdoptPreparedAsync(default, relaunched: true);
        var evidence = await restarted.ExecutePlanAsync(default, afterFirstStep, checkpoint: null);

        Assert.Equal(uninterrupted.Outcome, evidence.Outcome);
        Assert.Single(evidence.Commands, item => item.StepId == "verify-1");
        Assert.Single(evidence.Commands, item => item.StepId == "verify-2" && item.WorkspaceRole == role);
        Assert.Equal(["Product.NewFailure"], Assert.Single(evidence.Commands, item =>
            item is { StepId: "verify-2", Phase: "verification", WorkspaceRole: "candidate" }).NewFailures);
    }

    // legacyCheckpoint: written before the checkpoint held the scoped plan;
    // its carried verdicts still keep their aspects from running again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resumed_scoped_review_keeps_carried_aspects_and_the_previous_finding_prompt(bool legacyCheckpoint)
    {
        if (OperatingSystem.IsWindows()) return;
        var (baselineSha, subjectSha) = await SeedSubjectBranchAsync();
        var prompts = Path.Combine(_root, "scoped-resume-prompts.log");
        var fakeCodex = await PassingCodexAsync("scoped-resume-codex.sh", prompts);
        ReviewCommandDto[] commands = [AspectCommand("aspect-1"), AspectCommand("aspect-2"), AspectCommand("aspect-3")];
        var scoped = new ScopedReviewPlanDto(true, "attempt-previous", baselineSha, baselineSha, 10, ["aspect-3"],
        [
            new("aspect-1", "pass", "verified", "Untouched evidence.", EvidenceChecked: "other.txt"),
            new("aspect-2", "pass", "verified", "Touched evidence.", EvidenceChecked: "product.txt"),
            new("aspect-3", "block", "finding", "Previous problem in product.txt.", EvidenceChecked: "product.txt"),
        ]);
        RemoteReviewWorkspace CreateWorkspace() => Workspace("attempt-resume-scoped", subjectSha, commands, 27120,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main", codexCliBin: fakeCodex,
            reviewAspectParallelism: 1, deliveryRange: new(baselineSha), scopedReview: scoped).Workspace;
        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(null!, default);
        string? persisted = null;
        await Assert.ThrowsAsync<StopAfterCheckpointException>(() => workspace.ExecutePlanAsync(
            default, resume: null, checkpoint: (progress, _) =>
            {
                persisted = JsonSerializer.Serialize(progress, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                throw new StopAfterCheckpointException();
            }));
        var saved = JsonSerializer.Deserialize<ReviewExecutionCheckpoint>(persisted!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        if (legacyCheckpoint) saved = saved with { ScopedCommands = null };
        var first = Assert.Single(saved.Commands!).StepId;

        var restarted = CreateWorkspace();
        await restarted.AdoptPreparedAsync(default, relaunched: true);
        var evidence = await restarted.ExecutePlanAsync(default, saved, checkpoint: null);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3"], evidence.Verdicts.Select(item => item.Aspect));
        Assert.Equal("attempt-previous", evidence.Verdicts[0].CarriedOverFrom);
        Assert.DoesNotContain(evidence.Commands, item => item.StepId == "aspect-1");
        Assert.Equal(2, evidence.Commands.Count);
        var invocations = (await File.ReadAllTextAsync(prompts))
            .Split("\n--- prompt end ---\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, invocations.Length);
        var findingPrompt = Assert.Single(invocations, item => item.Contains("Grade aspect-3.", StringComparison.Ordinal));
        Assert.Contains(first, new[] { "aspect-2", "aspect-3" });
        // The legacy checkpoint cannot restore the prompt of a finding aspect
        // that had not run yet.
        if (!legacyCheckpoint || first == "aspect-3")
            Assert.Contains("Previous finding to verify", findingPrompt, StringComparison.Ordinal);
    }

    private static ReviewCommandDto AspectCommand(string aspect)
        => new(aspect, aspect, "codex", [], TimeoutSeconds: 30, ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: $"Grade {aspect}.", CliType: CliSelection.CodexCli, Model: "gpt-5.4-mini", ThinkingLevel: "high");

    private async Task<string> PassingCodexAsync(string name, string? promptLog)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);
        var capture = promptLog is null
            ? "cat > /dev/null\n"
            : $"cat >> '{promptLog}'\nprintf '\\n--- prompt end ---\\n' >> '{promptLog}'\n";
        await File.WriteAllTextAsync(path, "#!/bin/sh\n" + capture
            + "printf '%s\\n' '{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Checked.\\\\n[[ASPECT_VERDICT: status=pass; summary=Aspect passed.; evidence_checked=delivery diff; missing=none]]\"}}'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
