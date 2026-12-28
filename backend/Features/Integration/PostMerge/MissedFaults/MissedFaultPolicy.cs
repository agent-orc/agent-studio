using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>The last settled review of a card and what its selection audit says it ran.</summary>
internal sealed record MissedFaultReview(string Id, bool Passed, TestSelectionAudit? Audit);

/// <summary>
/// The red test of an incident. <paramref name="Command"/> is the command of its suite in the full
/// check. <paramref name="Categories"/> holds its <c>Category</c> traits and is null when the
/// source could not be read.
/// </summary>
internal sealed record MissedFaultTest(string Name, string? SuiteId, string? Command, string? File,
    IReadOnlyList<string?>? Categories);

/// <summary>
/// AGT-5584: compares a red test with the selection audit of the causing card's last review.
/// A comparison the evidence cannot decide is <c>unknown</c>, never a guess.
/// </summary>
internal static partial class MissedFaultPolicy
{
    internal static string Decide(MissedFaultTest test, MissedFaultReview? review)
    {
        if (review?.Audit is not { } audit) return PostMergeMissedFaultReasons.Unknown;
        return Selected(test, audit) switch
        {
            // A review that did not pass proves nothing about a test it ran.
            true => review.Passed ? PostMergeMissedFaultReasons.SelectedAndGreen : PostMergeMissedFaultReasons.Unknown,
            false => IsRuleTest(test) switch
            {
                true => PostMergeMissedFaultReasons.NotSelectedRuleTest,
                false => PostMergeMissedFaultReasons.NotSelected,
                null => PostMergeMissedFaultReasons.Unknown,
            },
            null => PostMergeMissedFaultReasons.Unknown,
        };
    }

    /// <summary>The test class and method without theory arguments; null when the name is no qualified .NET name.</summary>
    internal static (string Class, string Method)? DotNetName(string test)
    {
        var name = test.Split('(', 2)[0].Trim();
        var separator = name.LastIndexOf('.');
        return separator > 0 && QualifiedName().IsMatch(name) ? (name[..separator], name[(separator + 1)..]) : null;
    }

    /// <summary>The test project a command names, relative to the repository.</summary>
    internal static string? ProjectFile(string? command)
        => command is not null && Project().Match(command) is { Success: true } match
            ? match.Value.Replace('\\', '/').TrimStart('.', '/') : null;

    private static bool? IsRuleTest(MissedFaultTest test)
    {
        if (test.File?.Replace('\\', '/').Split('/')[..^1].Contains("Architecture", StringComparer.OrdinalIgnoreCase) == true
            || DotNetName(test.Name)?.Class.Split('.').Contains("Architecture") == true
            || test.Categories?.Contains("Guard", StringComparer.OrdinalIgnoreCase) == true) return true;
        // Only .NET tests carry the trait, and only a readable source proves its absence.
        return DotNetName(test.Name) is not null && test.Categories?.Contains(null) != false ? null : false;
    }

    private static bool? Selected(MissedFaultTest test, TestSelectionAudit audit)
    {
        if (audit.FullSuiteRan) return true;
        var commands = audit.SelectedCommands.Select(Split).ToArray();
        return DotNetName(test.Name) is { } name
            ? SelectedByDotNet(test, name, audit, commands)
            : SelectedByCommand(test, audit, commands);
    }

    private static bool? SelectedByDotNet(MissedFaultTest test, (string Class, string Method) name,
        TestSelectionAudit audit, IReadOnlyList<(string Directory, string Command)> commands)
    {
        var project = ProjectFile(test.Command);
        var candidate = new DotNetReviewCase(name.Class, name.Method, 1, 0, test.Categories ?? [null]);
        var decided = false;
        bool? selected = false;
        foreach (var (directory, command) in commands.Where(command => DotNetTest().IsMatch(command.Command)))
        {
            decided = true;
            // Null: the filter has a form this comparison does not read, or needs a trait that is not known.
            var matches = DotNetReviewCaseFilter.Parse(ReviewBaseChecks.ExplicitFilter(command))?.Invoke(candidate);
            if (matches == false) continue;
            if (ProjectFile(command) is { } file)
            {
                // A command that names a project says nothing about a test of an unknown project.
                if (project is null) matches = null;
                else if (!project.Equals(directory + file, StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (matches == true) return true;
            selected = null;
        }
        // The class list, with or without namespaces, settles only what the commands leave open.
        var type = name.Class.Split('+')[0];
        return (selected is null || !decided) && audit.SelectedTestClasses.Any(listed => listed == type
            || type.EndsWith("." + listed, StringComparison.Ordinal)) ? true : selected;
    }

    private static bool? SelectedByCommand(MissedFaultTest test, TestSelectionAudit audit,
        IReadOnlyList<(string Directory, string Command)> commands)
    {
        if (test.SuiteId is { Length: > 0 } suite && audit.OmittedSuites.Contains(suite, StringComparer.OrdinalIgnoreCase)
            && !audit.SelectedSuites.Contains(suite, StringComparer.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(test.Command)) return null;
        var full = Split(test.Command);
        bool? selected = false;
        foreach (var command in commands.Where(command => command.Directory == full.Directory
                     && Base(command.Command) == Base(full.Command)))
        {
            if (command.Command == full.Command || Base(command.Command) == command.Command) return true;
            var files = Include().Matches(command.Command)
                .Select(match => match.Groups["file"].Value.Trim('"', '\'').Replace('\\', '/')).ToArray();
            var file = (test.File ?? test.Name.Split(" > ")[0].Trim()).Replace('\\', '/');
            // Arguments other than a list of files do not say which tests ran.
            if (files.Length == 0 || files.Any(value => value.Contains('*')) || !file.Contains('.')) selected = null;
            else if (files.Any(value => value == file || value.EndsWith("/" + file, StringComparison.Ordinal)
                         || file.EndsWith("/" + value, StringComparison.Ordinal))) return true;
        }
        return selected;
    }

    /// <summary>Undoes <see cref="TestSelectionPlanner.Describe"/>: a leading <c>(folder)</c> is the working folder.</summary>
    private static (string Directory, string Command) Split(string described)
        => Described().Match(described.Trim()) is { Success: true } match
            ? (match.Groups["directory"].Value.Replace('\\', '/').Trim('/') + "/", match.Groups["command"].Value)
            : ("", described.Trim());

    private static string Base(string command) => command.Split(" -- ", 2)[0].Trim();

    [GeneratedRegex(@"\A[A-Za-z_][\w+`]*(?:\.[A-Za-z_][\w+`]*)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedName();

    [GeneratedRegex(@"[\w./\\-]+\.csproj", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Project();

    [GeneratedRegex(@"\bdotnet\s+test\b", RegexOptions.CultureInvariant)]
    private static partial Regex DotNetTest();

    [GeneratedRegex(@"\A\((?<directory>[^()\s]+)\)\s+(?<command>.+)\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Described();

    [GeneratedRegex(@"--include(?:=|\s+)(?<file>""[^""]*""|'[^']*'|\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex Include();
}
