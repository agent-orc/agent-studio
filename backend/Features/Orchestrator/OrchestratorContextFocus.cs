using System.Globalization;
using System.Text;

namespace AgentStudio.Orchestrator;

public static class OrchestratorContextFocusKinds
{
    public const string Tab = "tab";
    public const string File = "file";
    public const string Line = "line";
    public const string Picture = "picture";
}

/// <summary>
/// The part of a card a chat message is about (AGT-5860): a tab, a changed file, a line of a
/// file at a commit, or a picture. Optional; without it the message is about the whole card.
/// </summary>
/// <param name="Kind">One of <see cref="OrchestratorContextFocusKinds"/>.</param>
/// <param name="Tab">The open card tab; required for kind <c>tab</c>.</param>
/// <param name="Path">Repository-relative file path; required for <c>file</c> and <c>line</c>.</param>
/// <param name="Line">Line number, counted from 1; required for <c>line</c>.</param>
/// <param name="Commit">Full commit SHA; required for <c>line</c>, optional for <c>file</c>.</param>
/// <param name="PictureId">The picture's path below the card, such as <c>results/home.png</c>; required for <c>picture</c>.</param>
public sealed record OrchestratorContextFocus(
    string Kind,
    string? Tab = null,
    string? Path = null,
    int? Line = null,
    string? Commit = null,
    string? PictureId = null);

/// <summary>A focus the server checked against the card, and the text the prompt shows for it.</summary>
internal sealed record ResolvedContextFocus(string SourceId, string Content, string? Revision);

/// <summary>The checks and texts of a focus that need no card, file or Git read.</summary>
internal static class OrchestratorContextFocusPolicy
{
    internal const int SurroundingLines = 20;
    /// <summary>Longer lines are cut, so one minified line cannot push the asked line out of the context budget.</summary>
    private const int MaxLineCharacters = 240;
    private const int MaxReferenceCharacters = 500;

    private static readonly HashSet<string> Tabs = new(StringComparer.Ordinal)
    {
        "overview", "brief", "concept", "code", "tests", "delivery", "pictures", "team", "activity", "cost", "related",
    };

    /// <summary>The focus with the fields of its kind only, or a refusal. Null stays null.</summary>
    internal static OrchestratorContextFocus? Normalize(OrchestratorContextFocus? focus, OrchestratorConversationScope scope)
    {
        if (focus is null) return null;
        if (scope.Kind != "task")
            throw Refused("scope", "Only a question about a card can name a tab, file, line or picture.");
        var tab = Clean(focus.Tab)?.ToLowerInvariant();
        if (tab is not null && !Tabs.Contains(tab))
            throw Refused("tab-unknown", $"The card has no tab '{tab}'.");
        switch (Clean(focus.Kind)?.ToLowerInvariant())
        {
            case OrchestratorContextFocusKinds.Tab:
                return new(OrchestratorContextFocusKinds.Tab,
                    tab ?? throw Refused("tab-unknown", "A question about a tab names the tab."));
            case OrchestratorContextFocusKinds.File:
                return new(OrchestratorContextFocusKinds.File, tab, FilePath(focus.Path),
                    Commit: Clean(focus.Commit) is { } commit ? CommitSha(commit) : null);
            case OrchestratorContextFocusKinds.Line:
                return new(OrchestratorContextFocusKinds.Line, tab, FilePath(focus.Path),
                    focus.Line is > 0 and var line ? line : throw Refused("line-missing", "A question about a line names a line number from 1."),
                    CommitSha(Clean(focus.Commit) ?? throw Refused("commit-missing", "A question about a line names the commit it was read at.")));
            case OrchestratorContextFocusKinds.Picture:
                return new(OrchestratorContextFocusKinds.Picture, tab,
                    PictureId: Clean(focus.PictureId)?.Replace('\\', '/') ?? throw Refused("picture-missing", "A question about a picture names the picture."));
            default:
                throw Refused("kind-unknown", $"Studio cannot ask about '{Clean(focus.Kind) ?? "nothing"}'. It knows tab, file, line and picture.");
        }
    }

    internal static ResolvedContextFocus Tab(OrchestratorContextFocus focus) => new(
        $"focus:tab/{focus.Tab}", $"The person asks about the tab \"{Title(focus.Tab!)}\" of this card.", null);

    internal static ResolvedContextFocus File(OrchestratorContextFocus focus) => new(
        $"focus:file/{focus.Path}",
        $"The person asks about this file that the card changed.\nFile: {focus.Path}"
        + (focus.Commit is null ? "" : $"\nCommit: {focus.Commit}"), focus.Commit);

    internal static ResolvedContextFocus Picture(OrchestratorContextFocus focus, TaskScreenshot picture) => new(
        $"focus:picture/{focus.PictureId}",
        $"The person asks about this picture of the card.\nPicture: {picture.RelativePath}\nCaption: {picture.Caption}", null);

    /// <summary>The asked line first, so a small budget cuts the surroundings and never the line itself.</summary>
    internal static ResolvedContextFocus Line(OrchestratorContextFocus focus, string content)
    {
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        var count = lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        var asked = focus.Line!.Value;
        if (asked > count)
            throw Refused("line-not-found", $"{focus.Path} has {count} lines at commit {Short(focus.Commit!)}. Line {asked} does not exist.");
        var first = Math.Max(1, asked - SurroundingLines);
        var last = Math.Min(count, asked + SurroundingLines);
        var text = new StringBuilder()
            .AppendLf("The person asks about this line of a file that the card changed.")
            .AppendLf($"File: {focus.Path}")
            .AppendLf($"Commit: {focus.Commit}")
            .AppendLf($"Line {asked}: {Cut(lines[asked - 1])}")
            .AppendLf($"Lines {first} to {last}, the asked line marked with >:");
        for (var number = first; number <= last; number++)
            text.AppendLf($"{(number == asked ? '>' : ' ')} {number.ToString(CultureInfo.InvariantCulture)} | {Cut(lines[number - 1])}");
        return new($"focus:line/{focus.Path}:{asked}", text.ToString().TrimEnd(), focus.Commit);
    }

    internal static OrchestratorContextEnvelopeException Refused(string reason, string message)
        => new("context-focus-" + reason, message);

    internal static string Short(string sha) => sha[..Math.Min(7, sha.Length)];

    private static string FilePath(string? value)
    {
        var path = Clean(value)?.Replace('\\', '/') ?? throw Refused("file-missing", "A question about a file names the file.");
        if (path.StartsWith('/') || path.Contains(':') || path.Split('/').Any(part => part is "" or "." or ".."))
            throw Refused("file-invalid", "The file path must be relative to the repository.");
        return path;
    }

    private static string CommitSha(string value)
        => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit)
            ? value.ToLowerInvariant()
            : throw Refused("commit-invalid", "The commit must be a full commit SHA.");

    private static string? Clean(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        // Focus values are quoted in the prompt as single lines.
        if (text.Length > MaxReferenceCharacters || text.Any(char.IsControl))
            throw Refused("invalid", "The part of the card this question names is not valid.");
        return text;
    }

    private static string Cut(string line) => line.Length <= MaxLineCharacters ? line : line[..MaxLineCharacters] + " [line cut]";

    private static string Title(string tab) => char.ToUpperInvariant(tab[0]) + tab[1..];
}
