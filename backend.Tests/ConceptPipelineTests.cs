using System.Text.Json;
using AgentStudio.Git;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public sealed class ConceptPipelineTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "concept-pipeline-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("+| [Topic](../topic/) | Description |", true)]
    [InlineData("+| [Topic](../topic/section/index.html) | Section: details |", true)]
    [InlineData("+| Topic | [Dossier](../topic/index.html) |", false)]
    [InlineData("+| [Title | Description](../topic/index.html) |", false)]
    [InlineData(" \n+| [Topic](../topic/) | Description |\n | Topic | Start here |\n |---|---|", false)]
    [InlineData("+| [Topic](../topic/) | Description |\n-| Old | Row |", false)]
    [InlineData("+| [Other](../topic-other/index.html) | Description |", false)]
    [InlineData("+| [Topic](../topic/%2e%2e/other/index.html) | Description |", false)]
    [InlineData("+| [Topic](../topic/) | [Other](../topic/) |", false)]
    [InlineData("+| [Topic](../topic/) | ![Image](../topic/image.png) |", false)]
    [InlineData("+| [Topic](../topic/) | <b>HTML</b> |", false)]
    [InlineData("+| [Topic](../topic/) | Text\\ |", false)]
    [InlineData("+| [Topic](../topic/) | One | Two |", false)]
    [InlineData("+| Text [Topic](../topic/) | Description |", false)]
    [InlineData("+| [Topic](../topic/) | Description |\n+More text", false)]
    [InlineData("+| Topic | No link |", false)]
    [InlineData(" \n+| [Topic](../topic/) | Description |", false)]
    public void Index_exception_requires_an_additive_table_diff_for_the_delivered_topic(string lines, bool allowed)
    {
        const string index = "docs/start/README.md";
        string[] paths = ["docs/topic/index.html", index];
        var diff = $"""
            diff --git a/{index} b/{index}
            index 1234567..abcdef0 100644
            --- a/{index}
            +++ b/{index}
            @@ -2,1 +2,2 @@
             | Existing | Row |
            {lines}
            """;

        Assert.Null(ConceptWorkbenchContract.SingleDossierDirectory(paths));
        var review = ConceptWorkbenchContract.ReviewContainment(paths, diff);
        if (allowed)
            Assert.Equal("docs/topic", review.RepoRelativeDirectory);
        else
        {
            Assert.Null(review.RepoRelativeDirectory);
            Assert.Contains(index, review.Summary);
        }
    }

    [Fact]
    public void Scaffold_ProducesReviewableWorkbenchDocument()
    {
        Directory.CreateDirectory(_root);

        var directory = ConceptWorkbenchContract.CreateScaffold(
            _root,
            "concept-pipeline",
            "Concept pipeline",
            "A document-first task pipeline.",
            "AGT-2358");
        var review = ConceptWorkbenchContract.ReviewChangedFiles(
            _root,
            [
                "docs/concept-pipeline/workbench.json",
                "docs/concept-pipeline/index.html",
            ],
            "AGT-2358");

        Assert.True(review.IsComplete, review.Summary);
        Assert.Equal("concept-pipeline", review.Topic);
        Assert.Equal("concept", review.Descriptor!.Pattern);
        Assert.True(File.Exists(Path.Combine(directory, "workbench.json")));
        Assert.True(File.Exists(Path.Combine(directory, "index.html")));
        var html = File.ReadAllText(Path.Combine(directory, "index.html"));
        Assert.Contains("data-article-template=\"v3\"", html);
        Assert.Contains("data-document-section=\"evidence\"", html);
        Assert.Contains("<b>Sources</b> AGT-2358", html);
        Assert.Matches(@"<time datetime=""\d{4}-\d{2}-\d{2}"">", html);
        Assert.DoesNotContain("{{", html);
        Assert.Contains(DossierImplementationContract.SectionStartMarker, html);
        Assert.Contains(DossierImplementationContract.LogStartMarker, html);
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(
            File.ReadAllText(Path.Combine(directory, "workbench.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("decision-pending", descriptor!.Status);
        Assert.Equal(["AGT-2358"], descriptor.SourceTaskKeys);
    }

    [Fact]
    public void Scaffold_RendersTheUiVariantFromTheCanonicalArticleTemplate()
    {
        Directory.CreateDirectory(_root);

        var directory = ConceptWorkbenchContract.CreateScaffold(
            _root,
            "visual-options",
            "Visual options",
            "Compare two interface directions.",
            "AGT-2536",
            "ui");
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(
            File.ReadAllText(Path.Combine(directory, "workbench.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var html = File.ReadAllText(Path.Combine(directory, "index.html"));

        Assert.Equal("ui", descriptor.Pattern);
        Assert.Contains("data-document-pattern=\"ui\"", html);
        Assert.Contains("data-article-template=\"v3\"", html);
        Assert.Contains("--article-band: #2c50d0;", html);
        Assert.Contains("class=\"figures\"", html);
        Assert.Contains("class=\"jump\"", html);
        Assert.Contains("main > section:nth-of-type(even)", html);
        Assert.Contains("[data-document-pattern=\"ui\"] .variant-grid", html);
        Assert.Contains("[data-document-pattern=\"concept\"] .evidence-class", html);
        Assert.Contains("data-article-example=\"evidence-figure\"", html);
        Assert.Contains("data-article-example=\"decision\"", html);
        Assert.Contains("docs/operations/&lt;slug&gt;/assets/", html);
        Assert.Contains("figure-as-of", html);
        Assert.Contains("article-document-v3-example.html", html);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script src", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", html, StringComparison.Ordinal);
        Assert.DoesNotContain("@font-face", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ArticleTemplate_TextInksMeetAaContrastInBothThemes()
    {
        // AGT-3835 set the 4.5:1 floor; AGT-4770 moved the tokens to light-dark() pairs.
        var html = ConceptWorkbenchContract.RenderHouseStyleIndex(new ConceptWorkbenchDescriptor
        {
            Title = "Contrast", Summary = "Contrast", Status = "active", Phase = "shaping",
        });
        var pairs = System.Text.RegularExpressions.Regex.Matches(
                html, @"--article-([\w-]+):\s*light-dark\((#[0-9a-fA-F]{6}),\s*(#[0-9a-fA-F]{6})\);")
            .ToDictionary(m => m.Groups[1].Value, m => (Light: m.Groups[2].Value, Dark: m.Groups[3].Value));
        var themes = new Dictionary<string, Dictionary<string, string>>
        {
            ["light"] = pairs.ToDictionary(p => p.Key, p => p.Value.Light),
            ["dark"] = pairs.ToDictionary(p => p.Key, p => p.Value.Dark),
        };
        var checks = new List<(string Fg, string Bg)>();
        foreach (var ink in new[] { "ink", "muted", "faint" })
            foreach (var surface in new[] { "paper", "band-soft", "surface", "surface-strong" })
                checks.Add((ink, surface));
        foreach (var status in new[] { "link", "good", "warn", "bad" })
            checks.AddRange([(status, "paper"), (status, "band-soft"), (status, "surface"), (status, status + "-soft")]);

        var failures = new List<string>();
        foreach (var (theme, palette) in themes)
            foreach (var (fg, bg) in checks)
            {
                var ratio = ContrastRatio(palette[fg], palette[bg]);
                if (ratio < 4.5) failures.Add($"{theme} {fg} on {bg}: {ratio:0.00}");
            }

        // The header band is solid royal blue in both themes and carries white text.
        var band = Token(html, "article-band");
        foreach (var ink in new[] { "article-on-band", "article-on-band-muted" })
            if (ContrastRatio(Token(html, ink), band) is var ratio && ratio < 4.5)
                failures.Add($"{ink} on article-band: {ratio:0.00}");

        // Counts printed inside stacked-bar segments use the paired ink.
        for (var i = 1; i <= 8; i++)
            if (ContrastRatio(Token(html, $"cat-{i}-ink"), Token(html, $"cat-{i}")) is var ratio && ratio < 4.5)
                failures.Add($"cat-{i}-ink on cat-{i}: {ratio:0.00}");
        Assert.Empty(failures);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void ArticleTemplateExample_CarriesTheCanonicalBlocksVerbatim()
    {
        var templates = Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "docs", "app", "templates");
        var template = File.ReadAllText(Path.Combine(templates, "article-document-v3.html"));
        var example = File.ReadAllText(Path.Combine(templates, "article-document-v3-example.html"));

        foreach (var pattern in new[]
                 {
                     @"<style data-article-template=""v3"">.*?</style>",
                     @"<script data-article-template=""v3"">.*?</script>",
                 })
        {
            var canonical = System.Text.RegularExpressions.Regex.Match(
                template, pattern, System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(canonical.Success, pattern);
            Assert.Contains(canonical.Value, example);
        }
        foreach (var section in new[] { "alternatives", "recommendation", "evidence", "open-decisions" })
            Assert.Contains($"data-document-section=\"{section}\"", example);
        foreach (var component in new[]
                 {
                     "class=\"doc-band\"", "class=\"figures\"", "class=\"jump\"", "class=\"seg c1\"",
                     "class=\"matrix\"", "class=\"num heat\"", "<svg class=\"diagram\"", "data-edge=",
                     "data-decision-kind=\"single\"", "data-ref=",
                 })
            Assert.Contains(component, example);
        Assert.Contains(DossierImplementationContract.LogStartMarker, example);
        Assert.DoesNotContain("{{", example);
    }

    private static string Token(string css, string name) =>
        System.Text.RegularExpressions.Regex.Match(css, $@"--{name}:\s*(#[0-9a-fA-F]{{6}});").Groups[1].Value;

    private static double ContrastRatio(string foreground, string background)
    {
        static double Luminance(string hex)
        {
            double Channel(int offset)
            {
                var value = Convert.ToInt32(hex.Substring(offset, 2), 16) / 255.0;
                return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
        }
        var (a, b) = (Luminance(foreground), Luminance(background));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    [Fact]
    public void Review_RejectsAWorkbenchWithoutRequiredEvidenceSection()
    {
        var directory = ConceptWorkbenchContract.CreateScaffold(
            _root, "incomplete", "Incomplete", "Missing evidence.", "AGT-2358");
        var entrypoint = Path.Combine(directory, "index.html");
        File.WriteAllText(
            entrypoint,
            File.ReadAllText(entrypoint).Replace(
                "data-document-section=\"evidence\"",
                "data-removed-section=\"evidence\"",
                StringComparison.Ordinal));

        var review = ConceptWorkbenchContract.ReviewDirectory(
            _root, "docs/incomplete", "AGT-2358");

        Assert.False(review.IsComplete);
        Assert.Contains(review.Findings, finding => finding.Contains("evidence", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NewConceptDelivery_CreatesDossierAndProjectsBothTaskFileReferences()
    {
        var taskFolder = Path.Combine(_root, "task");
        Directory.CreateDirectory(taskFolder);
        var dossierPath = "docs/sidesheet-concept/index.html";

        ConceptWorkbenchContract.CreateScaffold(
            _root,
            "sidesheet-concept",
            "Sidesheet concept",
            "A decision dossier.",
            "AGT-2548");

        ConceptDossierContract.WriteReference(taskFolder, dossierPath);

        var review = ConceptWorkbenchContract.ReviewDirectory(
            _root,
            "docs/sidesheet-concept",
            "AGT-2548");
        Assert.True(review.IsComplete, review.Summary);
        Assert.True(File.Exists(Path.Combine(_root, dossierPath)));
        Assert.True(File.Exists(Path.Combine(_root, "docs", "sidesheet-concept", "workbench.json")));
        Assert.Empty(ConceptDossierContract.ReviewAgentReferences(taskFolder, dossierPath));
        var summary = TaskEndpointHelpers.BuildConceptDossierSummary(new TaskInfo
        {
            Id = "concept-card",
            Mode = TaskModes.Concept,
            FolderPath = taskFolder,
            Dossier = new TaskDossier { Path = dossierPath },
        });
        Assert.NotNull(summary);
        Assert.True(summary.ContractSatisfied);
        Assert.Equal(dossierPath, summary.RepoRelativePath);
        Assert.Equal("task.json.dossier", summary.ReferenceSource);
        var legacyOnly = TaskEndpointHelpers.BuildConceptDossierSummary(new TaskInfo
        {
            Id = "older-concept", Mode = TaskModes.Concept, FolderPath = taskFolder,
        });
        Assert.False(legacyOnly!.ContractSatisfied);
        Assert.True(ConceptDossierClosureStore.Write(taskFolder, "Concept discarded."));
        var closed = ConceptDossierContract.Read(taskFolder);
        Assert.True(closed.NoDossierNeeded);
        Assert.Null(closed.RepoRelativePath);
        Assert.Contains(dossierPath, File.ReadAllText(Path.Combine(taskFolder, "status.md")));
        Assert.Contains(dossierPath, File.ReadAllText(Path.Combine(taskFolder, "results", "deliverables.md")));
        Assert.Null(ConceptDossierContract.NormalizePath("/docs/sidesheet-concept/index.html"));
        Assert.True(ConceptDossierContract.IsDossierPath("docs/operations/legacy/index.html"));
    }

    [Fact]
    public void Review_RejectsWrongSourceCardAndNonPendingStatus()
    {
        var directory = ConceptWorkbenchContract.CreateScaffold(
            _root, "wrong-source", "Wrong source", "Invalid descriptor.", "AGT-OTHER");
        var descriptorPath = Path.Combine(directory, "workbench.json");
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(
            File.ReadAllText(descriptorPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))! with { Status = "active" };
        File.WriteAllText(
            descriptorPath,
            JsonSerializer.Serialize(descriptor, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

        var review = ConceptWorkbenchContract.ReviewDirectory(
            _root, "docs/wrong-source", "AGT-2358");

        Assert.False(review.IsComplete);
        Assert.Contains(review.Findings, finding => finding.Contains("decision-pending", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(review.Findings, finding => finding.Contains("AGT-2358", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Review_KeepsLegacyOperationsWorkbenchReadableWithoutMigration()
    {
        var created = ConceptWorkbenchContract.CreateScaffold(
            _root, "legacy", "Legacy", "Published before the dossier contract.", "AGT-OLD");
        var descriptorPath = Path.Combine(created, "workbench.json");
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(
            File.ReadAllText(descriptorPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))! with { Status = "active" };
        File.WriteAllText(
            descriptorPath,
            JsonSerializer.Serialize(descriptor, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        var legacyParent = Path.Combine(_root, "docs", "operations");
        Directory.CreateDirectory(legacyParent);
        Directory.Move(created, Path.Combine(legacyParent, "legacy"));

        var review = ConceptWorkbenchContract.ReviewDirectory(
            _root, "docs/operations/legacy", "AGT-NEW");

        Assert.True(review.IsComplete, review.Summary);
        Assert.Equal("legacy", review.Topic);
    }

    [Fact]
    public void Promotion_CreatesCodingCardsFromPublishedDocument_Idempotently()
    {
        var (taskStore, config, scanner, _, mutations, source) = PublishConceptWithTwoSlices();
        Assert.True(mutations.SetJobCliType(source.Id, CliTypes.Codex, taskStore));
        Assert.True(mutations.SetJobModel(source.Id, ModelIds.Gpt6Sol, taskStore));
        Assert.True(mutations.SetJobThinkingLevel(source.Id, "high", taskStore));
        source = scanner.FindJob(source.Id, taskStore)!;

        var plan = scanner.BuildPromoteConceptPlan(source.Id, taskStore);
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.Items.Count);
        var notifier = new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance);
        var updates = new List<WorkbenchDecisionRecordedEvent>();
        notifier.DecisionRecorded += updates.Add;
        var service = new ConceptPromotionService(
            scanner, mutations,
            new ManagedRepositoryMutationService(
                new GitService(NullLogger<GitService>.Instance, scanner, config)),
            notifier,
            NullLogger<ConceptPromotionService>.Instance);

        var first = service.Promote(source, plan, new PromoteConceptRequest());
        var repeated = service.Promote(source, plan, new PromoteConceptRequest());

        Assert.Equal(2, first.Created.Count);
        Assert.Equal(
            first.Created.Select(item => item.JobId),
            repeated.Created.Select(item => item.JobId));
        foreach (var promoted in first.Created)
        {
            var created = scanner.FindJob(promoted.JobId, taskStore);
            Assert.NotNull(created);
            Assert.Equal(TaskModes.Coding, created!.Mode);
            Assert.Equal(TaskStates.Preparation, created.State);
            Assert.Equal(CliTypes.Codex, created.CliType);
            Assert.Equal(ModelIds.Gpt6Sol, created.Model);
            Assert.Equal("high", created.ThinkingLevel);
            Assert.Equal(TaskAcceptanceDeliveryModes.BoundedSlice,
                created.AcceptanceScope!.DeliveryMode);
            Assert.Equal(created.Title, created.AcceptanceScope.Slice);
            Assert.StartsWith("Implement the approved concept",
                File.ReadAllText(Path.Combine(created.FolderPath, "prompt.md")));
            Assert.Contains(
                "docs/delivery-flow/index.html",
                File.ReadAllText(Path.Combine(created.FolderPath, "prompt.md")));
            Assert.Contains("Delivery mode [delivery-mode]: A: queued (recommended) [queued] (recommended working assumption)",
                File.ReadAllText(Path.Combine(created.FolderPath, "prompt.md")));
            Assert.Equal("docs/delivery-flow/index.html", created.Dossier?.Path);
        }
        var apiCard = scanner.FindJob(first.Created[0].JobId, taskStore);
        Assert.Equal("§4", apiCard?.Dossier?.Section);
        Assert.Equal("delivery-mode", apiCard?.Dossier?.Decision);
        Assert.Equal(0, apiCard?.Dossier?.ImplementationIndex);
        using var descriptor = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            _root, "repository", "docs", "delivery-flow", "workbench.json")));
        Assert.NotEqual("decided", descriptor.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, scanner.BuildPromoteConceptPlan(source.Id, taskStore)?.Items.Count);
        Assert.Empty(updates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Promotion_PreservesSliceBriefAndRewritesSiblingReferences(bool failAfterBrief)
    {
        var (taskStore, config, scanner, _, mutations, source) = PublishConceptWithTwoSlices();
        var plan = scanner.BuildPromoteConceptPlan(source.Id, taskStore)!;
        const string brief = """
            ## Goal
            Build the API with entry second-slice and `second-slice`.

            ## Why
            Follow delivery-mode and leave uncreated-slice available.

            ## Do
            Integrate second-slice, keeping second-slice-extra intact.

            ## Not in this card
            UI implementation.

            ## Acceptance
            API is ready.
            """;
        plan = plan with
        {
            Items =
            [
                plan.Items[0] with { Id = "first-slice", PromptMarkdown = brief,
                    Summary = "Use entry second-slice and `second-slice`, not second-slice-extra or uncreated-slice." },
                plan.Items[1] with { Id = "second-slice", PromptMarkdown = brief.Replace("delivery-mode", "delivery-mode-extra") },
                new() { Id = "uncreated-slice", Title = "Later slice", PromptMarkdown = "Later work." },
            ],
            Source = plan.Source with { Decisions =
            [
                new() { Id = "delivery-mode", Label = "Delivery mode", OptionId = "direct", OptionLabel = "Direct", OperatorSelected = true },
                new() { Id = "unrelated", Label = "Unrelated", OptionId = "other", OperatorSelected = true },
            ] },
        };
        var service = new ConceptPromotionService(scanner, mutations,
            new ManagedRepositoryMutationService(new GitService(NullLogger<GitService>.Instance, scanner, config)),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance);
        var request = new PromoteConceptRequest { ItemIndexes = [0, 1] };
        if (failAfterBrief)
        {
            service.FailurePoint = point => { if (point == "after-brief-rewritten") throw new IOException("Injected failure"); };
            Assert.Throws<IOException>(() => service.Promote(source, plan, request));
            Assert.Equal("creating-cards", service.GetRecovery(source).Phase);
            service.FailurePoint = null;
        }
        var result = service.Promote(source, plan, request);
        var first = scanner.FindJob(result.Created[0].JobId, taskStore)!;
        var second = scanner.FindJob(result.Created[1].JobId, taskStore)!;
        var reference = $"{second.Key} (second-slice)";
        var prompt = scanner.ReadJobFile(first.Id, "prompt.md", taskStore)!;
        Assert.StartsWith("## Goal", prompt);
        Assert.DoesNotContain("Implement the approved concept", prompt);
        Assert.Contains($"entry {reference} and `{reference}`", prompt);
        Assert.Contains($"entry {reference} and `{reference}`", first.Summary);
        Assert.Contains("second-slice-extra", prompt);
        Assert.Contains("uncreated-slice", prompt);
        Assert.Contains("second-slice-extra or uncreated-slice", first.Summary);
        Assert.Contains("## Why\n\n- Operator-selected decision Delivery mode [delivery-mode]: Direct [direct]", prompt);
        Assert.DoesNotContain("Unrelated", prompt);
        Assert.DoesNotContain("Operator-selected decision", scanner.ReadJobFile(second.Id, "prompt.md", taskStore));
        Assert.Equal(2, SpawnedTaskLedger.Read(source.FolderPath).Count);
        service.Promote(source, plan, request);
        Assert.Equal(prompt, scanner.ReadJobFile(first.Id, "prompt.md", taskStore));
        Assert.Equal(first.Summary, scanner.FindJob(first.Id, taskStore)!.Summary);
    }

    [Theory]
    [InlineData(CliTypes.Codex, ModelIds.Gpt6Sol)]
    [InlineData(CliTypes.Claude, ModelIds.ClaudeSonnet5)]
    public void Promotion_UsesProjectDefaultsWhenConceptHasNoRoute(string cli, string model)
    {
        var (taskStore, config, scanner, _, mutations, source) = PublishConceptWithTwoSlices();
        Assert.Null(source.CliType);
        Assert.Null(source.Model);
        Assert.Null(source.ThinkingLevel);
        var workspaces = new WorkspaceRegistry(config, NullLogger<WorkspaceRegistry>.Instance);
        workspaces.EnsureDefaultWorkspace();
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var project = projects.EnsureProjectForStorage(taskStore, "Concept project", DefaultWorkspace.Id);
        projects.Update(project.Id, new UpdateProjectRequest
        {
            CliDefault = cli, ModelDefault = model,
        }, workspaces);
        var thinking = ModelMetadataRegistry.DefaultThinkingLevelForCli(cli, model);
        var service = new ConceptPromotionService(scanner, mutations,
            new ManagedRepositoryMutationService(
                new GitService(NullLogger<GitService>.Instance, scanner, config)),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance, projects: projects);
        var plan = scanner.BuildPromoteConceptPlan(source.Id, taskStore)!;
        var preview = service.WithPromotedSlices(source, plan);
        Assert.Equal(cli, preview.Route?.CliType);
        Assert.Equal(model, preview.Route?.Model);
        Assert.Equal(thinking, preview.Route?.ThinkingLevel);

        var result = service.Promote(source, plan, new PromoteConceptRequest());
        Assert.All(result.Created, promoted =>
        {
            var card = scanner.FindJob(promoted.JobId, taskStore)!;
            Assert.Equal(cli, card.CliType);
            Assert.Equal(model, card.Model);
            Assert.Equal(thinking, card.ThinkingLevel);
        });
    }

    [Fact]
    public void PromotionPlan_Refusal_NamesTheMissingPiece()
    {
        var (taskStore, _, scanner, _, mutations, source) = PublishConceptWithTwoSlices();
        Assert.NotNull(scanner.ReadPromoteConceptPlan(source.Id, taskStore).Plan);

        // A concept review failure names its findings (AGT-3875).
        var descriptorPath = Path.Combine(_root, "repository", "docs", "delivery-flow", "workbench.json");
        var descriptor = File.ReadAllText(descriptorPath);
        File.WriteAllText(descriptorPath, descriptor.Replace("\"decision-pending\"", "\"active\""));
        var failed = scanner.ReadPromoteConceptPlan(source.Id, taskStore);
        Assert.Null(failed.Plan);
        Assert.Equal(ConceptPromotionRefusals.ReviewFailed, failed.RefusalCode);
        Assert.Contains("did not pass concept review", failed.Refusal);
        Assert.Contains("status must be decision-pending", failed.Refusal);

        // A concept card that never delivered a Dossier was never concept-reviewed.
        File.Delete(Path.Combine(source.FolderPath, ".metadata", "concept-workbench.json"));
        var unpublished = scanner.ReadPromoteConceptPlan(source.Id, taskStore);
        Assert.Equal(ConceptPromotionRefusals.NoReview, unpublished.RefusalCode);
        Assert.Contains("has not delivered a reviewed Dossier", unpublished.Refusal);

        var codingId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "coding-card", Title = "Coding card", Mode = TaskModes.Coding,
            RequiresIntegration = false, WatchPath = taskStore, TargetState = TaskStates.Ready,
        });
        var coding = scanner.ReadPromoteConceptPlan(codingId!, taskStore);
        Assert.Equal(ConceptPromotionRefusals.NoConceptCard, coding.RefusalCode);
        Assert.Contains("is not a concept card", coding.Refusal);
        Assert.Null(scanner.BuildPromoteConceptPlan(source.Id, taskStore));
    }

    [Theory]
    [InlineData("after-card-created", "creating-cards")]
    [InlineData("after-cards-recorded", "cards-recorded")]
    public async Task Promotion_Failure_ExposesCreatedKeys_AndRetryConverges(string failurePoint, string expectedPhase)
    {
        var repository = Path.Combine(_root, "repository");
        var taskStore = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(taskStore);
        var (config, scanner, states, mutations) = BuildServices(repository, taskStore);
        var sourceId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "concept-recovery-source", Title = "Concept recovery source",
            Mode = TaskModes.Concept, RequiresIntegration = false,
            WatchPath = taskStore, TargetState = TaskStates.HumanReview,
        })!;
        var source = scanner.FindJob(sourceId, taskStore)!;
        var directory = ConceptWorkbenchContract.CreateScaffold(
            repository, "recovery", "Recovery", "Recovery test.", source.Key ?? source.Id);
        var descriptorPath = Path.Combine(directory, "workbench.json");
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(
            File.ReadAllText(descriptorPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        descriptor = descriptor with { Status = "active", ImplementationTasks =
        [
            new() { Id = "first", Title = "First slice", PromptMarkdown = "Implement first slice." },
            new() { Id = "second", Title = "Second slice", PromptMarkdown = "Implement second slice.", DependsOn = ["first"] },
        ] };
        File.WriteAllText(descriptorPath, JsonSerializer.Serialize(descriptor,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        var placedDescriptor = Path.Combine(ConceptWorkbenchStore.SnapshotRoot(source.FolderPath),
            "docs", "recovery", "workbench.json");
        Directory.CreateDirectory(Path.GetDirectoryName(placedDescriptor)!);
        File.Copy(descriptorPath, placedDescriptor);
        var plan = new PromoteConceptResponse
        {
            Source = new ConceptSourceDocument
            {
                RepoRelativePath = "docs/recovery/index.html", Title = "Recovery",
            },
            Items = descriptor.ImplementationTasks,
        };
        var service = new ConceptPromotionService(scanner, mutations,
            new ManagedRepositoryMutationService(
                new GitService(NullLogger<GitService>.Instance, scanner, config)),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance);
        service.FailurePoint = point => { if (point == failurePoint) throw new IOException("Injected promotion failure"); };

        Assert.Throws<IOException>(() => service.Promote(source, plan, new PromoteConceptRequest()));
        var recovery = service.GetRecovery(source);
        Assert.Equal(expectedPhase, recovery.Phase);
        Assert.NotEmpty(recovery.Created);
        Assert.All(recovery.Created, card => Assert.False(string.IsNullOrWhiteSpace(card.TaskKey ?? card.JobId)));
        Assert.Equal(recovery.Created.Select(card => card.JobId),
            ConceptPromotionRecoveryStore.Read(source.FolderPath)!.Created.Select(card => card.JobId));
        if (failurePoint == "after-card-created")
            Assert.Empty(SpawnedTaskLedger.Read(source.FolderPath));

        service.FailurePoint = null;
        var result = service.Promote(source, plan, new PromoteConceptRequest());
        Assert.Equal(2, result.Created.Count);
        Assert.Equal(2, scanner.ScanAllJobs().Count(card =>
            card.CreationSource.StartsWith("concept-promotion:", StringComparison.Ordinal)));
        Assert.Equal(2, SpawnedTaskLedger.Read(source.FolderPath).Count);
        Assert.All(result.Created, promoted =>
        {
            var card = scanner.FindJob(promoted.JobId, taskStore)!;
            Assert.Equal("docs/recovery/index.html", card.Dossier?.Path);
            Assert.Contains(source.Key ?? source.Id, card.References.RelatedTo);
        });
        Assert.Equal([result.Created[0].TaskKey], scanner.FindJob(result.Created[1].JobId, taskStore)!
            .References.DependsOn.Select(edge => edge.Key));
        using var pending = JsonDocument.Parse(File.ReadAllText(placedDescriptor));
        Assert.Equal("active", pending.RootElement.GetProperty("status").GetString());
        Assert.Equal("completed", ConceptPromotionRecoveryStore.Read(source.FolderPath)?.Phase);

        Directory.CreateDirectory(TaskPaths.ResultsDir(source.FolderPath));
        File.WriteAllText(Path.Combine(TaskPaths.ResultsDir(source.FolderPath), "deliverables.md"),
            "# Approved concept\n\nThe sight review approved this deliverable.\n");
        CompletionContentFixture.RecordPassedReview(source.FolderPath, "concept-fit");
        var pipelineLog = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        pipelineLog.Begin(source.FolderPath, PipelineCatalogue.Concept, source.ProjectName, source.Id);
        var now = source.CreatedAt.ToUniversalTime().AddMinutes(1);
        foreach (var stepId in new[] { PipelineCatalogue.ConceptSightReviewGateStepId,
                     PipelineCatalogue.ConceptPromotionStepId })
            pipelineLog.RecordStep(source.FolderPath, new PipelineStepExecution
            {
                StepId = stepId,
                Kind = stepId == PipelineCatalogue.ConceptPromotionStepId ? StepKind.Tool : StepKind.Orchestrator,
                Status = PipelineStepStatus.Passed,
                StartedAt = now, CompletedAt = now, Verdict = "sight-review-approved",
            });
        pipelineLog.Complete(source.FolderPath, now);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var transitions = new TaskTransitionService(scanner, states, mutations,
            new GitService(NullLogger<GitService>.Instance, scanner, config, prompts),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            NullLogger<TaskTransitionService>.Instance, pipelineLog: pipelineLog);
        var move = await transitions.MoveAsync(source.Id, TaskStates.Completed, taskStore);
        Assert.Equal(MoveJobStatus.Success, move.Status);
        var completed = scanner.FindJob(source.Id, taskStore)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        Assert.Equal("completed", ConceptPromotionRecoveryStore.Read(completed.FolderPath)?.Phase);
    }

    [Fact]
    public void Review_RejectsSliceDependenciesThatAreUnknownForwardOrDuplicated()
    {
        var directory = ConceptWorkbenchContract.CreateScaffold(
            _root, "slices", "Slices", "Three slices.", "AGT-2358");
        WriteImplementationTasks(directory,
        [
            Slice("slice-1", "Build store"),
            Slice("slice-2", "Build API", "slice-3"),
            Slice("slice-3", "Build UI", "slice-9"),
            Slice("slice-1", "Build docs", "slice-1"),
        ]);

        var review = ConceptWorkbenchContract.ReviewDirectory(_root, "docs/slices", "AGT-2358");

        Assert.False(review.IsComplete);
        Assert.Contains("implementationTasks[1].dependsOn names the later slice 'slice-3'. List every slice after the slices it depends on.", review.Findings);
        Assert.Contains("implementationTasks[2].dependsOn names unknown slice id 'slice-9'.", review.Findings);
        Assert.Contains("implementationTasks[3] id 'slice-1' is already used by implementationTasks[0].", review.Findings);
    }

    [Fact]
    public void Review_ReportsAStringAcceptanceScopeAsAFindingOfThatEntry()
    {
        var directory = ConceptWorkbenchContract.CreateScaffold(
            _root, "string-scope", "String scope", "Two slices.", "AGT-2358");
        WriteImplementationTasks(directory, [Slice("slice-1", "Build store"), Slice("slice-2", "Build API")]);
        var path = Path.Combine(directory, "workbench.json");
        var descriptor = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["implementationTasks"]![1]!["acceptanceScope"] = "One sentence instead of a bounded slice.";
        File.WriteAllText(path, descriptor.ToJsonString());

        var review = ConceptWorkbenchContract.ReviewDirectory(_root, "docs/string-scope", "AGT-2358");

        Assert.False(review.IsComplete);
        Assert.NotNull(review.Descriptor);
        Assert.Null(review.Descriptor!.ImplementationTasks[1].AcceptanceScope);
        Assert.Equal("Build API", review.Descriptor.ImplementationTasks[1].Title);
        var finding = Assert.Single(review.Findings);
        Assert.Equal("implementationTasks[1].acceptanceScope has an unsupported string shape; "
            + ConceptImplementationTaskReader.AcceptanceScopeFixHint + ".", finding);
        Assert.DoesNotContain(review.Findings, text => text.Contains("workbench.json is invalid"));
    }

    [Theory]
    [InlineData("\"a sentence\"", "string")]
    [InlineData("42", "number")]
    [InlineData("[\"a\"]", "array")]
    [InlineData("{\"deliveryMode\":\"bounded-slice\",\"slice\":\"s\",\"criteria\":\"not a list\"}", "object")]
    public void ImplementationTaskReader_LeavesAMalformedScopeNullAndRefusesPromotion(string scope, string shape)
    {
        using var entry = JsonDocument.Parse(
            $"{{\"title\":\"Build API\",\"promptMarkdown\":\"Deliver it.\",\"acceptanceScope\":{scope}}}");

        var item = ConceptImplementationTaskReader.Read(
            entry.RootElement, 3, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Null(item.AcceptanceScope);
        Assert.Equal("Deliver it.", item.PromptMarkdown);
        Assert.StartsWith($"implementationTasks[3].acceptanceScope has an unsupported {shape} shape;", item.AcceptanceScopeFinding);
        // Promotion must not fall back to the title/prompt boundary for a malformed scope.
        var error = Assert.Throws<InvalidDataException>(
            () => DossierImplementationCardPolicy.AcceptanceScopeFor(item));
        Assert.Contains(ConceptImplementationTaskReader.AcceptanceScopeFixHint, error.Message);
    }

    [Fact]
    public void ImplementationTaskReader_KeepsAValidObjectScopeUnchanged()
    {
        using var entry = JsonDocument.Parse(
            "{\"title\":\"Build API\",\"promptMarkdown\":\"Deliver it.\",\"acceptanceScope\":"
            + "{\"deliveryMode\":\"bounded-slice\",\"slice\":\"API\",\"criteria\":[\"Endpoint answers\"]}}");

        var item = ConceptImplementationTaskReader.Read(
            entry.RootElement, 0, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Null(item.AcceptanceScopeFinding);
        Assert.Equal("API", item.AcceptanceScope!.Slice);
        Assert.Equal(["Endpoint answers"], item.AcceptanceScope.Criteria);
        Assert.Equal("API", DossierImplementationCardPolicy.AcceptanceScopeFor(item).Slice);
    }

    [Fact]
    public void Review_AcceptsSlicesThatDependOnEarlierSlices()
    {
        var directory = ConceptWorkbenchContract.CreateScaffold(
            _root, "ordered-slices", "Ordered slices", "Three slices.", "AGT-2358");
        WriteImplementationTasks(directory,
        [
            Slice("slice-1", "Build store"),
            Slice("slice-2", "Build API", "slice-1"),
            Slice("slice-3", "Build UI", "SLICE-1", "slice-2"),
        ]);

        var review = ConceptWorkbenchContract.ReviewDirectory(_root, "docs/ordered-slices", "AGT-2358");

        Assert.True(review.IsComplete, review.Summary);
        // Slice ids match case-insensitively; the descriptor keeps them as written.
        Assert.Equal(["SLICE-1", "slice-2"], review.Descriptor!.ImplementationTasks[2].DependsOn);
    }

    [Fact]
    public void Promotion_CreatesDependsOnEdgesBetweenSlicesAndPromotesPredecessorsFirst()
    {
        var repository = Path.Combine(_root, "repository");
        var taskStore = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(taskStore);
        var (config, scanner, _, mutations) = BuildServices(repository, taskStore);
        var source = CreateConceptSource(scanner, mutations, taskStore);
        var producerId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "producer", Title = "Supply producer facts", WatchPath = taskStore, TargetState = TaskStates.Backlog,
        });
        var producer = scanner.FindJob(producerId!, taskStore)!;
        Assert.False(string.IsNullOrWhiteSpace(producer.Key));
        var directory = ConceptWorkbenchContract.CreateScaffold(
            repository, "sliced-flow", "Sliced flow", "Three dependent slices.", source.Key ?? source.Id);
        WriteImplementationTasks(directory,
        [
            Slice("slice-1", "Build store"),
            Slice("slice-2", "Build API", "slice-1"),
            Slice("slice-3", "Build UI", "slice-1", "slice-2") with { ExternalDependsOn = [producer.Key!] },
        ]);
        PublishDossier(source, "docs/sliced-flow");
        var plan = scanner.BuildPromoteConceptPlan(source.Id, taskStore);
        Assert.NotNull(plan);
        var service = new ConceptPromotionService(
            scanner, mutations,
            new ManagedRepositoryMutationService(
                new GitService(NullLogger<GitService>.Instance, scanner, config)),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance);

        // Selecting only the last slice still creates its predecessors, first.
        var result = service.Promote(source, plan!, new PromoteConceptRequest { ItemIndexes = [2] });

        Assert.Equal(["Build store", "Build API", "Build UI"], result.Created.Select(card => card.Title));
        Assert.Equal([0, 1, 2], result.Created.Select(card => card.ItemIndex));
        var cards = result.Created.Select(card => scanner.FindJob(card.JobId, taskStore)!).ToList();
        var keys = cards.Select(card => card.Key ?? card.Id).ToList();
        Assert.Empty(cards[0].References.DependsOn);
        Assert.Equal([keys[0]], cards[1].References.DependsOn.Select(edge => edge.Key));
        Assert.Equal([keys[0], keys[1], producer.Key], cards[2].References.DependsOn.Select(edge => edge.Key));
        Assert.All(cards.SelectMany(card => card.References.DependsOn), edge =>
        {
            Assert.False(edge.RequiresCompletion);
            Assert.False(edge.ReleaseGate);
        });
        Assert.All(cards, card =>
        {
            if (source.Key is { } sourceKey) Assert.Equal([sourceKey], card.References.RelatedTo);
            Assert.DoesNotContain(card.References.DependsOn, edge => edge.Key == (source.Key ?? source.Id));
            Assert.Equal(3, card.Dossier?.ImplementationCount);
        });
        Assert.Equal([0, 1, 2], cards.Select(card => card.Dossier?.ImplementationIndex ?? -1));
        Assert.True(cards[0].Order < cards[1].Order && cards[1].Order < cards[2].Order);

        // A repeated request repairs an earlier card whose edges were absent.
        Assert.True(mutations.SetTaskReferences(cards[2].Id,
            cards[2].References with { DependsOn = [] }, taskStore));
        var repeated = service.Promote(source, plan!, new PromoteConceptRequest());
        Assert.Equal(result.Created.Select(card => card.JobId), repeated.Created.Select(card => card.JobId));
        Assert.Equal([keys[0], keys[1], producer.Key], scanner.FindJob(cards[2].Id, taskStore)!
            .References.DependsOn.Select(edge => edge.Key));
    }

    [Fact]
    public void Promotion_LinksALaterSliceToThePredecessorCardPromotedEarlier()
    {
        var repository = Path.Combine(_root, "repository");
        var taskStore = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(taskStore);
        var (config, scanner, _, mutations) = BuildServices(repository, taskStore);
        var source = CreateConceptSource(scanner, mutations, taskStore);
        var directory = ConceptWorkbenchContract.CreateScaffold(
            repository, "two-step", "Two step", "Two dependent slices.", source.Key ?? source.Id);
        WriteImplementationTasks(directory, [Slice("store", "Build store"), Slice("api", "Build API", "store")]);
        PublishDossier(source, "docs/two-step");
        var plan = scanner.BuildPromoteConceptPlan(source.Id, taskStore)!;
        var service = new ConceptPromotionService(
            scanner, mutations,
            new ManagedRepositoryMutationService(
                new GitService(NullLogger<GitService>.Instance, scanner, config)),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance);

        var first = service.Promote(source, plan, new PromoteConceptRequest { ItemIndexes = [0] });
        var second = service.Promote(source, plan, new PromoteConceptRequest { ItemIndexes = [1] });

        Assert.Single(first.Created);
        Assert.Equal(first.Created[0].JobId, second.Created[0].JobId);
        var api = scanner.FindJob(second.Created[1].JobId, taskStore)!;
        Assert.Equal([first.Created[0].TaskKey], api.References.DependsOn.Select(edge => edge.Key));
    }

    [Fact]
    public void Promotion_RecordedOperatorDecision_OverridesRecommendation()
    {
        Directory.CreateDirectory(_root);
        var html = Path.Combine(_root, "index.html");
        var descriptor = Path.Combine(_root, "workbench.json");
        File.WriteAllText(html, """
            <div data-decision-id="delivery-mode" data-decision-kind="single" data-decision-label="Delivery mode">
              <label data-option-id="queued" data-option-label="A: queued (recommended)"><input checked></label>
              <label data-option-id="direct" data-option-label="B: direct"><input></label>
            </div>
            """);
        File.WriteAllText(descriptor, """{"decision":{"responses":[{"decisionId":"delivery-mode","selectedOptionIds":["direct"]}]}}""");

        var decisions = ConceptDecisionAssumptions.Read(html, descriptor);
        Assert.Equal(2, decisions.Count);
        Assert.False(decisions[0].IsWorkingAssumption);
        Assert.Equal("direct", decisions[1].OptionId);
        Assert.True(decisions[1].OperatorSelected);
        Assert.True(decisions[1].IsWorkingAssumption);
        var prompt = ConceptPromotionService.BuildPrompt(
            new ConceptSourceDocument
            {
                RepoRelativePath = "docs/delivery-flow/index.html",
                Decisions = decisions,
            },
            new ConceptImplementationTask
            {
                Title = "Implement delivery",
                PromptMarkdown = "Build the selected delivery path.",
            });
        Assert.Contains("[direct] (operator-selected working assumption)", prompt);
        Assert.Contains("[queued] (alternative)", prompt);
    }

    [Fact]
    public void DossierPolicy_RejectsOneOpenEndedImplementAllRecommendationsCard()
    {
        var item = new ConceptImplementationTask
        {
            Title = "Implement all Dossier recommendations",
            PromptMarkdown = "Use the approved design as the implementation source.",
        };

        var error = Assert.Throws<InvalidDataException>(
            () => DossierImplementationCardPolicy.AcceptanceScopeFor(item));

        Assert.Contains("one implementationTasks entry per slice", error.Message);
    }

    [Fact]
    public async Task CompletingSightReview_IsSuccessfulAndClearsPendingGate()
    {
        var repository = Path.Combine(_root, "repository");
        var taskStore = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(taskStore);
        var (config, scanner, states, mutations) = BuildServices(repository, taskStore);
        var sourceId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "sight-review",
            Title = "Sight review",
            Mode = TaskModes.Concept,
            RequiresIntegration = false,
            WatchPath = taskStore,
            TargetState = TaskStates.HumanReview,
        });
        var source = scanner.FindJob(sourceId!, taskStore)!;
        Directory.CreateDirectory(TaskPaths.ResultsDir(source.FolderPath));
        File.WriteAllText(Path.Combine(TaskPaths.ResultsDir(source.FolderPath), "deliverables.md"),
            "# Approved concept\n\nThe sight review approved this no-code deliverable.\n");
        CompletionContentFixture.RecordPassedReview(source.FolderPath, "concept-fit");
        var pipelineLog = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        pipelineLog.Begin(
            source.FolderPath,
            PipelineCatalogue.Concept,
            source.ProjectName,
            source.Id);
        var now = DateTime.UtcNow;
        pipelineLog.RecordStep(source.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.ConceptSightReviewGateStepId,
            Kind = StepKind.Orchestrator,
            Status = PipelineStepStatus.Running,
            StartedAt = now,
            Verdict = "awaiting-sight-review",
        });
        SteerPendingMarker.Write(source.FolderPath, new SteerPendingRecord
        {
            Kind = SteerPendingKinds.ConceptSightReview,
            WaitStartedAt = now,
            Question = "Approve the concept.",
        });
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var transitions = new TaskTransitionService(
            scanner,
            states,
            mutations,
            new GitService(NullLogger<GitService>.Instance, scanner, config, prompts),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            NullLogger<TaskTransitionService>.Instance,
            pipelineLog: pipelineLog);

        var outcome = await transitions.MoveAsync(
            source.Id, TaskStates.Completed, taskStore);

        Assert.Equal(MoveJobStatus.Success, outcome.Status);
        var completed = scanner.FindJob(source.Id, taskStore)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        Assert.False(SteerPendingMarker.Exists(completed.FolderPath));
        var execution = JsonSerializer.Deserialize<PipelineExecutionRecord>(
            File.ReadAllText(Path.Combine(completed.FolderPath, PipelineExecutionLog.FileName)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(execution.IsComplete);
        Assert.Equal(
            PipelineStepStatus.Passed,
            execution.Steps.Single(step =>
                step.StepId == PipelineCatalogue.ConceptSightReviewGateStepId).Status);
        Assert.Equal(
            PipelineStepStatus.Skipped,
            execution.Steps.Single(step =>
                step.StepId == PipelineCatalogue.ConceptPromotionStepId).Status);
    }

    [Fact]
    public async Task Promotion_IsSeparateFromAcceptance_AndCreatesOnlyTheSelectedSlices()
    {
        var (taskStore, config, scanner, states, mutations, source) = PublishConceptWithTwoSlices();
        var pipelineLog = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        pipelineLog.Begin(source.FolderPath, PipelineCatalogue.Concept, source.ProjectName, source.Id);
        var service = new ConceptPromotionService(
            scanner, mutations,
            new ManagedRepositoryMutationService(
                new GitService(NullLogger<GitService>.Instance, scanner, config)),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance, pipelineLog);
        var plan = scanner.BuildPromoteConceptPlan(source.Id, taskStore)!;
        Assert.Empty(service.WithPromotedSlices(source, plan).Promoted);

        var result = service.Promote(source, plan, new PromoteConceptRequest { ItemIndexes = [1] });

        var created = Assert.Single(result.Created);
        Assert.Equal(1, created.ItemIndex);
        Assert.Equal("Implement delivery UI", created.Title);
        Assert.Equal(TaskStates.Preparation, created.State);
        Assert.Equal(TaskStates.HumanReview, scanner.FindJob(source.Id, taskStore)!.State);
        var descriptorPath = Path.Combine(_root, "repository", "docs", "delivery-flow", "workbench.json");
        using (var beforeAcceptance = JsonDocument.Parse(File.ReadAllText(descriptorPath)))
            Assert.NotEqual("decided", beforeAcceptance.RootElement.GetProperty("status").GetString());
        var promoted = Assert.Single(service.WithPromotedSlices(source, plan).Promoted);
        Assert.Equal(created.JobId, promoted.JobId);
        Assert.Equal(1, promoted.ItemIndex);
        Assert.Equal(PipelineStepStatus.Passed, PromotionStep(source.FolderPath).Status);

        // A refused acceptance is a separate request and cannot erase the
        // successful promotion response or its ledger-backed card list.
        var refused = await Transitions(config, scanner, states, mutations, pipelineLog)
            .MoveAsync(source.Id, TaskStates.Completed, taskStore,
                expectedSourceState: TaskStates.Ready);
        Assert.NotEqual(MoveJobStatus.Success, refused.Status);
        Assert.Equal(TaskStates.HumanReview, scanner.FindJob(source.Id, taskStore)!.State);
        Assert.Equal(created.JobId,
            Assert.Single(service.WithPromotedSlices(source, plan).Promoted).JobId);

        Directory.CreateDirectory(TaskPaths.ResultsDir(source.FolderPath));
        File.WriteAllText(Path.Combine(TaskPaths.ResultsDir(source.FolderPath), "deliverables.md"),
            "# Approved concept\n\nThe sight review approved this no-code deliverable.\n");
        CompletionContentFixture.RecordPassedReview(source.FolderPath, "concept-fit");
        using var services = new ServiceCollection().AddSingleton(service).BuildServiceProvider();
        var outcome = await Transitions(config, scanner, states, mutations, pipelineLog, services)
            .MoveAsync(source.Id, TaskStates.Completed, taskStore);

        Assert.Equal(MoveJobStatus.Success, outcome.Status);
        var accepted = scanner.FindJob(source.Id, taskStore)!;
        Assert.Equal(TaskStates.Completed, accepted.State);
        Assert.Equal(PipelineStepStatus.Passed, PromotionStep(accepted.FolderPath).Status);
        using (var afterAcceptance = JsonDocument.Parse(File.ReadAllText(descriptorPath)))
            Assert.Equal("decided", afterAcceptance.RootElement.GetProperty("status").GetString());
        var repeated = service.Promote(accepted, plan, new PromoteConceptRequest { ItemIndexes = [1] });
        Assert.Equal(created.JobId, Assert.Single(repeated.Created).JobId);
    }

    private static PipelineStepExecution PromotionStep(string folder)
    {
        var execution = JsonSerializer.Deserialize<PipelineExecutionRecord>(
            File.ReadAllText(Path.Combine(folder, PipelineExecutionLog.FileName)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return execution.Steps.Single(step => step.StepId == PipelineCatalogue.ConceptPromotionStepId);
    }

    private static TaskTransitionService Transitions(
        IConfiguration config, TaskScannerService scanner, TaskStateMachine states,
        TaskMutationService mutations, PipelineExecutionLog pipelineLog,
        IServiceProvider? services = null)
    {
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        return new TaskTransitionService(
            scanner,
            states,
            mutations,
            new GitService(NullLogger<GitService>.Instance, scanner, config, prompts),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            NullLogger<TaskTransitionService>.Instance,
            pipelineLog: pipelineLog,
            services: services);
    }

    private (string TaskStore, IConfiguration Config, TaskScannerService Scanner, TaskStateMachine States,
        TaskMutationService Mutations, TaskInfo Source) PublishConceptWithTwoSlices()
    {
        var repository = Path.Combine(_root, "repository");
        var taskStore = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(taskStore);
        var (config, scanner, states, mutations) = BuildServices(repository, taskStore);
        var sourceId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "concept-source",
            Title = "Concept source",
            Mode = TaskModes.Concept,
            RequiresIntegration = false,
            WatchPath = taskStore,
            TargetState = TaskStates.HumanReview,
        });
        Assert.NotNull(sourceId);
        var source = scanner.FindJob(sourceId!, taskStore);
        Assert.NotNull(source);

        var workbenchDirectory = ConceptWorkbenchContract.CreateScaffold(
            repository,
            "delivery-flow",
            "Delivery flow",
            "Approved delivery design.",
            source!.Key ?? source.Id);
        var descriptorPath = Path.Combine(workbenchDirectory, "workbench.json");
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(
            File.ReadAllText(descriptorPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        descriptor = descriptor with
        {
            ImplementationTasks =
            [
                new ConceptImplementationTask
                {
                    Title = "Implement delivery API",
                    PromptMarkdown = "Add the approved delivery endpoint.",
                    Section = "§4",
                    DecisionId = "delivery-mode",
                },
                new ConceptImplementationTask
                {
                    Title = "Implement delivery UI",
                    PromptMarkdown = "Add the approved delivery controls.",
                },
            ],
        };
        File.WriteAllText(
            descriptorPath,
            JsonSerializer.Serialize(
                descriptor,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.AppendAllText(Path.Combine(workbenchDirectory, "index.html"), """
            <div data-decision-id="delivery-mode" data-decision-kind="single" data-decision-label="Delivery mode">
              <label data-option-id="queued" data-option-label="A: queued (recommended)"><input checked></label>
              <label data-option-id="direct" data-option-label="B: direct"><input></label>
            </div>
            """);
        Assert.True(ConceptWorkbenchStore.Write(source.FolderPath, new ConceptWorkbenchRecord
        {
            RepoRelativeDirectory = "docs/delivery-flow",
            RepoRelativeEntrypoint = "docs/delivery-flow/index.html",
            Title = descriptor.Title,
            PublishedAt = DateTime.UtcNow,
        }));

        return (taskStore, config, scanner, states, mutations, scanner.FindJob(source.Id, taskStore)!);
    }

    private static ConceptImplementationTask Slice(string id, string title, params string[] dependsOn) => new()
    {
        Id = id,
        Title = title,
        PromptMarkdown = $"Deliver the {title.ToLowerInvariant()} slice.",
        DependsOn = [.. dependsOn],
    };

    private static void WriteImplementationTasks(string directory, List<ConceptImplementationTask> items)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var path = Path.Combine(directory, "workbench.json");
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(File.ReadAllText(path), options)!;
        File.WriteAllText(path, JsonSerializer.Serialize(descriptor with { ImplementationTasks = items }, options));
    }

    private static TaskInfo CreateConceptSource(
        TaskScannerService scanner, TaskMutationService mutations, string taskStore)
    {
        var sourceId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "concept-source",
            Title = "Concept source",
            Mode = TaskModes.Concept,
            RequiresIntegration = false,
            WatchPath = taskStore,
            TargetState = TaskStates.HumanReview,
        });
        Assert.NotNull(sourceId);
        return scanner.FindJob(sourceId!, taskStore)!;
    }

    private static void PublishDossier(TaskInfo source, string directory)
    {
        Assert.True(ConceptWorkbenchStore.Write(source.FolderPath, new ConceptWorkbenchRecord
        {
            RepoRelativeDirectory = directory,
            RepoRelativeEntrypoint = directory + "/index.html",
            Title = directory,
            // clock-independent: the publication time is fixture data; promotion never compares it with now.
            PublishedAt = new DateTime(2026, 11, 9, 10, 0, 0, DateTimeKind.Utc),
        }));
    }

    private (
        IConfiguration Config,
        TaskScannerService Scanner,
        TaskStateMachine States,
        TaskMutationService Mutations) BuildServices(
        string repository,
        string taskStore)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = "Concept project",
                ["WatchPaths:0:Path"] = taskStore,
                ["WatchPaths:0:RootPath"] = repository,
                ["WatchPaths:0:RepositoryPath"] = repository,
            })
            .Build();
        var summary = new SummaryGenerationService(
            NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(
            config, NullLogger<TaskScannerService>.Instance, summary);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        states.EnsureStateFoldersAndMigrate();
        var clients = new ClientIdentityStore(
            config, NullLogger<ClientIdentityStore>.Instance);
        clients.EnsureLoaded();
        var mutations = new TaskMutationService(
            scanner,
            clients,
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        return (config, scanner, states, mutations);
    }
}
