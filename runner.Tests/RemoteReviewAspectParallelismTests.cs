using System.Collections.Concurrent;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-3424 (AGT-3400 PK7, option X-B): Remote Review runs its tool commands
/// serially and then its agent aspects with at most four in flight. The fake
/// aspects run on a <see cref="FakeTimeProvider"/>, so "four aspects of 10 s"
/// cost 10 s of attempt time when they overlap and 40 s when they do not.
/// </summary>
public sealed class RemoteReviewAspectParallelismTests : IDisposable
{
    private const string SubjectRef = "refs/heads/task/aspects";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-11-02T08:00:00Z"));
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "review-aspect-parallel-" + Guid.NewGuid().ToString("N"));
    private readonly string _origin;

    public RemoteReviewAspectParallelismTests()
    {
        _origin = Path.Combine(_root, "origin.git");
    }

    [Fact]
    public async Task Four_ten_second_aspects_finish_in_under_twenty_seconds_with_verdicts_in_plan_order()
    {
        var runner = new FakeAspectRunner(_time);
        var registeredTimers = new ConcurrentQueue<string>();
        runner.Work = (command, ct) =>
        {
            var delay = Task.Delay(TimeSpan.FromSeconds(10), _time, ct);
            registeredTimers.Enqueue(command.StepId);
            return delay;
        };
        var workspace = await PreparedAsync("attempt-four-aspects", Aspects(4), runner);
        var startedAt = _time.GetUtcNow();

        var attempt = workspace.ExecutePlanAsync(default);
        await runner.InFlightReached(4).WaitAsync(Patience);
        Assert.Equal(4, registeredTimers.Count);
        _time.Advance(TimeSpan.FromSeconds(10));
        var evidence = await attempt.WaitAsync(Patience);

        Assert.True(_time.GetUtcNow() - startedAt < TimeSpan.FromSeconds(20));
        Assert.Equal(4, runner.MaxInFlight);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3", "aspect-4"], evidence.Verdicts.Select(item => item.Aspect));
        Assert.All(evidence.Verdicts, verdict => Assert.Equal("pass", verdict.Status));
    }

    [Fact]
    public async Task Aspects_that_finish_in_reverse_are_recorded_and_checkpointed_one_at_a_time()
    {
        var runner = new FakeAspectRunner(_time);
        var gates = GatesFor(4);
        runner.Work = (command, ct) => gates[command.StepId].Task.WaitAsync(ct);
        var workspace = await PreparedAsync("attempt-reverse-order", Aspects(4), runner);
        var checkpoints = new List<IReadOnlyList<string>>();
        var writing = 0;
        var overlappingWrites = 0;

        var attempt = workspace.ExecutePlanAsync(default, resume: null, checkpoint: async (progress, _) =>
        {
            if (Interlocked.Increment(ref writing) > 1) Interlocked.Increment(ref overlappingWrites);
            await Task.Yield();
            checkpoints.Add(progress.Verdicts!.Select(item => item.Aspect).ToArray());
            Interlocked.Decrement(ref writing);
        });
        await runner.InFlightReached(4).WaitAsync(Patience);
        foreach (var step in new[] { "aspect-4", "aspect-3", "aspect-2", "aspect-1" })
            gates[step].SetResult();
        var evidence = await attempt.WaitAsync(Patience);

        Assert.Equal(0, overlappingWrites);
        Assert.Equal([1, 2, 3, 4], checkpoints.Select(item => item.Count));
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3", "aspect-4"], evidence.Verdicts.Select(item => item.Aspect));
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3", "aspect-4"], evidence.Commands.Select(item => item.StepId));
    }

    [Fact]
    public async Task Restart_after_a_crash_mid_run_reruns_only_the_aspects_without_a_checkpoint()
    {
        var runner = new FakeAspectRunner(_time);
        var gates = GatesFor(4);
        runner.Work = (command, ct) => gates[command.StepId].Task.WaitAsync(ct);
        var workspace = await PreparedAsync("attempt-crash-resume", Aspects(4), runner);
        ReviewExecutionCheckpoint? saved = null;
        var firstCheckpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var crashed = workspace.ExecutePlanAsync(default, resume: null, checkpoint: (progress, _) =>
        {
            saved = progress;
            firstCheckpoint.TrySetResult();
            // The worker dies right after it persisted the second aspect.
            if (progress.Verdicts!.Count == 2) throw new WorkerCrashedException();
            return Task.CompletedTask;
        });
        await runner.InFlightReached(4).WaitAsync(Patience);
        gates["aspect-3"].SetResult();
        await firstCheckpoint.Task.WaitAsync(Patience);
        gates["aspect-1"].SetResult();
        await Assert.ThrowsAsync<WorkerCrashedException>(() => crashed.WaitAsync(Patience));

        Assert.Equal(["aspect-3", "aspect-1"], saved!.Verdicts!.Select(item => item.Aspect));
        Assert.Equal(["aspect-2", "aspect-4"], runner.Cancelled.Order());

        runner.Work = (_, _) => Task.CompletedTask;
        var evidence = await workspace.ExecutePlanAsync(default, saved, checkpoint: null).WaitAsync(Patience);

        Assert.Equal(["aspect-2", "aspect-4"], runner.Started.Skip(4).Order());
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3", "aspect-4"], evidence.Verdicts.Select(item => item.Aspect));
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3", "aspect-4"], evidence.Commands.Select(item => item.StepId));
    }

    [SkippableFact]
    public async Task Tool_commands_finish_before_the_first_aspect_starts()
    {
        Skip.IfNot(PosixShell.IsAvailable, "The tool command is a POSIX shell script.");
        var marker = Path.Combine(_root, "tool-finished");
        var runner = new FakeAspectRunner(_time);
        var sawTool = new ConcurrentQueue<bool>();
        runner.Work = (_, _) =>
        {
            sawTool.Enqueue(File.Exists(marker));
            return Task.CompletedTask;
        };
        // The plan lists an aspect first on purpose: tools still run first.
        ReviewCommandDto[] plan =
        [
            Aspect(1),
            new("verify-tool", "build-tests", "sh", ["-c", $"sleep 1; printf done > '{marker}'"]),
            Aspect(2),
        ];
        var workspace = await PreparedAsync("attempt-tools-first", plan, runner);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal([true, true], sawTool);
        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(["verify-tool", "aspect-1", "aspect-2"], evidence.Commands.Select(item => item.StepId));
    }

    [SkippableFact]
    public async Task A_tool_infrastructure_failure_stops_the_attempt_before_any_aspect_starts()
    {
        Skip.IfNot(PosixShell.IsAvailable, "The tool command is a POSIX shell script.");
        var runner = new FakeAspectRunner(_time);
        ReviewCommandDto[] plan =
        [
            new("verify-tool", "build-tests", "sh", ["-c", "exit 127"]),
            .. Aspects(2),
        ];
        var workspace = await PreparedAsync("attempt-tool-stops", plan, runner);

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal("ToolUnavailable", failure.Classification);
        Assert.Empty(runner.Started);
    }

    [Fact]
    public async Task Codex_input_too_large_refusal_is_review_infrastructure()
    {
        var runner = new FakeAspectRunner(_time)
        {
            Reply = _ => new ProcessResult(1, string.Empty,
                "Error: turn/start: Input exceeds the maximum length of 1048576 characters. " +
                "(code -32602), data: {\"input_error_code\":\"input_too_large\",\"actual_chars\":1071145}"),
        };
        var workspace = await PreparedAsync("attempt-input-refused", [Aspect(1)], runner);

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(
            () => workspace.ExecutePlanAsync(default));

        Assert.Equal(ReviewCliRefusalPolicy.InputTooLarge, failure.Classification);
        Assert.Equal("ReviewInfra", failure.Evidence!.Outcome);
        Assert.Contains("input_too_large", failure.Message);
        Assert.Single(failure.Evidence.Commands);
    }

    [Fact]
    public async Task Delivery_sized_visual_prompt_is_bounded_before_the_cli_and_reports_omissions()
    {
        var runner = new FakeAspectRunner(_time);
        var aspect = Aspect(1) with
        {
            StepId = "aspect-visual-review",
            Aspect = "visual-review",
            Prompt = new string('x', 1_071_145),
        };
        var workspace = await PreparedAsync("attempt-large-visual", [aspect], runner);

        var evidence = await workspace.ExecutePlanAsync(default);

        var prompt = Assert.Single(runner.Prompts);
        Assert.True(prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        Assert.Contains("Authored context:", prompt);
        var report = Assert.Single(evidence.Artifacts, artifact =>
            artifact.Name == "review-input-budget-aspect-visual-review.txt");
        Assert.Contains("Authored context:", System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(report.ContentBase64!)));
    }

    [Fact]
    public async Task An_aspect_infrastructure_failure_cancels_the_running_aspects_and_reports_all_evidence()
    {
        var runner = new FakeAspectRunner(_time);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (command, ct) => command.StepId switch
        {
            "aspect-1" => finishFirst.Task,
            "aspect-2" => failSecond.Task,
            _ => Task.Delay(Timeout.InfiniteTimeSpan, _time, ct),
        };
        runner.Reply = command => command.StepId == "aspect-2"
            ? new ProcessResult(124, string.Empty, "killed on its budget")
            : null;
        var workspace = await PreparedAsync("attempt-aspect-timeout", Aspects(4), runner);
        var firstRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var attempt = workspace.ExecutePlanAsync(default, resume: null, checkpoint: (_, _) =>
        {
            firstRecorded.TrySetResult();
            return Task.CompletedTask;
        });
        await runner.InFlightReached(4).WaitAsync(Patience);
        finishFirst.SetResult();
        await firstRecorded.Task.WaitAsync(Patience);
        failSecond.SetResult();
        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => attempt.WaitAsync(Patience));

        Assert.Equal("AspectTimeout", failure.Classification);
        Assert.Equal(["aspect-3", "aspect-4"], runner.Cancelled.Order());
        Assert.Equal(["aspect-1", "aspect-2"], failure.Evidence!.Commands.Select(item => item.StepId));
    }

    [Fact]
    public async Task A_blocking_verdict_does_not_stop_the_other_aspects()
    {
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command => command.StepId == "aspect-1"
            ? new ProcessResult(
                0,
                "[[ASPECT_VERDICT: status=block; summary=Aspect one refuses the change.; "
                + "evidence_checked=feature.txt; missing=a test]]",
                string.Empty)
            : null;
        var workspace = await PreparedAsync("attempt-block-continues", Aspects(4), runner);

        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);

        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Empty(runner.Cancelled);
        Assert.Equal(["block", "pass", "pass", "pass"], evidence.Verdicts.Select(item => item.Status));
    }

    /// <summary>AGT-5491: only the aspect that named no text runs again, and only once.</summary>
    [Theory]
    [InlineData("items", "block", "missing-content", "ProductFailure")]
    [InlineData("none", "concerns", ReviewVerdictCitationPolicy.BlockWithoutCitation, "Pass")]
    [InlineData("unparseable", "concerns", ReviewVerdictCitationPolicy.BlockWithoutCitation, "Pass")]
    [InlineData("withdrawn", "pass", "RemoteAspectVerdict", "Pass")]
    [InlineData("failed", "block", "RemoteAspectVerdict", "ProductFailure")]
    public async Task Content_block_without_items_repeats_only_its_aspect_once(
        string second, string status, string classification, string outcome)
    {
        const string first = "[[ASPECT_VERDICT: status=block; summary=The document does not list the key.; "
            + "evidence_checked=feature.txt:1; missing=the key]]";
        var runner = new FakeAspectRunner(_time) { Usage = _ => new RemoteAgentUsage("gpt-5.4-mini", 10, 2, 0, 0, false) };
        var calls = 0;
        runner.Reply = command => command.Aspect != "documentation-impact" ? null
            : Interlocked.Increment(ref calls) == 1 ? new ProcessResult(0, first, "") : second switch
            {
                "items" => new ProcessResult(0, """
                    [[ASPECT_VERDICT: status=block; summary=The key is absent.; evidence_checked=feature.txt:1; missing=the key; classification=missing-content; expected=["usage.key"]; expected_in=feature.txt]]
                    """, ""),
                "none" => new ProcessResult(0, first, ""),
                "unparseable" => new ProcessResult(0, "No verdict.", ""),
                "failed" => new ProcessResult(1, "", "CLI unavailable"),
                _ => null,
            };
        var workspace = await PreparedAsync("attempt-content-" + second,
            [Aspect(1), Aspect(2) with { StepId = "aspect-documentation-impact", Aspect = "documentation-impact" }], runner);

        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);

        Assert.Equal(["aspect-1", "aspect-documentation-impact", "aspect-documentation-impact"], runner.Started.Order());
        Assert.Single(runner.Prompts, prompt => prompt.Contains("Repeat this aspect: name the missing text", StringComparison.Ordinal));
        Assert.Equal(outcome, evidence.Outcome);
        var verdict = evidence.Verdicts.Single(item => item.Aspect == "documentation-impact");
        Assert.Equal(status, verdict.Status);
        Assert.Equal(classification, verdict.Classification);
        Assert.Equal(second == "items" ? "delivered feature" : null,
            Text(ReviewContentClaimPolicy.FileArtifactName("documentation-impact"))?.TrimEnd());
        Assert.Equal(second == "failed" ? null : first, Text("review-first-reply-aspect-documentation-impact.txt"));
        Assert.Equal(20, evidence.Commands.Single(item => item.Aspect == "documentation-impact").InputTokens);

        string? Text(string name) => evidence.Artifacts.SingleOrDefault(item => item.Name == name) is { } artifact
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(artifact.ContentBase64!)) : null;
    }

    [Fact]
    public async Task Block_for_wrong_behavior_is_not_repeated()
    {
        var runner = new FakeAspectRunner(_time)
        {
            Reply = _ => new ProcessResult(0, "[[ASPECT_VERDICT: status=block; summary=The missing guard loses the last row.; "
                + "evidence_checked=feature.txt:1; missing=a guard; classification=wrong-behavior]]", ""),
        };
        var workspace = await PreparedAsync("attempt-wrong-behavior",
            [Aspect(1) with { StepId = "aspect-requirement-fit", Aspect = "requirement-fit" }], runner);

        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);

        Assert.Single(runner.Started);
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal("block", Assert.Single(evidence.Verdicts).Status);
    }

    [Theory]
    [InlineData("addressed", "Pass")]
    [InlineData("still-present", "ProductFailure")]
    public async Task Earlier_defect_in_base_is_checked_at_delivery_even_when_only_feature_changes(
        string disposition, string outcome)
    {
        var prior = Prior(1);
        var finder = Aspect(1) with
        {
            StepId = "aspect-code-quality", Aspect = "code-quality",
            FindingVerifier = new("claude", "claude-opus-5-5", "medium", true),
        };
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command =>
        {
            if (command.StepId == ReviewFindingVerificationPolicy.StepId)
            {
                Assert.Contains(prior.Id!, command.Prompt);
                return new ProcessResult(0, """
                    REVIEW_FINDING_VERDICT {"id":1,"verdict":"confirmed","evidence":"product.txt:1","reason":"The original reader still drops this header."}
                    """, "");
            }
            Assert.Contains("1: immutable product", command.Prompt);
            Assert.Contains("feature.txt", command.Prompt);
            return new ProcessResult(0, Recheck(prior, disposition) + PassMarker, "");
        };
        var workspace = await PreparedAsync("prior-in-base", [finder], runner, open: [prior]);
        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);
        Assert.Equal(outcome, evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        if (disposition == "addressed")
            Assert.Equal("addressed", Assert.Single(verdict.FindingRechecks!).Disposition);
        else
            Assert.Equal("block", Assert.Single(verdict.FindingVerification!.Findings).Disposition);
    }

    [Fact]
    public async Task Omitted_excerpt_cannot_be_closed_with_a_nonexistent_line_even_on_retry()
    {
        var open = Enumerable.Range(1, 400).Select(Prior).ToArray();
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command =>
        {
            var answer = Recheck(open[^1], "addressed").Replace("product.txt:1", "product.txt:500");
            return new ProcessResult(0, answer + PassMarker, "");
        };
        var workspace = await PreparedAsync("omitted",
            [Aspect(1) with { StepId = "aspect-code-quality", Aspect = "code-quality" }], runner, open: open);
        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);

        Assert.Contains(open[^1].Id + " product.txt Read [excerpt omitted", runner.Prompts.First());
        var answers = Assert.Single(evidence.Verdicts).FindingRechecks!;
        var invalid = Assert.Single(answers, answer => answer.Id == open[^1].Id);
        Assert.Equal("not-rechecked", invalid.Disposition);
        Assert.Equal("Input limit", invalid.Reason);
        Assert.Equal(2, runner.Started.Count);
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, 400)]
    [InlineData(true, false, 400)]
    public async Task Recurrence_blocks_at_settlement_without_a_verifier(bool retry, bool followUp, int count)
    {
        var open = Enumerable.Range(1, count).Select(Prior).ToArray();
        var prior = open[^1];
        var prompt = CodeQualityReviewPolicy.ProtocolHeading;
        var marker = PassMarker;
        if (followUp)
        {
            prompt = CodeQualityReviewPolicy.WithPreviousFinding(prompt, "previous",
                new("code-quality", "block", CodeQualityReviewPolicy.Confirmed, prior.Violation, prior.Evidence, prior.Contract));
            marker = PassMarker.Replace("status=pass;", "status=pass; classification=quality-rechecked;");
        }
        var finder = Aspect(1) with
        {
            StepId = "aspect-code-quality", Aspect = "code-quality", Prompt = prompt,
        };
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command =>
        {
            var answer = Recheck(prior, "still-present");
            if (command.StepId != finder.StepId) return new ProcessResult(0, retry ? answer : "", "");
            return new ProcessResult(0, retry ? marker : answer + marker, "");
        };
        var workspace = await PreparedAsync("no-verifier", [finder], runner, open: open);
        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);
        if (count > 1)
            Assert.Contains(prior.Id + " product.txt Read [excerpt omitted", runner.Prompts.First());
        Assert.Equal("ProductFailure", evidence.Outcome);
        Assert.Equal(retry || count > 1 ? 2 : 1, runner.Started.Count);

        var report = new ReviewReportRequest("executor", "instance", "lease", 1, "report",
            evidence.Outcome, null, null, evidence.Workspace, workspace.EnvironmentEvidence(),
            evidence.Commands, evidence.Artifacts, evidence.Verdicts);
        var normalized = ReviewVerdictCitationPolicy.NormalizeReport(report, ["code-quality"],
            new ReviewPlanDto([finder], ["code-quality"]), open);
        var settled = ReviewFindingIdentity.Record(normalized, "task", new(open, []), normalized.Outcome);
        var recurrence = Assert.Single(settled.FindingRound!.Rechecks, item => item.Disposition == "still-present");
        Assert.Equal(prior.Id, recurrence.Id);
        Assert.Equal(count, settled.FindingRound.Rechecks.Count);
        Assert.Equal(count, settled.FindingRound.OpenFindings.Count);
    }

    [Fact]
    public async Task Retry_rebuilds_omitted_excerpts_for_only_the_two_unanswered_findings()
    {
        var open = Enumerable.Range(1, 400).Select(Prior).ToArray();
        var answered = open[..^2];
        var missing = open[^2..];
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command => command.StepId == "aspect-code-quality"
            ? new ProcessResult(0, string.Concat(answered.Select(item => Recheck(item, "addressed"))) + PassMarker, "")
            : new ProcessResult(0, Recheck(missing[0], "addressed"), "");
        var workspace = await PreparedAsync("retry-omitted",
            [Aspect(1) with { StepId = "aspect-code-quality", Aspect = "code-quality" }], runner, open: open);
        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);

        Assert.Equal(["aspect-code-quality", "aspect-code-quality-recheck"], runner.Started);
        var first = runner.Prompts.First();
        var retry = runner.Prompts.Last();
        Assert.All(answered, item => Assert.DoesNotContain(item.Id!, retry));
        Assert.All(missing, item =>
        {
            Assert.Contains(item.Id + " product.txt Read [excerpt omitted", first);
            Assert.Contains(item.Id + " product.txt Read\nContract: " + item.Contract
                + "\nDefect: " + item.Violation + "\nPrior: product.txt:1\n1: immutable product", retry);
        });
        Assert.True(retry.Length <= ReviewAspectInputBudget.MaximumRecheckCharacters);
        var answers = Assert.Single(evidence.Verdicts).FindingRechecks!;
        Assert.Equal(open.Length - 1, answers.Count(item => item.Disposition == "addressed"));
        Assert.Equal("No model answer", Assert.Single(answers, item => item.Id == missing[1].Id).Reason);
    }

    [Fact]
    public async Task Recheck_questions_repeat_once_only_for_the_two_missing_ids()
    {
        var prior = Enumerable.Range(1, 5).Select(Prior).ToArray();
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command =>
        {
            if (command.StepId == "aspect-code-quality")
                return new ProcessResult(0, string.Concat(prior.Take(3).Select(item => Recheck(item, "addressed")))
                    + Recheck(prior[3], "addressed").Replace("product.txt:1", "no location") + PassMarker, "");
            Assert.DoesNotContain("feature.txt", command.Prompt);
            Assert.All(prior.Take(3), item => Assert.DoesNotContain(item.Id!, command.Prompt));
            Assert.All(prior.Skip(3), item => Assert.Contains(item.Id!, command.Prompt));
            Assert.Contains("immutable product", command.Prompt);
            return new ProcessResult(0, Recheck(prior[3], "addressed"), "");
        };
        var workspace = await PreparedAsync("missing-two",
            [Aspect(1) with { StepId = "aspect-code-quality", Aspect = "code-quality" }], runner, open: prior);
        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);
        Assert.Equal(["aspect-code-quality", "aspect-code-quality-recheck"], runner.Started);
        var answers = Assert.Single(evidence.Verdicts).FindingRechecks!;
        Assert.Equal(4, answers.Count(item => item.Disposition == "addressed"));
        Assert.Equal("No model answer", Assert.Single(answers, item => item.Id == prior[4].Id).Reason);
    }

    [Fact]
    public async Task Missing_source_and_out_of_range_evidence_never_close_the_old_finding()
    {
        var deleted = Prior(1) with { Evidence = "gone.txt:1", Subject = "gone.txt Read" };
        var current = Prior(2);
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command =>
        {
            Assert.Contains("File missing", command.Prompt);
            Assert.Contains(current.Id!, command.Prompt);
            var records = Recheck(deleted, "addressed").Replace("product.txt:1", "gone.txt:1")
                + Recheck(current, "addressed").Replace("product.txt:1", "product.txt:500");
            return new ProcessResult(0, records + PassMarker, "");
        };
        var workspace = await PreparedAsync("deleted",
            [Aspect(1) with { StepId = "aspect-code-quality", Aspect = "code-quality" }], runner, open: [deleted, current]);
        var receipt = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);
        var answers = Assert.Single(receipt.Verdicts).FindingRechecks!;
        Assert.Equal("Pass", receipt.Outcome);
        Assert.Equal(2, runner.Started.Count);
        Assert.Equal(["Material missing", "No model answer"], answers.Select(answer => answer.Reason));
        Assert.All(answers, answer => Assert.Equal("not-rechecked", answer.Disposition));
    }

    private const string PassMarker = "[[ASPECT_VERDICT: status=pass; summary=Checked the repair.; evidence_checked=product.txt:1; missing=none]]";

    private static ReviewFindingClaim Prior(int index)
        => new("product.txt Read", "Preserve the header", $"Header {index} is skipped", "product.txt:1")
        {
            Id = "rfi_" + index.ToString("x64"),
        };

    private static string Recheck(ReviewFindingClaim claim, string disposition)
        => "REVIEW_FINDING_RECHECK " + System.Text.Json.JsonSerializer.Serialize(new
        {
            id = claim.Id, disposition, evidence = "product.txt:1 Inspected header handling.",
        }) + "\n";

    [Theory]
    [InlineData("confirmed", "ProductFailure", "block")]
    [InlineData("unconfirmed", "Pass", "concern")]
    [InlineData("unavailable", "Pass", "concern")]
    [InlineData(null, "ProductFailure", "block")]
    public async Task Code_quality_only_blocks_corroborated_findings_and_checkpoints_the_receipt(
        string? reply, string outcome, string disposition)
    {
        const string finderId = "aspect-code-quality";
        var verifierId = ReviewFindingVerificationPolicy.StepId;
        var finder = Aspect(1) with
        {
            StepId = finderId,
            Aspect = "code-quality",
            FindingVerifier = reply is null ? null : new("claude", "claude-opus-5-5", "medium", true),
        };
        var runner = new FakeAspectRunner(_time);
        runner.Reply = command =>
        {
            if (command.StepId == finderId)
                return new ProcessResult(0, """
                    REVIEW_FINDING {"subject":"feature.txt","contract":"Every feature has a header","violation":"The reader skips the first feature","evidence":"feature.txt:1"}
                    [[ASPECT_VERDICT: status=block; classification=quality-confirmed; summary=The header is missing; evidence_checked=feature.txt:1; missing=header]]
                    """, "");
            Assert.Equal(verifierId, command.StepId);
            Assert.Equal("claude-opus-5-5", command.Model);
            Assert.Equal("medium", command.ThinkingLevel);
            Assert.Contains("feature.txt:1", command.Prompt);
            Assert.Contains("Every feature has a header", command.Prompt);
            Assert.Contains("The reader skips the first feature", command.Prompt);
            return reply == "unavailable"
                ? new ProcessResult(127, "", "CLI unavailable")
                : new ProcessResult(0, $$"""
                    REVIEW_FINDING_VERDICT {"id":1,"verdict":"{{reply}}","evidence":"feature.txt:1","reason":"Checked the reader and the delivered header."}
                    """, "");
        };
        var workspace = await PreparedAsync("attempt-quality-verification", [finder], runner);
        ReviewExecutionCheckpoint? checkpoint = null;
        var evidence = await workspace.ExecutePlanAsync(default, resume: null, checkpoint: (progress, _) =>
        {
            checkpoint = progress;
            return Task.CompletedTask;
        });

        Assert.Equal(outcome, evidence.Outcome);
        var verdict = Assert.Single(evidence.Verdicts);
        if (reply is null)
        {
            Assert.Equal("block", verdict.Status);
            Assert.Null(verdict.FindingVerification);
            Assert.Equal([finderId], runner.Started);
            return;
        }
        var verification = Assert.IsType<ReviewFindingVerification>(verdict.FindingVerification);
        Assert.Equal("block", verification.FinderStatus);
        var finding = Assert.Single(verification.Findings);
        Assert.Equal(reply, finding.VerifierVerdict);
        Assert.Equal(disposition, finding.Disposition);
        if (disposition == "concern")
        {
            Assert.Equal("concerns", verdict.Status);
            Assert.Equal(CodeQualityReviewPolicy.Uncorroborated, verdict.Classification);
            Assert.Empty(verdict.FindingClaims!);
        }
        else
            Assert.Single(verdict.FindingClaims!);
        if (reply == "unavailable")
            Assert.Contains("verification was unavailable", verdict.Summary);

        Assert.NotNull(checkpoint);
        var resumed = await workspace.ExecutePlanAsync(default, checkpoint, checkpoint: null);
        Assert.Equal(outcome, resumed.Outcome);
        Assert.Equal(finding, Assert.Single(Assert.Single(resumed.Verdicts).FindingVerification!.Findings));
        Assert.Equal([finderId, verifierId], runner.Started);
    }

    [Fact]
    public async Task Six_aspects_never_run_more_than_four_at_a_time()
    {
        var runner = new FakeAspectRunner(_time);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (_, ct) => release.Task.WaitAsync(ct);
        var workspace = await PreparedAsync("attempt-cap-four", Aspects(6), runner);

        var attempt = workspace.ExecutePlanAsync(default);
        await runner.InFlightReached(4).WaitAsync(Patience);
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3", "aspect-4"], runner.Started.Order());
        release.SetResult();
        var evidence = await attempt.WaitAsync(Patience);

        Assert.Equal(4, runner.MaxInFlight);
        Assert.Equal(6, evidence.Verdicts.Count);
    }

    [Fact]
    public async Task Parallelism_one_runs_the_aspects_serially_in_plan_order()
    {
        var runner = new FakeAspectRunner(_time);
        var workspace = await PreparedAsync("attempt-serial", Aspects(4), runner, aspectParallelism: 1);

        var evidence = await workspace.ExecutePlanAsync(default).WaitAsync(Patience);

        Assert.Equal(1, runner.MaxInFlight);
        Assert.Equal(["aspect-1", "aspect-2", "aspect-3", "aspect-4"], runner.Started);
        Assert.Equal(4, evidence.Verdicts.Count);
    }

    private static ReviewCommandDto[] ClaudeAspects(int count)
        => Aspects(count).Select(command => command with
        {
            FileName = "claude",
            CliType = "claude",
            Model = "claude-opus-5-5",
            Prompt = "Shared brief\n<!-- remote-review-shared-material-v1 -->\nAspect " + command.Aspect,
        }).ToArray();

    [Fact]
    public async Task Claude_siblings_start_on_the_lead_aspects_first_streamed_usage_not_on_its_end()
    {
        var runner = new FakeAspectRunner(_time) { SharesPrefix = _ => true };
        var leadStreams = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.FirstEvent = (command, ct) => command.StepId == "aspect-1"
            ? leadStreams.Task.WaitAsync(ct) : Task.CompletedTask;
        runner.StreamedUsage = _ => new RemoteAgentUsage("claude-opus-5-5", 3, 1, 10_700, 52_000, false);
        runner.Work = (_, ct) => release.Task.WaitAsync(ct);
        var workspace = await PreparedAsync("attempt-cache-lead", ClaudeAspects(4), runner);

        var attempt = workspace.ExecutePlanAsync(default);
        await runner.InFlightReached(1).WaitAsync(Patience);
        Assert.Equal(["aspect-1"], runner.Started);
        leadStreams.SetResult();
        // The lead is still running: its siblings start on its first usage.
        await runner.InFlightReached(4).WaitAsync(Patience);
        Assert.Equal(4, runner.MaxInFlight);
        release.SetResult();
        var evidence = await attempt.WaitAsync(Patience);

        Assert.Equal("Pass", evidence.Outcome);
        var launches = runner.Launches.ToArray();
        Assert.Equal(4, launches.Length);
        Assert.All(launches, launch => Assert.True(launch.SharedPrefixLength > 0));
        var shared = launches.Select(launch => launch.Prompt[..launch.SharedPrefixLength]).ToArray();
        Assert.All(shared, prefix => Assert.Equal(shared[0], prefix));
        Assert.StartsWith("Shared brief", shared[0]);
        Assert.Contains("feature.txt", shared[0]);
        Assert.DoesNotContain("remote-review-shared-material-v1", shared[0]);
        Assert.DoesNotContain("Aspect aspect-", shared[0]);
        foreach (var launch in launches)
            Assert.Contains("Aspect " + launch.StepId, launch.Prompt[launch.SharedPrefixLength..]);
    }

    [Fact]
    public async Task Claude_siblings_start_when_the_lead_ends_without_streamed_usage()
    {
        var runner = new FakeAspectRunner(_time) { SharesPrefix = _ => true };
        var releaseLead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (command, ct) => command.StepId == "aspect-1"
            ? releaseLead.Task.WaitAsync(ct) : releaseRest.Task.WaitAsync(ct);
        var workspace = await PreparedAsync("attempt-cache-no-usage", ClaudeAspects(4), runner);

        var attempt = workspace.ExecutePlanAsync(default);
        await runner.InFlightReached(1).WaitAsync(Patience);
        Assert.Equal(["aspect-1"], runner.Started);
        releaseLead.SetResult();
        // No serial fallback: the siblings run in parallel.
        await runner.InFlightReached(3).WaitAsync(Patience);
        releaseRest.SetResult();
        var evidence = await attempt.WaitAsync(Patience);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Equal(3, runner.MaxInFlight);
    }

    [Fact]
    public async Task Aspects_start_together_when_the_runner_cannot_share_the_prefix()
    {
        var runner = new FakeAspectRunner(_time);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (_, ct) => release.Task.WaitAsync(ct);
        var workspace = await PreparedAsync("attempt-cache-unsupported", ClaudeAspects(4), runner);

        var attempt = workspace.ExecutePlanAsync(default);
        await runner.InFlightReached(4).WaitAsync(Patience);
        release.SetResult();
        await attempt.WaitAsync(Patience);

        Assert.Equal(4, runner.MaxInFlight);
    }

    [Fact]
    public async Task An_aspect_on_another_model_does_not_wait_for_the_lead()
    {
        var runner = new FakeAspectRunner(_time) { SharesPrefix = _ => true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (_, ct) => release.Task.WaitAsync(ct);
        var plan = ClaudeAspects(3);
        plan[2] = plan[2] with { Model = "claude-sonnet-5-5" };
        var workspace = await PreparedAsync("attempt-cache-other-model", plan, runner);

        var attempt = workspace.ExecutePlanAsync(default);
        await runner.InFlightReached(2).WaitAsync(Patience);
        Assert.Equal(["aspect-1", "aspect-3"], runner.Started.Order());
        release.SetResult();
        await attempt.WaitAsync(Patience);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_claude_group_after_a_codex_aspect_starts_its_own_lead()
    {
        var runner = new FakeAspectRunner(_time) { SharesPrefix = _ => true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (_, ct) => release.Task.WaitAsync(ct);
        var plan = ClaudeAspects(3);
        plan[0] = plan[0] with { CliType = "codex", FileName = "codex", Model = "gpt-5.4-mini" };
        var workspace = await PreparedAsync("attempt-mixed-cli-lead", plan, runner);
        var attempt = workspace.ExecutePlanAsync(default);
        try
        {
            await runner.InFlightReached(2).WaitAsync(Patience);
            Assert.Equal(["aspect-1", "aspect-2"], runner.Started.Order());
        }
        finally
        {
            release.TrySetResult();
            await attempt.WaitAsync(Patience);
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Codex_layout_does_not_enable_lead_scheduling_without_cache_receipt_evidence()
    {
        var runner = new FakeAspectRunner(_time) { SharesPrefix = _ => true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (_, ct) => release.Task.WaitAsync(ct);
        var plan = ClaudeAspects(4).Select(command => command with
        {
            CliType = "codex", FileName = "codex", Model = "gpt-5.4-mini",
        }).ToArray();
        var workspace = await PreparedAsync("attempt-codex-no-lead", plan, runner);
        var attempt = workspace.ExecutePlanAsync(default);
        try
        {
            await runner.InFlightReached(4).WaitAsync(Patience);
            Assert.Equal(4, runner.MaxInFlight);
        }
        finally
        {
            release.TrySetResult();
            await attempt.WaitAsync(Patience);
        }
    }

    [Theory]
    [InlineData("level")]
    [InlineData("arguments")]
    [InlineData("executable")]
    [InlineData("directory")]
    [InlineData("prefix")]
    [InlineData("override")]
    [InlineData("cli")]
    [InlineData("activity")]
    [Trait("Category", "MachineBound")]
    public async Task Incompatible_aspects_do_not_wait_for_the_lead(string difference)
    {
        var runner = new FakeAspectRunner(_time) { SharesPrefix = _ => true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Work = (_, ct) => release.Task.WaitAsync(ct);
        var plan = ClaudeAspects(3);
        plan[2] = difference switch
        {
            "level" => plan[2] with { ThinkingLevel = "low" },
            "arguments" => plan[2] with { Arguments = ["--tools", ""] },
            "executable" => plan[2] with { FileName = "/other/claude" },
            "directory" => plan[2] with { WorkingSubdir = "docs" },
            "prefix" => plan[2] with { Prompt = "Different brief\n<!-- remote-review-shared-material-v1 -->\nAspect 3" },
            "override" => plan[2] with { Prompt = "Authored override." },
            "activity" => plan[2] with { Prompt = plan[2].Prompt!.Replace("\nAspect",
                "\n## Recent log\nExtra activity\n<!-- remote-review-aspect-instructions-v1 -->\nAspect", StringComparison.Ordinal) },
            _ => plan[2] with { CliType = "codex", Model = "gpt-5.4-mini" },
        };
        var workspace = await PreparedAsync("attempt-incompatible-" + difference, plan, runner);

        var attempt = workspace.ExecutePlanAsync(default);
        try
        {
            await runner.InFlightReached(2).WaitAsync(Patience);
            Assert.Equal(["aspect-1", "aspect-3"], runner.Started.Order());
        }
        finally
        {
            release.TrySetResult();
            await attempt.WaitAsync(Patience);
        }
    }

    [Fact]
    public void Stock_sized_delivery_evidence_and_instructions_fit_without_new_omissions()
    {
        var common = "## Task body (`prompt.md`)\n" + new string('b', 64_000)
            + "\n## results/ folder inventory\n" + new string('r', 24_000)
            + "\n## Status summary (the agent's own report)\n" + new string('s', 16_000) + "STATUS-END\n";
        var activity = "## Recent log (last lines)\n" + new string('l', 5_000);
        var result = ReviewAspectInputBudget.Compose(common + RemoteReviewWorkspace.SharedMaterialMarker
            + activity + "<!-- remote-review-aspect-instructions-v1 -->" + new string('i', 5_000),
            "Authoritative diff", "");

        Assert.Equal("No review input omitted.", result.Report);
        Assert.Contains(common, result.Prompt[..result.SharedPrefixLength]);
        Assert.Contains(activity, result.Prompt[..result.SharedPrefixLength]);
    }

    [Fact]
    public void Large_shared_context_is_bounded_independently_of_aspect_instructions()
    {
        var prefix = "## Status summary\n" + new string('s', 110_000);
        var activity = "## Recent log (last lines)\n" + new string('l', 20_000);
        var prompts = new[] { "Short verdict", new string('i', 80_000) + "Verdict tail" }
            .Select(instructions => ReviewAspectInputBudget.Compose(prefix
                + RemoteReviewWorkspace.SharedMaterialMarker + activity
                + "<!-- remote-review-aspect-instructions-v1 -->" + instructions,
                "Authoritative diff\n[[REVIEW_DIFF_TRUNCATED: file limit]]", "")).ToArray();

        Assert.True(prompts[0].SharedPrefixLength > 0);
        Assert.Equal(prompts[0].Prompt[..prompts[0].SharedPrefixLength],
            prompts[1].Prompt[..prompts[1].SharedPrefixLength]);
        Assert.All(prompts, result =>
        {
            Assert.True(result.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
            Assert.Contains("Shared review context", result.Report);
            Assert.Contains("Recent activity", result.Report);
            Assert.Contains("[[REVIEW_DIFF_TRUNCATED: file limit]]", result.Prompt);
            Assert.DoesNotContain("remote-review-", result.Prompt);
        });
        Assert.Contains("Verdict tail", prompts[1].Prompt);
        Assert.Contains("Aspect instructions", prompts[1].Report);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Activity_is_shared_only_by_consumers_and_overrides_keep_their_layout(string newline)
    {
        const string marker = "<!-- remote-review-aspect-instructions-v1 -->";
        var common = "Delivery context\n## Status summary\nAgent report\n";
        var activity = "## Recent log (last lines)\nActivity evidence\n";
        var results = Enumerable.Range(0, 4).Select(index => ReviewAspectInputBudget.Compose(
            (common + RemoteReviewWorkspace.SharedMaterialMarker + (index == 2 ? "" : activity)
                + marker + "Aspect " + index).ReplaceLineEndings(newline), "Authoritative diff", "")).ToArray();
        var shared = results.Select(result => result.Prompt[..result.SharedPrefixLength]).ToArray();
        Assert.All(shared, prefix => Assert.StartsWith(shared[2], prefix));
        Assert.Equal(shared[0], shared[1]);
        Assert.Equal(shared[0], shared[3]);
        Assert.DoesNotContain("Activity evidence", results[2].Prompt);
        Assert.All(results, result => Assert.Equal(1, result.Prompt.Split("Agent report").Length - 1));
        var authored = ReviewAspectInputBudget.Compose("Explicit override instructions.", "Authoritative diff", "");
        Assert.Equal(0, authored.SharedPrefixLength);
        Assert.StartsWith("Explicit override instructions.", authored.Prompt);
    }

    [Theory]
    [InlineData(-3, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(16, 4)]
    public void Configured_parallelism_is_clamped_between_serial_and_four(int configured, int expected)
        => Assert.Equal(expected, ReviewAspectFanOut.Normalize(configured));

    private static Dictionary<string, TaskCompletionSource> GatesFor(int count)
        => Enumerable.Range(1, count).ToDictionary(
            index => $"aspect-{index}",
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private static ReviewCommandDto[] Aspects(int count)
        => Enumerable.Range(1, count).Select(Aspect).ToArray();

    private static ReviewCommandDto Aspect(int index)
        => new(
            $"aspect-{index}",
            $"aspect-{index}",
            "codex",
            [],
            TimeoutSeconds: 30,
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: $"Grade aspect {index}.",
            CliType: CliSelection.CodexCli,
            Model: "gpt-5.4-mini",
            ThinkingLevel: "high");

    private async Task<RemoteReviewWorkspace> PreparedAsync(
        string attemptId,
        IReadOnlyList<ReviewCommandDto> plan,
        IReviewAgentCommandRunner runner,
        int aspectParallelism = ReviewAspectFanOut.MaximumParallelism,
        IReadOnlyList<ReviewFindingClaim>? open = null)
    {
        var sha = await SeedOriginAsync();
        var now = _time.GetUtcNow().UtcDateTime;
        var subject = new ReviewSubjectDto(
            "subject-" + attemptId,
            "task-" + attemptId,
            "run-" + attemptId,
            TaskServerClient.RepositoryIdentity(_origin)!,
            _origin,
            sha,
            SubjectRef,
            null,
            null,
            "coding-host",
            "policy",
            new ReviewPlanDto(
                plan,
                plan.Select(command => command.Aspect).ToArray(),
                IntegrationRef: "refs/heads/main"),
            now) { OpenFindings = open };
        var lease = new ReviewLeaseDto(
            "lease-" + attemptId,
            attemptId,
            subject.SubjectId,
            "review-executor",
            "review-instance",
            "review-host",
            1,
            now,
            now.AddMinutes(2),
            "active",
            $"review-{attemptId}-f1",
            25400);
        var options = new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "review-executor",
            RunnerName = "review-executor",
            Hostname = "review-host",
            BackendName = "remote-review",
            Role = "review",
            WorkDir = Path.Combine(_root, "coding"),
            ReviewWorkDir = Path.Combine(_root, "review"),
            BaseBranch = "main",
            ReviewAspectParallelism = aspectParallelism,
        };
        var workspace = new RemoteReviewWorkspace(options, subject, lease, _ => { }, runner);
        await workspace.PrepareAsync(null!, default);
        return workspace;
    }

    /// <summary>A main branch and a subject branch that adds <c>feature.txt</c>.</summary>
    private async Task<string> SeedOriginAsync()
    {
        if (Directory.Exists(_origin))
            return (await GitAsync(_origin, "rev-parse", SubjectRef)).StdOut.Trim();
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "--bare", _origin);
        await GitAsync(_root, "init", "-b", "main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "product.txt"), "immutable product");
        await GitAsync(seed, "add", "product.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "result");
        await GitAsync(seed, "remote", "add", "origin", _origin);
        await GitAsync(seed, "push", "origin", "main");
        await GitAsync(seed, "checkout", "-b", "task/aspects");
        await File.WriteAllTextAsync(Path.Combine(seed, "feature.txt"), "delivered feature");
        await GitAsync(seed, "add", "feature.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-m", "subject");
        await GitAsync(seed, "push", "origin", "task/aspects");
        return (await GitAsync(seed, "rev-parse", "HEAD")).StdOut.Trim();
    }

    private static async Task<ProcessResult> GitAsync(string workingDirectory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory);
        Assert.True(result.Success, result.StdErr);
        return result;
    }

    public void Dispose()
    {
        ResilientDirectory.TryDelete(_root);
    }

    private sealed class WorkerCrashedException : Exception;

    /// <summary>
    /// Records which aspects started or were cancelled, and the
    /// highest number in flight. By default an aspect passes at once.
    /// </summary>
    private sealed class FakeAspectRunner(FakeTimeProvider time) : IReviewAgentCommandRunner
    {
        private readonly ConcurrentQueue<(int Count, TaskCompletionSource Signal)> _inFlightWaiters = new();
        private int _inFlight;
        private int _maxInFlight;

        public Func<ReviewCommandDto, CancellationToken, Task> Work { get; set; } = (_, _) => Task.CompletedTask;
        public Func<ReviewCommandDto, ProcessResult?> Reply { get; set; } = _ => null;
        public Func<ReviewCommandDto, RemoteAgentUsage?> Usage { get; set; } = _ => null;
        public Func<ReviewCommandDto, bool> SharesPrefix { get; set; } = _ => false;
        public Func<ReviewCommandDto, CancellationToken, Task> FirstEvent { get; set; } = (_, _) => Task.CompletedTask;
        public Func<ReviewCommandDto, RemoteAgentUsage?> StreamedUsage { get; set; } = _ => null;
        public ConcurrentQueue<(string StepId, string Prompt, int SharedPrefixLength)> Launches { get; } = new();
        public ConcurrentQueue<string> Started { get; } = new();
        public ConcurrentQueue<string> Prompts { get; } = new();
        public ConcurrentQueue<string> Cancelled { get; } = new();
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public Task InFlightReached(int count) => Await(_inFlightWaiters, count, () => Volatile.Read(ref _inFlight));

        public string PlannedExecutable(ReviewCommandDto command) => command.FileName;

        public bool SharesReviewPrefix(ReviewCommandDto command) => SharesPrefix(command);

        public Task<CommandExecution> RunAsync(ReviewCommandDto command, ReviewAspectLaunch launch, CancellationToken ct)
        {
            Launches.Enqueue((command.StepId, command.Prompt ?? string.Empty, launch.SharedPrefixLength));
            if (launch.OnFirstUsage is { } notify)
                _ = FirstEvent(command, ct).ContinueWith(task =>
                {
                    if (task.IsCompletedSuccessfully && StreamedUsage(command) is { } usage) notify(usage);
                }, TaskScheduler.Default);
            return RunAsync(command, ct);
        }

        public async Task<CommandExecution> RunAsync(ReviewCommandDto command, CancellationToken ct)
        {
            var startedAt = time.GetUtcNow().UtcDateTime;
            Started.Enqueue(command.StepId);
            Prompts.Enqueue(command.Prompt ?? string.Empty);
            var counted = false;
            try
            {
                // Count the aspect only after Work has registered any fake timer.
                var work = Work(command, ct);
                var inFlight = Interlocked.Increment(ref _inFlight);
                counted = true;
                var max = Volatile.Read(ref _maxInFlight);
                while (inFlight > max && Interlocked.CompareExchange(ref _maxInFlight, inFlight, max) != max)
                    max = Volatile.Read(ref _maxInFlight);
                Signal(_inFlightWaiters, inFlight);
                await work;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Cancelled.Enqueue(command.StepId);
                throw;
            }
            finally
            {
                if (counted) Interlocked.Decrement(ref _inFlight);
            }
            var process = Reply(command) ?? new ProcessResult(
                0,
                $"[[ASPECT_VERDICT: status=pass; summary={command.Aspect} passed.; "
                + "evidence_checked=feature.txt; missing=none]]",
                string.Empty);
            return new CommandExecution(process, startedAt, time.GetUtcNow().UtcDateTime, null, Usage(command));
        }

        private static Task Await(
            ConcurrentQueue<(int Count, TaskCompletionSource Signal)> waiters,
            int count,
            Func<int> current)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Enqueue((count, signal));
            if (current() >= count) signal.TrySetResult();
            return signal.Task;
        }

        private static void Signal(ConcurrentQueue<(int Count, TaskCompletionSource Signal)> waiters, int reached)
        {
            foreach (var (count, signal) in waiters)
                if (reached >= count) signal.TrySetResult();
        }
    }
}
