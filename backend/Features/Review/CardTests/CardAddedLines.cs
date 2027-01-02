using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentStudio.Review;

/// <summary>
/// The lines a card's own commits added to its files (AGT-5863), followed
/// through later commits and renames. Feed the commits oldest first. A line
/// that was in the file before the card and comes back or moves inside the
/// file is not new. Commits of other cards are never fed, so their lines
/// count as old. Pure.
/// </summary>
internal sealed partial class CardAddedLines
{
    private readonly Dictionary<string, FileLines> _files = new(StringComparer.Ordinal);

    private sealed class FileLines
    {
        /// <summary>Added lines: current line number and trimmed text.</summary>
        public List<(int Line, string Text)> Added = [];
        /// <summary>Lines of the file before the card that the card removed, by text.</summary>
        public readonly Dictionary<string, int> RemovedOriginals = new(StringComparer.Ordinal);
        public bool Created;
        public bool Deleted;
        public bool Incomplete;
    }

    /// <summary>The paths the card changed, under their newest names.</summary>
    internal IEnumerable<string> Paths => _files.Keys;

    internal bool IsDeleted(string path) => _files.TryGetValue(path, out var file) && file.Deleted;

    /// <summary>False when a patch was not stored completely, so the card's lines are unknown.</summary>
    internal bool IsComplete(string path) => !_files.TryGetValue(path, out var file) || file.Created || !file.Incomplete;

    /// <summary>True when every patch of the file was stored completely.</summary>
    internal bool HasEveryLine(string path) => !_files.TryGetValue(path, out var file) || !file.Incomplete;

    /// <summary>The lines the card added to the file as it is now, in line order, trimmed.</summary>
    internal IReadOnlyList<(int Line, string Text)> AddedTo(string path)
        => _files.TryGetValue(path, out var file) ? file.Added.OrderBy(added => added.Line).ToList() : [];

    /// <summary>The trimmed lines of the file before the card that the card took out of it.</summary>
    internal IEnumerable<string> RemovedFrom(string path)
        => _files.TryGetValue(path, out var file) ? file.RemovedOriginals.Where(line => line.Value > 0).Select(line => line.Key) : [];

    /// <param name="patches">The stored patch sections of the file in this commit.</param>
    internal void ApplyPatches(GitCommitFileFact change, IReadOnlyList<GitPatchFile> patches)
        // A change without a patch section has no changed lines, such as a pure rename.
        => Apply(change, patches.Any(part => part.Truncated) || patches.Count == 0 && change.Added + change.Removed > 0
            ? null : string.Concat(patches.Select(part => part.Patch)));

    /// <param name="patch">The file's unified patch in this commit, or null when it was not stored completely.</param>
    internal void Apply(GitCommitFileFact change, string? patch)
    {
        var status = change.Status.Length == 0 ? 'M' : change.Status[0];
        if (status == 'R' && change.OldPath is { } old && _files.Remove(old, out var moved)) _files[change.Path] = moved;
        if (!_files.TryGetValue(change.Path, out var file))
            _files[change.Path] = file = new FileLines { Created = status == 'A' };
        file.Deleted = status == 'D';
        if (patch is null) file.Incomplete |= !change.Binary;
        else ApplyPatch(file, patch);
    }

    /// <summary>
    /// The tests whose declaration line the card added. Each added line answers
    /// for one test: the one with the same text, nearest to its line.
    /// </summary>
    internal IReadOnlySet<TestDeclaration> NewTests(string path, string content, IReadOnlyList<TestDeclaration> tests)
    {
        if (!_files.TryGetValue(path, out var file)) return new HashSet<TestDeclaration>();
        if (file is { Created: true, Incomplete: true }) return tests.ToHashSet();
        var lines = content.Split('\n');
        var found = new HashSet<TestDeclaration>();
        var byText = file.Added.ToLookup(added => added.Text, StringComparer.Ordinal);
        var pairs = tests.SelectMany(test => byText[lines[test.Line - 1].Trim()]
                .Select(added => (Test: test, added.Line, Distance: Math.Abs(added.Line - test.Line))))
            .OrderBy(pair => pair.Distance);
        var used = new HashSet<int>();
        foreach (var pair in pairs)
            if (!found.Contains(pair.Test) && used.Add(pair.Line)) found.Add(pair.Test);
        return found;
    }

    private static void ApplyPatch(FileLines file, string patch)
    {
        var removed = new List<(int Line, string Text)>();
        var added = new List<(int Line, string Text)>();
        int oldLine = 0, newLine = 0, oldLeft = 0, newLeft = 0;
        foreach (var raw in patch.Split('\n'))
        {
            if (oldLeft <= 0 && newLeft <= 0)
            {
                if (HunkHeader().Match(raw) is not { Success: true } hunk) continue;
                oldLine = Number(hunk, 1, 0);
                oldLeft = Number(hunk, 2, 1);
                newLine = Number(hunk, 3, 0);
                newLeft = Number(hunk, 4, 1);
                continue;
            }
            switch (raw.Length == 0 ? ' ' : raw[0])
            {
                case '-': removed.Add((oldLine++, raw[1..].Trim())); oldLeft--; break;
                case '+': added.Add((newLine++, raw[1..].Trim())); newLeft--; break;
                case '\\': break;
                default: oldLine++; newLine++; oldLeft--; newLeft--; break;
            }
        }

        var own = file.Added.ToDictionary(entry => entry.Line);
        foreach (var (line, text) in removed)
        {
            if (!own.Remove(line))
                file.RemovedOriginals[text] = file.RemovedOriginals.GetValueOrDefault(text) + 1;
        }
        file.Added = own.Values.Select(entry => (Shift(entry.Line, removed, added), entry.Text)).ToList();
        foreach (var (line, text) in added)
        {
            if (file.RemovedOriginals.GetValueOrDefault(text) is > 0 and var left) file.RemovedOriginals[text] = left - 1;
            else file.Added.Add((line, text));
        }
    }

    /// <summary>Where an unchanged line of the old file is in the new file.</summary>
    private static int Shift(int line, List<(int Line, string Text)> removed, List<(int Line, string Text)> added)
    {
        var position = line - removed.Count(entry => entry.Line < line);
        foreach (var (addedLine, _) in added)
        {
            if (addedLine > position) break;
            position++;
        }
        return position;
    }

    private static int Number(Match match, int group, int missing)
        => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : missing;

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HunkHeader();
}
