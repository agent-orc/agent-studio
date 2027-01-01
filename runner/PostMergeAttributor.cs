using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Collects evidence on the runner checkout. The server decides how to repair it.</summary>
public static partial class PostMergeAttributor
{
    [GeneratedRegex(@"^\s*Failed\s+(?<name>[^\s\[(]+)", RegexOptions.Multiline)]
    private static partial Regex FailedDotNetTest();
    [GeneratedRegex(@"^\s*FAIL\s+(?<name>[^\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex FailedOtherTest();
    [GeneratedRegex(@"^[ \t]*(?:ERROR|FAIL):[ \t]+(?<method>\w+)[ \t]+\((?:\w+\.)*(?<class>\w+)\.\k<method>\)", RegexOptions.Multiline)]
    private static partial Regex FailedUnittest();
    [GeneratedRegex(@"\bIntegrate\s+(?<id>[A-Za-z0-9_-]+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex IntegrationTaskId();

    public static IReadOnlyList<string> FailedTests(string output)
        => AllFailedTests(output).Take(PostMergeFailedTests.MaximumTests).ToArray();

    internal static IReadOnlyList<string> AllFailedTests(string output)
    {
        var clean = Regex.Replace(output, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        var tests = FailedDotNetTest().Matches(clean).Concat(FailedOtherTest().Matches(clean))
            .Select(match => match.Groups["name"].Value.Trim());
        var python = FailedUnittest().Matches(clean)
            .Select(match => $"{match.Groups["class"].Value}.{match.Groups["method"].Value}");
        return tests.Concat(python).Where(name => name.Length <= 256)
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    public static string? TaskIdFromMergeMessage(string message)
    {
        var match = IntegrationTaskId().Match(message);
        return match.Success ? match.Groups["id"].Value : null;
    }

    public static string? FocusedCommand(string command, IReadOnlyList<string> tests)
    {
        if (tests.Count == 0 || !command.Contains("dotnet test ", StringComparison.Ordinal)) return null;
        if (tests.Any(test => !Regex.IsMatch(test, @"^[A-Za-z_][A-Za-z0-9_.+`]*$"))) return null;
        var clauses = tests.Select(test => "FullyQualifiedName~" + test);
        var filter = string.Join("|", clauses);
        var option = Regex.Match(command, @"(?<!\S)--filter(?=\s|=|$)");
        if (!option.Success) return command + " --filter \"" + filter + "\"";

        // Only replace a complete shell word. Keep escapes intact inside its original quotes.
        var value = Regex.Match(command[(option.Index + option.Length)..],
            """^(?:\s+|=)(?:"(?<filter>(?:\\.|[^"\\])+)"|(?<single>'(?<filter>[^']+)')|(?<filter>[\w.!~=+:/-]+))(?=\s|$)""");
        if (!value.Success) return null;
        var quote = value.Groups["single"].Success ? "'" : "\"";
        var narrowed = $"--filter {quote}({value.Groups["filter"].Value})&({filter}){quote}";
        return command.Remove(option.Index, option.Length + value.Length).Insert(option.Index, narrowed);
    }

    public static bool SameTest(string reported, string test) => string.Equals(reported, test, StringComparison.Ordinal);

    [GeneratedRegex(@"^(?:\|[^|\r\n]+\|[ \t]+)?(?<file>[A-Za-z0-9_./@-]+\.(?:spec|test)\.(?:ts|tsx|js|mjs|cjs))(?:\s+>|$)")]
    private static partial Regex VitestTestFile();
    [GeneratedRegex(@"\bdotnet\s+test\s+(?<project>['""]?[^\s'""]+\.csproj['""]?)(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex DotnetTestProject();

    /// <summary>The spec file of a Vitest failure name such as <c>src/a.spec.ts &gt; Suite &gt; case</c>.</summary>
    public static string? VitestFile(string test)
    {
        var match = VitestTestFile().Match(test);
        return match.Success && !match.Groups["file"].Value.Contains("..", StringComparison.Ordinal)
            ? match.Groups["file"].Value : null;
    }

    /// <summary>
    /// RT-3: a Vitest suite run through an npm script, narrowed to the failing
    /// spec files with the Angular unit-test builder's <c>--include</c> option
    /// (the form the base suite already uses). Null for any other command or name.
    /// </summary>
    public static string? FocusedVitestCommand(string command, IReadOnlyList<string> tests)
    {
        if (tests.Count == 0 || command.Contains("dotnet ", StringComparison.Ordinal)
            || !Regex.IsMatch(command, @"\b(?:npm|npx|pnpm|yarn|ng)\b|npm-[A-Za-z0-9_-]+\.sh")) return null;
        var files = tests.Select(VitestFile).ToArray();
        if (files.Any(file => file is null)) return null;
        var includes = string.Join(" ", files.Distinct(StringComparer.Ordinal).Select(file => "--include " + file));
        return command.Contains(" -- ", StringComparison.Ordinal) ? command + " " + includes : command + " -- " + includes;
    }

    /// <summary>The <c>.csproj</c> path of a <c>dotnet test</c> command, without quotes.</summary>
    public static string? TestProject(string command)
    {
        var match = DotnetTestProject().Match(command);
        return match.Success ? match.Groups["project"].Value.Trim('\'', '"') : null;
    }

    /// <summary>
    /// RT-3 (RT-D9 B): the build a control or bisect point needs. A .NET suite
    /// builds only its test project (<c>dotnet build &lt;project&gt; --no-restore</c>,
    /// keeping any wrapper before <c>dotnet</c>); a Vitest suite uses the build
    /// command that shares its launcher (the frontend build). Prepare, the
    /// solution build and the other build commands never run at a point. Null when
    /// no partial build is known; then no point is tested.
    /// </summary>
    public static string? PartialBuildCommand(ProjectExecutionDefinition definition, string failedCommand,
        IReadOnlyList<string> tests)
    {
        var match = DotnetTestProject().Match(failedCommand);
        if (match.Success)
            return failedCommand[..match.Index] + "dotnet build " + match.Groups["project"].Value + " --no-restore";
        if (tests.Count == 0 || tests.Any(test => VitestFile(test) is null)) return null;
        var launcher = Launcher(failedCommand);
        return launcher is null ? null : definition.Commands.Build.FirstOrDefault(command =>
            !string.IsNullOrWhiteSpace(command) && Launcher(command) == launcher);
    }

    private static string? Launcher(string command)
    {
        var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length < 2 ? null : tokens[0] + " " + tokens[1];
    }

    public static IReadOnlyList<string> BlockingTests(string checkout, IReadOnlyList<string> failed,
        DateTimeOffset now)
        => TestQuarantinePolicy.Partition(failed, TestQuarantinePolicy.Read(checkout).Entries,
            DateOnly.FromDateTime(now.UtcDateTime)).Blocking;

    public static string Fingerprint(IReadOnlyList<string> failedTests, string command, string excerpt)
    {
        return FailureOutputNormalizer.PostMergeFingerprint(failedTests, command, excerpt);
    }

    internal static bool SuiteCouldAffect(ProjectExecutionDefinition definition, IReadOnlyList<string> changedPaths,
        string failedCommand)
    {
        bool Covers(string command) => failedCommand == command || failedCommand.StartsWith(command + " ", StringComparison.Ordinal)
            || command.Contains("dotnet test ", StringComparison.Ordinal)
            && failedCommand.Contains(command.Split(" --filter", StringSplitOptions.None)[0], StringComparison.Ordinal);
        if (PostMergeRunPlan.SelectAffected(definition, changedPaths).Any(Covers)) return true;
        // The selection map names routine suites only. Without a routine suite of the same
        // project, nothing can clear a merge of a nightly failure.
        var covering = definition.TestSuites.Where(suite => Covers(suite.Command)).ToArray();
        return covering.Any(suite => suite.Category == ProjectTestSuiteCategories.Nightly)
            && covering.All(suite => suite.Category != ProjectTestSuiteCategories.Routine);
    }

    /// <summary>Static RT test reach narrows suspects only when every failing test has a known scope.</summary>
    public static bool TouchesFailure(IReadOnlyList<string> paths,
        IReadOnlyList<PostMergeCoveringFolders.Result> scopes)
    {
        if (scopes.Count == 0 || scopes.Any(scope => scope.Fallback || scope.TestFile is null)) return true;
        return paths.Any(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".proj", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
            || path is "global.json" or "package.json" or "package-lock.json"
            || string.Equals(Path.GetFileName(path), "NuGet.config", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(".agent-studio/", StringComparison.Ordinal)
            || path.StartsWith("scripts/", StringComparison.Ordinal)
            || scopes.Any(scope => path == scope.TestFile || scope.Folders.Any(folder =>
                string.Equals(Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "", folder.TrimEnd('/'), StringComparison.Ordinal))));
    }

    public static string Excerpt(string text) => text.Length <= 2000 ? text : text[^2000..];
}

/// <summary>Checkout-local test project graph, including process-level references.</summary>
public sealed class PostMergeProjectMap
{
    private readonly Dictionary<string, IReadOnlyList<string>> _references = new(StringComparer.OrdinalIgnoreCase);

    public PostMergeProjectMap(string checkout, IReadOnlyList<string> projectFiles)
    {
        foreach (var relativePath in projectFiles.Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            var file = Path.Combine(checkout, relativePath);
            var relative = Normalize(Path.GetRelativePath(checkout, file));
            try
            {
                // Directory.Build.props and .targets above the project add references
                // too (the backend test projects share theirs, AGT-4750).
                var directory = Path.GetDirectoryName(file)!;
                _references[relative] = BuildFiles(checkout, directory).Prepend(file)
                    .SelectMany(source => XDocument.Load(source).Descendants("ProjectReference")
                        .Select(node => node.Attribute("Include")?.Value)
                        .Where(value => !string.IsNullOrWhiteSpace(value))
                        .Select(value => value!
                            .Replace("$(MSBuildThisFileDirectory)", Path.GetDirectoryName(source)! + Path.DirectorySeparatorChar,
                                StringComparison.OrdinalIgnoreCase)
                            .Replace("$(MSBuildProjectDirectory)", directory, StringComparison.OrdinalIgnoreCase)))
                    .Select(value => Normalize(Path.GetRelativePath(checkout,
                        Path.GetFullPath(value.Replace('\\', Path.DirectorySeparatorChar), directory))))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception exception) when (exception is System.Xml.XmlException or IOException or ArgumentException)
            {
                // An incomplete graph cannot safely exclude a suspect.
                _references.Clear();
                return;
            }
        }
        if (_references.Values.SelectMany(references => references)
            .Any(reference => !_references.ContainsKey(reference)))
            _references.Clear();
    }

    /// <summary>The Directory.Build.props and .targets files from the project folder up to the checkout.</summary>
    private static IEnumerable<string> BuildFiles(string checkout, string directory)
    {
        var root = Path.GetFullPath(checkout).TrimEnd(Path.DirectorySeparatorChar);
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent)
        {
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
            {
                var path = Path.Combine(current.FullName, name);
                if (File.Exists(path)) yield return path;
            }
            if (string.Equals(current.FullName.TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.Ordinal)) yield break;
        }
    }

    public bool CouldAffect(ProjectExecutionDefinition definition, IReadOnlyList<string> changedPaths,
        string failedCommand)
    {
        // Documentation cannot change a test project, even when the project graph is incomplete.
        changedPaths = changedPaths.Where(path => !IsDocumentation(path)).ToArray();
        if (changedPaths.Count == 0) return false;
        var match = Regex.Match(failedCommand,
            @"\bdotnet\s+test\s+['"" ]?(?<project>[^\s'""]+\.csproj)", RegexOptions.IgnoreCase);
        if (!match.Success)
            return PostMergeAttributor.SuiteCouldAffect(definition, changedPaths, failedCommand);
        if (_references.Count == 0) return true;
        var testProject = Normalize(match.Groups["project"].Value);
        if (!_references.ContainsKey(testProject)) return true;
        var closure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string project)
        {
            if (!closure.Add(project) || !_references.TryGetValue(project, out var references)) return;
            foreach (var reference in references) Visit(reference);
        }
        Visit(testProject);
        if (closure.Any(project => DirectoryOf(project).Length == 0)) return true;
        foreach (var changed in changedPaths)
        {
            var path = Normalize(changed);
            if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return true;
            var owner = _references.Keys.Where(project =>
                    path.StartsWith(DirectoryOf(project) + "/", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(project => DirectoryOf(project).Length).FirstOrDefault();
            if (owner is null)
            {
                if (PostMergeAttributor.SuiteCouldAffect(definition, [path], failedCommand)) return true;
            }
            else if (closure.Contains(owner)) return true;
        }
        return false;
    }

    private static bool IsDocumentation(string path)
    {
        var normalized = Normalize(path);
        return normalized.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
            || !normalized.Contains('/') && normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized;
    }
    private static string DirectoryOf(string project) => Path.GetDirectoryName(project)?.Replace('\\', '/') ?? "";
}
