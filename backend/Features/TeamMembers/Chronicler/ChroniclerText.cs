using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Milestones;

namespace AgentStudio.TeamMembers;

/// <summary>The Chronicler's reply: an optional name and category and the story.</summary>
internal sealed record ChroniclerStory(string? Name, string? Category, string Text);

/// <summary>A decider's reply on a milestone proposal.</summary>
internal sealed record ChroniclerVerdict(string Verdict, string Reason, string Sensitivity, string? SensitivityReason);

/// <summary>
/// The evidence the Chronicler and the deciding team member read, and the strict readers of
/// their replies. The screenshots and numbers stay with the milestone API; the evidence only
/// hands the model what it needs to tell the story.
/// </summary>
internal static partial class ChroniclerText
{
    private const int MaxReply = 16_000;
    private const int MaxAreas = 8;
    private const int MaxDecisions = 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [GeneratedRegex(@"\S+")] private static partial Regex Word();
    [GeneratedRegex(@"^\s*```(?:json)?\s*(?<body>[\s\S]*?)\s*```\s*$")] private static partial Regex Fence();

    internal static string StoryEvidence(ChroniclerTrigger trigger, MilestoneComparisonPreview preview) =>
        JsonSerializer.Serialize(new
        {
            trigger = new { trigger.Type, trigger.SourceKind, trigger.SourceRef, trigger.Title, trigger.At },
            comparison = Comparison(preview.PreviousMilestoneId, preview.CodeChange, preview.UiChange, preview.Usage,
                preview.Decisions),
        }, Json);

    internal static string DecisionEvidence(Milestone milestone, string role, IReadOnlyList<TeamMemberVerdict> verdicts) =>
        JsonSerializer.Serialize(new
        {
            role,
            milestone = new
            {
                milestone.Id, milestone.Name, milestone.SourceKind, milestone.SourceRef, milestone.Commit,
                milestone.Category, milestone.Story, milestone.ProposedBy,
            },
            comparison = Comparison(milestone.PreviousMilestoneId, milestone.CodeChange, milestone.UiChange, milestone.Usage,
                milestone.Decisions),
            verdicts = verdicts.Select(verdict => new { member = verdict.MemberId, verdict = verdict.Outcome, verdict.Reason }),
        }, Json);

    private static object Comparison(string? previous, MilestoneCodeChange code, MilestoneUiChange ui, MilestoneUsage usage,
        IReadOnlyList<MilestoneDecisionLink> decisions) => new
    {
        previousMilestone = previous,
        code = new
        {
            code.State, code.Note, code.FilesChanged, code.LinesAdded, code.LinesRemoved, code.TestFilesChanged,
            areas = code.Areas.Take(MaxAreas),
        },
        ui = new { ui.ViewsChanged, views = ui.Views.Select(view => view.View) },
        usage = new { usage.Cards, usage.Tokens, usage.Cost, usage.AllPriced, models = usage.Models.Select(model => model.Model) },
        decisions = decisions.Take(MaxDecisions).Select(link => new { link.Key, link.Choice, link.DecidedByKind, link.CardKey }),
    };

    /// <summary>
    /// Reads <c>{ "name"?, "category"?, "story" }</c>, optionally in a Markdown fence. A story
    /// over <see cref="ChroniclerRole.StoryWords"/> words is cut at the last sentence end
    /// within the limit, or at the limit. Null when the reply has no story.
    /// </summary>
    internal static ChroniclerStory? ParseStory(string? reply)
    {
        if (Object(reply) is not { } root) return null;
        if (Text(root, "story") is not { Length: > 0 } story) return null;
        var name = Text(root, "name") is { Length: > 0 and <= MilestoneService.NameLimit } named && !named.Any(char.IsControl)
            ? named : null;
        var category = Text(root, "category") is { } kind && MilestoneCategories.All.Contains(kind) ? kind : null;
        return new(name, category, Limit(story.ReplaceLineEndings("\n"), ChroniclerRole.StoryWords));
    }

    /// <summary>Reads <c>{ "verdict", "reason", "sensitivity", "sensitivityReason"? }</c>; null unless the verdict is an allowed outcome.</summary>
    internal static ChroniclerVerdict? ParseVerdict(string? reply)
    {
        if (Object(reply) is not { } root) return null;
        if (Text(root, "verdict") is not { } verdict || !ChroniclerRole.Outcomes.Contains(verdict)) return null;
        if (Text(root, "reason") is not { Length: > 0 } reason) return null;
        var sensitivity = Text(root, "sensitivity") == TeamMemberVerdict.Sensitive ? TeamMemberVerdict.Sensitive : "not-sensitive";
        var trimmed = reason.ReplaceLineEndings("\n");
        return new(verdict, trimmed.Length > MilestoneService.ReasonLimit ? trimmed[..MilestoneService.ReasonLimit] : trimmed,
            sensitivity, Text(root, "sensitivityReason"));
    }

    /// <summary>The words of <paramref name="text"/>.</summary>
    internal static int Words(string text) => Word().Count(text);

    internal static string Limit(string text, int words)
    {
        var matches = Word().Matches(text);
        if (matches.Count <= words) return text;
        var cut = text[..(matches[words - 1].Index + matches[words - 1].Length)];
        var sentence = cut.LastIndexOfAny(['.', '!', '?']);
        return sentence >= cut.Length / 2 ? cut[..(sentence + 1)] : cut + "…";
    }

    private static JsonElement? Object(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply) || reply.Length > MaxReply) return null;
        var body = Fence().Match(reply) is { Success: true } fenced ? fenced.Groups["body"].Value : reply.Trim();
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
}
