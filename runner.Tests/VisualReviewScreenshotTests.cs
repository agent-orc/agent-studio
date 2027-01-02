using System.Security.Cryptography;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class VisualReviewScreenshotTests
{
    [Fact]
    public void Delivery_5817_prioritizes_heading_and_excludes_failed_tests()
    {
        string[] views = ["mobile-decide/heading", "decide-word", "listen-episode", "project-stage",
            "operations", "decide-confirmation", "decide-second-factor", "decide-details", "decide-waiting",
            "messages", "team-second-factor", "mobile-decide/normal"];
        var pairs = (from view in views
                     from width in new[] { 360, 390 }
                     where width == 360 || view != views[0]
                     from theme in new[] { "light", "dark" }
                     let prefix = "results/" + view + (view.Contains('/') ? "-" : "/")
                     select new { view, width, theme, before = $"{prefix}before-{width}-{theme}.png",
                         after = $"{prefix}after-{width}-{theme}.png" }).ToArray();
        var files = pairs.SelectMany(pair => new[] { pair.before, pair.after })
            .Concat(["results/playwright/mobile-decide/test-failed-1.png", "results/playwright/mobile-messages/test-failed-1.png"])
            .ToArray();
        Assert.Equal(94, files.Length);
        var selection = new VisualScreenshotSelection<string>(files, name => name, _ => true,
            System.Text.Json.JsonSerializer.Serialize(new { pairs }));
        var chosen = new List<string>();
        var first = new List<string>();
        foreach (var (file, _) in selection.Candidates(null))
        {
            if (!selection.SecondPass) first.Add(file);
            selection.Attach(file);
            chosen.Add(file);
        }
        Assert.Equal(pairs.Take(12).Select(pair => pair.after), first);
        Assert.Equal(pairs.Take(24).Select(pair => pair.after), chosen);
        Assert.DoesNotContain(selection.Omitted, name => name.Contains("test-failed-"));
    }

    [Fact]
    public void A_block_survives_a_later_pass_and_a_technical_failure()
    {
        var block = new ReviewVerdictDto("visual-review", "block", "visual", "Missing heading.",
            "header.png title", "Heading");
        var pass = block with { Status = "pass", Summary = "Good contrast.", EvidenceChecked = "footer.png", Missing = "none" };
        var combined = VisualReviewEvidence.Combine(block, pass);
        Assert.Equal("block", combined.Status);
        Assert.Contains("header.png", combined.EvidenceChecked);
        Assert.Contains("footer.png", combined.EvidenceChecked);
        var incomplete = VisualReviewEvidence.Combine(block, null);
        Assert.Equal("block", incomplete.Status);
        Assert.Contains("technical reason", incomplete.Summary);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("""{"pairs":[{"view":"Bars","width":390,"theme":"dark","before":"results/bars/before.png","after":"results/../other.png"}]}""")]
    public void Missing_or_refused_file_keeps_view_order(string? json)
    {
        string[] files = ["results/bars/after.png", "results/aaa/after.png", "results/bars/before.png"];
        var selection = new VisualScreenshotSelection<string>(files, name => name, _ => true, json);
        Assert.Equal(files.Order(), selection.Candidates(null).Select(candidate =>
        {
            selection.Attach(candidate.Item);
            return candidate.Item;
        }).ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("approved-6.png")]
    public async Task Card_pictures_take_six_complete_pairs_in_brief_order_and_survive_worker_reload(string? invalid)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mockups-{Guid.NewGuid():N}");
        try
        {
            var bytes = VisualScreenshotFixture.Png(1440, 900);
            var fileNames = Enumerable.Range(1, 8).Reverse().Select(i => $"settings-{i}-after-1440-light.png")
                .Concat(["a.png", "b.png", "c.png", "d.png"]).ToArray();
            var images = Enumerable.Range(1, 8).Select(i =>
                new DesignPicture($"settings-{i}", 1440, "light", $"attachments/approved-{i}.png")).ToArray();
            var read = new List<string>();
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync(
                fileNames.Select(file => Artifact(file, file, bytes)).ToArray(),
                (item, _) => Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(item, bytes)),
                root, default, new CardDesignReference("settings", images), (file, _) =>
                {
                    read.Add(file);
                    return Task.FromResult(file == invalid ? Array.Empty<byte>() : bytes);
                });

            var comparison = VisualReviewScreenshotBundle.Comparison(root)!;
            var expected = images.Where(image => image.FileName != invalid).Take(6).ToArray();
            Assert.Equal(expected, comparison.Pairs.Select(pair => pair.Picture));
            Assert.Equal(images.Take(invalid is null ? 6 : 7).Select(item => item.FileName), read);
            Assert.Equal(18, Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*.png").Length);
            Assert.Equal(6, VisualReviewScreenshotBundle.Continuation(root)!.Screenshots.Count);
            var prompt = VisualReviewScreenshotBundle.PromptSection(VisualReviewScreenshotBundle.LoadEvidence(root), root, root);
            Assert.Contains("report every visible difference", prompt);
            Assert.DoesNotContain("Increment 3 reference images", prompt);
            Assert.Equal(invalid is null ? 2 : 1, comparison.Omitted.Count);
            Assert.All(comparison.Omitted, name => Assert.Contains(name, prompt));
            var followUp = VisualReviewScreenshotBundle.Continuation(root)!.Screenshots;
            Assert.All(fileNames, name => Assert.True(evidence.Contains(name) || followUp.Any(item => item.Name == name)));
            if (invalid is null) Assert.Empty(comparison.Concerns);
            else Assert.Contains(invalid, Assert.Single(comparison.Concerns));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task An_unreadable_picture_and_wrong_theme_are_concerns_even_after_a_clean_model_verdict()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mockups-{Guid.NewGuid():N}");
        try
        {
            var bytes = VisualScreenshotFixture.Png(1440, 900);
            var artifact = Artifact("one", "settings-after-1440-light.png", bytes);
            await VisualReviewScreenshotBundle.CaptureAsync([artifact],
                (item, _) => Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(item, bytes)),
                root, default, new CardDesignReference("settings",
                    [new("settings", 1440, "light", "attachments/bad.png"),
                     new("settings", 1440, "dark", "attachments/good.png")]), (_, _) => Task.FromResult<byte[]>([1]));
            var comparison = VisualReviewScreenshotBundle.Comparison(root)!;
            var verdict = comparison.Enforce(new ReviewVerdictDto("visual-review", "pass", "clean", "OK"));
            Assert.Equal("concerns", verdict.Status);
            Assert.Contains("bad.png", verdict.Summary);
            Assert.Contains("settings, 1440px, dark", verdict.Summary);
            Assert.Empty(comparison.Pairs);
            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Current_card_web_access_and_run_route_images_precede_their_baselines()
    {
        var groups = new[] { "baseline/card-web-access/after", "baseline/run-route/after",
            "card-web-access/after", "run-route/after", "run-route/before", "run-route/initial" };
        var names = (from prefix in groups
                     from width in new[] { 390, 1440 }
                     from theme in new[] { "dark", "light" }
                     select $"results/{prefix}-{width}-{theme}.png").ToArray();
        var bytes = VisualScreenshotFixture.Png(390, 800);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync(
                names.Select(name => Artifact(name, name, bytes)).ToArray(),
                (artifact, _) => Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(artifact, bytes)),
                root, default);
            var index = File.ReadAllText(Path.Combine(root, "visual-evidence", "index.json"));
            using var json = System.Text.Json.JsonDocument.Parse(index);
            var selected = json.RootElement.GetProperty("screenshots").EnumerateArray()
                .Select(image => image.GetProperty("name").GetString()!).ToArray();
            Assert.Equal(12, selected.Length);
            Assert.Equal(names[8..16].Order(), selected.Take(8).Order());
            Assert.All(selected.Skip(8), name => Assert.False(VisualReviewEvidence.IsAfterScreenshot(name)));
            Assert.Equal(2, selected.Skip(8).Count(name => name.Contains("run-route")));
            var prompt = VisualReviewScreenshotBundle.PromptSection(VisualReviewScreenshotBundle.LoadEvidence(root), root);
            Assert.Equal(evidence, VisualReviewScreenshotBundle.LoadEvidence(root));
            foreach (var name in names.Except(selected))
            {
                Assert.Contains(name, index);
                Assert.Contains(name, prompt);
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Missing_run_ids_give_ten_views_a_turn_before_any_repeat_regardless_of_input_order()
    {
        var bytes = VisualScreenshotFixture.Png(390, 800);
        var artifacts = (from view in Enumerable.Range(0, 10)
                         from width in new[] { 390, 1440 }
                         from theme in new[] { "dark", "light" }
                         let name = $"view-{view}/after-{width}-{theme}.png"
                         select Artifact(name, name, bytes) with
                         {
                             RunId = string.Empty, CreatedAt = DateTime.UnixEpoch.AddDays(view),
                         }).ToArray();
        async Task<string[]> Pick(ArtifactDto[] input)
        {
            var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
            var reads = new List<string>();
            try
            {
                await VisualReviewScreenshotBundle.CaptureAsync(input, (item, _) =>
                {
                    reads.Add(item.Name);
                    return Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(item, bytes));
                }, root, default);
                return reads.ToArray();
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
        var chosen = await Pick(artifacts);
        Assert.Equal(await Pick(artifacts.Reverse().ToArray()), chosen);
        Assert.Equal(24, chosen.Length);
        Assert.Equal(10, chosen.Take(10).Select(Path.GetDirectoryName).Distinct().Count());
        Assert.Equal("view-0/after-1440-dark.png", chosen[0]);
        Assert.Equal("view-0/after-390-light.png", chosen[10]);
    }

    [Fact]
    public async Task Latest_run_precedes_older_views_and_unmatched_baselines_are_never_read()
    {
        var bytes = VisualScreenshotFixture.Png(390, 800);
        var earlier = Artifact("a", "a/after.png", bytes);
        var current = Artifact("z", "z/after.png", bytes) with { RunId = "current", CreatedAt = DateTime.UnixEpoch.AddDays(1) };
        var orphan = current with { Name = "orphan/initial.png", ArtifactId = "orphan" };
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        var reads = new List<string>();
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([earlier, orphan, current],
                (artifact, _) =>
                {
                    reads.Add(artifact.Name);
                    return Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(artifact, bytes));
                }, root, default);
            Assert.Equal([current.Name, earlier.Name], reads);
            Assert.Contains(orphan.Name, evidence);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("clean-footer.png", "pass")]
    [InlineData("run-on-footer.png", "concerns")]
    public async Task Screenshot_fixtures_are_delivered_to_visual_aspect_with_citable_names(
        string fixture, string modelStatus)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", fixture));
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var artifact = new ArtifactDto("image-1", "run-1", $"bars/{fixture}",
            "image/png", sha, bytes.Length, "key", 1, DateTime.UnixEpoch);
        var content = new ArtifactContentDto(artifact.ArtifactId, artifact.RunId,
            artifact.Name, artifact.MediaType, sha, Convert.ToBase64String(bytes), bytes.Length);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([artifact],
                (_, _) => Task.FromResult<ArtifactContentDto?>(content), root, default);
            var image = Assert.Single(Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*"));
            Assert.Equal(bytes, File.ReadAllBytes(image));
            var prompt = VisualReviewScreenshotBundle.PromptSection(evidence, root);
            Assert.Contains(artifact.Name, prompt);
            Assert.Contains(image, prompt);
            Assert.Contains("image-viewing tool", prompt);

            // The model is stubbed: this verifies the screenshot and its cited
            // verdict survive the review boundary, not machine vision quality.
            var modelVerdict = new ReviewVerdictDto("visual-review", modelStatus,
                "RemoteAspectVerdict", modelStatus == "pass" ? "Footer is separated."
                    : "Footer metrics run together and end with a separator.",
                $"{artifact.Name}: footer", modelStatus == "pass" ? "none"
                    : "Separate footer metrics and remove the dangling separator.");
            var actual = VisualReviewEvidence.EnforceMissingScreenshots(modelVerdict,
                ["frontend/src/app/layout/footer.component.html"], hasReadableScreenshot: true);
            Assert.Equal(modelStatus, actual.Status);
            Assert.Contains($"{fixture}: footer", actual.EvidenceChecked);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Missing_screenshot_is_a_named_concern_for_frontend_styles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        string evidence;
        try
        {
            evidence = await VisualReviewScreenshotBundle.CaptureAsync([], (_, _) =>
                Task.FromResult<ArtifactContentDto?>(null), root, default);
            Assert.Equal(evidence, VisualReviewScreenshotBundle.LoadEvidence(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        Assert.Contains("No delivered screenshots", evidence);
        var reportedPass = new ReviewVerdictDto("visual-review", "pass", "RemoteAspectVerdict",
            "Looks fine.", "frontend/src/app/layout/footer.component.scss", "none");
        var enforced = VisualReviewEvidence.EnforceMissingScreenshots(reportedPass,
            ["frontend/src/app/layout/footer.component.scss"], hasReadableScreenshot: false);
        Assert.Equal("concerns", enforced.Status);
        Assert.Contains("screenshot", enforced.Missing, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("footer.component.scss", enforced.EvidenceChecked);
        Assert.Equal("pass", VisualReviewEvidence.EnforceMissingScreenshots(reportedPass,
            ["backend/Program.cs"], hasReadableScreenshot: false).Status);
    }

    [Fact]
    public async Task Matching_before_and_after_artifacts_both_reach_the_review_prompt()
    {
        var beforeBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "run-on-footer.png"));
        var afterBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "clean-footer.png"));
        var before = Artifact("before", "bars/before-1920-light.png", beforeBytes);
        var after = Artifact("after", "bars/after-1920-light.png", afterBytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([before, after],
                (artifact, _) => Task.FromResult<ArtifactContentDto?>(new ArtifactContentDto(
                    artifact.ArtifactId, artifact.RunId, artifact.Name, artifact.MediaType,
                    artifact.Sha256,
                    Convert.ToBase64String(artifact.ArtifactId == "before" ? beforeBytes : afterBytes),
                    artifact.SizeBytes)), root, default);
            Assert.Contains(before.Name, evidence);
            Assert.Contains(after.Name, evidence);
            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.True(evidence.IndexOf(after.Name, StringComparison.Ordinal)
                < evidence.IndexOf(before.Name, StringComparison.Ordinal));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*").Length);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Before_only_artifact_does_not_satisfy_after_evidence_requirement()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "run-on-footer.png"));
        var before = Artifact("before", "bars/before-1920-light.png", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([before],
                (_, _) => Task.FromResult<ArtifactContentDto?>(new ArtifactContentDto(
                    before.ArtifactId, before.RunId, before.Name, before.MediaType,
                    before.Sha256, Convert.ToBase64String(bytes), before.SizeBytes)), root, default);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*"));
            Assert.Contains(before.Name, evidence);
            Assert.False(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));

            var reportedPass = new ReviewVerdictDto("visual-review", "pass", "RemoteAspectVerdict",
                "Looks fine.", before.Name, "none");
            var enforced = VisualReviewEvidence.EnforceMissingScreenshots(reportedPass,
                ["frontend/src/app/layout/footer.component.html"],
                VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.Equal("concerns", enforced.Status);
            Assert.Contains("after screenshots", enforced.Missing);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task After_artifact_is_prioritized_ahead_of_one_hundred_before_artifacts()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "clean-footer.png"));
        var before = Enumerable.Range(0, 100)
            .Select(index => Artifact($"before-{index}", $"bars/before-{index:D3}.png", bytes));
        var after = Artifact("after", "bars/after-1920-light.png", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync(
                [.. before, after],
                (artifact, _) => Task.FromResult<ArtifactContentDto?>(new ArtifactContentDto(
                    artifact.ArtifactId, artifact.RunId, artifact.Name, artifact.MediaType,
                    artifact.Sha256, Convert.ToBase64String(bytes), artifact.SizeBytes)),
                root, default);

            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.StartsWith($"- \"{after.Name}\"", evidence);
            Assert.Contains("omitted by the 12-image review limit", evidence);
            Assert.Contains("bars/before-079.png", evidence);
            Assert.Contains("bars/before-099.png", evidence);
            Assert.Equal(12, Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*").Length);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Image_limit_counts_readable_images_so_later_valid_after_evidence_is_loaded()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "clean-footer.png"));
        var bad = Enumerable.Range(0, 100)
            .Select(index => Artifact($"bad-{index}", $"bars/after-{index:D3}.png", bytes));
        var valid = Artifact("valid", "bars/after-999.png", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync(
                [.. bad, valid],
                (artifact, _) => Task.FromResult<ArtifactContentDto?>(artifact.ArtifactId == "valid"
                    ? new ArtifactContentDto(artifact.ArtifactId, artifact.RunId, artifact.Name,
                        artifact.MediaType, artifact.Sha256, Convert.ToBase64String(bytes), artifact.SizeBytes)
                    : null), root, default);

            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.Contains($"\"{valid.Name}\":", evidence);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Oversized_screenshot_is_named_without_reading_its_content()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "clean-footer.png"));
        var oversized = Artifact("large", "bars/after-large.png", bytes) with
        {
            SizeBytes = 3L * 1024 * 1024,
        };
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([oversized],
                (_, _) => throw new InvalidOperationException("Oversized image must not be read."), root, default);

            Assert.Contains("bars/after-large.png", evidence);
            Assert.Contains("2 MiB per-image", evidence);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_artifacts_do_not_hide_a_later_valid_after_screenshot()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "clean-footer.png"));
        var failedRead = Artifact("failed-read", "bars/after-001.png", bytes);
        var invalidContent = Artifact("invalid-content", "bars/after-002.png", bytes);
        var valid = Artifact("valid", "bars/after-003.png", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync(
                [failedRead, invalidContent, valid],
                (artifact, _) => artifact.ArtifactId switch
                {
                    "failed-read" => throw new IOException("Artifact read failed."),
                    "invalid-content" => Task.FromResult<ArtifactContentDto?>(new ArtifactContentDto(
                        artifact.ArtifactId, artifact.RunId, artifact.Name, artifact.MediaType,
                        artifact.Sha256, "invalid base64", artifact.SizeBytes)),
                    _ => Task.FromResult<ArtifactContentDto?>(new ArtifactContentDto(
                        artifact.ArtifactId, artifact.RunId, artifact.Name, artifact.MediaType,
                        artifact.Sha256, Convert.ToBase64String(bytes), artifact.SizeBytes)),
                }, root, default);

            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.StartsWith($"- \"{valid.Name}\"", evidence);
            Assert.Contains($"\"{failedRead.Name}\": unavailable", evidence);
            Assert.Contains($"\"{invalidContent.Name}\": unavailable", evidence);
            Assert.Contains($"\"{valid.Name}\":", evidence);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Truncated_headers_do_not_use_the_limit_before_a_valid_after_screenshot()
    {
        var validBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "visual-review", "clean-footer.png"));
        var corruptBytes = validBytes[..20];
        var corrupt = Enumerable.Range(0, 100)
            .Select(index => Artifact($"corrupt-{index}", $"bars/after-{index:D3}.png", corruptBytes));
        var valid = Artifact("valid", "bars/after-999.png", validBytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync(
                [.. corrupt, valid],
                (artifact, _) => Task.FromResult<ArtifactContentDto?>(new ArtifactContentDto(
                    artifact.ArtifactId, artifact.RunId, artifact.Name, artifact.MediaType,
                    artifact.Sha256,
                    Convert.ToBase64String(artifact.ArtifactId == "valid" ? validBytes : corruptBytes),
                    artifact.SizeBytes)), root, default);

            Assert.Equal(8, evidence.Split("invalid image", StringSplitOptions.None).Length - 1);
            Assert.Contains("92 more failed screenshots omitted from this list", evidence);
            Assert.StartsWith($"- \"{valid.Name}\"", evidence);
            Assert.Contains($"\"{valid.Name}\":", evidence);
            Assert.DoesNotContain("omitted by the 12-image review limit", evidence);
            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.Single(Directory.GetFiles(Path.Combine(root, "visual-evidence"), "*-image-*"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Webp_after_screenshot_uploaded_as_octet_stream_is_readable_evidence()
    {
        var bytes = VisualScreenshotFixture.Webp(1920, 1080);
        var artifact = VisualScreenshotFixture.Artifact("after", "run-1", "bars/after-1920-light.webp",
            "application/octet-stream", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            Assert.True(VisualReviewEvidence.IsScreenshot(artifact));
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([artifact],
                (_, _) => Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(artifact, bytes)),
                root, default);

            Assert.StartsWith($"- \"{artifact.Name}\"", evidence);
            Assert.Contains("after-image-01.webp", evidence);
            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.Equal(evidence, VisualReviewScreenshotBundle.LoadEvidence(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Image_extension_without_an_image_header_is_rejected_whatever_its_media_type()
    {
        var bytes = "not an image"u8.ToArray();
        var artifact = VisualScreenshotFixture.Artifact("text", "run-1", "bars/after-1920-light.png",
            "image/png", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([artifact],
                (_, _) => Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(artifact, bytes)),
                root, default);

            Assert.Contains($"\"{artifact.Name}\": invalid image", evidence);
            Assert.False(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.Equal(evidence, VisualReviewScreenshotBundle.LoadEvidence(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Retrying_preparation_replaces_the_index_and_ignores_stale_after_files()
    {
        var bytes = VisualScreenshotFixture.Png(320, 180);
        var after = Artifact("after", "bars/after.png", bytes);
        var baseline = Artifact("old", "baseline/bars/after.png", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            Task<string> Capture() => VisualReviewScreenshotBundle.CaptureAsync([after, baseline],
                (item, _) => Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(item, bytes)), root, default);
            Assert.Equal(await Capture(), await Capture());
            Assert.True(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));

            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([after, baseline],
                (_, _) => Task.FromResult<ArtifactContentDto?>(null), root, default);
            Assert.False(VisualReviewScreenshotBundle.HasReadableAfterScreenshot(root));
            Assert.Contains(baseline.Name, evidence);
            Assert.DoesNotContain("before-image-", evidence);
            Assert.Equal(evidence, VisualReviewScreenshotBundle.LoadEvidence(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Screenshot_removed_after_preparation_is_named_unavailable_on_reload()
    {
        var bytes = VisualScreenshotFixture.Png(320, 180);
        var artifact = VisualScreenshotFixture.Artifact("after", "run-1", "bars/after-1920-dark.png",
            "image/png", bytes);
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        try
        {
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync([artifact],
                (_, _) => Task.FromResult<ArtifactContentDto?>(VisualScreenshotFixture.Content(artifact, bytes)),
                root, default);
            Assert.EndsWith(" (dark theme)", evidence);
            File.Delete(Path.Combine(root, VisualReviewScreenshotBundle.DirectoryName, "after-image-01.png"));

            Assert.Equal($"- \"{artifact.Name}\": unavailable after preparation",
                VisualReviewScreenshotBundle.LoadEvidence(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Attempt_without_a_screenshot_index_has_no_delivered_screenshots()
    {
        var root = Path.Combine(Path.GetTempPath(), $"visual-review-{Guid.NewGuid():N}");
        Assert.Equal(VisualReviewScreenshotBundle.NoScreenshots, VisualReviewScreenshotBundle.LoadEvidence(root));
    }

    [Theory]
    [InlineData("results/bars/after-1920-light.webp", "image/webp")]
    [InlineData("results/bars/after-1920-light.WEBP", "image/webp")]
    [InlineData("results/bars/after-1920-light.png", "image/png")]
    [InlineData("results/bars/after-1920-light.jpeg", "image/jpeg")]
    public void Coding_runner_uploads_screenshots_with_an_image_media_type(string path, string expected)
        => Assert.Equal(expected, TaskServerClient.MediaTypeForPath(path));

    [Theory]
    [InlineData("bars/after-1920-light.png", "light")]
    [InlineData("bars/dark/after-1920.png", "dark")]
    [InlineData("bars/after_1920_DARK.webp", "dark")]
    [InlineData("bars/highlight-1920.png", null)]
    [InlineData("bars/after-1920.png", null)]
    public void Screenshot_theme_is_read_from_the_delivered_name(string name, string? expected)
        => Assert.Equal(expected, VisualReviewScreenshotBundle.Theme(name));

    [Theory]
    [InlineData(@"results\BASELINE\bars\after-390-light.png", false)]
    [InlineData("bars/after.initial_390.png", false)]
    [InlineData("bars/baseline-390.png", false)]
    [InlineData("initialization/baselines/after.png", true)]
    [InlineData("bars/before-1920-light.png", false)]
    [InlineData("before.png", false)]
    [InlineData("bars/before/1920-light.png", false)]
    [InlineData("bars/before-1920-light/footer.png", false)]
    [InlineData("bars/footer-before/screenshot.png", false)]
    [InlineData("bars/1920-light-before.png", false)]
    [InlineData("bars/after-1920-light.png", true)]
    [InlineData("bars/clean-footer.png", true)]
    public void Screenshot_stage_uses_delivered_artifact_name(string name, bool expectedAfter)
    {
        Assert.Equal(expectedAfter, VisualReviewEvidence.IsAfterScreenshot(name));
    }

    private static ArtifactDto Artifact(string id, string name, byte[] bytes) => new(
        id, "run-1", name, "image/png", Convert.ToHexStringLower(SHA256.HashData(bytes)),
        bytes.Length, "key", 1, DateTime.UnixEpoch);

    [Fact]
    public void Visual_prompt_receives_product_and_admin_rules()
    {
        var root = Path.Combine(Path.GetTempPath(), $"visual-rules-{Guid.NewGuid():N}");
        try
        {
            var product = Path.Combine(root, "docs/quality/design/style-guide-hard-rules.md");
            var admin = Path.Combine(root, "docs/operations/admin-design-guideline/index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(product)!);
            Directory.CreateDirectory(Path.GetDirectoryName(admin)!);
            File.WriteAllText(product, "No decorative left accent line on a card.");
            File.WriteAllText(admin, "<li>Light and dark themes MUST preserve contrast and spacing.</li>");

            var prompt = VisualReviewScreenshotBundle.PromptSection(
                "- bars/after.png: /review/visual-evidence/image-01.png", root);

            Assert.Contains("No decorative left accent", prompt);
            Assert.Contains("Light and dark themes MUST preserve contrast", prompt);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Visual_prompt_prefers_the_studio_design_rules_file()
    {
        var root = Path.Combine(Path.GetTempPath(), $"visual-rules-{Guid.NewGuid():N}");
        try
        {
            var design = Path.Combine(root, "docs/quality/design");
            Directory.CreateDirectory(design);
            File.WriteAllText(Path.Combine(design, "studio-design-rules.md"), "### DR-13: Full-bleed views use the viewport");
            File.WriteAllText(Path.Combine(design, "style-guide-hard-rules.md"), "Moved to studio-design-rules.md.");

            var prompt = VisualReviewScreenshotBundle.PromptSection(
                "- bars/after.png: /review/visual-evidence/image-01.png", root);

            Assert.Contains("(docs/quality/design/studio-design-rules.md)", prompt);
            Assert.Contains("DR-13: Full-bleed views", prompt);
            Assert.DoesNotContain("Moved to studio-design-rules.md.", prompt);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(12, false)]
    public async Task Visual_prompt_lists_soft_rules_and_the_reference_within_the_image_limit(int screenshots, bool referenced)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "visual-review", "clean-footer.png"));
        var root = Path.Combine(Path.GetTempPath(), $"visual-design-{Guid.NewGuid():N}");
        try
        {
            var repository = Path.Combine(root, "repo");
            Directory.CreateDirectory(Path.Combine(repository, "docs/quality/design"));
            Directory.CreateDirectory(Path.Combine(repository, DesignReviewReferences.ReferenceDirectory));
            File.WriteAllText(Path.Combine(repository, DesignReviewReferences.RulesPath), """
                ```design-rules
                [
                  { "id": "DR-1", "kind": "hard", "statement": "No coloured left accent line.", "check": "lint:design" },
                  { "id": "DR-23", "kind": "soft", "statement": "Corners follow the six-step radius scale; no pill control shapes.", "check": "visual-review" }
                ]
                ```
                """);
            File.WriteAllText(Path.Combine(repository, DesignReviewReferences.RouteMapPath), """
                { "views": [ { "view": "taskboard", "title": "Taskboard", "match": ["board"], "routes": ["#/board"] } ] }
                """);
            File.WriteAllBytes(Path.Combine(repository, DesignReviewReferences.ReferenceDirectory, "taskboard-dark.png"), bytes);
            var artifacts = Enumerable.Range(0, screenshots)
                .Select(i => Artifact($"image-{i}", $"board/after-{i:D2}-1440-dark.png", bytes)).ToArray();
            var attempt = Path.Combine(root, "attempt");
            var evidence = await VisualReviewScreenshotBundle.CaptureAsync(artifacts,
                (artifact, _) => Task.FromResult<ArtifactContentDto?>(new ArtifactContentDto(artifact.ArtifactId,
                    artifact.RunId, artifact.Name, artifact.MediaType, artifact.Sha256,
                    Convert.ToBase64String(bytes), bytes.Length)), attempt, default);

            var prompt = VisualReviewScreenshotBundle.PromptSection(evidence, repository, attempt);

            Assert.Contains("- DR-23: Corners follow the six-step radius scale; no pill control shapes.", prompt);
            Assert.DoesNotContain("- DR-1: ", prompt);
            Assert.Contains("start the summary with the rule id", prompt);
            var reference = Path.GetFullPath(Path.Combine(repository, DesignReviewReferences.ReferenceDirectory, "taskboard-dark.png"));
            Assert.Equal(referenced, prompt.Contains(System.Text.Json.JsonSerializer.Serialize(reference), StringComparison.Ordinal));
            if (!referenced) Assert.Contains("the image limit leaves no room", prompt);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
