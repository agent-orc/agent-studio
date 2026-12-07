using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace AgentStudio.DependencyMap.Tests;

/// <summary>Runs the Roslyn pass over a small two-project solution written to a temporary folder.</summary>
public sealed class FactCollectorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dependency-map-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static readonly IReadOnlyDictionary<string, string> Production = new Dictionary<string, string>
    {
        ["backend/Features/Runner/Lease.cs"] = "namespace App; public class Lease { public void Renew() { } }",
        ["backend/Features/Tasks/TaskInfo.cs"] = "namespace App; public record TaskInfo(string Id);",
        ["backend/Shared/Clock.cs"] = "namespace App; public static class Clock { public static int Now() => 1; }",
    };

    private static readonly IReadOnlyDictionary<string, string> Tests = new Dictionary<string, string>
    {
        ["backend.Tests/LeaseTests.cs"] = """
            using App;
            using Xunit;
            namespace App.Tests;
            [Collection("serial")]
            public partial class LeaseTests
            {
                [Fact]
                public void Renews()
                {
                    var lease = new Lease();
                    lease.Renew();
                    _ = new TaskInfo("a");
                    _ = Clock.Now();
                    _ = Builder.Make();
                }
            }
            """,
        ["backend.Tests/LeaseTests.Part.cs"] = "namespace App.Tests; public partial class LeaseTests { }",
        ["backend.Tests/Builder.cs"] = "namespace App.Tests; public static class Builder { public static App.Lease Make() => new(); }",
        ["backend.Tests/Serial.cs"] = """
            using Xunit;
            namespace App.Tests;
            [CollectionDefinition("serial", DisableParallelization = true)]
            public sealed class Serial { }
            """,
        ["backend.Tests/Architecture/LayerTests.cs"] = """
            using Xunit;
            namespace App.Tests.Architecture;
            public sealed class LayerTests
            {
                [Fact, Trait("Category", "Guard")]
                public void Holds() { }
            }
            """,
    };

    [Fact]
    public async Task A_shared_source_compiled_by_every_split_project_is_analysed_once()
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        const string module = "backend.Tests/Module/BackendTestModule.cs";
        const string twice = "backend.Tests/Twice.cs";
        var full = Path.Combine(_root, module);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, "namespace App.Tests; internal static class BackendTestModule { }");
        var projects = new List<ProjectId>();
        foreach (var name in new[] { "Runner", "Tasks" })
        {
            var id = ProjectId.CreateNewId();
            projects.Add(id);
            solution = solution.AddProject(ProjectInfo.Create(id, VersionStamp.Default, name, name, LanguageNames.CSharp,
                filePath: Path.Combine(_root, "backend.Tests", name, $"OrchestratorApi.{name}.Tests.csproj"),
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
            solution = solution.AddDocument(DocumentId.CreateNewId(id), "BackendTestModule.cs",
                SourceText.From(await File.ReadAllTextAsync(full)), filePath: full);
        }
        var collector = new FactCollector(_root, PlannerTests.Config() with { Shared = [module] });
        var split = projects.Select(id => solution.GetProject(id)!).ToList();

        var facts = await collector.CollectTestsAsync(split, new HashSet<string>(), CancellationToken.None);

        Assert.Equal([module], facts.Select(file => file.Path));
        // Any other source in two projects still stops the plan.
        foreach (var id in projects)
            solution = solution.AddDocument(DocumentId.CreateNewId(id), "Twice.cs",
                SourceText.From("namespace App.Tests; public sealed class Twice { }"), filePath: Path.Combine(_root, twice));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => collector.CollectTestsAsync(
            projects.Select(id => solution.GetProject(id)!).ToList(), new HashSet<string>(), CancellationToken.None));
        Assert.Contains(twice, error.Message);
    }

    [Fact]
    public async Task Counts_area_references_test_dependencies_collections_partials_subjects_and_guards()
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        // The test host's trusted platform assemblies include the BCL and xUnit.
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(FactAttribute).Assembly.Location)
            .DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
        var app = ProjectId.CreateNewId();
        solution = solution.AddProject(ProjectInfo.Create(app, VersionStamp.Default, "App", "App", LanguageNames.CSharp,
            filePath: Path.Combine(_root, "backend", "App.csproj"),
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            metadataReferences: references));
        var tests = ProjectId.CreateNewId();
        solution = solution.AddProject(ProjectInfo.Create(tests, VersionStamp.Default, "App.Tests", "App.Tests", LanguageNames.CSharp,
            filePath: Path.Combine(_root, "backend.Tests", "App.Tests.csproj"),
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            metadataReferences: references,
            projectReferences: [new ProjectReference(app)]));
        foreach (var (project, sources) in new[] { (app, Production), (tests, Tests) })
        {
            foreach (var (path, text) in sources)
            {
                var full = Path.Combine(_root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, text);
                solution = solution.AddDocument(DocumentId.CreateNewId(project), Path.GetFileName(path),
                    SourceText.From(text), filePath: full);
            }
        }

        var collector = new FactCollector(_root, PlannerTests.Config());
        var facts = (await collector.CollectTestsAsync([solution.GetProject(tests)!], new HashSet<string>(), CancellationToken.None))
            .ToDictionary(file => file.Path);

        Assert.Equal(
            ["backend.Tests/Architecture/LayerTests.cs", "backend.Tests/Builder.cs", "backend.Tests/LeaseTests.Part.cs",
                "backend.Tests/LeaseTests.cs", "backend.Tests/Serial.cs"],
            facts.Keys.Order(StringComparer.Ordinal));
        var lease = facts["backend.Tests/LeaseTests.cs"];
        Assert.Equal(0, lease.Errors);
        Assert.Equal(new AreaUse(2, 1), lease.Areas["Runner"]);
        Assert.Equal(new AreaUse(1, 1), lease.Areas["Tasks"]);
        Assert.Equal(new AreaUse(2, 1), lease.Areas["Shared"]);
        Assert.Equal(2, lease.TestDependencies["backend.Tests/Builder.cs"]);
        Assert.False(lease.TestDependencies.ContainsKey("backend.Tests/LeaseTests.Part.cs"));
        Assert.Equal("Runner", lease.Subjects["App.Lease"]);
        Assert.Equal(["serial"], lease.CollectionMembers);
        Assert.Equal(["App.Tests.LeaseTests"], lease.PartialTypes);
        Assert.Equal((1, 0, false), (lease.Tests, lease.GuardTests, lease.Architecture));

        Assert.Equal(new AreaUse(2, 1), facts["backend.Tests/Builder.cs"].Areas["Runner"]);
        Assert.Equal(["serial"], facts["backend.Tests/Serial.cs"].CollectionDefinitions);
        var guard = facts["backend.Tests/Architecture/LayerTests.cs"];
        Assert.Equal((1, 1, true), (guard.Tests, guard.GuardTests, guard.Architecture));

        var plan = new Planner(PlannerTests.Config()).Build(facts.Values.ToList());
        Assert.Equal("Runner", plan.Files.Single(file => file.Path == "backend.Tests/Builder.cs").Project);
        Assert.Equal("Runner", plan.Files.Single(file => file.Path == "backend.Tests/Serial.cs").Project);
        Assert.Equal("Guards", plan.Files.Single(file => file.Path == "backend.Tests/Architecture/LayerTests.cs").Project);
    }
}
