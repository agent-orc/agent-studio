using System.Text;

namespace AgentStudio.Git;

/// <summary>One conflict hunk that was resolved by keeping both sides.</summary>
/// <param name="Path">Repository path of the file.</param>
/// <param name="Line">First line of the kept block in the resolved file (1-based).</param>
/// <param name="OursLines">Lines the integration side added at this place.</param>
/// <param name="TheirsLines">Lines the delivery added at this place.</param>
public sealed record UnionResolvedHunk(string Path, int Line, int OursLines, int TheirsLines);

/// <summary>The outcome of resolving the conflicts of one file.</summary>
public sealed record AddAddUnionResult(
    bool Resolved,
    string? Content,
    IReadOnlyList<UnionResolvedHunk> Hunks,
    string? Refusal);

/// <summary>
/// AGT-3968: resolves a conflicted file only when every conflict hunk is an
/// add/add hunk, that is when both sides only added lines at the same place
/// relative to the merge base. The union keeps both blocks, the integration
/// side first. A hunk where either side changed or removed a base line (two
/// different wraps of one import line, for example) is refused, so the whole
/// file goes to the agent as before.
/// <para>The input is <c>git merge-file --diff3</c> output written with
/// <see cref="MarkerSize"/>-character markers, so a conflict marker cannot be
/// confused with content.</para>
/// </summary>
public static class AddAddUnionResolution
{
    public const int MarkerSize = 31;

    private static readonly string Start = new('<', MarkerSize);
    private static readonly string Base = new('|', MarkerSize);
    private static readonly string Separator = new('=', MarkerSize);
    private static readonly string End = new('>', MarkerSize);

    private enum Section { Outside, Ours, Base, Theirs }

    public static AddAddUnionResult Resolve(string path, string diff3Text)
        => ResolveHunks(path, diff3Text, null, KeepBothAdditions);

    public static AddAddUnionResult ResolveWithin(
        string path, string diff3Text, string startMarker, string endMarker)
        => ResolveHunks(path, diff3Text, (startMarker, endMarker), KeepBothAdditions);

    /// <summary>The lines that replace one conflict hunk, or the reason why it has no safe answer.</summary>
    internal readonly record struct HunkAnswer(IReadOnlyList<string>? Lines, string? Refusal);

    /// <summary>Decides one hunk from its integration, merge-base and delivery lines (line ends included).</summary>
    internal delegate HunkAnswer HunkRule(
        IReadOnlyList<string> ours, IReadOnlyList<string> baseLines, IReadOnlyList<string> theirs);

    private static HunkAnswer KeepBothAdditions(
        IReadOnlyList<string> ours, IReadOnlyList<string> baseLines, IReadOnlyList<string> theirs)
    {
        if (baseLines.Count > 0)
            return new(null, $"both sides changed {baseLines.Count} merge-base {(baseLines.Count == 1 ? "line" : "lines")}");
        return ours.Count == 0 || theirs.Count == 0
            ? new(null, "one side of the conflict is empty")
            : new([.. ours, .. theirs], null);
    }

    /// <summary>Reads the diff3 text and replaces each conflict hunk by the answer of <paramref name="rule"/>.</summary>
    internal static AddAddUnionResult ResolveHunks(
        string path, string diff3Text, (string Start, string End)? region, HunkRule rule)
    {
        ArgumentNullException.ThrowIfNull(diff3Text);
        var output = new StringBuilder(diff3Text.Length);
        var hunks = new List<UnionResolvedHunk>();
        var ours = new List<string>();
        var theirs = new List<string>();
        var baseLines = new List<string>();
        var outputLine = 1;
        var section = Section.Outside;
        var insideRegion = false;
        var regionsStarted = 0;
        var regionsEnded = 0;
        foreach (var line in Lines(diff3Text))
        {
            var text = line.TrimEnd('\r', '\n');
            if (region is { } registered && section != Section.Outside
                && (text.Trim() == registered.Start || text.Trim() == registered.End))
                return Refuse(path, outputLine, "an append-only marker is part of the conflict");
            switch (section)
            {
                case Section.Outside when IsMarker(text, Start):
                    if (region is not null && !insideRegion)
                        return Refuse(path, outputLine, "the addition is outside the registered append-only section");
                    section = Section.Ours;
                    ours.Clear();
                    theirs.Clear();
                    baseLines.Clear();
                    continue;
                case Section.Outside:
                    if (region is { } bounds)
                    {
                        if (text.Trim() == bounds.Start)
                        {
                            if (++regionsStarted != 1 || regionsEnded != 0)
                                return Refuse(path, outputLine, "duplicate append-only start marker");
                            insideRegion = true;
                        }
                        if (text.Trim() == bounds.End)
                        {
                            if (!insideRegion || ++regionsEnded != 1)
                                return Refuse(path, outputLine, "misplaced append-only end marker");
                            insideRegion = false;
                        }
                    }
                    output.Append(line);
                    if (line.EndsWith('\n')) outputLine++;
                    continue;
                case Section.Ours when IsMarker(text, Base):
                    section = Section.Base;
                    continue;
                case Section.Ours when text == Separator:
                    return Refuse(path, outputLine, "the conflict has no merge-base section");
                case Section.Ours:
                    ours.Add(line);
                    continue;
                case Section.Base when text == Separator:
                    section = Section.Theirs;
                    continue;
                case Section.Base:
                    baseLines.Add(line);
                    continue;
                case Section.Theirs when IsMarker(text, End):
                    var answer = rule(ours, baseLines, theirs);
                    if (answer.Lines is not { } keptLines)
                        return Refuse(path, outputLine, answer.Refusal!);
                    hunks.Add(new UnionResolvedHunk(path, outputLine,
                        AddedLines(ours, baseLines), AddedLines(theirs, baseLines)));
                    foreach (var kept in keptLines)
                    {
                        output.Append(kept);
                        if (!kept.EndsWith('\n')) output.Append('\n');
                        outputLine++;
                    }
                    section = Section.Outside;
                    continue;
                case Section.Theirs:
                    theirs.Add(line);
                    continue;
            }
        }
        if (section != Section.Outside)
            return Refuse(path, outputLine, "a conflict marker is not closed");
        if (region is not null && (regionsStarted != 1 || regionsEnded != 1))
            return Refuse(path, outputLine, "the registered append-only markers are missing or unclosed");
        if (hunks.Count == 0)
            return Refuse(path, 1, "the file has no conflict hunk");
        return new AddAddUnionResult(true, output.ToString(), hunks, null);
    }

    private static int AddedLines(List<string> side, List<string> baseLines)
        => side.Count(line => !baseLines.Contains(line));

    private static bool IsMarker(string text, string marker)
        => text == marker || text.StartsWith(marker + " ", StringComparison.Ordinal);

    private static AddAddUnionResult Refuse(string path, int line, string reason)
        => new(false, null, [], $"{path}:{line}: {reason}");

    private static IEnumerable<string> Lines(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            if (newline < 0)
            {
                yield return text[start..];
                yield break;
            }
            yield return text[start..(newline + 1)];
            start = newline + 1;
        }
    }
}
