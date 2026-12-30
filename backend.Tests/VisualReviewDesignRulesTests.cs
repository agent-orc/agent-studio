using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5041: the visual-review aspect receives the soft rules of the Studio
/// design rules file and the Increment 3 reference image of each delivered
/// screenshot's view, and a soft-rule violation becomes a concern that cites
/// the rule id. The fixture repository carries the real rules file, route
/// mapping and reference image of this repository.
/// </summary>
[Trait("Category", "Guard")]
public sealed class VisualReviewDesignRulesTests : IDisposable
{
    private const string Screenshot = "board/after-1440-light.png";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"visual-design-rules-{Guid.NewGuid():N}");
    private readonly string _repository;
    private readonly string _jobFolder;

    public VisualReviewDesignRulesTests()
    {
        _repository = Path.Combine(_root, "repo");
        _jobFolder = Path.Combine(_root, "job");
        foreach (var relative in new[]
                 {
                     DesignReviewReferences.RulesPath,
                     DesignReviewReferences.RouteMapPath,
                     $"{DesignReviewReferences.ReferenceDirectory}/taskboard-light.png",
                 })
        {
            var target = Path.Combine(_repository, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(RepoRoot(), relative), target);
        }
        Directory.CreateDirectory(Path.Combine(_jobFolder, "results", "board"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Repository_rules_file_yields_every_soft_rule_and_no_hard_rule()
    {
        var rules = DesignReviewReferences.LoadSoftRules(RepoRoot());

        Assert.Null(rules.Problem);
        Assert.Equal(Enumerable.Range(13, 17).Select(n => $"DR-{n}"), rules.Rules.Select(rule => rule.Id));
        Assert.Contains(rules.Rules, rule => rule.Id == "DR-23" && rule.Statement.Contains("radius scale"));
    }

    [Fact]
    public void Every_mapped_view_has_a_1440_reference_in_both_themes()
    {
        var root = RepoRoot();
        using var map = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, DesignReviewReferences.RouteMapPath)));
        var views = map.RootElement.GetProperty("views").EnumerateArray().ToArray();
        Assert.NotEmpty(views);
        foreach (var view in views)
        {
            Assert.NotEmpty(view.GetProperty("routes").EnumerateArray());
            foreach (var theme in new[] { "light", "dark" })
            {
                var image = Path.Combine(root, DesignReviewReferences.ReferenceDirectory,
                    $"{view.GetProperty("view").GetString()}-{theme}.png");
                var header = ImageHeaderReader.ReadFile(image);
                Assert.True(header is { Format: "png", Width: 1440 }, $"{image} is not a 1440 px PNG.");
            }
        }
    }

    [Theory]
    [InlineData("board/after-1440-light.png", "taskboard-light.png")]
    [InlineData("projects-wiki-after-1440-dark.png", "wiki-dark.png")]
    [InlineData("decision-desk-after-390-light.png", "decisions-light.png")]
    [InlineData("workspace-settings/access-after-1280-dark.png", "users-dark.png")]
    [InlineData("footer/after-1920-light.png", null)]
    [InlineData("board/before-1440-light.png", null)]
    public void Screenshot_names_select_the_reference_of_their_view(string screenshot, string? expected)
    {
        var reference = DesignReviewReferences.Select(RepoRoot(), [screenshot], 8).SingleOrDefault();

        Assert.Equal(expected, reference is null ? null : Path.GetFileName(reference.RelativePath));
    }

    [Fact]
    public async Task Visual_prompt_of_a_ui_card_carries_the_soft_rules_and_the_matching_reference()
    {
        File.Copy(Fixture("scale-filter-chips.png"), Path.Combine(_jobFolder, "results", Screenshot));
        string? prompt = null;
        var runner = BuildRunner(sent =>
        {
            prompt = sent;
            return "[[ASPECT_VERDICT: status=pass; summary=Meets the soft rules.]]\n[[TASK_DONE]]";
        });

        await runner.RunAsync(Inputs(), ["visual-review"], "claude", "claude-sonnet-5",
            TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.NotNull(prompt);
        Assert.Contains("## Studio soft design rules (docs/quality/design/studio-design-rules.md)", prompt);
        Assert.Contains("- DR-23: Corners follow the six-step radius scale; no pill control shapes.", prompt);
        Assert.Contains("- DR-28: ", prompt);
        var panelRule = Assert.Single(DesignReviewReferences.LoadSoftRules(_repository).Rules, rule => rule.Id == "DR-29");
        Assert.StartsWith("Tables, lists and charts sit on a panel.", panelRule.Statement);
        Assert.Contains($"- DR-29: {panelRule.Statement}", prompt);
        Assert.DoesNotContain("- DR-1: ", prompt);
        Assert.Contains("- Image 1: board", prompt);
        Assert.Contains("- Image 2 (reference): docs/design/reference/taskboard-light.png (Taskboard, light theme; "
            + "Studio routes #/board, #/projects/<id>/board) for \"board/after-1440-light.png\"", prompt);
        Assert.Contains("start the summary with the rule id", prompt);
        Assert.Contains("only when a soft rule covers it", prompt);
        var images = LocalVisualScreenshotEvidence.Images(_jobFolder, _repository);
        Assert.Equal(2, images.Count);
        Assert.Equal(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(_repository,
            DesignReviewReferences.ReferenceDirectory, "taskboard-light.png"))), images[1].Base64);
    }

    [Fact]
    public void References_stay_within_the_twelve_image_limit_and_after_screenshots_keep_priority()
    {
        var results = Path.Combine(_jobFolder, "results", "board");
        for (var i = 0; i < 12; i++)
            File.Copy(Fixture("scale-filter-chips.png"), Path.Combine(results, $"after-{i}-light.png"));

        Assert.Equal(12, LocalVisualScreenshotEvidence.Images(_jobFolder, _repository).Count);
        Assert.Contains("No reference image is attached",
            LocalVisualScreenshotEvidence.PromptSection(_jobFolder, _repository));

        File.Delete(Path.Combine(results, "after-11-light.png"));
        File.Copy(Fixture("scale-filter-chips.png"), Path.Combine(results, "before-1440-light.png"));
        var images = LocalVisualScreenshotEvidence.Images(_jobFolder, _repository);
        Assert.Equal(12, images.Count);
        Assert.Contains("Image 12 (reference)", LocalVisualScreenshotEvidence.PromptSection(_jobFolder, _repository));
        Assert.Contains("before-1440-light.png", LocalVisualScreenshotEvidence.PromptSection(_jobFolder, _repository));
        Assert.DoesNotContain(LocalVisualScreenshotEvidence.Select(_jobFolder, _repository).Delivered,
            path => path.EndsWith("before-1440-light.png", StringComparison.Ordinal));
    }

    /// <summary>
    /// Fixture review. The model is stubbed: it reports the pill-shaped chips
    /// it is shown only when the prompt hands it DR-23 and a reference image,
    /// so this proves the rule reaches the reviewer and its cited concern
    /// survives the aspect boundary, not machine vision quality.
    /// </summary>
    [Theory]
    [InlineData("pill-filter-chips.png", true)]
    [InlineData("scale-filter-chips.png", false)]
    public async Task Fixture_review_cites_the_soft_rule_only_for_the_violating_screenshot(string fixture, bool violates)
    {
        File.Copy(Fixture(fixture), Path.Combine(_jobFolder, "results", Screenshot));
        var pill = Convert.ToBase64String(File.ReadAllBytes(Fixture("pill-filter-chips.png")));
        var runner = BuildRunner(prompt =>
        {
            var images = LocalVisualScreenshotEvidence.Images(_jobFolder, _repository);
            var ruleGiven = prompt.Contains("- DR-23: Corners follow the six-step radius scale", StringComparison.Ordinal)
                && prompt.Contains("Image 2 (reference)", StringComparison.Ordinal) && images.Count == 2;
            return ruleGiven && images[0].Base64 == pill
                ? "[[ASPECT_VERDICT: status=concerns; summary=DR-23: the filter chips in the board toolbar use pill shapes; "
                    + "evidence_checked=DR-23 board/after-1440-light.png: toolbar filter chips; missing=Use the sm radius step.]]\n[[TASK_DONE]]"
                : "[[ASPECT_VERDICT: status=pass; summary=The board toolbar meets the soft rules.; "
                    + "evidence_checked=board/after-1440-light.png: toolbar; missing=none]]\n[[TASK_DONE]]";
        });

        var report = await runner.RunAsync(Inputs(), ["visual-review"], "claude", "claude-sonnet-5",
            TimeSpan.FromSeconds(5), CancellationToken.None);

        var verdict = Assert.Single(report.Verdicts);
        var written = AspectVerdictParsing.TryParseJson(
            File.ReadAllText(Path.Combine(_jobFolder, "aspect-visual-review.json")));
        Assert.NotNull(written);
        if (violates)
        {
            Assert.Equal(AspectStatus.Concerns, verdict.Status);
            Assert.StartsWith("DR-23:", verdict.Summary);
            Assert.Equal(new[] { "visual:concerns" }, report.ConcernTagIds);
            Assert.StartsWith("DR-23:", written!.Summary);
        }
        else
        {
            Assert.Equal(AspectStatus.Pass, verdict.Status);
            Assert.Empty(report.ConcernTagIds);
            Assert.DoesNotContain("DR-", verdict.Summary);
        }
    }

    private AspectRunInputs Inputs() => new(
        Project: "agent-studio",
        JobId: "AGT-9001",
        JobTitle: "Restyle the board filter chips",
        JobFolderPath: _jobFolder,
        TaskBody: "Restyle the board filter chips.",
        RecentLog: string.Empty,
        DiffSummary: "Files changed: 1",
        StatusSummary: "Done.")
    {
        ChangedPaths = ["frontend/src/app/features/board/board-filter.component.scss"],
        RepositoryPath = _repository,
    };

    private static AspectRunnerService BuildRunner(Func<string, string> reviewer)
    {
        var prompts = new RuntimePromptService(new ConfigurationBuilder().Build(),
            NullLogger<RuntimePromptService>.Instance);
        return new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance)
        {
            VerdictRetryBackoff = _ => TimeSpan.Zero,
            CliRunner = (_, _, _, prompt, _, _) => Task.FromResult(reviewer(prompt)),
        };
    }

    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "visual-design-rules", name);

    private static string RepoRoot([CallerFilePath] string sourceFile = "")
    {
        for (var dir = Path.GetDirectoryName(sourceFile); dir is not null; dir = Path.GetDirectoryName(dir))
            if (File.Exists(Path.Combine(dir, DesignReviewReferences.RulesPath))) return dir;
        throw new DirectoryNotFoundException($"No repository root above {sourceFile}.");
    }
}
