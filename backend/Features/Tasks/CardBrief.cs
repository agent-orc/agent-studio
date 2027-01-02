using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Prompts;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>
/// Text of a card the platform writes itself, in the format of the card-writing
/// guide (<c>backend/Policies/prompt-rules/card-writing-guide.md</c>, AGT-4726):
/// a summary for people and an agent brief with the sections Goal, Why, Do,
/// Not in this card and Acceptance. Every system creator with a fixed creation
/// source builds its card through this type, so its form matches the guide the
/// authoring agents receive. Section bodies use <c>###</c> or deeper headings.
/// </summary>
public sealed partial record CardBrief(
    string Summary,
    string Goal,
    string Why,
    string Do,
    string NotInThisCard,
    string Acceptance)
{
    /// <summary>The brief sections in the order the guide prescribes.</summary>
    public static readonly IReadOnlyList<string> SectionHeadings =
        ["Goal", "Why", "Do", "Not in this card", "Acceptance"];

    /// <summary>
    /// The fixed creation sources of the system creators that build their card
    /// through this type (docs/system/contracts/card-writing-guide.md, "System
    /// card builder"). Their cards skip the brief check (AGT-4727).
    /// </summary>
    public static readonly IReadOnlySet<string> SystemCreationSources = new HashSet<string>(StringComparer.Ordinal)
    {
        "environment-health", "deployment", "tag-maintenance", "break-glass", "managed-database",
        "decision-desk-gap", "post-merge-attribution", "review-plan-skew-repair",
        "review-concern-follow-up", "review-budget-follow-up",
    };

    private const string Ellipsis = "…";

    /// <summary>The body of a section whose data-driven text is blank, so card creation never fails on it.</summary>
    public const string EmptySection = "None recorded.";

    /// <summary>
    /// The summary for the card field. A summary over the field limit would fail
    /// the whole create, so a long interpolated value is shortened instead; a
    /// blank summary falls back to the goal.
    /// </summary>
    public string CardSummary
    {
        get
        {
            var text = TaskSummaryText.Normalize(Summary) ?? TaskSummaryText.Normalize(Goal) ?? EmptySection;
            return text.Length <= TaskSummaryText.MaxLength
                ? text
                : text[..(TaskSummaryText.MaxLength - Ellipsis.Length)].TrimEnd() + Ellipsis;
        }
    }

    /// <summary>The agent brief: the five sections in guide order, LF line endings.</summary>
    public string Prompt
    {
        get
        {
            string[] bodies = [Goal, Why, Do, NotInThisCard, Acceptance];
            var text = new StringBuilder();
            for (var index = 0; index < bodies.Length; index++)
            {
                var body = bodies[index]?.ReplaceLineEndings("\n").Trim();
                if (string.IsNullOrEmpty(body)) body = EmptySection;
                if (index > 0) text.AppendLf();
                text.Append("## ").AppendLf(SectionHeadings[index]);
                text.AppendLf();
                text.AppendLf(body);
            }
            return text.ToString();
        }
    }

    /// <summary>Sets the summary and the brief on a create request; other fields stay as they are.</summary>
    public CreateTaskRequest Apply(CreateTaskRequest request) =>
        request with { Summary = CardSummary, PromptMarkdown = Prompt };

    /// <summary>
    /// The authored part of a stored brief. Continuation rounds and the prompt enrichment that the
    /// platform appends behind a rule are left out.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(markdown))]
    internal static string? Authored(string? markdown)
    {
        if (markdown is null) return null;
        var suffix = GeneratedSuffix().Match(markdown);
        return suffix.Success ? markdown[..suffix.Index] : markdown;
    }

    [GeneratedRegex(@"(?m)\r?\n\r?\n---\r?\n\r?\n## (?:Continuous Session Note - |Prompt enrichment\r?\n)")]
    private static partial Regex GeneratedSuffix();
}
