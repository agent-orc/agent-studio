using System.Text.RegularExpressions;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// State files are replaced durably (AGT-5348). After the power loss of
/// 2026-12-22 <c>.security/access-state.json</c> had 0 bytes: the store wrote a
/// temp file with <c>File.WriteAllText</c> and renamed it with <c>File.Move</c>,
/// and the rename reached the disk before the content.
///
/// <para>A backend writer that publishes a file with a temp file and
/// <c>File.Move</c> or <c>File.Replace</c> uses
/// <see cref="AgentStudio.Infrastructure.Persistence.DurableFile"/> or
/// <see cref="AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter"/>
/// instead, which flush the content and the folder.
/// <c>Fixtures/state-file-writer-baseline.txt</c> lists the writers that existed
/// before the helper, with their number of such calls. The list only shrinks: converting a
/// writer lowers or removes its entry, and a new writer fails the guard.</para>
/// </summary>
[Trait("Category", "Guard")]
public sealed partial class StateFileWriterGuardTests
{
    /// <summary>The primitive behind the helper; its rename is the durable one.</summary>
    private const string Primitive = "backend/Infrastructure/Persistence/AtomicFilePublication.cs";

    /// <summary>
    /// Temp-and-rename writers that existed before AGT-5348 and were left out of
    /// it, one <c>&lt;file&gt; &lt;calls&gt;</c> line each; see the fixture header.
    /// </summary>
    private const string BaselinePath = "backend.Tests/Architecture/Fixtures/state-file-writer-baseline.txt";

    private static IReadOnlyDictionary<string, int> LegacyWriters(string root)
        => File.ReadLines(Path.Combine(root, BaselinePath))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToDictionary(parts => parts[0], parts => int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                StringComparer.Ordinal);

    [Fact]
    public void New_temp_and_rename_writers_use_the_durable_helper()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var legacy = LegacyWriters(root);
        var census = CSharpSourceScanner.SourceFiles(root, "backend")
            .Select(path => (File: CSharpSourceScanner.Relative(root, path), Calls: Replacements(CSharpSourceScanner.Read(path))))
            .Where(source => source.File != Primitive && source.Calls.Count > 0)
            .ToDictionary(source => source.File, source => source.Calls, StringComparer.Ordinal);

        var added = census
            .Where(entry => entry.Value.Count > legacy.GetValueOrDefault(entry.Key))
            .SelectMany(entry => entry.Value.Select(call => $"{entry.Key}:{call.Line}  {call.Text}"))
            .ToList();
        Assert.True(added.Count == 0,
            "Replace state files with DurableFile.WriteAllText/WriteAllBytes/Write or IAtomicJsonFileWriter "
            + "(AGT-5348): a temp file renamed with File.Move or File.Replace is not flushed to the disk, and a power "
            + "loss can leave the file empty.\n  " + string.Join("\n  ", added)
            + "\nCurrent census, for a deliberate change of the legacy list:\n" + Census(census));

        var stale = legacy
            .Where(entry => census.GetValueOrDefault(entry.Key)?.Count is not { } count || count < entry.Value)
            .Select(entry => $"{entry.Key}: listed {entry.Value}, found {census.GetValueOrDefault(entry.Key)?.Count ?? 0}")
            .ToList();
        Assert.True(stale.Count == 0,
            $"A legacy writer was converted or removed; lower its entry in {BaselinePath}:\n  " + string.Join("\n  ", stale)
            + "\nCurrent census:\n" + Census(census));
    }

    [Fact]
    public void The_guard_finds_a_writer_without_the_helper()
    {
        const string legacy = """
            internal static class Store
            {
                public static void Save(string path, string json)
                {
                    var temp = path + ".tmp";
                    File.WriteAllText(temp, json);
                    File.Move(temp, path, true);
                }

                public static void SaveAgain(string path, string json)
                {
                    File.WriteAllText(path + ".next", json);
                    File.Move(path + ".next", path, overwrite: true);
                }

                public static void SaveOnWindows(string path, string json, string staging)
                {
                    File.Replace(staging, path, null);
                }
            }
            """;
        var found = Replacements(legacy);
        Assert.Equal([7, 13, 18], found.Select(call => call.Line));

        const string durable = """
            internal static class Store
            {
                // File.Move(temp, path, true) was here before AGT-5348.
                public static void Save(string path, string json) => DurableFile.WriteAllText(path, json);
                public static void Archive(string path, string archive) => File.Move(path, archive);
                public static string Describe() => "File.Move(temp, path, true)";
                public static string Normalize(Item item) => item.File.Replace('\\', '/');
            }
            """;
        Assert.Empty(Replacements(durable));
    }

    /// <summary>
    /// Every <c>File.Replace</c>, and every <c>File.Move</c> that overwrites or
    /// moves a temp file. A plain move of a file to a new name (an archive, a
    /// quarantine without overwrite) is not a replacement.
    /// </summary>
    internal static IReadOnlyList<(int Line, string Text)> Replacements(string source)
    {
        var code = CSharpSourceScanner.MaskCommentsAndLiterals(source);
        var visible = CSharpSourceScanner.MaskComments(source);
        var found = new List<(int Line, string Text)>();
        foreach (Match match in FileRename().Matches(code))
        {
            var open = match.Index + match.Length - 1;
            var close = CSharpSourceScanner.FindBalancedEnd(code, open, '(', ')');
            if (close < 0) continue;
            var arguments = SplitArguments(code, visible, open + 1, close);
            var replaces = match.Groups["kind"].Value == "Replace"
                || (arguments.Count >= 3 && OverwriteTrue().IsMatch(arguments[2]))
                || (arguments.Count >= 1 && TempSource().IsMatch(arguments[0]));
            if (replaces)
                found.Add((CSharpSourceScanner.LineAt(code, match.Index),
                    Regex.Replace(visible[match.Index..(close + 1)], @"\s+", " ")));
        }
        return found;
    }

    private static List<string> SplitArguments(string code, string visible, int start, int end)
    {
        var arguments = new List<string>();
        var depth = 0;
        var from = start;
        for (var index = start; index < end; index++)
        {
            switch (code[index])
            {
                case '(' or '[' or '{': depth++; break;
                case ')' or ']' or '}': depth--; break;
                case ',' when depth == 0:
                    arguments.Add(visible[from..index].Trim());
                    from = index + 1;
                    break;
            }
        }
        arguments.Add(visible[from..end].Trim());
        return arguments;
    }

    private static string Census(IReadOnlyDictionary<string, IReadOnlyList<(int Line, string Text)>> census)
        => string.Join("\n", census.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key} {entry.Value.Count}"));

    // The static System.IO.File, not a property named File (item.File.Replace('\\', '/')).
    [GeneratedRegex(@"(?<![\w.]\s*)(?:System\s*\.\s*IO\s*\.\s*)?\bFile\s*\.\s*(?<kind>Move|Replace)\s*\(")]
    private static partial Regex FileRename();

    [GeneratedRegex(@"^(?:overwrite\s*:\s*)?true$")]
    private static partial Regex OverwriteTrue();

    // A temp, staging or partial name as a whole word part: "tempPath", "pathTmp", ".tmp"; not "attempt" or "template".
    [GeneratedRegex(@"(?i)(?<![a-z])(?:te?mp(?!late)|temporary)|(?:te?mp|temporary)(?![a-z])|\.tmp|\bpartial|\bprepared|\bstaging|\.next")]
    private static partial Regex TempSource();
}
