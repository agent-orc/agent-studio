using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Bounds the final prompt, including material added after the plan was frozen.</summary>
internal static class ReviewAspectInputBudget
{
    internal const int MaximumRecheckCharacters = 60_000;
    internal const int MaximumCharacters = 800_000;
    internal const string InstructionsMarker = "<!-- remote-review-aspect-instructions-v1 -->";
    private const int MaximumContextCharacters = ReviewAspectBudgetDefaults.MaximumContextCharacters;
    private const int MaximumDiffCharacters = 580_000;
    private const int MaximumFileCharacters = 40_000;
    private const int MaximumScreenshotCharacters = 24_000;
    private const int OmissionReserveCharacters = 21_000;

    /// <summary>
    /// <paramref name="SharedPrefixLength"/> is the length of the leading part that
    /// every aspect in a compatible evidence group shares byte for byte (the review context and the
    /// authoritative diff, plus recent activity for its consumers); 0 when the
    /// authored prompt has no marker. The rest is the aspect's own question.
    /// </summary>
    internal sealed record Result(string Prompt, string Report, int SharedPrefixLength = 0);

    internal static Result Compose(string authored, string material, string screenshotSection)
        => Compose(authored, material, screenshotSection, string.Empty, 0);

    internal static Result Compose(string authored, string material, string screenshotSection,
        string dossierSection, int dossierExcerptCharacters, string skillBlock = "", string recheckBlock = "")
    {
        if (recheckBlock.Length > MaximumRecheckCharacters)
            throw new ArgumentOutOfRangeException(nameof(recheckBlock));
        // Reserve the entire fenced section outside the authored-instruction and final CLI trims.
        skillBlock += recheckBlock;
        var report = new StringBuilder();
        if (dossierSection.Length > dossierExcerptCharacters && dossierExcerptCharacters > 0)
        {
            report.AppendLf($"Dossier excerpt: {dossierSection.Length - dossierExcerptCharacters} characters omitted.");
            // Keep the excerpt's own truncation marker at the end.
            var marker = dossierSection.LastIndexOf("[[DOSSIER_EXCERPT_TRUNCATED:", StringComparison.Ordinal);
            var suffix = marker >= 0 ? dossierSection[marker..] : "\n[[DOSSIER_EXCERPT_TRUNCATED: input budget]]";
            var head = Math.Max(0, dossierExcerptCharacters - suffix.Length);
            dossierSection = dossierSection[..head] + suffix;
        }
        foreach (var line in screenshotSection.Split('\n'))
            if (line.Contains("omitted", StringComparison.OrdinalIgnoreCase))
                report.AppendLf("Screenshot evidence: " + line.Trim());
        if (material.Contains("[[REVIEW_DIFF_TRUNCATED:", StringComparison.Ordinal))
            report.AppendLf("Source diff was already limited by the review material file and line budget; see its truncation marker.");
        var context = BoundContext(authored, report);

        var fences = Regex.Matches(material, @"^```diff\r?\n(?<body>[\s\S]*?)^```\r?$", RegexOptions.Multiline);
        if (fences.Count == 0)
        {
            var (promptWithoutDiff, sharedWithoutDiff) = Join(context, material, screenshotSection, dossierSection, report);
            return Finish(promptWithoutDiff, report, dossierSection, sharedWithoutDiff, skillBlock);
        }
        var byFence = new List<List<(int Id, string Text, string File)>>();
        var all = new List<(int Id, string Text, string File)>();
        foreach (Match fence in fences)
        {
            var sections = new List<(int Id, string Text, string File)>();
            foreach (var section in Regex.Split(fence.Groups["body"].Value.TrimStart('\r', '\n'),
                         @"(?=^diff --git )", RegexOptions.Multiline).Where(section => section.Length > 0))
            {
                var item = (Id: all.Count, Text: section, File: FileName(section));
                sections.Add(item);
                all.Add(item);
            }
            byFence.Add(sections);
        }
        // A kept Dossier snapshot and the package excerpt take room the diff would
        // otherwise use, so the diff is cut and named here rather than by the
        // final CLI-limit trim.
        var diffBudget = Math.Min(MaximumDiffCharacters, MaximumCharacters - context.Length
            - dossierSection.Length - skillBlock.Length - MaximumScreenshotCharacters - OmissionReserveCharacters);
        var ordered = all.OrderByDescending(section => IsTemplateOrStyle(section.File))
            .ThenBy(section => section.File, StringComparer.Ordinal).ToArray();
        var selected = new Dictionary<int, string>();
        var omitted = new List<string>();
        var used = 0;
        var fileUsage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var section in ordered)
        {
            var available = Math.Min(MaximumFileCharacters - fileUsage.GetValueOrDefault(section.File) - 1,
                diffBudget - used - 1);
            if (available < 300)
            {
                omitted.Add(section.File);
                continue;
            }
            if (section.Text.Length > available)
            {
                var cut = section.Text.LastIndexOf('\n', available - 1);
                if (cut < available / 2) cut = available;
                selected[section.Id] = section.Text[..cut] + "\n";
                used += selected[section.Id].Length;
                fileUsage[section.File] = fileUsage.GetValueOrDefault(section.File) + selected[section.Id].Length;
                report.AppendLf($"{section.File}: {section.Text.Length - cut} diff characters omitted (per-file or total limit).");
            }
            else
            {
                selected[section.Id] = section.Text;
                used += section.Text.Length;
                fileUsage[section.File] = fileUsage.GetValueOrDefault(section.File) + section.Text.Length;
            }
        }
        if (omitted.Count > 0)
            report.AppendLf($"Diff sections omitted ({omitted.Count}): {string.Join(", ", omitted)}");
        var bounded = new StringBuilder();
        var cursor = 0;
        for (var index = 0; index < fences.Count; index++)
        {
            var fence = fences[index];
            bounded.Append(material, cursor, fence.Index - cursor).AppendLf("```diff");
            foreach (var section in byFence[index])
                if (selected.TryGetValue(section.Id, out var excerpt)) bounded.Append(excerpt);
            bounded.Append("```");
            cursor = fence.Index + fence.Length;
        }
        bounded.Append(material, cursor, material.Length - cursor);
        var boundedMaterial = bounded.ToString();
        var (joined, shared) = Join(context, boundedMaterial, screenshotSection, dossierSection, report);
        return Finish(joined, report, dossierSection, shared, skillBlock);
    }

    /// <summary>
    /// Bounds the authored prompt. A concept-fit Dossier snapshot span is kept whole:
    /// the plan builder already bounded it and names every file it left out, so only
    /// the brief and instructions around it share the context budget.
    /// </summary>
    private static string BoundContext(string authored, StringBuilder report)
    {
        var materialAt = authored.IndexOf(RemoteReviewWorkspace.SharedMaterialMarker, StringComparison.Ordinal);
        var instructionsAt = authored.IndexOf(InstructionsMarker, StringComparison.Ordinal);
        if (materialAt >= 0 && instructionsAt > materialAt)
        {
            // Reserve instructions independently of their actual size. Common
            // evidence takes priority; activity uses the remaining evidence room.
            // Both scopes stay identical across their consumers. The spare 1,000
            // characters cover markers and labels when activity is fully omitted.
            var activityAt = materialAt + RemoteReviewWorkspace.SharedMaterialMarker.Length;
            var common = BoundPart(authored[..materialAt], 110_000, "Shared review context", report);
            return common + RemoteReviewWorkspace.SharedMaterialMarker
                + BoundPart(authored[activityAt..instructionsAt], 110_000 - common.Length, "Recent activity", report)
                + InstructionsMarker
                + BoundPart(authored[(instructionsAt + InstructionsMarker.Length)..], 9_000, "Aspect instructions", report);
        }
        if (ConceptDossierSnapshotSpan.TrySplit(authored, out var before, out var span, out var after)
            && span.Length <= ConceptDossierSnapshotSpan.MaximumCharacters)
        {
            if (before.Length + after.Length <= MaximumContextCharacters) return authored;
            report.AppendLf($"Authored context around the Dossier snapshot: {before.Length + after.Length - MaximumContextCharacters} characters omitted; the snapshot is complete.");
            var tail = Math.Min(after.Length, 39_000);
            var head = MaximumContextCharacters - tail - 128;
            if (before.Length > head)
                before = before[..head] + "\n[Authored context omitted to meet review input budget.]\n";
            if (after.Length > tail)
                after = "\n[Authored context omitted to meet review input budget.]\n" + after[^tail..];
            return before + span + after;
        }
        if (authored.Length <= MaximumContextCharacters) return authored;
        report.AppendLf($"Authored context: {authored.Length - MaximumContextCharacters} characters omitted.");
        return authored[..80_000] + "\n[Authored context omitted to meet review input budget.]\n"
            + authored[^39_000..];
    }

    private static string BoundPart(string text, int limit, string name, StringBuilder report)
    {
        if (text.Length <= limit) return text;
        var omission = $"\n[{name} omitted to meet review input budget.]\n";
        if (limit < 256)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var content = text.TrimStart();
            var firstLine = content.Split('\n', 2)[0];
            var heading = firstLine.StartsWith("## ", StringComparison.Ordinal) ? firstLine + "\n" : "";
            report.AppendLf($"{name}: {text.Length - heading.Length} characters omitted.");
            return heading + omission;
        }
        var tail = Math.Min(4_000, limit / 4);
        var head = limit - tail - omission.Length;
        report.AppendLf($"{name}: {text.Length - head - tail} characters omitted.");
        return text[..head] + omission + text[^tail..];
    }

    private static Result Finish(string prompt, StringBuilder report, string dossier, int shared, string skillBlock)
    {
        var limit = MaximumCharacters - skillBlock.Length;
        if (prompt.Length > limit)
        {
            var excess = prompt.Length - limit + 512;
            report.AppendLf($"Final input: {excess} additional characters omitted to meet the CLI limit.");
            prompt = TrimKeepingDossier(prompt, limit - 512, dossier);
        }
        var summary = report.Length == 0
            ? "No review input omitted."
            : report.ToString().TrimEnd();
        if (summary.Length > 20_000)
            summary = summary[..20_000] + "\nAdditional omission names omitted from this report.";
        var note = "\n\n## Review input omissions\n" + summary;
        if (prompt.Length + note.Length > limit)
            prompt = TrimKeepingDossier(prompt, limit - note.Length, dossier);
        // A trim that reached into the shared part leaves no reliable boundary.
        return new Result(prompt + skillBlock + note, summary, shared <= prompt.Length ? shared : 0);
    }

    private static string TrimKeepingDossier(string prompt, int limit, string dossier)
        => dossier.Length > 0 && dossier.Length < limit
           && prompt.EndsWith(dossier, StringComparison.Ordinal)
            ? prompt[..(limit - dossier.Length)] + dossier
            : prompt[..limit];

    private static (string Prompt, int SharedPrefixLength) Join(
        string context, string material, string screenshots, string dossier, StringBuilder report)
    {
        if (screenshots.Length > MaximumScreenshotCharacters)
        {
            report.AppendLf($"Screenshot section: {screenshots.Length - MaximumScreenshotCharacters} characters omitted.");
            screenshots = screenshots[..MaximumScreenshotCharacters];
        }
        var marker = RemoteReviewWorkspace.SharedMaterialMarker;
        var at = context.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return (context.TrimEnd() + "\n\n" + material + screenshots + dossier, 0);
        // The delivery evidence and material are common to all stock aspects.
        // Activity extends that prefix only for its consumers; instructions,
        // screenshots and Dossier remain after the shared evidence.
        var shared = context[..at] + material;
        var rest = context[(at + marker.Length)..];
        var instructionsAt = rest.IndexOf(InstructionsMarker, StringComparison.Ordinal);
        if (instructionsAt >= 0)
        {
            var activity = rest[..instructionsAt].Trim();
            if (activity.Length > 0) shared += "\n\n" + activity;
            rest = rest[(instructionsAt + InstructionsMarker.Length)..];
        }
        return (shared + "\n\n" + rest.TrimStart() + screenshots + dossier, shared.Length);
    }

    private static string FileName(string section)
    {
        var line = section.Split('\n', 2)[0];
        var at = line.LastIndexOf(" b/", StringComparison.Ordinal);
        return at < 0 ? "unknown diff section" : line[(at + 3)..].Trim();
    }

    private static bool IsTemplateOrStyle(string path)
        => path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".scss", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".sass", StringComparison.OrdinalIgnoreCase);
}
