using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Direct tests against <see cref="AspectRunnerService"/>. The CLI is
/// stubbed: each aspect's reply is supplied per-aspect-id so a
/// fixture can drive a deterministic mix of pass / concerns / block
/// responses without spinning up a model.
///
/// ADR-0025: an unparseable model reply must default to a Concerns
/// verdict (no silent durchwinken). The aspect runner writes one
/// <c>aspect-{id}.md</c> file per aspect into the job folder; the
/// frontmatter status token is the load-bearing field downstream
/// readers rely on.
/// </summary>
public class AspectRunnerTests : IDisposable
{
    private readonly string _jobFolder;

    public AspectRunnerTests()
    {
        _jobFolder = Path.Combine(Path.GetTempPath(), "aspect-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_jobFolder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_jobFolder, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task AllAspectsPass_OverallIsPass_NoConcernTags_AllMdsWritten()
    {
        var runner = BuildRunner(_ => "[[ASPECT_VERDICT: status=pass; summary=Looks fine.]]\n[[TASK_DONE]]");

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Pass, report.Overall);
        Assert.Empty(report.ConcernTagIds);
        Assert.Equal(4, report.Verdicts.Count);

        foreach (var aspect in new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" })
        {
            var path = Path.Combine(_jobFolder, $"aspect-{aspect}.md");
            Assert.True(File.Exists(path), $"missing aspect MD for {aspect}");
            var content = File.ReadAllText(path);
            Assert.Equal(AspectStatus.Pass, AspectVerdictParsing.ReadStatusFromReport(content));
            Assert.Contains("Looks fine.", content);
        }
    }

    [Fact]
    public async Task EachAspect_WritesStructuredJsonTwin_AlongsideMarkdown()
    {
        // Concept doc §5: the aspect runner now writes a structured
        // `aspect-{id}.json` source of truth next to the human-readable
        // `.md`. The JSON must carry the load-bearing fields the Files tab
        // and Result head read; the markdown twin stays for existing readers.
        var runner = BuildRunner(aspect => aspect switch
        {
            "code-quality" => "The helper duplicates foo().\n[[ASPECT_VERDICT: status=concerns; classification=quality-advisory; summary=Dead helper left behind.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        await runner.RunAsync(BuildInputs(),
            new[] { "code-quality" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        var mdPath = Path.Combine(_jobFolder, "aspect-code-quality.md");
        var jsonPath = Path.Combine(_jobFolder, "aspect-code-quality.json");
        Assert.True(File.Exists(mdPath), "markdown twin must still be written");
        Assert.True(File.Exists(jsonPath), "structured JSON source of truth must be written");

        var doc = AspectVerdictParsing.TryParseJson(File.ReadAllText(jsonPath));
        Assert.NotNull(doc);
        Assert.Equal("code-quality", doc!.Aspect);
        Assert.Equal("concerns", doc.Status);
        Assert.Equal("Dead helper left behind.", doc.Summary);
        Assert.Equal("quality:concerns", doc.Tag);
        Assert.Equal("claude-haiku-4-5", doc.Model);
        Assert.Contains("duplicates foo()", doc.Details);
        Assert.Equal(AspectVerdictParsing.AspectDocumentSchemaVersion, doc.SchemaVersion);
    }

    [Theory]
    [InlineData(12, 1, AspectStatus.Pass)]
    [InlineData(13, 2, AspectStatus.Block)]
    public async Task Visual_passes_share_one_verdict_and_keep_the_stronger_finding(int count, int calls, AspectStatus expected)
    {
        var results = Directory.CreateDirectory(Path.Combine(_jobFolder, "results"));
        for (var index = 0; index < count; index++)
            File.WriteAllBytes(Path.Combine(results.FullName, $"bars-{index:D2}-after-390-light.png"), ValidPng());
        var prompts = new List<string>();
        var runner = BuildRunner(_ => "");
        runner.CliRunner = (_, _, _, prompt, _, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult(prompts.Count == 1
                ? "[[ASPECT_VERDICT: status=pass; summary=Bars fit.; evidence_checked=bars-00-after-390-light.png: footer; missing=none]]"
                : "[[ASPECT_VERDICT: status=block; summary=Footer clipped.; evidence_checked=bars-12-after-390-light.png: footer; missing=Clipped footer text.]]");
        };
        var report = await runner.RunAsync(BuildInputs() with { ChangedPaths = ["frontend/layout.scss"] },
            ["visual-review"], "claude", "claude-sonnet-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(calls, prompts.Count);
        Assert.Contains("one theme is a concern", prompts[0]);
        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(expected, verdict.Status);
        var stored = AspectVerdictParsing.TryParseJson(await File.ReadAllTextAsync(Path.Combine(_jobFolder, "aspect-visual-review.json")));
        Assert.Equal(Enumerable.Range(0, count).Select(index => $"results/bars-{index:D2}-after-390-light.png"), stored!.Pictures!);
        Assert.Contains("Bars fit.", verdict.Summary);
        if (calls == 2)
        {
            Assert.Contains("Bars fit.", prompts[1]);
            Assert.Contains("bars-12-after-390-light.png", prompts[1]);
            Assert.Contains("Footer clipped.", verdict.Summary);
        }
    }

    [Theory]
    [InlineData(1, false, 0)]
    [InlineData(13, true, 12)]
    public async Task A_visual_pass_without_a_readable_answer_judged_no_picture(int count, bool firstReadable, int judged)
    {
        var results = Directory.CreateDirectory(Path.Combine(_jobFolder, "results"));
        for (var index = 0; index < count; index++)
            File.WriteAllBytes(Path.Combine(results.FullName, $"bars-{index:D2}-after-390-light.png"), ValidPng());
        var calls = 0;
        var runner = BuildRunner(_ => "");
        runner.CliRunner = (_, _, _, _, _, _) => Task.FromResult(++calls == 1 && firstReadable
            ? "[[ASPECT_VERDICT: status=pass; summary=Bars fit.; evidence_checked=bars-00-after-390-light.png: footer; missing=none]]"
            : "I could not finish.");

        await runner.RunAsync(BuildInputs() with { ChangedPaths = ["frontend/layout.scss"] },
            ["visual-review"], "claude", "claude-sonnet-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        var stored = AspectVerdictParsing.TryParseJson(await File.ReadAllTextAsync(Path.Combine(_jobFolder, "aspect-visual-review.json")));
        Assert.Equal(judged, stored!.Pictures!.Count);
    }

    [Fact]
    public async Task A_missing_theme_remains_a_concern_when_the_after_view_has_both_widths()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_jobFolder, "results", "bars"));
        foreach (var width in new[] { 390, 1440 })
            File.WriteAllBytes(Path.Combine(folder.FullName, $"after-{width}-light.png"), ValidPng());
        var runner = BuildRunner(_ => "");
        string? actualPrompt = null;
        runner.CliRunner = (_, _, _, prompt, _, _) =>
        {
            actualPrompt = prompt;
            return Task.FromResult("[[ASPECT_VERDICT: status=concerns; summary=Only light bars were delivered.; "
                + "evidence_checked=bars/after-390-light.png: footer; missing=Dark bars at both widths.]]");
        };
        var report = await runner.RunAsync(BuildInputs() with { ChangedPaths = ["frontend/layout.scss"] },
            ["visual-review"], "claude", "claude-sonnet-5", TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("one theme is a concern", actualPrompt);
        Assert.Contains("after-390-light.png", actualPrompt);
        Assert.Contains("after-1440-light.png", actualPrompt);
        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(AspectStatus.Concerns, verdict.Status);
        Assert.Contains("Dark bars", verdict.Missing);
    }

    [Fact]
    public async Task Visual_aspect_without_screenshot_names_missing_frontend_evidence()
    {
        var runner = BuildRunner(_ => "[[ASPECT_VERDICT: status=pass; summary=Looks fine.]]\n[[TASK_DONE]]");
        var inputs = BuildInputs() with
        {
            DiffSummary = "Files changed: 1",
            ChangedPaths = ["frontend/src/app/layout/footer.component.scss"],
        };

        var report = await runner.RunAsync(inputs, ["visual-review"], "claude",
            "claude-sonnet-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(AspectStatus.Concerns, verdict.Status);
        Assert.Contains("screenshot", verdict.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("footer.component.scss", verdict.EvidenceChecked);
    }

    [Fact]
    public async Task Visual_aspect_with_before_only_screenshot_names_missing_after_evidence()
    {
        var results = Path.Combine(_jobFolder, "results", "bars");
        Directory.CreateDirectory(results);
        File.WriteAllBytes(Path.Combine(results, "before-1920-light.png"), ValidPng());
        var runner = BuildRunner(_ => "[[ASPECT_VERDICT: status=pass; summary=Looks fine.]]\n[[TASK_DONE]]");
        var inputs = BuildInputs() with
        {
            ChangedPaths = ["frontend/src/app/layout/footer.component.scss"],
        };

        var report = await runner.RunAsync(inputs, ["visual-review"], "claude",
            "claude-sonnet-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(AspectStatus.Concerns, verdict.Status);
        Assert.Contains("after screenshots", verdict.Body);
    }

    [Fact]
    public async Task Visual_aspect_prioritizes_after_screenshot_beyond_eight_before_images()
    {
        var results = Path.Combine(_jobFolder, "results", "bars");
        Directory.CreateDirectory(results);
        for (var i = 0; i < 8; i++)
            File.WriteAllBytes(Path.Combine(results, $"before-{i:D2}.png"), ValidPng());
        File.WriteAllBytes(Path.Combine(results, "after-1920-light.png"), ValidPng());
        var runner = BuildRunner(_ => "[[ASPECT_VERDICT: status=pass; summary=Looks fine.]]\n[[TASK_DONE]]");
        var inputs = BuildInputs() with
        {
            ChangedPaths = ["frontend/src/app/layout/footer.component.scss"],
        };

        var report = await runner.RunAsync(inputs, ["visual-review"], "claude",
            "claude-sonnet-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Pass, Assert.Single(report.Verdicts).Status);
        Assert.Contains("after-1920-light.png", LocalVisualScreenshotEvidence.PromptSection(_jobFolder));
    }

    [Fact]
    public void Corrupt_local_images_do_not_hide_a_later_valid_after_screenshot()
    {
        var results = Path.Combine(_jobFolder, "results", "bars");
        Directory.CreateDirectory(results);
        for (var i = 0; i < 8; i++)
            File.WriteAllBytes(Path.Combine(results, $"after-{i:D2}.png"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(results, "after-99.png"), ValidPng());

        Assert.EndsWith("after-99.png", Assert.Single(LocalVisualScreenshotEvidence.Select(_jobFolder, null).Delivered));
        Assert.Contains("after-99.png", LocalVisualScreenshotEvidence.PromptSection(_jobFolder));
        Assert.Single(LocalVisualScreenshotEvidence.Images(_jobFolder));
    }

    [Theory]
    [InlineData("docs/operations/setup/linux-runner-host.md", false, "block", "quality-confirmed")]
    [InlineData("docs/operations/setup/other.md", false, "concerns", "review-concern-no-diff-evidence")]
    [InlineData(null, false, "concerns", "review-concern-no-diff-evidence")]
    [InlineData(null, true, "concerns", "review-concern-no-diff-evidence")]
    public async Task Code_quality_checks_the_delivery_citation_and_persists_the_disposition(
        string? changedPath, bool useCustomPrompt, string expectedStatus, string expectedClassification)
    {
        var runner = BuildRunner(_ =>
            "[[ASPECT_VERDICT: status=block; classification=quality-confirmed; summary=A failed verification still enables the launcher.; evidence_checked=docs/operations/setup/linux-runner-host.md migration step 3; missing=The migration shell block lacks a failure gate.]]\n[[TASK_DONE]]");
        var inputs = BuildInputs() with { ChangedPaths = changedPath is null ? null : [changedPath] };
        var report = await runner.RunAsync(inputs,
            ["code-quality"], "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None,
            promptForAspect: useCustomPrompt ? _ => "Review the delivery." : null);

        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(expectedStatus, AspectVerdictParsing.StatusToken(report.Overall));
        Assert.Equal(expectedStatus, AspectVerdictParsing.StatusToken(verdict.Status));
        Assert.Equal(expectedClassification, verdict.ReviewClassification);
        Assert.Equal("docs/operations/setup/linux-runner-host.md migration step 3", verdict.EvidenceChecked);
        Assert.Equal("The migration shell block lacks a failure gate.", verdict.Missing);
        var document = Assert.IsType<AspectDocument>(AspectVerdictParsing.TryParseJson(
            File.ReadAllText(Path.Combine(_jobFolder, "aspect-code-quality.json"))));
        Assert.Equal(expectedStatus, document.Status);
        Assert.Equal(verdict.ReviewClassification, document.ReviewClassification);
        Assert.Equal(verdict.EvidenceChecked, document.EvidenceChecked);
        Assert.Equal(verdict.Missing, document.Missing);
    }

    private static byte[] ValidPng() => PngFixture.Create(1, 1);

    [Fact]
    public async Task Code_quality_checkpoint_cannot_restore_a_block_without_the_delivery_diff()
    {
        const string path = "src/delivery.cs";
        var pipeline = BeginAspectPipeline();
        var runner = BuildRunner(_ =>
            "[[ASPECT_VERDICT: status=block; classification=quality-confirmed; summary=The launcher starts after verification fails.; evidence_checked=src/delivery.cs:42; missing=Honor the failed exit status.]]\n[[TASK_DONE]]",
            pipeline);
        var inputs = BuildInputs() with { ChangedPaths = [path] };
        var initial = await runner.RunAsync(inputs,
            ["code-quality"], "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(AspectStatus.Block, initial.Overall);

        var resumed = await runner.RunAsync(inputs with { ChangedPaths = null },
            ["code-quality"], "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Concerns, resumed.Overall);
        Assert.Equal("review-concern-no-diff-evidence", Assert.Single(resumed.Verdicts).ReviewClassification);
        Assert.Equal("concerns", pipeline.ReadRestartCheckpoint(_jobFolder, "aspect-code-quality")?.Verdict);
        var saved = AspectVerdictParsing.TryParseJson(File.ReadAllText(Path.Combine(_jobFolder, "aspect-code-quality.json")));
        Assert.Equal("concerns", saved?.Status);
    }

    /// <summary>AGT-5870: the conditions come with the answer of the aspect, so a review makes one call per aspect as before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_conditions_cost_no_further_model_call(bool listed)
    {
        File.WriteAllText(Path.Combine(_jobFolder, "prompt.md"), "# Task\n\n## Acceptance\n\n- The report exists.\n- It is short.\n");
        Directory.CreateDirectory(Path.Combine(_jobFolder, "results"));
        File.WriteAllText(Path.Combine(_jobFolder, "results", "status.md"), "Done.");
        var prompts = new System.Collections.Concurrent.ConcurrentBag<string>();
        var runner = BuildRunner(_ => "", BeginAspectPipeline());
        runner.CliRunner = (aspect, _, _, prompt, _, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult((listed && aspect == "requirement-fit"
                ? "REVIEW_CONDITION {\"number\":1,\"state\":\"proven\",\"proof\":\"The report is there.\",\"kind\":\"file\",\"reference\":\"results/status.md\"}\n"
                    + "REVIEW_CONDITION {\"number\":2,\"state\":\"proven\",\"proof\":\"One page.\",\"kind\":\"file\",\"reference\":\"results/gone.md\"}\n" : "")
                + "[[ASPECT_VERDICT: status=pass; summary=Done; evidence_checked=results/status.md; missing=none]]");
        };

        var report = await runner.RunAsync(BuildInputs(), ["requirement-fit", "documentation-impact"], "claude", "claude-haiku-4-5",
            TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(2, prompts.Count);
        Assert.Contains(prompts, prompt => prompt.Contains("1. The report exists.\n2. It is short.", StringComparison.Ordinal));
        Assert.Equal(AspectStatus.Pass, report.Overall);
        var conditions = report.Verdicts.Single(verdict => verdict.Aspect == "requirement-fit").Conditions!;
        Assert.Equal(listed ? ["proven", "open"] : ["open", "open"], conditions.Select(item => item.State));
        Assert.Null(report.Verdicts.Single(verdict => verdict.Aspect == "documentation-impact").Conditions);
        var stored = AspectVerdictParsing.TryParseJson(File.ReadAllText(Path.Combine(_jobFolder, "aspect-requirement-fit.json")))!;
        Assert.Equal(conditions, stored.Conditions);
    }

    private const string ContentBlockWithoutItems =
        "[[ASPECT_VERDICT: status=block; summary=The document does not list the key; evidence_checked=usage.md:1; missing=the key]]";

    [Fact]
    public async Task Local_content_block_without_items_is_repeated_once_and_then_only_a_concern()
    {
        var calls = 0;
        var runner = BuildRunner(_ => { calls++; return ContentBlockWithoutItems; }, BeginAspectPipeline());

        var report = await runner.RunAsync(BuildInputs(), ["documentation-impact"], "claude", "claude-haiku-4-5",
            TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(AspectStatus.Concerns, report.Overall);
        Assert.Equal("block-without-citation", Assert.Single(report.Verdicts).ReviewClassification);
    }

    /// <summary>AGT-5491: the local review checks the text that the repetition names in the reviewed commit.</summary>
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("usage.key", AspectStatus.Concerns, "block-refuted")]
    [InlineData("usage.other", AspectStatus.Block, null)]
    public async Task Local_content_block_is_repeated_once_and_checked_in_the_delivery(
        string item, AspectStatus status, string? classification)
    {
        var (repository, sha) = DeliveryWith("usage.md", "# Usage\n\n**usage.key** counts tokens.\n");
        File.WriteAllText(Path.Combine(_jobFolder, "prompt.md"), "Document `usage.key` and `usage.other`.");
        var calls = 0;
        var runner = BuildRunner(_ => ++calls == 1 ? ContentBlockWithoutItems
            : "[[ASPECT_VERDICT: status=block; summary=The key is absent; evidence_checked=usage.md:1; missing=the key; "
                + $"classification=missing-content; expected=[\"{item}\"]; expected_in=usage.md]]",
            BeginAspectPipeline());

        var report = await runner.RunAsync(BuildInputs() with
            {
                RepositoryPath = repository,
                ReviewedResultSha = sha,
            },
            ["documentation-impact"], "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(status, report.Overall);
        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(classification, verdict.ReviewClassification);
        Assert.Contains(ContentBlockWithoutItems, verdict.Body);
        if (classification == "block-refuted")
            Assert.Contains("\"usage.key\" is in usage.md at line 3.", verdict.Summary);
        if (status == AspectStatus.Block)
            Assert.Equal("\"usage.other\"", verdict.Missing);
    }

    /// <summary>AGT-5870: a test is a proof only when the reviewed commit declares it.</summary>
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("tests/ReportTests.cs::Report_exists", "proven", null)]
    [InlineData("tests/ReportTests.cs::Report_is_short", "open", "tests/ReportTests.cs has no test with this name.")]
    [InlineData("tests/Gone.cs::Report_exists", "open", "The delivery has no tests/Gone.cs.")]
    public async Task A_condition_is_proven_only_by_a_test_the_reviewed_commit_has(string reference, string state, string? reason)
    {
        var (repository, sha) = DeliveryWith("tests/ReportTests.cs",
            "public class ReportTests\n{\n    [Fact]\n    public void Report_exists() { }\n}\n");
        File.WriteAllText(Path.Combine(_jobFolder, "prompt.md"), "# Task\n\n## Acceptance\n\n- The report exists.\n");
        var runner = BuildRunner(_ => "REVIEW_CONDITION {\"number\":1,\"state\":\"proven\",\"proof\":\"The test reads the report.\",\"kind\":\"test\",\"reference\":\""
            + reference + "\"}\n[[ASPECT_VERDICT: status=pass; summary=Done; evidence_checked=tests; missing=none]]", BeginAspectPipeline());

        var report = await runner.RunAsync(BuildInputs() with { RepositoryPath = repository, ReviewedResultSha = sha },
            ["requirement-fit"], "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(30), CancellationToken.None);

        var condition = Assert.Single(Assert.Single(report.Verdicts).Conditions!);
        Assert.Equal((state, reason), (condition.State, condition.Reason));
    }

    private (string Repository, string Sha) DeliveryWith(string path, string text)
    {
        var repository = Path.Combine(_jobFolder, "repository");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repository, path))!);
        File.WriteAllText(Path.Combine(repository, path), text);
        Git("init");
        Git("add", path);
        Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "delivery");
        return (repository, Git("rev-parse", "HEAD").Trim());

        string Git(params string[] arguments)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = repository, RedirectStandardOutput = true, UseShellExecute = false,
            })!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            return output;
        }
    }

    [Theory]
    [InlineData("[[ASPECT_VERDICT: status=block; summary=Criterion 2 is unmet; missing=Criterion 2]]",
        null, "Criterion 2", AspectStatus.Concerns, "block-without-citation")]
    [InlineData("[[ASPECT_VERDICT: status=block; summary=Criterion 2 is unmet; evidence_checked=src/foo.ts; missing=none]]",
        "src/foo.ts", "none", AspectStatus.Concerns, "block-without-citation")]
    [InlineData("Status: block\n\nCriterion 2 is unmet.",
        null, null, AspectStatus.Concerns, "block-without-citation")]
    [InlineData("[[ASPECT_VERDICT: status=unknown; evidence_checked=src/foo.ts; missing=Criterion 2]]\n\nStatus: block",
        null, null, AspectStatus.Concerns, "block-without-citation")]
    [InlineData("[[ASPECT_VERDICT: status=block; summary=Criterion 2 is unmet; evidence_checked=src/foo.ts; missing=Criterion 2]]",
        "src/foo.ts", "Criterion 2", AspectStatus.Block, null)]
    public async Task Local_requirement_fit_applies_citation_policy_before_aggregation_and_persistence(
        string reply, string? evidenceChecked, string? missing, AspectStatus status, string? classification)
    {
        var pipeline = BeginAspectPipeline();
        var calls = 0;
        var runner = BuildRunner(_ =>
        {
            calls++;
            return reply + "\n[[TASK_DONE]]";
        }, pipeline);

        var report = await runner.RunAsync(BuildInputs(),
            ["requirement-fit"], "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(status, report.Overall);
        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(status, verdict.Status);
        Assert.Equal(classification, verdict.ReviewClassification);
        Assert.Equal(evidenceChecked, verdict.EvidenceChecked);
        Assert.Equal(missing, verdict.Missing);
        var markdown = File.ReadAllText(Path.Combine(_jobFolder, "aspect-requirement-fit.md"));
        Assert.Equal(status, AspectVerdictParsing.ReadStatusFromReport(markdown));
        using var json = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(_jobFolder, "aspect-requirement-fit.json")));
        Assert.Equal(AspectVerdictParsing.StatusToken(status), json.RootElement.GetProperty("status").GetString());
        Assert.Equal(evidenceChecked, ReadOptionalString("evidenceChecked"));
        Assert.Equal(missing, ReadOptionalString("missing"));
        Assert.Equal(classification, ReadOptionalString("reviewClassification"));

        var resumed = await runner.RunAsync(BuildInputs(),
            ["requirement-fit"], "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);
        var restored = Assert.Single(resumed.Verdicts);
        Assert.Equal(verdict.Conditions, restored.Conditions);
        Assert.Equal(verdict with { Body = verdict.Body.Trim(), Conditions = restored.Conditions }, restored);
        Assert.Equal(1, calls);

        string? ReadOptionalString(string name)
            => json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    [Fact]
    public async Task Local_aspect_preserves_evidence_checked_for_scoped_rereview()
    {
        var runner = BuildRunner(_ =>
            "[[ASPECT_VERDICT: status=concerns; summary=Dead assertion remains; evidence_checked=backend.Tests/FooTests.cs; missing=Remove the dead assertion.]]\n[[TASK_DONE]]");

        var report = await runner.RunAsync(
            BuildInputs(),
            ["code-quality"],
            "claude",
            "claude-haiku-4-5",
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal("backend.Tests/FooTests.cs", verdict.EvidenceChecked);
        var document = Assert.IsType<AspectDocument>(AspectVerdictParsing.TryParseJson(
            File.ReadAllText(Path.Combine(_jobFolder, "aspect-code-quality.json"))));
        Assert.Equal("backend.Tests/FooTests.cs", document.EvidenceChecked);
        Assert.Equal("Remove the dead assertion.", verdict.Missing);
        Assert.Equal(verdict.Missing, document.Missing);
    }

    [Fact]
    public async Task PassAspect_JsonTwin_HasNullTag()
    {
        var runner = BuildRunner(_ => "[[ASPECT_VERDICT: status=pass; summary=Looks fine.]]\n[[TASK_DONE]]");

        await runner.RunAsync(BuildInputs(),
            new[] { "requirement-fit" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        var doc = AspectVerdictParsing.TryParseJson(
            File.ReadAllText(Path.Combine(_jobFolder, "aspect-requirement-fit.json")));
        Assert.NotNull(doc);
        Assert.Equal("pass", doc!.Status);
        Assert.Null(doc.Tag);
    }

    [Fact]
    public async Task OneConcernsThreePasses_OverallIsConcerns_ConcernTagAddedForThatNamespace()
    {
        var runner = BuildRunner(aspect => aspect switch
        {
            "code-quality" => "[[ASPECT_VERDICT: status=concerns; classification=quality-advisory; summary=Dead helper left behind.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Concerns, report.Overall);
        Assert.Single(report.ConcernTagIds);
        Assert.Contains("quality:concerns", report.ConcernTagIds);

        var qualityMd = File.ReadAllText(Path.Combine(_jobFolder, "aspect-code-quality.md"));
        Assert.Equal(AspectStatus.Concerns, AspectVerdictParsing.ReadStatusFromReport(qualityMd));
        Assert.Contains("quality:concerns", qualityMd);

        var docsMd = File.ReadAllText(Path.Combine(_jobFolder, "aspect-documentation-impact.md"));
        Assert.Equal(AspectStatus.Pass, AspectVerdictParsing.ReadStatusFromReport(docsMd));
    }

    [Fact]
    public async Task QualityAndTestsBothConcerns_DedupesToOneQualityConcernsTag()
    {
        // code-quality and tests-and-evidence share the `quality` namespace
        // for their concern tag. Two concerns in that namespace must
        // collapse to one chip on the card so the user does not see two
        // visually identical "quality:concerns" tags.
        var runner = BuildRunner(aspect => aspect switch
        {
            "code-quality" => "[[ASPECT_VERDICT: status=concerns; summary=Helper is duplicated.]]\n[[TASK_DONE]]",
            "tests-and-evidence" => "[[ASPECT_VERDICT: status=concerns; summary=No regression test for the fix.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Concerns, report.Overall);
        Assert.Single(report.ConcernTagIds);
        Assert.Equal("quality:concerns", report.ConcernTagIds[0]);
    }

    [Fact]
    public async Task OneBlockBeatsConcerns_OverallIsBlock_FollowUpListsBothFindings()
    {
        var runner = BuildRunner(aspect => aspect switch
        {
            "requirement-fit" => "[[ASPECT_VERDICT: status=block; summary=Acceptance criterion 2 not met.; evidence_checked=src/foo.ts; missing=Acceptance criterion 2]]\n[[TASK_DONE]]",
            "code-quality" => "[[ASPECT_VERDICT: status=concerns; summary=Helper duplicated.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Block, report.Overall);
        Assert.Contains("requirement:concerns", report.ConcernTagIds);
        Assert.Contains("quality:concerns", report.ConcernTagIds);
        Assert.Contains("requirement-fit", report.FollowUpSummary);
        Assert.Contains("Acceptance criterion 2 not met.", report.FollowUpSummary);
        Assert.Contains("code-quality", report.FollowUpSummary);
        Assert.Contains("Helper duplicated.", report.FollowUpSummary);
    }

    [Fact]
    public async Task UnparseableReply_DefaultsToConcerns_WithUnparseableTag()
    {
        // The user's hard rule: a job that lands in 4-auto-review must
        // not pass through with no opinion. An unparseable model reply
        // still produces a Concerns verdict so the user sees a chip.
        // F1 (2026-05-21): the tag changed from `{namespace}:concerns`
        // to `review:unparseable` so the operator can distinguish
        // "model has a real concern" from "format violation".
        var runner = BuildRunner(_ => "I have no opinion.");

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "code-quality" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Concerns, report.Overall);
        Assert.Single(report.ConcernTagIds);
        Assert.Equal("review:unparseable", report.ConcernTagIds[0]);

        var content = File.ReadAllText(Path.Combine(_jobFolder, "aspect-code-quality.md"));
        Assert.Equal(AspectStatus.Concerns, AspectVerdictParsing.ReadStatusFromReport(content));
    }

    [Fact]
    public async Task Backend_restart_with_two_of_four_graded_aspects_resumes_only_remaining_aspects()
    {
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        pipeline.Begin(_jobFolder, PipelineCatalogue.Standard, "demo", "test-job");
        foreach (var aspect in new[] { "requirement-fit", "code-quality" })
        {
            var verdict = new AspectVerdict(
                aspect,
                AspectStatus.Pass,
                $"{aspect} was already graded.",
                "Persisted review evidence.",
                null);
            File.WriteAllText(
                Path.Combine(_jobFolder, $"aspect-{aspect}.json"),
                AspectVerdictParsing.RenderJson(verdict, "checkpoint-model", DateTime.UtcNow));
            pipeline.RecordStep(_jobFolder, new PipelineStepExecution
            {
                StepId = $"aspect-{aspect}",
                Kind = StepKind.Aspect,
                Status = PipelineStepStatus.Passed,
                StartedAt = DateTime.UtcNow.AddSeconds(-1),
                CompletedAt = DateTime.UtcNow,
                Verdict = "pass",
            });
        }

        var calls = new List<string>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var replacement = new AspectRunnerService(
            prompts,
            NullLogger<AspectRunnerService>.Instance,
            pipelineLog: new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance));
        replacement.CliRunner = (aspect, _, _, _, _, _) =>
        {
            lock (calls) calls.Add(aspect);
            return Task.FromResult(
                $"[[ASPECT_VERDICT: status=pass; summary={aspect} completed after restart.]]\n[[TASK_DONE]]");
        };

        var report = await replacement.RunAsync(
            BuildInputs(),
            ["requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence"],
            "claude",
            "claude-haiku-4-5",
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

        Assert.Equal(4, report.Verdicts.Count);
        Assert.Equal(
            ["documentation-impact", "tests-and-evidence"],
            calls.OrderBy(value => value, StringComparer.Ordinal).ToArray());
        Assert.Contains(report.Verdicts, verdict =>
            verdict.Aspect == "requirement-fit"
            && verdict.Summary == "requirement-fit was already graded.");
    }

    [Theory]
    [InlineData("Criterion 2", AspectStatus.Block)]
    [InlineData("none", AspectStatus.Concerns)]
    [InlineData(null, AspectStatus.Concerns)]
    public async Task Restart_repairs_legacy_block_checkpoints_before_returning_the_original_finding(
        string? originalMissing, AspectStatus expectedStatus)
    {
        var pipeline = BeginAspectPipeline();
        const string summary = "Criterion 2 is unmet";
        var reply = originalMissing is null
            ? $"Status: block\n\n{summary}"
            : $"[[ASPECT_VERDICT: status=block; summary={summary}; evidence_checked=src/foo.ts; missing={originalMissing}]]";
        var original = new AspectVerdict("requirement-fit", AspectStatus.Block, summary,
            $"## Model reply\n\n```\n{reply}\n```", "requirement:concerns")
        {
            EvidenceChecked = originalMissing is null ? null : "src/foo.ts",
        };
        var completedAt = Assert.IsType<PipelineExecutionRecord>(pipeline.Read(_jobFolder)).StartedAt;
        var documentPath = Path.Combine(_jobFolder, "aspect-requirement-fit.json");
        var markdownPath = Path.Combine(_jobFolder, "aspect-requirement-fit.md");
        File.WriteAllText(documentPath, AspectVerdictParsing.RenderJson(original, "checkpoint-model",
            completedAt, new Dictionary<string, string> { ["files"] = "1" }));
        File.WriteAllText(markdownPath, AspectVerdictParsing.RenderReport(original, completedAt));
        pipeline.RecordStep(_jobFolder, new PipelineStepExecution
        {
            StepId = "aspect-requirement-fit",
            Kind = StepKind.Aspect,
            Status = PipelineStepStatus.Passed,
            StartedAt = completedAt,
            CompletedAt = completedAt,
            Verdict = "block",
        });

        var calls = 0;
        var runner = BuildReplacement();
        var originalJson = File.ReadAllText(documentPath);
        var originalMarkdown = File.ReadAllText(markdownPath);
        var originalStep = pipeline.ReadRestartCheckpoint(_jobFolder, "aspect-requirement-fit");
        using (File.Open(documentPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failure = await Assert.ThrowsAsync<AspectCheckpointReadException>(() => runner.RunAsync(
                BuildInputs(), ["requirement-fit", "code-quality"], "claude", "replacement-model",
                TimeSpan.FromSeconds(5), CancellationToken.None));
            Assert.IsAssignableFrom<IOException>(failure.InnerException);
            Assert.Equal(0, calls);
        }
        Assert.Equal(originalJson, File.ReadAllText(documentPath));
        Assert.Equal(originalMarkdown, File.ReadAllText(markdownPath));
        Assert.Equal(originalStep, pipeline.ReadRestartCheckpoint(_jobFolder, "aspect-requirement-fit"));

        var report = await runner.RunAsync(BuildInputs(),
            ["requirement-fit"], "claude", "replacement-model", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(expectedStatus, report.Overall);
        var verdict = Assert.Single(report.Verdicts);
        var classification = expectedStatus == AspectStatus.Concerns ? "block-without-citation" : null;
        Assert.StartsWith(summary, verdict.Summary);
        Assert.Equal(original.Body, verdict.Body);
        Assert.Equal(original.EvidenceChecked, verdict.EvidenceChecked);
        Assert.Equal(originalMissing, verdict.Missing);
        Assert.Equal(classification, verdict.ReviewClassification);

        var repairedJson = File.ReadAllText(documentPath);
        var saved = Assert.IsType<AspectDocument>(AspectVerdictParsing.TryParseJson(repairedJson));
        Assert.Equal(AspectVerdictParsing.StatusToken(expectedStatus), saved.Status);
        Assert.Equal(verdict.Summary, saved.Summary);
        Assert.Equal(verdict.Missing, saved.Missing);
        Assert.Equal(verdict.EvidenceChecked, saved.EvidenceChecked);
        Assert.Equal(classification, saved.ReviewClassification);
        Assert.Equal(completedAt, saved.CreatedAt);
        Assert.Equal("checkpoint-model", saved.Model);
        Assert.Equal("1", saved.Metrics?["files"]);
        Assert.Equal(expectedStatus, AspectVerdictParsing.ReadStatusFromReport(File.ReadAllText(markdownPath)));
        var step = Assert.IsType<PipelineStepExecution>(pipeline.ReadRestartCheckpoint(_jobFolder, "aspect-requirement-fit"));
        Assert.Equal(AspectVerdictParsing.StatusToken(expectedStatus), step.Verdict);
        Assert.Equal(completedAt, step.CompletedAt);
        Assert.Equal(1, step.Runs);

        var resumed = await BuildReplacement().RunAsync(BuildInputs(),
            ["requirement-fit"], "claude", "replacement-model", TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(verdict, Assert.Single(resumed.Verdicts));
        Assert.Equal(repairedJson, File.ReadAllText(documentPath));
        Assert.Equal(0, calls);

        AspectRunnerService BuildReplacement() => BuildRunner(_ =>
        {
            calls++;
            return "[[ASPECT_VERDICT: status=pass; summary=Fresh model pass.]]";
        }, new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance));
    }

    [Fact]
    public async Task SparkReply_WithMalformedVerdict_UsesDeterministicUnparseableConcern()
    {
        var runner = BuildRunner(_ => "Analysis complete. [[ASPECT_VERDICT: status=maybe; summary=looks fine]]");

        var report = await runner.RunAsync(BuildInputs(), ["documentation-impact"],
            CliTypes.Codex, "gpt-5.6-codex-spark", TimeSpan.FromSeconds(5), CancellationToken.None,
            modelForAspect: _ => "gpt-5.6-codex-spark",
            cliForAspect: _ => CliTypes.Codex);

        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal(AspectStatus.Concerns, verdict.Status);
        Assert.Equal("Aspect runner produced no parseable verdict.", verdict.Summary);
        Assert.Equal("review:unparseable", verdict.ConcernTagId);
    }

    [Fact]
    public void ParseVerdict_FinalFallbackStatusUsesItsOwnSummary()
    {
        const string finding = "Retry loses \"Ω\" | [details] #42.";
        var parsed = AspectVerdictParsing.ParseVerdict(
            $"Status: pass\nSummary: All clear.\n\nStatus: block\nSummary: {finding}");

        Assert.NotNull(parsed);
        Assert.Equal(AspectStatus.Block, parsed.Value.Status);
        Assert.Equal(finding, parsed.Value.Summary);
    }

    [Theory]
    [InlineData("Looks fine.\n\nStatus: pass", AspectStatus.Pass)]
    [InlineData("**Status:** concerns\n\nNeeds review.", AspectStatus.Concerns)]
    [InlineData("Verdict says block.\nstatus = blocked\n", AspectStatus.Block)]
    public void ParseVerdict_FallsBack_When_Sentinel_Missing_But_StatusLineFound(string reply, AspectStatus expected)
    {
        // F1 tolerant fallback: when the model drops the [[ASPECT_VERDICT]]
        // sentinel but still says "Status: pass|concerns|block" on a
        // line, the parser now recovers that signal instead of bouncing
        // straight to the no-parseable-verdict fallback. Reduces false-
        // positive "concerns" tags from format violations.
        var parsed = AspectVerdictParsing.ParseVerdict(reply);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed!.Value.Status);
    }

    [Theory]
    [InlineData("```\n[[ASPECT_VERDICT: status=pass; summary=fenced reply]]\n```")]
    [InlineData("```text\n[[ASPECT_VERDICT: status=pass; summary=fenced text]]\n```")]
    public void ParseVerdict_Recognises_Sentinel_Inside_Code_Fence(string reply)
    {
        // F1: models sometimes wrap the sentinel in triple-backtick
        // fences for visual emphasis. Strip the fence wrapper before
        // matching so this looks like a real verdict, not unparseable.
        var parsed = AspectVerdictParsing.ParseVerdict(reply);
        Assert.NotNull(parsed);
        Assert.Equal(AspectStatus.Pass, parsed!.Value.Status);
    }

    [Fact]
    public async Task UnknownAspectId_IsSkippedWithoutFailingTheRun()
    {
        var runner = BuildRunner(_ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "code-quality", "non-existent-aspect" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Single(report.Verdicts);
        Assert.Equal("code-quality", report.Verdicts[0].Aspect);
    }

    [Fact]
    public async Task RequirementFitPrompt_UsesFallbackEvidence_WhenTaskBodyIsEmpty()
    {
        string? capturedPrompt = null;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        runner.CliRunner = (_, _, _, prompt, _, _) =>
        {
            capturedPrompt = prompt;
            return Task.FromResult("[[ASPECT_VERDICT: status=pass; summary=fallback evidence is assessable.]]\n[[TASK_DONE]]");
        };

        var inputs = new AspectRunInputs(
            Project: "demo",
            JobId: "empty-prompt-job",
            JobTitle: "Convert legacy token aggregators to bus-backed shims",
            JobFolderPath: _jobFolder,
            TaskBody: "",
            RecentLog: "Agent reported the token aggregator shim conversion complete.",
            DiffSummary: "AdHocUsageService.cs, TokenSummary.cs, WorkspaceTokensTimelineService.cs changed.",
            StatusSummary: "Converted legacy token aggregator services to bus-backed shims.");

        var report = await runner.RunAsync(inputs,
            new[] { "requirement-fit" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(AspectStatus.Pass, report.Overall);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("If `prompt.md` is empty", capturedPrompt!);
        Assert.Contains("Do not flag an empty `prompt.md`", capturedPrompt);
        Assert.Contains("Convert legacy token aggregators to bus-backed shims", capturedPrompt);
        Assert.DoesNotContain("If the task body is empty or unclear, prefer `concerns` over `block`", capturedPrompt);
    }

    [Fact]
    public async Task RequirementFitPrompt_BoundedSlicePassesWithoutDemandingTheDossierWishlist()
    {
        string? capturedPrompt = null;
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(
            config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(
            prompts, NullLogger<AspectRunnerService>.Instance);
        runner.CliRunner = (_, _, _, prompt, _, _) =>
        {
            capturedPrompt = prompt;
            return Task.FromResult(
                "[[ASPECT_VERDICT: status=pass; summary=The S1 slice meets its bounded acceptance scope.]]\n[[TASK_DONE]]");
        };
        var scope = TaskAcceptanceScopes.BoundedSlice(
            "S1: stop identical requirement-fit review loops",
            "Escalate the same requirement-fit block after two rounds.");
        var body = "Implement all recommendations in the Dossier, including S1 through S9.";
        var inputs = new AspectRunInputs(
            Project: "demo",
            JobId: "bounded-slice",
            JobTitle: "Implement Dossier S1",
            JobFolderPath: _jobFolder,
            TaskBody: body,
            RecentLog: "S1 implemented and focused tests passed.",
            DiffSummary: "Review retry policy and tests changed.",
            StatusSummary: "Delivered S1.")
        {
            AcceptanceScope = RequirementAcceptanceScope.Describe(scope, body),
        };

        var report = await runner.RunAsync(
            inputs,
            ["requirement-fit"],
            "claude",
            "claude-haiku-4-5",
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

        Assert.Equal(AspectStatus.Pass, report.Overall);
        Assert.Contains("Acceptance mode: bounded slice", capturedPrompt);
        Assert.Contains("S1: stop identical requirement-fit review loops", capturedPrompt);
        Assert.Contains("Requirements outside this slice belong to the parent", capturedPrompt);
    }

    [Theory]
    [InlineData("Partial delivery is success for this card.")]
    [InlineData("Ship one slice per delivery and leave the rest in the Dossier.")]
    public void RequirementAcceptanceScope_InfersOnlyExplicitLegacySliceDeclarations(string taskBody)
    {
        var scope = RequirementAcceptanceScope.Describe(null, taskBody);

        Assert.Contains("Acceptance mode: bounded slice", scope);
        Assert.Contains("inferred", scope);
        Assert.Contains(
            "Acceptance mode: full task",
            RequirementAcceptanceScope.Describe(null, "Implement the approved change."));
    }

    [Fact]
    public async Task AspectPrompt_CarriesResultsInventoryAndCardMode_ForEvidenceCompleteness()
    {
        // AGT-2022: every aspect prompt must carry the results/ inventory and the
        // card-mode framing so a read-only / concept card is never false-BLOCKed
        // as "deliverables missing" when the deliverable lives outside the diff.
        string? capturedPrompt = null;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        runner.CliRunner = (_, _, _, prompt, _, _) =>
        {
            capturedPrompt = prompt;
            return Task.FromResult("[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");
        };

        var inputs = new AspectRunInputs(
            Project: "demo",
            JobId: "concept-job",
            JobTitle: "Analyse the pipeline and propose next steps",
            JobFolderPath: _jobFolder,
            TaskBody: "# Task\n\nWrite a plan.",
            RecentLog: "done",
            DiffSummary: "No commits attributed to this task.",
            StatusSummary: "Plan written to results/plan.md.")
        {
            ResultsInventory = "results/ folder contains 1 file(s):\n- plan.md (512 bytes)",
            CardMode = ReviewCardMode.Describe("planning"),
        };

        await runner.RunAsync(inputs,
            new[] { "requirement-fit" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.NotNull(capturedPrompt);
        Assert.Contains("results/ folder inventory", capturedPrompt!);
        Assert.Contains("plan.md", capturedPrompt);
        Assert.Contains("read-only", capturedPrompt);
        Assert.Contains("Deliverables rule", capturedPrompt);
    }

    [Fact]
    public async Task PerAspectModel_RoutesEachAspectsCliCallToItsConfiguredModel()
    {
        // The load-bearing per-step-model-selection acceptance: when the
        // orchestrator hands RunAsync a modelForAspect resolver, each
        // aspect's CLI call must use the model that resolver returns, and
        // the recorded run-wide model must stay the fallback for the rest.
        var captured = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        runner.CliRunner = (aspectId, _, model, _, _, _) =>
        {
            captured[aspectId] = model;
            return Task.FromResult("[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");
        };

        // code-quality pinned to Haiku; every other aspect uses the
        // run-wide default the resolver echoes back unchanged.
        const string runWide = "claude-opus-4-1";
        Func<string, string> modelForAspect = id =>
            id == "code-quality" ? "claude-haiku-4-5" : runWide;

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" },
            "claude", runWide, TimeSpan.FromSeconds(5), CancellationToken.None, modelForAspect);

        Assert.Equal(AspectStatus.Pass, report.Overall);
        Assert.Equal("claude-haiku-4-5", captured["code-quality"]);
        Assert.Equal(runWide, captured["requirement-fit"]);
        Assert.Equal(runWide, captured["documentation-impact"]);
        Assert.Equal(runWide, captured["tests-and-evidence"]);
    }

    [Fact]
    public async Task NullModelForAspect_KeepsRunWideModelForEveryAspect()
    {
        var captured = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        runner.CliRunner = (aspectId, _, model, _, _, _) =>
        {
            captured[aspectId] = model;
            return Task.FromResult("[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");
        };

        await runner.RunAsync(BuildInputs(),
            new[] { "code-quality", "tests-and-evidence" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None, modelForAspect: null);

        Assert.Equal("claude-haiku-4-5", captured["code-quality"]);
        Assert.Equal("claude-haiku-4-5", captured["tests-and-evidence"]);
    }

    [Fact]
    public async Task PerAspectCli_RoutesConfiguredCodexCliWithSparkModel()
    {
        string? capturedCli = null;
        string? capturedModel = null;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        runner.CliRunner = (_, cli, model, _, _, _) =>
        {
            capturedCli = cli;
            capturedModel = model;
            return Task.FromResult("[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");
        };

        await runner.RunAsync(BuildInputs(), new[] { "documentation-impact" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None,
            modelForAspect: _ => "gpt-5.3-codex-spark",
            cliForAspect: _ => CliTypes.Codex);

        Assert.Equal(CliTypes.Codex, capturedCli);
        Assert.Equal("gpt-5.3-codex-spark", capturedModel);
    }

    [Fact]
    public async Task NullPerAspectCli_KeepsRunWideCli()
    {
        string? capturedCli = null;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        runner.CliRunner = (_, cli, _, _, _, _) =>
        {
            capturedCli = cli;
            return Task.FromResult("[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");
        };

        await runner.RunAsync(BuildInputs(), ["documentation-impact"],
            CliTypes.Codex, ModelIds.Gpt54Mini, TimeSpan.FromSeconds(5), CancellationToken.None,
            cliForAspect: null);

        Assert.Equal(CliTypes.Codex, capturedCli);
    }

    [Fact]
    public void AspectVerdictParsing_RoundTripsStatusToken()
    {
        var v = new AspectVerdict("code-quality", AspectStatus.Concerns, "summary text", "body", "quality:concerns");
        var rendered = AspectVerdictParsing.RenderReport(v, DateTime.UtcNow);
        Assert.Equal(AspectStatus.Concerns, AspectVerdictParsing.ReadStatusFromReport(rendered));
        Assert.Contains("aspect: code-quality", rendered);
        Assert.Contains("tag: quality:concerns", rendered);
    }

    [Theory]
    [InlineData("[[ASPECT_VERDICT: status=pass; summary=ok]]", AspectStatus.Pass, "ok")]
    [InlineData("[[ASPECT_VERDICT:status=concerns;summary=needs work]]", AspectStatus.Concerns, "needs work")]
    [InlineData("[[ASPECT_VERDICT: status=block; summary=must fix]]", AspectStatus.Block, "must fix")]
    [InlineData("[[ASPECT_VERDICT: SUMMARY=order-flip; STATUS=pass]]", AspectStatus.Pass, "order-flip")]
    [InlineData("[[ASPECT_VERDICT: status=**'ConCerN'**; summary=needs work]]", AspectStatus.Concerns, "needs work")]
    [InlineData("[[ASPECT_VERDICT: status=pass, classification=none, summary=Board filtering, sorting and paging.]]", AspectStatus.Pass, "Board filtering, sorting and paging.")]
    public void AspectVerdictParsing_AcceptsCommonShapes(string input, AspectStatus expectedStatus, string expectedSummary)
    {
        var parsed = AspectVerdictParsing.ParseVerdict(input);
        Assert.NotNull(parsed);
        Assert.Equal(expectedStatus, parsed!.Value.Status);
        Assert.Equal(expectedSummary, parsed.Value.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no sentinel here")]
    [InlineData("[[ASPECT_VERDICT: status=mystery; summary=x]]")]
    [InlineData("[[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<one short sentence>]]")]
    public void AspectVerdictParsing_RejectsUnparseable(string input)
    {
        Assert.Null(AspectVerdictParsing.ParseVerdict(input));
    }

    [Fact]
    public void SerializeFindings_EmitsCamelCaseTokenisedArray_ForTheFrontend()
    {
        var verdicts = new[]
        {
            new AspectVerdict("requirement-fit", AspectStatus.Concerns, "missing edge-case test", "body", "fit:concerns"),
            new AspectVerdict("code-quality", AspectStatus.Block, "helper duplicated", "body", "quality:block"),
        };

        var json = AspectVerdictParsing.SerializeFindings(verdicts);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var items = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);

        // camelCase property names + normalised status token (not the enum name).
        Assert.Equal("requirement-fit", items[0].GetProperty("aspect").GetString());
        Assert.Equal("concerns", items[0].GetProperty("verdict").GetString());
        Assert.Equal("missing edge-case test", items[0].GetProperty("reason").GetString());
        Assert.Equal("code-quality", items[1].GetProperty("aspect").GetString());
        Assert.Equal("block", items[1].GetProperty("verdict").GetString());
    }

    [Fact]
    public void SerializeFindings_EmptyInput_YieldsEmptyArray()
    {
        Assert.Equal("[]", AspectVerdictParsing.SerializeFindings(Array.Empty<AspectVerdict>()));
    }

    [Fact]
    public void RenderJson_EmitsCamelCaseStructuredDocument_AndRoundTrips()
    {
        var verdict = new AspectVerdict(
            "code-quality", AspectStatus.Concerns, "Dead helper.",
            "## Model reply\n\n```\nnarrative\n```\n", "quality:concerns");
        var now = new DateTime(2026, 7, 9, 19, 21, 3, DateTimeKind.Utc);

        var json = AspectVerdictParsing.RenderJson(verdict, "claude-haiku-4-5", now);

        using (var probe = System.Text.Json.JsonDocument.Parse(json))
        {
            var root = probe.RootElement;
            Assert.Equal("code-quality", root.GetProperty("aspect").GetString());
            Assert.Equal("concerns", root.GetProperty("status").GetString());
            Assert.Equal("Dead helper.", root.GetProperty("summary").GetString());
            Assert.Equal("quality:concerns", root.GetProperty("tag").GetString());
            Assert.Equal("claude-haiku-4-5", root.GetProperty("model").GetString());
            // Empty metrics is dropped from the wire, not emitted as {}.
            Assert.False(root.TryGetProperty("metrics", out _));
        }

        var parsed = AspectVerdictParsing.TryParseJson(json);
        Assert.NotNull(parsed);
        Assert.Equal("code-quality", parsed!.Aspect);
        Assert.Equal("concerns", parsed.Status);
        Assert.Equal("quality:concerns", parsed.Tag);
    }

    [Fact]
    public void RenderJson_PassVerdict_OmitsTag_AndKeepsMetricsWhenProvided()
    {
        var verdict = new AspectVerdict("tests-and-evidence", AspectStatus.Pass, "ok", "body", null);
        var metrics = new Dictionary<string, string> { ["filesChanged"] = "3", ["testsPassed"] = "157" };

        var json = AspectVerdictParsing.RenderJson(verdict, "claude-haiku-4-5", DateTime.UtcNow, metrics);

        using var probe = System.Text.Json.JsonDocument.Parse(json);
        var root = probe.RootElement;
        Assert.False(root.TryGetProperty("tag", out _)); // null tag dropped
        Assert.Equal("3", root.GetProperty("metrics").GetProperty("filesChanged").GetString());
        Assert.Equal("157", root.GetProperty("metrics").GetProperty("testsPassed").GetString());
    }

    [Fact]
    public void TryParseJson_RejectsMarkdownTwin_AndBlankInput()
    {
        var md = AspectVerdictParsing.RenderReport(
            new AspectVerdict("code-quality", AspectStatus.Pass, "ok", "body", null), DateTime.UtcNow);
        Assert.Null(AspectVerdictParsing.TryParseJson(md));
        Assert.Null(AspectVerdictParsing.TryParseJson(""));
        Assert.Null(AspectVerdictParsing.TryParseJson("   "));
        Assert.Null(AspectVerdictParsing.TryParseJson("{ not valid json"));
    }

    // ---- AGT-2021: environmental retry-once + InfraCrash --------------------

    [Fact]
    public async Task MissingVerdict_FromDeadReviewer_RetriesOnce_ThenRecovers()
    {
        // The backend cut kills the reviewing CLI mid-run -> the first call
        // returns nothing. This is an INFRASTRUCTURE fault, not the card's work,
        // so the aspect runner reruns the step once with the environmental
        // backoff; the retry succeeds and the aspect passes cleanly.
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var runner = BuildRunner(aspect =>
        {
            var n = calls.AddOrUpdate(aspect, 1, (_, c) => c + 1);
            return n == 1
                ? string.Empty // dead reviewer: no output
                : "[[ASPECT_VERDICT: status=pass; summary=Recovered on retry.]]\n[[TASK_DONE]]";
        });

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "code-quality" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(report.HasInfraFailure);
        Assert.Equal(AspectStatus.Pass, report.Overall);
        Assert.Empty(report.ConcernTagIds);
        Assert.Equal(2, calls["code-quality"]); // ran once, retried once
        Assert.False(report.Verdicts.Single().IsInfraFailure);
    }

    [Fact]
    public async Task MissingVerdict_Twice_RecordsInfraCrash_NotUnfinishedWork()
    {
        // The reviewer dies on both the run and the retry -> environmental
        // InfraCrash. The verdict is flagged IsInfraFailure and hangs NO
        // review:unparseable concern tag (that tag means "model replied but broke
        // the format", a different, non-infra signal).
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var runner = BuildRunner(aspect =>
        {
            calls.AddOrUpdate(aspect, 1, (_, c) => c + 1);
            return string.Empty; // dead every time
        });

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "code-quality" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(report.HasInfraFailure);
        Assert.Single(report.InfraFailures);
        Assert.Equal("code-quality", report.InfraFailures[0].Aspect);
        Assert.True(report.Verdicts.Single().IsInfraFailure);
        Assert.Null(report.Verdicts.Single().ConcernTagId);
        Assert.Empty(report.ConcernTagIds); // no review:unparseable chip leaks
        Assert.Equal(2, calls["code-quality"]); // one run + one retry, then stop
        Assert.Contains("environmental infra crash", report.Verdicts.Single().Summary);
    }

    [Fact]
    public async Task ReviewerThrows_TreatedAsInfra_RetriesThenInfraCrash()
    {
        // A CLI invocation that THROWS (not just an empty reply) is the same
        // infra class: retry once, then InfraCrash.
        var calls = 0;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance)
        {
            VerdictRetryBackoff = _ => TimeSpan.Zero
        };
        runner.CliRunner = (_, _, _, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("reviewing CLI died");
        };

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "requirement-fit" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(report.HasInfraFailure);
        Assert.Equal(2, calls); // one run + one retry
    }

    [Fact]
    public async Task NonEmptyUnparseableReply_RetriesOnce_ThenSurfacesInfrastructureClassification()
    {
        // A malformed reviewer reply is not a product concern. Retry the aspect
        // once, then preserve review:unparseable so the shared follow-up policy
        // can surface the exhausted review-infrastructure result.
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var runner = BuildRunner(aspect =>
        {
            calls.AddOrUpdate(aspect, 1, (_, c) => c + 1);
            return "I have no opinion.";
        });

        var report = await runner.RunAsync(BuildInputs(),
            new[] { "code-quality" },
            "claude", "claude-haiku-4-5", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(report.HasInfraFailure);
        Assert.Equal(AspectStatus.Concerns, report.Overall);
        Assert.Equal("review:unparseable", report.ConcernTagIds[0]);
        Assert.Equal(2, calls["code-quality"]);
    }

    private AspectRunInputs BuildInputs() => new(
        Project: "demo",
        JobId: "test-job",
        JobTitle: "Test job",
        JobFolderPath: _jobFolder,
        TaskBody: "# Task\n\nDo the thing.",
        RecentLog: "[12:00:00] [stdout] running\n[12:00:01] [stdout] [[TASK_DONE]]",
        DiffSummary: "Files: src/foo.ts (+10, -2)",
        StatusSummary: "# Status\n\nDone.");

    private PipelineExecutionLog BeginAspectPipeline()
    {
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        pipeline.Begin(_jobFolder, PipelineCatalogue.Standard, "demo", "test-job");
        return pipeline;
    }

    private AspectRunnerService BuildRunner(Func<string, string> stub, PipelineExecutionLog? pipeline = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        // An unparseable or empty reply takes the environmental retry; the
        // production backoff before it is 30 seconds (AGT-3419).
        var runner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance, pipelineLog: pipeline)
        {
            VerdictRetryBackoff = _ => TimeSpan.Zero
        };
        runner.CliRunner = (aspectId, _, _, _, _, _) => Task.FromResult(stub(aspectId));
        return runner;
    }
}
