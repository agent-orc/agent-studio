using System.Text.Json;
using AgentRunner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Gates;
using AgentStudio.Git;
using AgentStudio.Prompts;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ProjectSettings = AgentStudio.Shared.ProjectSettings;
using TaskInfo = AgentStudio.Shared.TaskInfo;
using TaskModes = AgentStudio.Shared.TaskModes;
using TaskStates = AgentStudio.Shared.TaskStates;

namespace AgentRunner.Tests;

/// <summary>
/// Exact-SHA workspaces, agent aspects and review material, isolation between
/// parallel reviews and tool steps, compose disk admission and command watchdogs.
/// </summary>
public sealed partial class RemoteReviewWorkspaceExecutionTests : RemoteReviewWorkspaceTests
{
    private protected override int PortBlock => 0;

    [Fact]
    public async Task Exact_sha_workspace_records_head_tree_commands_environment_and_clean_after()
    {
        var sha = await SeedOriginAsync();
        var (workspace, _) = Workspace(
            "attempt-a", sha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["rev-parse", "HEAD"])],
            24000);

        var prepared = await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(sha, prepared.ActualHead);
        Assert.False(prepared.DirtyBefore);
        Assert.Equal(sha, Assert.Single(evidence.Commands).HeadBefore);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.False(evidence.Workspace.DirtyAfter);
        Assert.Equal("review-attempt-a-f1", evidence.Workspace.ResourceNamespace);
        Assert.Equal("24000", workspace.ProcessEnvironment()["PORT"]);
        Assert.StartsWith(workspace.AttemptRoot, workspace.ProcessEnvironment()["XDG_CACHE_HOME"]);
        var environment = workspace.EnvironmentEvidence();
        Assert.Contains("sha256=", environment.Toolchain["git"], StringComparison.Ordinal);
        Assert.Contains("sha256=", environment.Toolchain["command:verify"], StringComparison.Ordinal);
        Assert.Equal(workspace.BaselineCacheRoot, environment.Isolation["baselineResultCache"]);
        Assert.True(await workspace.CleanupAsync());
        Assert.False(Directory.Exists(workspace.AttemptRoot));
    }

    [Fact]
    public async Task Verdict_marker_quoted_in_green_command_output_does_not_judge_the_command()
    {
        if (OperatingSystem.IsWindows()) return;
        // AGT-3016: `dotnet test` prints AspectRunnerTests theory cases that
        // carry literal sentinels. The command exited 0, so it passes.
        const string testLog =
            "  Passed AgentStudio.Tests.AspectRunnerTests.ParseVerdict(output: \"[[ASPECT_VERDICT: status=concerns; summary=needs wor\"···, expectedStatus: Concerns, expectedSummary: \"needs work\") [< 1 ms]\n"
            + "  Passed AgentStudio.Tests.AspectRunnerTests.PassAspect_JsonTwin_HasNullTag [2 ms]\n"
            + "  Passed AgentStudio.Tests.AspectRunnerTests.Duplicate(output: \"[[ASPECT_VERDICT: status=concerns; summary=needs work; summary=again]]\") [< 1 ms]\n";
        var quoted = Assert.IsType<AspectVerdictMarker>(AspectVerdictMarkerParser.ParseLast(testLog));
        Assert.Equal("concerns", quoted.Status);
        Assert.Equal([AspectVerdictMarkerParser.DuplicateKey], quoted.Malformed);
        var sha = await SeedOriginAsync();
        var logPath = Path.Combine(_root, "aspect-runner-tests.log");
        await File.WriteAllTextAsync(logPath, testLog);
        var (workspace, _) = Workspace(
            "attempt-quoted-marker", sha,
            [new ReviewCommandDto("verify-3", "build-tests", PosixShell.RequirePath(), ["-c", $"cat '{logPath}'"])],
            24024);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(0, Assert.Single(evidence.Commands).ExitCode);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        Assert.Equal(ReviewCommandVerdictPolicy.CommandPassed, verdict.Classification);
        Assert.Equal("command:verify-3", verdict.EvidenceChecked);
        Assert.Equal("Pass", evidence.Outcome);
    }

    [Fact]
    public async Task Agent_aspect_runs_read_only_on_remote_host_and_reports_attributed_evidence()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex.sh");
        await File.WriteAllTextAsync(fakeCodex, """
            #!/bin/sh
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"Looks good.\nREVIEW_FINDING_RECHECK {\"id\":\"test-finding-id\",\"disposition\":\"addressed\",\"evidence\":\"README.md:1\"}\n[[ASPECT_VERDICT: status=pass; summary=Remote aspect inspected the exact subject.]]"}}'
            printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":21,"output_tokens":8,"cached_input_tokens":5}}'
            """.Replace("test-finding-id", "rfi_" + new string('a', 64), StringComparison.Ordinal));
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto(
            "aspect-code-quality",
            "code-quality",
            "codex",
            [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "Inspect the exact result and return the required aspect sentinel.",
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");
        var (workspace, _) = Workspace(
            "attempt-agent-aspect",
            sha,
            [command],
            24100,
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new(sha));

        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        var executed = Assert.Single(evidence.Commands);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("remote", executed.ExecutionLocation);
        Assert.Equal("review-host", executed.HostId);
        Assert.Equal("review-executor", executed.ExecutorId);
        Assert.Equal("attempt-agent-aspect", executed.AttemptId);
        Assert.Equal(ReviewCommandKinds.AgentAspect, executed.ExecutionKind);
        Assert.Equal("gpt-5.4-mini", executed.Model);
        Assert.Equal("high", executed.ThinkingLevel);
        Assert.Equal(16, executed.InputTokens);
        Assert.Equal(8, executed.OutputTokens);
        Assert.Equal(5, executed.CacheReadTokens);
        Assert.True(executed.InputIncludesCached);
        Assert.Contains(evidence.Artifacts, artifact =>
            artifact.Sha256 == executed.StdoutSha256 && artifact.ContentBase64 is not null);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal("pass", verdict.Status);
        var recheck = Assert.Single(verdict.FindingRechecks!);
        Assert.Equal("addressed", recheck.Disposition);
        Assert.Equal("README.md:1", recheck.Evidence);
        Assert.False(evidence.Workspace.DirtyAfter);
    }

    [Theory]
    [InlineData(true, "block")]
    [InlineData(true, "concerns")]
    [InlineData(false, "concerns")]
    public async Task Concept_fit_reads_large_delivery_files_or_reports_infrastructure(bool canRead, string status)
    {
        if (OperatingSystem.IsWindows()) return;
        const string branch = "task/concept-mismatch";
        var largeIndex = new string('x', 520_000) + "<a href='cards.md'>Implementation cards</a>";
        const string cardText = "Combine every slice into one card";
        await SeedSubjectBranchWithFileAsync(branch, "docs/concept/cards.md", cardText);
        var seed = Path.Combine(_root, "seed");
        // This linked file is unchanged relative to the reviewed merge base.
        await GitAsync(seed, "push", "origin", "HEAD:refs/heads/main");
        await File.WriteAllTextAsync(Path.Combine(seed, "docs/concept/index.html"), largeIndex);
        await File.WriteAllTextAsync(Path.Combine(seed, "docs/concept/workbench.json"), "{\"implementationTasks\":[\"cards.md\"]}");
        await GitAsync(seed, "add", "docs/concept");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "add linked data");
        await GitAsync(seed, "push", "origin", branch);
        var subjectSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        var capturedPrompt = Path.Combine(_root, "concept-review-prompt.txt");
        var fakeCodex = Path.Combine(_root, "fake-concept-review.sh");
        // Follow the frozen snapshot instructions if they reach the CLI.
        const string legacyPrompt = """
            # Aspect review: concept fit

            Review the delivered Concept Dossier against the current task brief. This is a
            read-only content review. The brief below is `prompt.md` as frozen in the
            ReviewSubject. The published Dossier snapshot below contains the index and its
            linked files after delivery. Judge completeness against that snapshot.

            Check each requirement the brief actually makes:

            - Every open decision has a stated recommendation.

            If the exact Dossier content is absent or truncated so a required check cannot
            be made, return `concerns` and name the missing evidence. Do not claim a pass.

            ## Project and card

            ## Current brief (`prompt.md`)

            Use one card per independently reviewable slice.

            ## Published Dossier

            docs/concept/index.html: linked file is missing.

            End with `[[TASK_DONE]]` on its own line. Do not edit files or run tools.
            """;
        var denied = canRead ? "" : "Read denied";
        var finding = status == "block" ? "Implementation cards contradict the brief."
            : "The Dossier specifies no retry when review material is unavailable.";
        await File.WriteAllTextAsync(fakeCodex, $$$"""
            #!/bin/sh
            cat > '{{{capturedPrompt}}}'
            if grep -Eq 'Do not edit files or run tools|name the missing evidence|Judge completeness against that snapshot' '{{{capturedPrompt}}}' ||
               ! grep -q 'classification=ReviewMaterialUnavailable' '{{{capturedPrompt}}}'; then
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=concerns; summary=The published Dossier snapshot is incomplete.; missing=Full index.html]]"}}'
            elif [ -n '{{{denied}}}' ]; then
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=concerns; classification=ReviewMaterialUnavailable; summary=Read denied.; missing=docs/concept/index.html]]"}}'
            elif grep -q 'one card per independently reviewable slice' '{{{capturedPrompt}}}' &&
               test "$(wc -c < docs/concept/index.html)" -eq {{{largeIndex.Length}}} &&
               grep -q "href='cards.md'" docs/concept/index.html &&
               grep -q 'cards.md' docs/concept/workbench.json &&
               grep -q 'Combine every slice into one card' docs/concept/cards.md; then
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"The Dossier contradicts the brief.\n[[ASPECT_VERDICT: status={{{status}}}; summary={{{finding}}}; evidence_checked=docs/concept/workbench.json and prompt.md; missing=one card per independently reviewable slice]]"}}'
            else
              printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=No contradiction found.]]"}}'
            fi
            """);
        File.SetUnixFileMode(fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto(
            "aspect-concept-fit", "concept-fit", "codex", [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: legacyPrompt.ReplaceLineEndings("\r\n"),
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");
        var (workspace, _) = Workspace(
            "attempt-concept-fit", subjectSha, [command], 24108,
            resultRef: "refs/heads/task/concept-mismatch",
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex);

        await workspace.PrepareAsync(null!, default);
        if (!canRead)
        {
            var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));
            Assert.Equal("ReviewMaterialUnavailable", failure.Classification);
            Assert.Contains("docs/concept/index.html", failure.Message);
            Assert.Equal("ReviewInfra", failure.Evidence!.Outcome);
            Assert.Empty(failure.Evidence.Verdicts);
            return;
        }
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(status == "block" ? "ProductFailure" : "Pass", evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal(status, verdict.Status);
        Assert.Equal(finding, verdict.Summary);
        Assert.True(verdict.UsesDossierCheckout);
        var prompt = await File.ReadAllTextAsync(capturedPrompt);
        Assert.Contains("Every open decision has a stated recommendation.", prompt);
        Assert.Contains("End with `[[TASK_DONE]]` on its own line.", prompt);
        Assert.DoesNotContain(cardText, prompt);
        Assert.DoesNotContain(largeIndex, prompt);
        Assert.Contains("docs/concept/index.html:", prompt);
        Assert.Contains("diff characters omitted", prompt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "ReviewFlaky")]
    [Trait("Category", "MachineBound")]
    public async Task Codex_checkout_failure_requires_sandbox_confirmation(bool sandboxReady)
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex-checkout-read.sh");
        const string failure = "bwrap: loopback: Failed RTM_NEWADDR: Operation not permitted";
        await File.WriteAllTextAsync(fakeCodex, $$$"""
            #!/bin/sh
            if [ "$3" = sandbox ]; then
                if [ "$4" = --help ]; then
                    printf '%s\n' 'Usage: codex sandbox [OPTIONS] [COMMAND]...'
                    exit 0
                fi
                [ "$#" -eq 6 ] && [ "$4" = -- ] && [ "$5" = /bin/cat ] && [ "$6" = probe.txt ] || exit 64
                if [ "{{{(sandboxReady ? "yes" : "no")}}}" = yes ]; then
                    exec "$5" "$6"
                fi
                printf '%s\n' '{{{failure}}}' >&2
                exit 1
            fi
            [ "$1" = exec ] || exit 64
            case " $* " in *" --sandbox read-only "*) ;; *) exit 64 ;; esac
            printf '%s\n' '{"type":"item.completed","item":{"type":"command_execution","command":"cat README.md","exit_code":1,"aggregated_output":"{{{failure}}}"}}'
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=Reviewed README.md; evidence_checked=README.md; missing=none]]"}}'
            """);
        File.SetUnixFileMode(fakeCodex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto("aspect-code-quality", "code-quality", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
            CliType: "codex", Model: "gpt-5.4-mini");
        var (workspace, _) = Workspace("attempt-checkout-read", sha, [command], 24108,
            integrationRef: "refs/heads/main", codexCliBin: fakeCodex, deliveryRange: new(sha));
        await workspace.PrepareAsync(null!, default);

        if (sandboxReady)
        {
            var review = await workspace.ExecutePlanAsync(default);
            Assert.Equal("Pass", review.Outcome);
            Assert.Equal("pass", Assert.Single(review.Verdicts).Status);
            return;
        }

        var error = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));

        Assert.Equal(ReviewCheckoutReadPolicy.FailureClassification, error.Classification);
        var evidence = Assert.Single(error.Evidence!.Commands);
        Assert.Contains(evidence.HostId!, error.Message);
        Assert.Contains(failure, error.Message);
        Assert.Equal("ReviewInfra", error.Evidence.Outcome);
    }

    [Theory]
    [InlineData(null, "pass", "Pass", null)]
    [InlineData("pass", "pass", "Pass", "pass")]
    [InlineData("block", "block", "ProductFailure", "concerns")]
    [InlineData("block", "pass", "Pass", "concerns")]
    [InlineData("unavailable", "pass", "Pass", "concerns")]
    public async Task Non_blocking_reviewer_reports_separately_from_the_primary_verdict(
        string? additionalReply, string primaryReply, string outcome, string? additionalStatus)
    {
        if (OperatingSystem.IsWindows()) return;
        var (baseSha, sha) = await SeedSubjectBranchAsync();
        var fakeCodex = Path.Combine(_root, "fake-codex-reviewers.sh");
        var calls = Path.Combine(_root, "reviewer-calls");
        await File.WriteAllTextAsync(fakeCodex, $$$"""
            #!/bin/sh
            prompt=$(cat)
            case "$prompt" in *product.txt*) ;; *) exit 125 ;; esac
            case "$*" in
              *gpt-6.2-sol*) model=gpt-6.2-sol; verdict={{{additionalReply ?? "unexpected"}}} ;;
              *) model=gpt-5.4-mini; verdict={{{primaryReply}}} ;;
            esac
            echo "$model" >> '{{{calls}}}'
            if [ "$verdict" = unavailable ]; then exit 125; fi
            printf '%s\n' "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"[[ASPECT_VERDICT: status=$verdict; classification=review; summary=Reviewed by $model; evidence_checked=product.txt; missing=product.txt contract]]\"}}"
            """);
        File.SetUnixFileMode(fakeCodex, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var primary = new ReviewCommandDto("aspect-requirement-fit", "requirement-fit", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.",
            CliType: "codex", Model: "gpt-5.4-mini");
        var command = additionalReply is null ? primary : primary with
        {
            NonBlockingReviewer = primary with { StepId = "aspect-requirement-fit-non-blocking", Model = "gpt-6.2-sol" },
        };
        var (workspace, _) = Workspace("attempt-reviewers", sha, [command], 24108,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new(baseSha));
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(outcome, evidence.Outcome);
        Assert.Single(evidence.Commands);
        var verdict = Assert.Single(evidence.Verdicts);
        Assert.Equal(primaryReply, verdict.Status);
        Assert.Equal(additionalStatus, verdict.NonBlockingReview?.Status);
        Assert.Equal(additionalReply is null ? ["gpt-5.4-mini"] : new[] { "gpt-5.4-mini", "gpt-6.2-sol" },
            await File.ReadAllLinesAsync(calls));
        if (additionalReply is "pass" or "block")
        {
            Assert.Equal("gpt-6.2-sol", verdict.NonBlockingReview!.Model);
            Assert.Equal("Reviewed by gpt-6.2-sol", verdict.NonBlockingReview.Summary);
            Assert.Equal("product.txt", verdict.NonBlockingReview.EvidenceChecked);
        }
    }

    // Serial aspects (parallelism 1): the run stops right after the second
    // checkpoint, so no other aspect was started. The parallel crash path is in
    // RemoteReviewAspectParallelismTests.
    [Fact]
    public async Task Restart_after_two_of_four_graded_aspects_resumes_without_rerunning_them()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var invocationLog = Path.Combine(_root, "aspect-invocations.log");
        var fakeCodex = Path.Combine(_root, "checkpoint-codex.sh");
        await File.WriteAllTextAsync(
            fakeCodex,
            "#!/bin/sh\n"
            + $"printf 'aspect\\n' >> '{invocationLog}'\n"
            + "printf '%s\\n' '{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Checkpointed verdict.\\\\n[[ASPECT_VERDICT: status=pass; summary=Checkpointed aspect passed.; evidence_checked=delivery diff; missing=none]]\"}}'\n");
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var commands = Enumerable.Range(1, 4)
            .Select(index => new ReviewCommandDto(
                $"aspect-{index}",
                $"aspect-{index}",
                "codex",
                [],
                TimeoutSeconds: 30,
                ExecutionKind: ReviewCommandKinds.AgentAspect,
                Prompt: $"Grade aspect {index}.",
                CliType: CliSelection.CodexCli,
                Model: "gpt-5.4-mini",
                ThinkingLevel: "high"))
            .ToArray();
        var (workspace, _) = Workspace(
            "attempt-checkpoint-resume",
            sha,
            commands,
            24120,
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex,
            reviewAspectParallelism: 1, deliveryRange: new(sha));
        await workspace.PrepareAsync(null!, default);

        ReviewExecutionCheckpoint? saved = null;
        await Assert.ThrowsAsync<StopAfterCheckpointException>(() => workspace.ExecutePlanAsync(
            default,
            resume: null,
            checkpoint: (progress, _) =>
            {
                saved = progress;
                if (progress.CompletedStepIds.Count == 2)
                    throw new StopAfterCheckpointException();
                return Task.CompletedTask;
            }));

        Assert.NotNull(saved);
        Assert.Equal(2, saved!.Verdicts?.Count);
        var evidence = await workspace.ExecutePlanAsync(default, saved, checkpoint: null);

        Assert.Equal(4, evidence.Commands.Count);
        Assert.Equal(4, evidence.Verdicts.Count);
        Assert.Equal(4, File.ReadAllLines(invocationLog).Length);
        Assert.Equal(4, evidence.Commands.Select(command => command.StepId).Distinct().Count());
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task Fixture_delivery_docs_change_is_present_in_every_aspect_input(
        bool contained, bool blocking, bool restartAfterAspect)
    {
        if (OperatingSystem.IsWindows()) return;
        const string documentationPath = "docs/system/domains/review.md";
        var (baselineSha, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/review-material",
            documentationPath,
            "# Review\n\nThe delivery diff is authoritative.\n");
        var seed = Path.Combine(_root, "seed");
        await File.WriteAllTextAsync(Path.Combine(seed, "one.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(seed, "two.txt"), "two");
        await GitAsync(seed, "add", "one.txt", "two.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "complete delivery");
        subjectSha = (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
        await GitAsync(seed, "push", "origin", "task/review-material");
        if (contained) await GitAsync(seed, "push", "origin", "HEAD:refs/heads/main");
        var promptCapture = Path.Combine(_root, "aspect-prompt.txt");
        var fakeCodex = Path.Combine(_root, "capture-codex.sh");
        var verdict = blocking
            ? "[[ASPECT_VERDICT: status=block; summary=Missing response field.; evidence_checked=docs/system/domains/review.md:1; missing=Document the response field]]"
            : "[[ASPECT_VERDICT: status=pass; summary=Verified the delivery.]]";
        await File.WriteAllTextAsync(
            fakeCodex,
            $$$"""
            #!/bin/sh
            cat > '{{{promptCapture}}}'
            printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"Checked the documentation diff.\n{{{verdict}}}"}}'
            """);
        File.SetUnixFileMode(
            fakeCodex,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var command = new ReviewCommandDto(
            "aspect-documentation-impact",
            "documentation-impact",
            "codex",
            [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "Review documentation impact.",
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");
        RemoteReviewWorkspace CreateWorkspace() => Workspace(
            "attempt-doc-material",
            subjectSha,
            [command],
            24110,
            resultRef: "refs/heads/task/review-material",
            integrationRef: "refs/heads/main",
            codexCliBin: fakeCodex, deliveryRange: new ReviewDeliveryRange(baselineSha, "original-review", baselineSha)).Workspace;

        var workspace = CreateWorkspace();
        await workspace.PrepareAsync(null!, default);
        ReviewExecutionEvidence evidence;
        if (restartAfterAspect)
        {
            string? saved = null;
            await Assert.ThrowsAsync<StopAfterCheckpointException>(() => workspace.ExecutePlanAsync(
                default, resume: null, checkpoint: (progress, _) =>
                {
                    saved = JsonSerializer.Serialize(progress);
                    throw new StopAfterCheckpointException();
                }));
            Assert.NotNull(saved);
            var checkpoint = JsonSerializer.Deserialize<ReviewExecutionCheckpoint>(saved);
            Assert.NotNull(checkpoint);
            Assert.Single(checkpoint.Commands!);
            File.Delete(fakeCodex);
            var restarted = CreateWorkspace();
            await restarted.AdoptPreparedAsync(default, relaunched: true);
            evidence = await restarted.ExecutePlanAsync(default, checkpoint, checkpoint: null);
        }
        else
        {
            evidence = await workspace.ExecutePlanAsync(default);
        }
        var prompt = await File.ReadAllTextAsync(promptCapture);

        Assert.Equal(blocking ? "ProductFailure" : "Pass", evidence.Outcome);
        string[] expectedPaths = [documentationPath, "one.txt", "two.txt"];
        Assert.Equal(expectedPaths, evidence.Workspace.ReviewedPaths);
        if (contained)
        {
            Assert.Empty(evidence.Workspace.ChangedPaths!);
            Assert.Equal(expectedPaths, evidence.Workspace.DeliveryChangedPaths);
        }
        else
        {
            Assert.Equal(expectedPaths, evidence.Workspace.ChangedPaths);
            Assert.Null(evidence.Workspace.DeliveryChangedPaths);
        }
        Assert.Contains($"- Target merge base: `{(contained ? subjectSha : baselineSha)}`", prompt);
        Assert.Contains($"- Delivery base: `{baselineSha}`", prompt);
        Assert.Contains($"- Target contains the result: {(contained ? "yes" : "no")}", prompt);
        Assert.Contains("- Changed files: 3", prompt);
        Assert.Contains("- `one.txt`", prompt);
        Assert.Contains("- `two.txt`", prompt);
        Assert.Contains("failure reproduced on the baseline alone", prompt);
        Assert.Equal(contained ? subjectSha : baselineSha, evidence.Workspace.MergeBaseSha);
        Assert.Contains($"- `{documentationPath}`", prompt, StringComparison.Ordinal);
        Assert.Contains("+# Review", prompt, StringComparison.Ordinal);
        Assert.Contains("### Unified diff", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("missing")]
    [InlineData("unreachable")]
    [InlineData("wrong-reviewed-base")]
    public async Task Contained_material_distinguishes_a_verified_empty_range_from_missing_proof(string source)
    {
        var (parent, result) = await SeedSubjectBranchAsync();
        await GitAsync(Path.Combine(_root, "seed"), "push", "origin", "HEAD:refs/heads/main");
        var range = source switch
        {
            "empty" => new ReviewDeliveryRange(result),
            "wrong-reviewed-base" => new ReviewDeliveryRange(parent, "prior", result),
            "unreachable" => new ReviewDeliveryRange(new string('9', 40)),
            _ => null,
        };
        var (workspace, _) = Workspace("contained", result, [], 24112,
            integrationRef: "refs/heads/main", deliveryRange: range);
        await workspace.PrepareAsync(null!, default);
        if (source == "empty")
        {
            var material = await workspace.BuildReviewMaterialAsync(10, 100, default);
            Assert.Contains("- Changed files: 0", material);
            Assert.Contains("_No changed files._", material);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ReviewInfrastructureException>(() =>
                workspace.BuildReviewMaterialAsync(10, 100, default));
            Assert.Equal(ReviewDeliveryRange.Unavailable, error.Classification);
            Assert.Contains("Original delivery range unavailable", error.Message);
        }
    }

    [Fact]
    public async Task Review_material_emits_explicit_truncation_note_when_budget_is_exceeded()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/truncated-material",
            "docs/large.md",
            string.Join('\n', Enumerable.Range(1, 30).Select(index => $"line {index}")));
        var (workspace, _) = Workspace(
            "attempt-truncated-material",
            subjectSha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["status", "--short"])],
            24120,
            resultRef: "refs/heads/task/truncated-material",
            integrationRef: "refs/heads/main");

        await workspace.PrepareAsync(null!, default);
        var material = await workspace.BuildReviewMaterialAsync(10, 5, default);

        Assert.Contains("diff truncated at 1 files/5 lines", material, StringComparison.Ordinal);
        Assert.Contains("budget 10 files/5 lines", material, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_material_from_the_producer_object_is_byte_identical_to_the_fallback()
    {
        var (baselineSha, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/source-facts-material",
            "docs/material.md",
            string.Join('\n', Enumerable.Range(1, 12).Select(index => $"material line {index}")));
        var facts = new FakeSourceFactsClient();
        var (fallbackWorkspace, subject) = Workspace(
            "attempt-material-fallback", subjectSha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["status", "--short"])],
            24130, resultRef: "refs/heads/task/source-facts-material", integrationRef: "refs/heads/main",
            sourceFacts: facts);
        await fallbackWorkspace.PrepareAsync(null!, default);

        // No object yet: the review runs the local diff, records the miss as a
        // demand and reports a fallback read.
        var fallback = await fallbackWorkspace.BuildReviewMaterialAsync(
            ReviewMaterialFiles, ReviewMaterialLines, default);
        var demand = Assert.Single(facts.Demands).Request;
        Assert.Equal((SourceFactKinds.Diff, "review-material-miss", baselineSha, subjectSha),
            (demand.Kind, demand.Reason, demand.BaseSha, demand.HeadSha));
        Assert.Equal(SourceReviewMaterialSources.Fallback, Assert.Single(facts.Reads).Report.Source);
        Assert.Equal("object-missing", facts.Reads[0].Report.MissReason);

        // The producer runs on another checkout whose Git configuration would
        // change plain diff output: prefixes, abbreviation length and colour.
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "config", "diff.noprefix", "true");
        await GitAsync(seed, "config", "diff.mnemonicPrefix", "true");
        await GitAsync(seed, "config", "core.abbrev", "12");
        await GitAsync(seed, "config", "color.ui", "always");
        await GitAsync(seed, "fetch", "origin");
        var producer = new AgentRunner.SourceFacts.SourceFactsProducer(facts, "producer-host:1", _ => { });
        var published = await producer.PublishHandoffAsync(
            subject.RepositoryId, seed, subjectSha, baselineSha, "main", null, default);
        Assert.True(published.Published);

        var (objectWorkspace, _) = Workspace(
            "attempt-material-object", subjectSha,
            [new ReviewCommandDto("verify", "build-tests", "git", ["status", "--short"])],
            24140, resultRef: "refs/heads/task/source-facts-material", integrationRef: "refs/heads/main",
            sourceFacts: facts);
        await objectWorkspace.PrepareAsync(null!, default);
        var fromObject = await objectWorkspace.BuildReviewMaterialAsync(
            ReviewMaterialFiles, ReviewMaterialLines, default);

        Assert.Equal(SourceReviewMaterialSources.Object, facts.Reads[^1].Report.Source);
        Assert.Single(facts.Demands);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(fallback), System.Text.Encoding.UTF8.GetBytes(fromObject));
        Assert.Contains("+material line 12", fromObject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_sha_fails_before_any_review_command()
    {
        await SeedOriginAsync();
        var wrong = new string('a', 40);
        var (workspace, _) = Workspace(
            "attempt-wrong", wrong,
            [new ReviewCommandDto("must-not-run", "requirements", "git", ["status"])],
            24008);

        var error = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.PrepareAsync(null!, default));

        Assert.Equal("ShaMismatch", error.Classification);
        Assert.Empty(Directory.Exists(workspace.ArtifactPath)
            ? Directory.EnumerateFiles(workspace.ArtifactPath)
            : []);
    }

    [Fact]
    public async Task Review_mutation_is_detected_even_when_the_command_exits_zero()
    {
        var sha = await SeedOriginAsync();
        var (workspace, _) = Workspace(
            "attempt-mutates", sha,
            [new ReviewCommandDto(
                "mutation", "code-quality", PosixShell.RequirePath(),
                ["-c", "printf mutation > unexpected.txt"])],
            24016);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.True(evidence.Workspace.DirtyAfter);
        Assert.Equal("Pass", evidence.Outcome);
    }

    [Fact]
    public async Task Three_parallel_reviews_use_distinct_workspaces_caches_ports_and_outputs()
    {
        var sha = await SeedOriginAsync();
        var items = Enumerable.Range(0, 3)
            .Select(index => Workspace(
                $"attempt-{index}", sha,
                [new ReviewCommandDto($"step-{index}", "artifacts", "git", ["status", "--short"])],
                25000 + index * 8))
            .ToArray();

        await Task.WhenAll(items.Select(item => item.Workspace.PrepareAsync(null!, default)));
        var evidence = await Task.WhenAll(items.Select(item => item.Workspace.ExecutePlanAsync(default)));

        Assert.Equal(3, items.Select(item => item.Workspace.AttemptRoot).Distinct().Count());
        Assert.Equal(3, items.Select(item => item.Workspace.CachePath).Distinct().Count());
        Assert.Equal(3, items.Select(item => item.Workspace.ProcessEnvironment()["PORT"]).Distinct().Count());
        Assert.Equal(6, evidence.SelectMany(item => item.Artifacts)
            .Select(item => item.Name).Distinct().Count());
        Assert.All(evidence, item => Assert.False(item.Workspace.DirtyAfter));
    }

    /// <summary>
    /// AGT-4654 guard: tool steps the plan marks independent really run at the
    /// same time, and every one of them sees its own TMPDIR and its own port
    /// range inside the attempt's leased range. Each step waits until all have
    /// started, so a serial executor fails this test instead of passing it.
    /// </summary>
    [Fact]
    [Trait("Category", "Guard")]
    public async Task Independent_tool_steps_overlap_with_their_own_temp_path_and_port_range()
    {
        if (OperatingSystem.IsWindows()) return;
        // The first step reserves at least two cores, so only the remaining
        // cores can host other simultaneously starting steps.
        var steps = Math.Min(3, TestEnvelope.ProcessorCount - 1);
        if (steps < 2) return;
        var sha = await SeedOriginAsync();
        var marks = Path.Combine(_root, "overlap-marks");
        var outputs = Path.Combine(_root, "overlap-outputs");
        Directory.CreateDirectory(marks);
        Directory.CreateDirectory(outputs);
        var commands = Enumerable.Range(0, steps).Select(index => new ReviewCommandDto(
            $"step-{index}", "build-tests", PosixShell.RequirePath(),
            ["-c",
                $"touch '{marks}/{index}'; i=0; " +
                $"while [ \"$(ls '{marks}' | wc -l)\" -lt {steps} ] && [ $i -lt 300 ]; do sleep 0.1; i=$((i+1)); done; " +
                $"printf '%s %s %s\\n' \"$TMPDIR\" \"$AGENT_REVIEW_PORT_BASE\" \"$AGENT_REVIEW_PORT_COUNT\" > '{outputs}/{index}'; " +
                $"[ \"$(ls '{marks}' | wc -l)\" -ge {steps} ]"],
            DependsOn: [])).ToArray();
        var (workspace, _) = Workspace("attempt-overlap", sha, commands, 25200);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var lanes = Enumerable.Range(0, steps)
            .Select(index => File.ReadAllText(Path.Combine(outputs, index.ToString())).Trim().Split(' '))
            .ToArray();
        Assert.Equal(steps, lanes.Select(lane => lane[0]).Distinct(StringComparer.Ordinal).Count());
        Assert.All(lanes, lane => Assert.StartsWith(workspace.TempRoot + Path.DirectorySeparatorChar, lane[0]));
        var ranges = lanes.Select(lane => (Start: int.Parse(lane[1]), End: int.Parse(lane[1]) + int.Parse(lane[2]) - 1))
            .ToArray();
        Assert.All(ranges, range =>
        {
            Assert.InRange(range.Start, 25200, 25207);
            Assert.InRange(range.End, range.Start, 25207);
        });
        for (var first = 0; first < ranges.Length; first++)
            for (var second = first + 1; second < ranges.Length; second++)
                Assert.True(ranges[first].End < ranges[second].Start || ranges[second].End < ranges[first].Start,
                    $"steps {first} and {second} share ports {ranges[first]} / {ranges[second]}");
        // Outside a tool step the attempt keeps its whole range.
        Assert.Equal("25200", workspace.ProcessEnvironment()["PORT"]);
    }

    /// <summary>
    /// AGT-4654: focused runs of one test project run once with the combined
    /// filter. A step takes the combined pass only when the run's VSTest report
    /// holds a passed case of its own filter; the other step runs on its own.
    /// </summary>
    [Fact]
    public async Task Focused_runs_of_one_test_project_share_one_run_and_keep_their_own_verdicts()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var log = Path.Combine(_root, "fake-dotnet.log");
        var trx = Path.Combine(_root, "fake.trx");
        await File.WriteAllTextAsync(trx, """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="a" testName="App.Tests.AlphaTests.Works" outcome="Passed" />
                <UnitTestResult testId="b" testName="App.Tests.BetaTests.Works" outcome="Passed" />
              </Results>
              <TestDefinitions>
                <UnitTest id="a"><TestMethod className="App.Tests.AlphaTests" name="Works" /></UnitTest>
                <UnitTest id="b"><TestMethod className="App.Tests.BetaTests" name="Works" /></UnitTest>
              </TestDefinitions>
              <ResultSummary outcome="Completed"><Counters total="2" passed="2" failed="0" /></ResultSummary>
            </TestRun>
            """);
        const string alpha = "FullyQualifiedName~AlphaTests";
        const string beta = "FullyQualifiedName~BetaTests";
        const string empty = "FullyQualifiedName~AlphaTests&Category=Missing";
        ReviewCommandDto Focused(string step, string filter) => new(step, "build-tests", "sh",
            ["-lc", $"dotnet test App.Tests.csproj --no-build --filter \"{filter}\""], DependsOn: []);
        var (workspace, _) = Workspace("attempt-merged", sha,
            [Focused("alpha", alpha), Focused("beta", beta), Focused("empty", empty)], 25216);
        await workspace.PrepareAsync(null!, default);
        await File.WriteAllTextAsync(Path.Combine(workspace.HomePath, ".profile"), $$"""
            dotnet() {
              echo "$*" >> '{{log}}'
              results=''
              filter=''
              while [ $# -gt 0 ]; do
                if [ "$1" = "--results-directory" ]; then results="$2"; fi
                if [ "$1" = "--filter" ]; then filter="$2"; fi
                shift
              done
              if [ -n "$results" ]; then
                mkdir -p "$results"
                cp '{{trx}}' "$results/review.trx"
              elif [ "$filter" = '{{empty}}' ]; then
                printf 'No test matches the given testcase filter `%s`\n' "$filter"
                return 0
              fi
              echo 'Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2'
            }
            """);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var runs = await File.ReadAllLinesAsync(log);
        Assert.Equal(2, runs.Length);
        Assert.Contains(runs, run => run.Contains($"({alpha})|({beta})", StringComparison.Ordinal));
        Assert.Contains(runs, run => run.Contains($"--filter {empty}", StringComparison.Ordinal));
        Assert.Equal(["alpha", "beta"], evidence.Commands.Single(item => item.StepId == "alpha").MergedTestRun!.StepIds);
        Assert.NotNull(evidence.Commands.Single(item => item.StepId == "beta").MergedTestRun);
        Assert.Null(evidence.Commands.Single(item => item.StepId == "empty").MergedTestRun);
        var verdicts = evidence.Verdicts.OrderBy(item => item.EvidenceChecked, StringComparer.Ordinal).ToArray();
        Assert.Equal(["alpha", "beta", "empty"], verdicts.Select(item => item.EvidenceChecked!["command:".Length..]));
        Assert.Equal(["pass", "pass", "not-applicable"], verdicts.Select(item => item.Status));
    }

    [Fact]
    public async Task Planned_category_filters_each_run_once_without_merging()
    {
        if (OperatingSystem.IsWindows()) return;
        var sha = await SeedOriginAsync();
        var log = Path.Combine(_root, "planned-dotnet.log");
        var journal = new System.Collections.Concurrent.ConcurrentQueue<string>();
        const string guards = "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)";
        const string focused = "((Category!=MachineBound)&(FullyQualifiedName~AlphaTests))&(Category!=Guard&FullyQualifiedName!~.Architecture.)";
        ReviewCommandDto Step(string id, string filter) => new(id, "build-tests", "sh",
            ["-lc", $"dotnet test App.Tests.csproj --no-build --filter \"{filter}\""], DependsOn: []);
        var (workspace, _) = Workspace("attempt-planned-filters", sha,
            [Step("guards", guards), Step("focused", focused)], 25224, log: journal.Enqueue);
        await workspace.PrepareAsync(null!, default);
        await File.WriteAllTextAsync(Path.Combine(workspace.HomePath, ".profile"), $$"""
            dotnet() {
              echo "$*" >> '{{log}}'
              echo 'Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2'
            }
            """);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var runs = await File.ReadAllLinesAsync(log);
        Assert.Equal(2, runs.Length);
        Assert.Contains($"test App.Tests.csproj --no-build --filter {guards}", runs);
        Assert.Contains($"test App.Tests.csproj --no-build --filter {focused}", runs);
        Assert.DoesNotContain(journal, line => line.Contains("review-merged-test-run", StringComparison.Ordinal));
        Assert.All(evidence.Commands, command => Assert.Null(command.MergedTestRun));
        Assert.Equal(["pass", "pass"], evidence.Verdicts.Select(item => item.Status));
    }

    [Fact]
    public void Restart_takeover_of_one_attempt_uses_a_new_fenced_workspace()
    {
        var sha = new string('a', 40);
        var first = Workspace("attempt-restart", sha, [], 25100, fence: 1).Workspace;
        var takeover = Workspace("attempt-restart", sha, [], 25108, fence: 2).Workspace;

        Assert.NotEqual(first.AttemptRoot, takeover.AttemptRoot);
        Assert.NotEqual(
            first.ProcessEnvironment()["AGENT_REVIEW_NAMESPACE"],
            takeover.ProcessEnvironment()["AGENT_REVIEW_NAMESPACE"]);
    }

    [Fact]
    public async Task Review_child_process_does_not_inherit_unapproved_coding_credentials()
    {
        var sha = await SeedOriginAsync();
        const string variable = "AGENT_TEST_WRITE_CREDENTIAL";
        Environment.SetEnvironmentVariable(variable, "must-not-leak");
        try
        {
            var (workspace, _) = Workspace(
                "attempt-credentials", sha,
                [new ReviewCommandDto(
                    "credential-check", "evidence", PosixShell.RequirePath(),
                    ["-c", $"test -z \"${{{variable}:-}}\""])],
                25032);
            await workspace.PrepareAsync(null!, default);

            var evidence = await workspace.ExecutePlanAsync(default);

            Assert.Equal("Pass", evidence.Outcome);
            Assert.Equal(0, Assert.Single(evidence.Commands).ExitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Declared_quarantined_review_failure_is_reported_and_remains_non_blocking(bool fromStore)
    {
        var (_, sha) = fromStore ? await SeedSubjectBranchAsync()
            : await SeedSubjectBranchWithFileAsync("task/new-failure", TestQuarantineFile.RelativePath,
                """{"tests":[{"test":"Product.Tests.Isolated","card":"repair","expiresOn":"9999-12-31"}]}""");
        var command = BaselineCommand(": 'dotnet test'; printf '  Failed Product.Tests.Isolated [1 ms]\\n'; exit 1");
        var (workspace, subject) = Workspace("attempt-declared-quarantine", sha, [command], 26330,
            resultRef: "refs/heads/task/new-failure", integrationRef: "refs/heads/main",
            quarantines: fromStore ? [new("quarantine-one", "Product.Tests.Isolated", "repair", DateOnly.MaxValue,
                null, "confirmed twice", "held", "system:post-merge", DateTimeOffset.UnixEpoch,
                DateTimeOffset.MaxValue, "fingerprint", [], ["backend/Features/Pipeline/PostMerge"])] : []);
        await workspace.PrepareAsync(null!, default);
        var evidence = await workspace.ExecutePlanAsync(default);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal("Pass", ReviewReportDiagnosisPolicy.Normalize(Report(evidence, workspace), subject.Plan).Outcome);
        var failed = Assert.Single(evidence.Commands);
        Assert.Equal(1, failed.ExitCode);
        Assert.False(failed.RetryPerformed);
        Assert.Equal("Product.Tests.Isolated", Assert.Single(failed.QuarantinedFailures).Test);
        Assert.Contains("Product.Tests.Isolated", Assert.Single(evidence.Verdicts).Summary);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Verification_uses_the_typed_working_subdirectory()
    {
        var (_, subjectSha) = await SeedSubjectBranchWithFileAsync(
            "task/typed-directory", "frontend/delivery.txt", "subject");
        var command = new ReviewCommandDto("verify-directory", "build-tests",
            PosixShell.RequirePath(), ["-c", "test -f delivery.txt"],
            WorkingSubdir: "frontend");
        var (workspace, _) = Workspace("attempt-typed-directory", subjectSha,
            [command], 26116, resultRef: "refs/heads/task/typed-directory");
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(0, CandidateVerification(evidence).ExitCode);
    }

    /// <summary>
    /// AGT-2993: a compose scenario on an almost full runner disk is refused as
    /// a typed infrastructure outcome before it builds anything, with the
    /// measured free space in the journal.
    /// </summary>
    [Fact]
    public async Task A_compose_scenario_below_the_free_disk_floor_is_refused_before_it_starts()
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-started");
        var command = await FakeComposeScenarioCommandAsync(marker);
        var journal = new List<string>();
        // Every real disk has less than 100 % free, so this floor always refuses.
        var (workspace, _) = Workspace(
            "attempt-scenario-disk-low",
            sha,
            [command],
            26990,
            composeScenarioMinFreePercent: 100,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ComposeScenarioDiskAdmission.DiskLowClassification, exception.Classification);
        Assert.Equal("ReviewInfra", exception.Evidence?.Outcome);
        Assert.Contains("below the 100 % floor", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
        Assert.Contains(journal, line =>
            line.StartsWith("review-compose-scenario-disk step=verify-scenario ", StringComparison.Ordinal)
            && line.Contains("minFreePercent=100 decision=refuse", StringComparison.Ordinal));
    }

    /// <summary>
    /// AGT-2993 review finding: <c>out=$(scripts/scenario.sh --target compose)</c>
    /// executes the scenario as much as a bare call does, so it is refused too.
    /// </summary>
    [Fact]
    public async Task A_compose_scenario_inside_a_command_substitution_is_refused_below_the_floor()
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-substituted");
        var command = await FakeComposeScenarioCommandAsync(marker, viaCommandSubstitution: true);
        var journal = new List<string>();
        var (workspace, _) = Workspace(
            "attempt-scenario-substitution",
            sha,
            [command],
            27005,
            composeScenarioMinFreePercent: 100,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ComposeScenarioDiskAdmission.DiskLowClassification, exception.Classification);
        Assert.False(File.Exists(marker));
        Assert.Contains(journal, line =>
            line.StartsWith("review-compose-scenario-disk step=verify-scenario ", StringComparison.Ordinal)
            && line.Contains("decision=refuse", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("-u FOO")]
    [InlineData("-a scenario-run")]
    [InlineData("--argv0 scenario-run")]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task An_env_operand_wrapped_compose_scenario_is_refused_before_it_starts(string envOptions)
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-env-operand");
        var command = await FakeComposeScenarioCommandAsync(marker, envOptions: envOptions);
        var (workspace, _) = Workspace(
            "attempt-scenario-env-operand",
            sha,
            [command],
            27006,
            composeScenarioMinFreePercent: 100);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ComposeScenarioDiskAdmission.DiskLowClassification, exception.Classification);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task A_compose_scenario_above_the_floor_runs_and_logs_the_free_disk()
    {
        var sha = await SeedOriginAsync();
        var marker = Path.Combine(_root, "compose-scenario-admitted");
        var command = await FakeComposeScenarioCommandAsync(marker);
        var journal = new List<string>();
        var (workspace, _) = Workspace(
            "attempt-scenario-disk-ok",
            sha,
            [command],
            26995,
            composeScenarioMinFreePercent: 0,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.True(File.Exists(marker));
        Assert.Contains(journal, line =>
            line.StartsWith("review-compose-scenario-disk step=verify-scenario ", StringComparison.Ordinal)
            && line.Contains("decision=admit", StringComparison.Ordinal)
            && !line.Contains("freeBytes=unknown", StringComparison.Ordinal));
    }

    /// <summary>
    /// AGT-2993 review finding: a step that only mentions the scenario (in a
    /// comment, an <c>echo</c> or quoted data) never builds an image, so even a
    /// floor that refuses every real compose scenario must not refuse it.
    /// </summary>
    [Fact]
    public async Task A_command_that_only_mentions_the_compose_scenario_is_not_gated_on_disk()
    {
        var sha = await SeedOriginAsync();
        var marker = PosixShell.ToShellPath(Path.Combine(_root, "mention-only-ran"));
        var command = new ReviewCommandDto(
            "verify-mention",
            "build-tests",
            PosixShell.RequirePath(),
            ["-lc", $"echo 'scripts/scenario.sh --target compose' && touch '{marker}' # scripts/scenario.sh --target compose --level full"]);
        var journal = new List<string>();
        var (workspace, _) = Workspace(
            "attempt-scenario-mention",
            sha,
            [command],
            27000,
            composeScenarioMinFreePercent: 100,
            log: line => { lock (journal) journal.Add(line); });
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.True(File.Exists(Path.Combine(_root, "mention-only-ran")));
        Assert.DoesNotContain(journal, line =>
            line.StartsWith("review-compose-scenario-disk ", StringComparison.Ordinal));
    }

    /// <summary>
    /// AGT-2820: four concurrent reviews sat on the same <c>dotnet test</c> at
    /// 0.0% CPU with nothing written for ten minutes and a host load average of
    /// 0.47. Each would have held its review slot for the full two-hour command
    /// budget, so one stuck batch cost eight review-hours.
    /// </summary>
    [Fact]
    public async Task A_command_that_goes_completely_silent_is_killed_long_before_its_budget()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "echo working; sleep 600"],
            TimeoutSeconds: 7200);
        var (workspace, _) = Workspace(
            "attempt-stalled",
            subjectSha,
            [command],
            26160,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            commandSilenceWatchdogSeconds: 2);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("CommandStalled", exception.Classification);
        Assert.Contains("produced no output for", exception.Message, StringComparison.Ordinal);
        Assert.Contains("silence watchdog", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2851 incident: an operator raised the silence window past the
    /// no-CPU-progress window trying to stop false-positive kills, but attempts
    /// kept getting reported as <c>CommandStalled</c> (silence) rather than
    /// <c>NoCpuProgress</c> - the wrong detector for the operator to have tuned.
    /// A command that is both silent and CPU-idle the whole time must be
    /// attributed to whichever watchdog actually reaches its own threshold
    /// first, never to the one with the larger configured window.
    /// </summary>
    [SkippableFact]
    public async Task A_looser_silence_window_never_relabels_a_no_cpu_progress_kill_as_silence()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The hang watchdog reads process CPU time from /proc.");
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "sleep 100"],
            TimeoutSeconds: 30);
        var (workspace, _) = Workspace(
            "attempt-mislabel-guard",
            subjectSha,
            [command],
            26192,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            // Silence window (25s) is deliberately looser than the derived
            // no-CPU-progress window (max(2, 30 * 0.5) = 15s): the CPU detector
            // must reach its own threshold first and own the classification.
            commandSilenceWatchdogSeconds: 25,
            reviewNoCpuProgressSeconds: 2);
        await workspace.PrepareAsync(null!, default);

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("NoCpuProgress", exception.Classification);
        Assert.Contains("detector=no-cpu-progress", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("detector=silence", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("silence watchdog", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The watchdog must never shorten a command that is still talking, and a
    /// command whose own budget is tighter than the window keeps its budget.
    /// </summary>
    [Fact]
    public async Task A_command_that_keeps_talking_is_left_alone_by_the_silence_watchdog()
    {
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "for i in 1 2 3 4 5 6; do echo tick $i; sleep 1; done"],
            TimeoutSeconds: 7200);
        var (workspace, _) = Workspace(
            "attempt-talking",
            subjectSha,
            [command],
            26168,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            commandSilenceWatchdogSeconds: 3);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(0, commandEvidence.ExitCode);
        Assert.Null(commandEvidence.Signal);
    }

    /// <summary>
    /// AGT-2851: a review host's no-CPU-progress watchdog cannot tell a test
    /// process sleeping through a real integration wait apart from a deadlock by
    /// CPU alone, so its window has to scale with the command's own budget
    /// instead of staying a small fixed floor. Seven seconds of pure silence
    /// would have tripped the old flat 3s-style floor immediately; it survives
    /// here because the effective window grows to half the 20s budget.
    /// </summary>
    [SkippableFact]
    public async Task A_quiet_test_wait_within_budget_survives_the_no_cpu_progress_watchdog()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The hang watchdog reads process CPU time from /proc.");
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "sleep 7; echo done"],
            TimeoutSeconds: 20);
        var (workspace, _) = Workspace(
            "attempt-quiet-wait",
            subjectSha,
            [command],
            26176,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            reviewNoCpuProgressSeconds: 3);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var commandEvidence = CandidateVerification(evidence);
        Assert.Equal(0, commandEvidence.ExitCode);
        Assert.Null(commandEvidence.Signal);
    }

    /// <summary>
    /// AGT-2851: growing the no-CPU-progress window with the command budget must
    /// not defeat the watchdog outright - a tree that never clears its CPU floor
    /// is still reaped well inside its budget, and the report names the detector
    /// and the effective window and measured CPU instead of guessing.
    /// </summary>
    [SkippableFact]
    public async Task A_command_with_no_cpu_progress_is_still_killed_and_the_report_names_the_detector()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The hang watchdog reads process CPU time from /proc.");
        var (_, subjectSha) = await SeedSubjectBranchAsync();
        var command = new ReviewCommandDto(
            "verify-2",
            "build-tests",
            PosixShell.RequirePath(),
            ["-c", "sleep 100"],
            TimeoutSeconds: 30);
        var (workspace, _) = Workspace(
            "attempt-blocked-tree",
            subjectSha,
            [command],
            26184,
            resultRef: "refs/heads/task/new-failure",
            integrationRef: "refs/heads/main",
            reviewNoCpuProgressSeconds: 2);
        await workspace.PrepareAsync(null!, default);
        var started = DateTime.UtcNow;

        var exception = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal("NoCpuProgress", exception.Classification);
        Assert.Contains("detector=no-cpu-progress", exception.Message, StringComparison.Ordinal);
        Assert.Contains("15s no-CPU-progress window", exception.Message, StringComparison.Ordinal);
        Assert.Contains("verify-2", exception.Message, StringComparison.Ordinal);
        // Reaped around the derived window (half the 30s budget), never the
        // full budget and never the command's own 100s sleep.
        Assert.True(elapsed < TimeSpan.FromSeconds(25), $"expected a kill near the 15s window, took {elapsed}");
    }
}
