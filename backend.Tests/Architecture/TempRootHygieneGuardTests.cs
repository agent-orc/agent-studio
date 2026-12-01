using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// Suite-level temp hygiene guard (AGT-2858).
///
/// The review host accumulated 19,313 entries and 42 GB in the shared
/// <c>/tmp</c>, 15,959 of them older than a day and all owned by the runner
/// service account. The bulk were per-test fixture directories
/// (<c>atp-crash*</c>, <c>atp-pickup-atomicity*</c>, <c>bus-bridge-fake-job*</c>,
/// <c>studio-task-artifacts*</c>, ...): every review runs the full suite, so the
/// leak compounded by roughly a hundred directories per review.
///
/// Per-fixture <c>Dispose</c> cleanup is necessary but not sufficient - the
/// dominant loss path is a test host that is killed or crashes before any
/// <c>Dispose</c> runs. What makes the guarantee hold is
/// <see cref="TestTempRoot"/>: the temp root itself is moved to one per-process
/// directory that is deleted at process exit and swept when it is left behind.
/// These tests hold that mechanism in place.
/// </summary>
public sealed class TempRootHygieneGuardTests
{
    private const string SharedTempRoot =
        @"(?:TestTempRoot\s*\.\s*(?:SuiteRoot|HostTempRoot)\b|Path\s*\.\s*GetTempPath\s*\(\s*\))";

    private const string DirectoryEnumeration =
        @"(?:Enumerate|Get)(?:Directories|FileSystem(?:Entries|Infos))\s*\(";

    // The single-argument fault-injection deletes remove empty blockers.
    // A nonempty DirectoryInfo.Delete argument can enable recursion at runtime.
    private static readonly Regex BatchPilotCleanup = new(
        @"\bDirectory\s*\.\s*Delete\s*\((?!\s*blockedPath!\s*\))"
        + @"|\b(?:TryDelete|DeleteDirectory)\s*\("
        + @"|(?<!\b(?:File|Directory)\s*)\.\s*Delete\s*\((?!\s*\))",
        RegexOptions.CultureInvariant);

    private static readonly Regex SharedRootCleanup = new(
        @"\bSweepStaleSuiteRoots\s*\([^;]*?\)"
        + @"|\b(?:Delete|TryDelete|DeleteDirectory)\s*\(\s*(?:path\s*:\s*)?" + SharedTempRoot,
        RegexOptions.CultureInvariant);

    private static readonly Regex SharedRootEnumeration = new(
        EnumerateRoot(SharedTempRoot), RegexOptions.CultureInvariant);

    private static readonly Regex SharedRootAliasEnumeration = new(
        @"\b(?<path>\w+)\s*=\s*" + SharedTempRoot + @"\s*;[\s\S]*?"
        + "(?:" + EnumerateRoot(@"\k<path>") + "|" + DeleteRoot(@"\k<path>") + ")"
        + @"|\b(?<info>\w+)\s*=\s*new\s+DirectoryInfo\s*\(\s*" + SharedTempRoot
        + @"\s*\)\s*;[\s\S]*?\b\k<info>\s*\.\s*(?:" + DirectoryEnumeration + @"|Delete\s*\()",
        RegexOptions.CultureInvariant);

    // A field initializer, an expression-bodied property, an auto-property
    // initializer, or a getter that returns the value: each caches the root in a member.
    private const string MemberValue =
        @"(?:=>?\s*|\{\s*(?:(?:private|protected|internal)\s+)?get\s*;\s*(?:(?:private\s+|protected\s+|internal\s+)?(?:set|init)\s*;\s*)?\}\s*=\s*"
        + @"|\{\s*get\s*(?:=>\s*|\{\s*return\s+))";

    private static readonly Regex SharedRootFieldInitializer = new(
        @"\b(?:string|String)\s+(?<path>\w+)\s*" + MemberValue + SharedTempRoot + @"\s*;"
        + @"|\bDirectoryInfo\s+(?<info>\w+)\s*" + MemberValue
        + @"new\s*(?:DirectoryInfo\s*)?\(\s*" + SharedTempRoot + @"\s*\)\s*;",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Projects whose <see cref="Path.GetTempPath"/> callers rely on the
    /// redirect, so each of them must carry the module initializer that installs
    /// it. A new test project without one leaks into the shared temp root again.
    /// </summary>
    private static readonly string[] RedirectedTestProjects =
    [
        "backend.Tests",
        "runner.Tests",
        "task-server.Tests",
        "retention.Tests",
        "orchestrator-engine.Tests",
    ];

    [Fact]
    public void Suite_temp_root_is_redirected_away_from_the_shared_temp_root()
    {
        Assert.True(
            TestTempRoot.IsRedirected,
            "TestTempRoot.Redirect() did not run. Without it every fixture that calls "
            + "Path.GetTempPath() writes straight into the host's shared temp root.");

        var current = Path.GetFullPath(Path.GetTempPath());
        Assert.Equal(
            Path.GetFullPath(TestTempRoot.SuiteRoot) + Path.DirectorySeparatorChar,
            current.EndsWith(Path.DirectorySeparatorChar) ? current : current + Path.DirectorySeparatorChar);
        Assert.NotEqual(
            Path.GetFullPath(TestTempRoot.HostTempRoot),
            Path.GetFullPath(TestTempRoot.SuiteRoot));
        Assert.True(Directory.Exists(TestTempRoot.SuiteRoot));
    }

    /// <summary>
    /// The count measurement, taken from inside the run: entries under the
    /// shared temp root carrying a known fixture prefix must not grow while the
    /// suite executes. It is a live count, not a source scan, so it also catches
    /// a fixture that reaches the host root through a hardcoded path or a child
    /// process with a scrubbed environment.
    ///
    /// It observes every test that ran before it, which is what makes it useful
    /// as a cheap in-suite tripwire; the whole-run number is measured from the
    /// outside by the before/after count in
    /// <c>scripts/measure-temp-residue.sh</c>.
    ///
    /// Attribution note: under a review attempt the "shared" root is the
    /// attempt's own fenced temp directory, so the measurement is exact. On a
    /// developer host where several unfenced suites share the real <c>/tmp</c>,
    /// a neighbour's leak lands in the same count - the statement about the
    /// shared root stays true, but the failing suite may not be the one that
    /// caused it. Export <c>TMPDIR</c> before a local run to fence it.
    /// </summary>
    [Fact]
    public void Shared_temp_root_gains_no_fixture_entries_while_the_suite_runs()
    {
        var residue = TestTempRoot.HostResidueSinceStart();

        Assert.True(
            residue.Count == 0,
            $"{residue.Count} fixture entries appeared in the shared temp root "
            + $"'{TestTempRoot.HostTempRoot}' during this run. Every fixture temp path must go "
            + "through Path.GetTempPath() (redirected) or TempWorkspace, never a hardcoded root:\n  "
            + string.Join("\n  ", residue.Take(25)));
    }

    [Fact]
    public void Every_redirected_test_project_installs_the_module_initializer()
    {
        var root = RepoRoot();
        var missing = RedirectedTestProjects
            .Where(project => !HasModuleInitializer(Path.Combine(root, project, "TempRootBootstrap.cs")))
            .ToList();

        Assert.True(
            missing.Count == 0,
            "Each test project needs a TempRootBootstrap with a [ModuleInitializer] calling "
            + "TestTempRoot.Redirect(); otherwise its fixtures write into the shared temp root. "
            + "Missing in: " + string.Join(", ", missing));
    }

    [Fact]
    public void Temp_workspace_creates_inside_the_suite_root_and_removes_itself()
    {
        string path;
        using (var workspace = new TempWorkspace("atp-temp-hygiene-guard"))
        {
            path = workspace.Path;
            File.WriteAllText(workspace.Combine("evidence.txt"), "content");
            Assert.StartsWith(
                Path.GetFullPath(TestTempRoot.SuiteRoot),
                Path.GetFullPath(path),
                StringComparison.Ordinal);
            Assert.True(Directory.Exists(path));
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void Batch_pilot_fixtures_use_owned_workspaces_for_recursive_cleanup()
    {
        var root = RepoRoot();
        var files = CSharpSourceScanner.SourceFiles(root, "backend.Tests")
            .Where(file => File.ReadAllText(file).Contains("BatchGatePilotServiceTests", StringComparison.Ordinal));
        var violations = CleanupSites(root, files, code => BatchPilotCleanup.Matches(code))
            .Select(match => match.Site).ToArray();

        Assert.True(violations.Length == 0,
            "Use TempWorkspace for recursive cleanup in batch pilot fixtures:\n"
            + string.Join("\n", violations));
    }

    [Theory]
    [InlineData("sibling.Delete(removeChildren);", true)]
    [InlineData("sibling.Delete(recursive: removeChildren);", true)]
    [InlineData("new DirectoryInfo(siblingPath).Delete(removeChildren);", true)]
    [InlineData("sibling.Delete();", false)]
    [InlineData("File.Delete(blocker);", false)]
    [InlineData("Directory.Delete(blockedPath!);", false)]
    [InlineData("_ownedWorkspace.Dispose();", false)]
    public void Batch_pilot_cleanup_guard_checks_the_recursive_overload(string source, bool violation)
        => Assert.Equal(violation, BatchPilotCleanup.IsMatch(CSharpSourceScanner.MaskCommentsAndLiterals(source)));

    [Fact]
    public void Only_the_suite_owner_sweeps_shared_temp_roots()
    {
        var root = RepoRoot();
        var directories = Directory.EnumerateDirectories(root, "*.Tests")
            .Select(directory => Path.GetFileName(directory))
            .Append("testsupport");
        var files = directories.SelectMany(directory => CSharpSourceScanner.SourceFiles(root, directory))
            .Where(file => CSharpSourceScanner.Relative(root, file) != "testsupport/TestTempRoot.cs");
        var violations = CleanupSites(root, files, FindSharedRootCleanup)
            .Where(match => !(match.File == "backend.Tests/Architecture/TempRootHygieneGuardTests.cs"
                && match.Source == "SweepStaleSuiteRoots(baseDirectory.Path, now)"))
            .Select(match => match.Site)
            .ToArray();

        Assert.True(violations.Length == 0,
            "TestTempRoot owns shared temp root cleanup:\n" + string.Join("\n", violations));
    }

    [Theory]
    [InlineData("foreach (var child in Directory.EnumerateDirectories(TestTempRoot.SuiteRoot)) Directory.Delete(child, true);", true)]
    [InlineData("var root = Path.GetTempPath(); foreach (var child in Directory.GetDirectories(root)) Directory.Delete(child, true);", true)]
    [InlineData("var root = TestTempRoot.HostTempRoot; return new DirectoryInfo(root).GetDirectories();", true)]
    [InlineData("var root = new DirectoryInfo(TestTempRoot.SuiteRoot); return root.EnumerateFileSystemInfos();", true)]
    [InlineData("var root = Path.Combine(Path.GetTempPath(), name); return Directory.EnumerateDirectories(root);", false)]
    [InlineData("return Directory.GetDirectories(workspace.Path);", false)]
    [InlineData("var root = TestTempRoot.SuiteRoot; Directory.Delete(root, true);", true)]
    [InlineData("var root = new DirectoryInfo(Path.GetTempPath()); root.Delete(true);", true)]
    [InlineData("var root = Path.Combine(TestTempRoot.SuiteRoot, name); Directory.Delete(root, true);", false)]
    public void Shared_root_cleanup_guard_checks_where_children_are_enumerated(string body, bool violation)
    {
        var source = CSharpSourceScanner.MaskCommentsAndLiterals($"void Fixture() {{ {body} }}");
        Assert.Equal(violation, FindSharedRootCleanup(source).Any());
    }

    [Theory]
    [InlineData("private readonly string _root = TestTempRoot.SuiteRoot;",
        "foreach (var child in Directory.GetDirectories(_root)) Directory.Delete(child, true);", true)]
    [InlineData("private static readonly string _root = Path.GetTempPath();",
        "foreach (var child in Directory.EnumerateDirectories(Fixture._root)) Directory.Delete(child, true);", true)]
    [InlineData("private readonly DirectoryInfo _root = new DirectoryInfo(TestTempRoot.HostTempRoot);",
        "foreach (var child in this._root.GetDirectories()) child.Delete(true);", true)]
    [InlineData("private readonly string _root = Path.Combine(TestTempRoot.SuiteRoot, name);",
        "foreach (var child in Directory.GetDirectories(_root)) Directory.Delete(child, true);", false)]
    [InlineData("private string Root => TestTempRoot.SuiteRoot;",
        "foreach (var child in Directory.GetDirectories(Root)) Directory.Delete(child, true);", true)]
    [InlineData("private static string Root { get; } = Path.GetTempPath();",
        "foreach (var child in Directory.EnumerateDirectories(Fixture.Root)) Directory.Delete(child, true);", true)]
    [InlineData("private string Root { get => TestTempRoot.HostTempRoot; }",
        "foreach (var child in Directory.GetDirectories(this.Root)) Directory.Delete(child, true);", true)]
    [InlineData("private string Root { get { return TestTempRoot.SuiteRoot; } }",
        "foreach (var child in Directory.GetDirectories(Root)) Directory.Delete(child, true);", true)]
    [InlineData("private DirectoryInfo Root => new DirectoryInfo(TestTempRoot.SuiteRoot);",
        "foreach (var child in Root.GetDirectories()) child.Delete(true);", true)]
    [InlineData("private readonly string _root = TestTempRoot.SuiteRoot;",
        "Directory.Delete(_root, true);", true)]
    [InlineData("private string Root => TestTempRoot.SuiteRoot;",
        "Directory.Delete(this.Root, recursive: true);", true)]
    [InlineData("private static string Root { get; } = Path.GetTempPath();",
        "new DirectoryInfo(Fixture.Root).Delete(true);", true)]
    [InlineData("private DirectoryInfo Root => new DirectoryInfo(TestTempRoot.HostTempRoot);",
        "Root.Delete(true);", true)]
    [InlineData("private readonly string _root = Path.Combine(TestTempRoot.SuiteRoot, name);",
        "Directory.Delete(_root, true);", false)]
    [InlineData("private string Root => Path.Combine(TestTempRoot.SuiteRoot, name);",
        "foreach (var child in Directory.GetDirectories(Root)) Directory.Delete(child, true);", false)]
    public void Shared_root_cleanup_guard_checks_field_initializers(string field, string body, bool violation)
    {
        var source = CSharpSourceScanner.MaskCommentsAndLiterals(
            $"class Fixture {{ void Clean() {{ {body} }} {field} }}");
        Assert.Equal(violation, FindSharedRootCleanup(source).Any());
    }

    [Fact]
    public void Shared_root_cleanup_guard_scopes_fields_to_their_declaring_type()
    {
        const string source = """
            class Reader
            {
                private readonly string _root = TestTempRoot.SuiteRoot;
                public bool Exists() => Directory.Exists(_root);
            }
            class Fixture
            {
                private readonly string _root = Path.Combine(TestTempRoot.SuiteRoot, "owned");
                public string[] Children() => Directory.GetDirectories(_root);
            }
            """;
        Assert.Empty(FindSharedRootCleanup(CSharpSourceScanner.MaskCommentsAndLiterals(source)));
    }

    private static string EnumerateRoot(string path) =>
        @"\bDirectory\s*\.\s*" + DirectoryEnumeration + @"\s*(?:path\s*:\s*)?" + path + @"\s*[,)]"
        + @"|\bnew\s+DirectoryInfo\s*\(\s*" + path + @"\s*\)\s*\.\s*" + DirectoryEnumeration;

    // Deleting an alias of a shared root removes the root and every sibling workspace.
    private static string DeleteRoot(string path) =>
        @"\b(?:Delete|TryDelete|DeleteDirectory)\s*\(\s*(?:path\s*:\s*)?" + path + @"\s*[,)]"
        + @"|\bnew\s+DirectoryInfo\s*\(\s*" + path + @"\s*\)\s*\.\s*Delete\s*\(";

    private static IEnumerable<Match> FindSharedRootCleanup(string code)
    {
        // The suite owner alone enumerates shared-root children. Guard the enumeration
        // so handing off the results to a cleanup helper cannot conceal a sweep.
        var directMatches = SharedRootCleanup.Matches(code).Concat(SharedRootEnumeration.Matches(code));
        if (!Regex.IsMatch(code, DirectoryEnumeration + @"|\bDelete\w*\s*\(", RegexOptions.CultureInvariant))
            return directMatches;

        var methods = CSharpSourceScanner.Methods(code).ToArray();
        var localMatches = methods
            .SelectMany(method => SharedRootAliasEnumeration.Matches(code, method.Start)
                .TakeWhile(match => match.Index < method.End)
                .Where(match => match.Index + match.Length <= method.End));
        return directMatches.Concat(localMatches).Concat(FindSharedRootFieldEnumerations(code, methods));
    }

    private static IEnumerable<Match> FindSharedRootFieldEnumerations(
        string code, IReadOnlyList<CSharpSourceScanner.MethodSpan> methods)
    {
        var fields = SharedRootFieldInitializer.Matches(code);
        if (fields.Count == 0)
            yield break;

        var types = CSharpSourceScanner.Types(code).ToArray();
        CSharpSourceScanner.TypeSpan? DeclaringType(int index) =>
            types.LastOrDefault(type => type.Start <= index && index < type.End);

        foreach (Match field in fields)
        {
            if (methods.Any(method => method.Start <= field.Index && field.Index < method.End)
                || DeclaringType(field.Index) is not { } type)
                continue;

            var qualifier = @"(?:(?:this|" + Regex.Escape(type.Name) + @")\s*\.\s*)?";
            var path = field.Groups["path"];
            var name = qualifier + Regex.Escape(path.Success ? path.Value : field.Groups["info"].Value);
            var pattern = path.Success
                ? EnumerateRoot(name) + "|" + DeleteRoot(name)
                : @"(?<![\w.])" + name + @"\s*\.\s*(?:" + DirectoryEnumeration + @"|Delete\s*\()";
            var enumerations = new Regex(pattern, RegexOptions.CultureInvariant);

            foreach (var match in enumerations.Matches(code, type.Start).TakeWhile(match => match.Index < type.End))
            {
                if (DeclaringType(match.Index) == type)
                    yield return match;
            }
        }
    }

    private static IEnumerable<(string File, string Site, string Source)> CleanupSites(
        string root, IEnumerable<string> files, Func<string, IEnumerable<Match>> cleanup)
        => files.SelectMany(file =>
        {
            var code = CSharpSourceScanner.MaskCommentsAndLiterals(CSharpSourceScanner.Read(file));
            var relative = CSharpSourceScanner.Relative(root, file);
            return cleanup(code).Select(match =>
                (relative, $"{relative}:{CSharpSourceScanner.LineAt(code, match.Index)}", match.Value));
        });

    /// <summary>
    /// A suite root a killed test host left behind is residue after
    /// <see cref="TestTempRoot.StaleSuiteRootRetention"/> and is swept by the
    /// next process that starts - the part per-fixture cleanup can never cover.
    ///
    /// The third directory is the fence: the base directory is normally the
    /// host's shared temp root, so an old directory that is not shaped like a
    /// suite root belongs to someone else and must survive.
    /// </summary>
    [Fact]
    public void Stale_suite_roots_are_swept_and_live_and_foreign_ones_are_kept()
    {
        using var baseDirectory = new TempWorkspace("atp-suite-root-sweep");
        var now = DateTime.UtcNow;
        var stale = baseDirectory.Directory(TempRootLengthPolicy.SuiteRootName("0123abcd"));
        var live = baseDirectory.Directory(TempRootLengthPolicy.SuiteRootName("4567ef89"));
        var foreign = baseDirectory.Directory("systemd-private-something");
        File.WriteAllText(Path.Combine(stale, "leaked.txt"), "residue");
        var expired = now - TestTempRoot.StaleSuiteRootRetention - TimeSpan.FromMinutes(1);
        Directory.SetLastWriteTimeUtc(stale, expired);
        Directory.SetLastWriteTimeUtc(live, now);
        Directory.SetLastWriteTimeUtc(foreign, expired);

        TestTempRoot.SweepStaleSuiteRoots(baseDirectory.Path, now);

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(foreign));
    }

    /// <summary>
    /// The bound the redirect owes every test below it (AGT-2858 review).
    ///
    /// Moving the temp root is only free while the new root is no longer than
    /// the old one. A first cut of this delivery nested the suite root inside the
    /// review attempt's temp directory, which produced roots of ~190 characters
    /// and broke <c>RemoteCommitAttributionGuardTests</c>: that fixture sizes a
    /// git branch so the product's fetch crosses MAX_PATH while the fixture's own
    /// refs stay below it, and there is no such size once the root is long. Any
    /// test that nests a repository, a clone or a worktree has the same
    /// dependency, and on Windows so does the product's own git.
    /// </summary>
    [Fact]
    public void Redirected_temp_root_stays_within_the_documented_length_bound()
    {
        var bound = TempRootLengthPolicy.MaxSuiteRootLength();
        var actual = Path.GetFullPath(TestTempRoot.SuiteRoot);

        Assert.True(
            TestTempRoot.IsWithinLengthBound,
            $"No temp root on this host fits the {bound}-character bound, so the suite runs with "
            + $"'{actual}'. Point {TestTempRoot.BaseOverrideVariable} at a short directory "
            + "(see docs/operations/temp-and-cache-hygiene.md).");
        Assert.True(
            actual.Length <= bound,
            $"The redirected temp root '{actual}' is {actual.Length} characters, above the "
            + $"documented bound of {bound}. Every test below it loses that budget against "
            + "MAX_PATH (260).");
    }

    /// <summary>
    /// The choice itself, as a matrix: the inherited root wins while it fits,
    /// because under a review attempt it is the attempt's own fenced temp
    /// directory; brevity only overrules the fence once the fence would break the
    /// bound.
    /// </summary>
    [Theory]
    // configured override, inherited host root, short root, expected base, expected fit
    [InlineData(null, "/tmp", "/tmp", "/tmp", true)]
    [InlineData("/srv/attempt/t", "/tmp", "/tmp", "/srv/attempt/t", true)]
    [InlineData(null, "/home/agent/runner-work/review-work/review-review-0a1b2c3d4e5f6a7b8c9d-f1/tmp", "/tmp", "/tmp", true)]
    [InlineData("/home/agent/runner-work/review-work/review-review-0a1b2c3d4e5f6a7b8c9d-f1/tmp", "/var/folders/xy/abcdefg/T", "/tmp", "/var/folders/xy/abcdefg/T", true)]
    [InlineData(null, "/0123456789/0123456789/0123456789/0123456789/0123456789/0123456789", "/0123456789/0123456789/0123456789/0123456789/0123456789", "/0123456789/0123456789/0123456789/0123456789/0123456789", false)]
    public void Base_directory_choice_prefers_the_inherited_root_until_it_breaks_the_bound(
        string? configured,
        string hostRoot,
        string shortRoot,
        string expectedBase,
        bool expectedWithinBound)
    {
        var choice = TempRootLengthPolicy.Choose(
            TempRootLengthPolicy.CandidateBases(configured, hostRoot, shortRoot),
            windows: false);

        Assert.Equal(expectedBase, choice.BaseDirectory);
        Assert.Equal(expectedWithinBound, choice.WithinBound);
    }

    /// <summary>
    /// Only what this code wrote is ever a sweep candidate. The suite root shares
    /// its directory with the whole host, so the name shape is the entire
    /// ownership proof.
    /// </summary>
    [Theory]
    [InlineData("ats-0123abcd", true)]
    [InlineData("ats-00000000", true)]
    [InlineData("ats-0123ABCD", false)]
    [InlineData("ats-0123abc", false)]
    [InlineData("ats-0123abcde", false)]
    [InlineData("ats-0123abcg", false)]
    [InlineData("atp-crash-123", false)]
    [InlineData("agent-studio-tests", false)]
    [InlineData("", false)]
    public void Only_suite_root_names_are_sweep_candidates(string name, bool expected)
        => Assert.Equal(expected, TempRootLengthPolicy.IsSuiteRootName(name));

    private static bool HasModuleInitializer(string bootstrapPath)
        => File.Exists(bootstrapPath)
           && File.ReadAllText(bootstrapPath) is var source
           && source.Contains("[ModuleInitializer]", StringComparison.Ordinal)
           && source.Contains("TestTempRoot.Redirect()", StringComparison.Ordinal);

    private static string RepoRoot([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFile), AppContext.BaseDirectory })
        {
            var current = start;
            while (!string.IsNullOrEmpty(current))
            {
                if (File.Exists(Path.Combine(current, "agent-taskboard.sln"))) return current;
                current = Path.GetDirectoryName(current);
            }
        }
        throw new InvalidOperationException(
            "agent-taskboard.sln not found above the guard source file or the test base directory.");
    }
}
