using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// AGT-4750: every C# file under a backend test folder (<c>backend.Tests</c>,
/// <c>backend.Isolated.Tests</c>) belongs to exactly one test project. SDK
/// projects compile every <c>.cs</c> file below their own folder, so once
/// backend.Tests is split into area projects (scripts/split-backend-tests.py)
/// a file left in the backend.Tests root, or in a folder without a project,
/// compiles nowhere and its tests silently stop running; a file below two
/// nested projects compiles twice. A source that backend.Tests/Directory.Build.props
/// compiles into every project (a module initializer) must sit outside every
/// project folder. With the split layout the guard also keeps
/// guard tests in the Guards project, which <c>agent-check guards</c> runs, and
/// keeps the Guards project referencing every other backend test project. A
/// project without an SDK (the review compatibility entry
/// <c>backend.Tests/OrchestratorApi.Tests.csproj</c>) has no compile glob and
/// owns no source.
/// </summary>
public sealed class TestProjectLayoutGuardTests
{
    [Fact]
    public void Every_backend_test_source_belongs_to_exactly_one_project()
    {
        var violations = TestProjectLayout.Violations(CSharpSourceScanner.RepoRoot());

        Assert.True(violations.Count == 0,
            "Each backend test source must compile in exactly one test project:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void Guard_flags_a_seeded_orphan_a_doubly_compiled_file_and_split_layout_drift()
    {
        var root = Directory.CreateTempSubdirectory("test-project-layout-").FullName;
        try
        {
            void Write(string path, string text)
            {
                var full = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            Write("agent-taskboard.sln", "");
            Write("backend.Tests/Directory.Build.props", """
                <Project><ItemGroup>
                  <Compile Include="$(MSBuildThisFileDirectory)Module\BackendTestModule.cs" Link="Module\BackendTestModule.cs" />
                  <Compile Include="$(MSBuildThisFileDirectory)Runner\LeaseTests.cs" />
                  <Compile Include="$(MSBuildThisFileDirectory)Module\*.cs" />
                </ItemGroup></Project>
                """);
            Write("backend.Tests/Module/BackendTestModule.cs", "namespace AgentStudio.Tests;\n");
            Write("backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("backend.Tests/Runner/LeaseTests.cs", "namespace AgentStudio.Tests;\npublic sealed class LeaseTests { }\n");
            Write("backend.Tests/Runner/obj/Debug/Generated.cs", "// build output\n");
            Write("backend.Tests/Runner/.hidden/Scratch.cs", "// hidden folder\n");
            Write("backend.Tests/Runner/Nested/Nested.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("backend.Tests/Runner/Nested/Twice.cs", "namespace AgentStudio.Tests;\n");
            Write("backend.Tests/Runner/RunnerGuardTests.cs",
                "namespace AgentStudio.Tests;\n[Trait(\"Category\", \"Guard\")]\npublic sealed class RunnerGuardTests { }\n");
            Write("backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup><Compile Remove="Skipped.cs" /></ItemGroup>
                </Project>
                """);
            Write("backend.Tests/Guards/Architecture/LayerTests.cs", "namespace AgentStudio.Tests.Architecture;\n");
            Write("backend.Tests/Runner/Architecture/Scanner.cs", "namespace AgentStudio.Tests.Architecture;\ninternal static class Scanner { }\n");
            Write("backend.Tests/Runner/Architecture/LayerProbeTests.cs",
                "namespace AgentStudio.Tests.Architecture;\npublic sealed class LayerProbeTests { [Fact] public void Holds() { } }\n");
            Write("backend.Tests/LeftInRootTests.cs", "namespace AgentStudio.Tests;\n");
            Write("backend.Tests/OrchestratorApi.Tests.csproj", "<Project><Target Name=\"VSTest\" /></Project>");
            Write("backend.Tests/Fixtures/Sample.cs", "namespace AgentStudio.Tests;\n");
            Write("backend.Isolated.Tests/OrchestratorApi.Isolated.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("backend.Isolated.Tests/CrashTests.cs", "namespace AgentStudio.Tests;\n");

            Assert.Equal(
            [
                "backend.Tests/Directory.Build.props: compiles $(MSBuildThisFileDirectory)Module\\*.cs; name each shared source",
                "backend.Tests/Fixtures/Sample.cs: belongs to no project",
                "backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj: declares Compile items or turns default compile items off; keep the default glob",
                "backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj: does not reference backend.Tests/Runner/Nested/Nested.csproj",
                "backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj: does not reference backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj",
                "backend.Tests/LeftInRootTests.cs: belongs to no project",
                "backend.Tests/Runner/Architecture/LayerProbeTests.cs: guard or architecture test outside the Guards project",
                "backend.Tests/Runner/LeaseTests.cs: compiled by backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj and shared by backend.Tests/Directory.Build.props",
                "backend.Tests/Runner/Nested/Twice.cs: compiled by backend.Tests/Runner/Nested/Nested.csproj and backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj",
                "backend.Tests/Runner/RunnerGuardTests.cs: guard or architecture test outside the Guards project",
            ], TestProjectLayout.Violations(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

/// <summary>Project ownership of the backend test sources, by the SDK's default compile glob.</summary>
internal static partial class TestProjectLayout
{
    private const string GuardsFolder = "backend.Tests/Guards";

    public static IReadOnlyList<string> Violations(string repoRoot)
    {
        var violations = new List<string>();
        var roots = Directory.EnumerateDirectories(repoRoot)
            .Select(Path.GetFileName).OfType<string>()
            .Where(name => name.StartsWith("backend.", StringComparison.Ordinal) && name.EndsWith("Tests", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToList();
        var projects = roots.SelectMany(root => Files(repoRoot, root, "*.csproj"))
            .Where(project => UsesSdk(Path.Combine(repoRoot, project))).ToList();
        foreach (var project in projects)
        {
            var text = File.ReadAllText(Path.Combine(repoRoot, project));
            if (text.Contains("<Compile ", StringComparison.Ordinal) || text.Contains("EnableDefaultCompileItems", StringComparison.Ordinal))
                violations.Add($"{project}: declares Compile items or turns default compile items off; keep the default glob");
        }

        var shared = SharedSources(repoRoot, violations);
        var owners = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var source in roots.SelectMany(root => Files(repoRoot, root, "*.cs")))
        {
            var owning = projects.Where(project => source.StartsWith(Folder(project) + "/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).ToList();
            owners[source] = owning;
            if (shared.Contains(source))
            {
                if (owning.Count > 0) violations.Add($"{source}: compiled by {string.Join(" and ", owning)} and shared by {SharedProps}");
            }
            else if (owning.Count == 0) violations.Add($"{source}: belongs to no project");
            else if (owning.Count > 1) violations.Add($"{source}: compiled by {string.Join(" and ", owning)}");
        }

        // The split layout: guard tests live in the Guards project, which sees every other project.
        var guards = projects.Where(project => Folder(project) == GuardsFolder).ToList();
        if (guards.Count == 1)
        {
            var referenced = XDocument.Load(Path.Combine(repoRoot, guards[0])).Descendants("ProjectReference")
                .Select(reference => reference.Attribute("Include")?.Value ?? "")
                .Select(include => Path.GetRelativePath(repoRoot,
                    Path.GetFullPath(Path.Combine(repoRoot, GuardsFolder, include.Replace('\\', '/')))).Replace('\\', '/'))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var project in projects.Where(project => project.StartsWith("backend.Tests/", StringComparison.Ordinal)
                         && project != guards[0] && !referenced.Contains(project)))
                violations.Add($"{guards[0]}: does not reference {project}");
            foreach (var (source, owning) in owners.Where(entry => entry.Key.StartsWith("backend.Tests/", StringComparison.Ordinal)
                         && entry.Value.Count == 1 && entry.Value[0] != guards[0]))
            {
                var code = CSharpSourceScanner.MaskComments(CSharpSourceScanner.Read(Path.Combine(repoRoot, source)));
                if (GuardTrait().IsMatch(code) || (ArchitectureNamespace().IsMatch(code) && TestMethod().IsMatch(code)))
                    violations.Add($"{source}: guard or architecture test outside the Guards project");
            }
        }
        return violations.Order(StringComparer.Ordinal).ToList();
    }

    private const string SharedProps = "backend.Tests/Directory.Build.props";

    /// <summary>Sources the shared build props compiles into every backend test project.</summary>
    private static HashSet<string> SharedSources(string repoRoot, List<string> violations)
    {
        var props = Path.Combine(repoRoot, SharedProps);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(props)) return shared;
        foreach (var include in XDocument.Load(props).Descendants("Compile")
                     .Select(item => item.Attribute("Include")?.Value ?? ""))
        {
            if (include.Contains('*') || !include.StartsWith("$(MSBuildThisFileDirectory)", StringComparison.Ordinal))
            {
                violations.Add($"{SharedProps}: compiles {include}; name each shared source");
                continue;
            }
            shared.Add("backend.Tests/" + include["$(MSBuildThisFileDirectory)".Length..].Replace('\\', '/'));
        }
        return shared;
    }

    /// <summary>Only an SDK project compiles the sources below its folder by default.</summary>
    private static bool UsesSdk(string projectFile)
    {
        var root = XDocument.Load(projectFile).Root!;
        return root.Attribute("Sdk") is not null || root.Elements("Sdk").Any()
            || root.Elements("Import").Any(import => import.Attribute("Sdk") is not null);
    }

    private static string Folder(string project) => Path.GetDirectoryName(project)!.Replace('\\', '/');

    /// <summary>Files below a test folder, without build output and hidden folders (the SDK's default excludes).</summary>
    private static IEnumerable<string> Files(string repoRoot, string root, string pattern)
        => Directory.EnumerateFiles(Path.Combine(repoRoot, root), pattern, SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(repoRoot, path).Replace('\\', '/'))
            .Where(path => !path.Split('/').Any(segment => segment is "bin" or "obj" || segment.StartsWith('.')))
            .Order(StringComparer.Ordinal);

    [GeneratedRegex("""\[\s*Trait\s*\(\s*"Category"\s*,\s*"Guard"\s*\)""")]
    private static partial Regex GuardTrait();

    [GeneratedRegex(@"^\s*namespace\s+[\w.]*\.Architecture\b", RegexOptions.Multiline)]
    private static partial Regex ArchitectureNamespace();

    [GeneratedRegex(@"\[\s*(?:Fact|Theory|SkippableFact|SkippableTheory)\b")]
    private static partial Regex TestMethod();
}
