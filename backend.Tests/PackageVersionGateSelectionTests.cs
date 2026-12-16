using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class PackageVersionGateSelectionTests : IDisposable
{
    private const string Backend = "backend/Backend.csproj";
    private const string NuGetLock = "backend/packages.lock.json";
    private const string Direct = "backend.Tests/Backend.Tests.csproj";
    private const string Transitive = "consumer.Tests/Consumer.Tests.csproj";
    private const string Unrelated = "other.Tests/Other.Tests.csproj";
    private const string Frontend = "frontend/package.json";
    private const string FrontendTest = "bash frontend/test-all.sh";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "package-gate-" + Guid.NewGuid().ToString("N"));
    private readonly string _repository;

    public PackageVersionGateSelectionTests()
    {
        _repository = Path.Combine(_root, "repository");
        Directory.CreateDirectory(_repository);
    }

    [Fact]
    public void NuGet_delivery_selects_direct_and_transitive_whole_projects()
    {
        WriteDotNetFixture();
        var before = new Dictionary<string, string?> { [Backend] = BackendProject("1.0.0"), [NuGetLock] = NuGetJson("1.0.0") };
        var after = new Dictionary<string, string?> { [Backend] = BackendProject("2.0.0"), [NuGetLock] = NuGetJson("2.0.0") };
        Write(Backend, after[Backend]!);
        Write(NuGetLock, after[NuGetLock]!);
        string[] paths = [Backend, NuGetLock];

        var plan = Plan(paths, PackageVersionChanges.Compare(paths, before, after));

        Assert.False(plan.Audit.FullSuiteRequired);
        Assert.Empty(plan.Audit.SelectedTestClasses);
        Assert.Empty(plan.Audit.ReferenceSelections);
        Assert.Equal(new[] { Whole(Direct), Whole(Transitive) }.Order(StringComparer.Ordinal),
            Tests(plan).Order(StringComparer.Ordinal));
        Assert.Contains($"package version changed: Example.Dependency 1.0.0 -> 2.0.0 in {Backend}", plan.Audit.Reasons);
        Assert.Contains($"package version changed: Example.Dependency 1.0.0 -> 2.0.0 in {NuGetLock}", plan.Audit.Reasons);
    }

    [Fact]
    public void Npm_manifest_selects_the_whole_package_command()
    {
        Write(Frontend, NpmJson("2.0.0"));
        var before = new Dictionary<string, string?> { [Frontend] = NpmJson("1.0.0") };
        var after = new Dictionary<string, string?> { [Frontend] = NpmJson("2.0.0") };
        var declared = new VerifyPlan([
            new(VerifyEcosystem.Node, VerifyCommandKind.Test, "frontend", "npm run test:ci"),
            new(VerifyEcosystem.Node, VerifyCommandKind.Test, "other", "npm test"),
        ], VerifyPlan.SourceAutoDiscovery);
        var changes = PackageVersionChanges.Compare([Frontend], before, after);

        var plan = DeterministicTestScope.Plan(_repository, declared, [Frontend], null, null, "integration",
            TestExecutionLevels.CompileOnly, packageChanges: changes);

        Assert.False(plan.Audit.FullSuiteRequired);
        Assert.Equal(["npm run test:ci"], Tests(plan));
        Assert.Contains($"package version changed: example-dependency 1.0.0 -> 2.0.0 in {Frontend}", plan.Audit.Reasons);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task Npm_delivery_runs_the_whole_frontend_command_during_compile_only_integration()
    {
        Git("init", "-q");
        Git("config", "user.email", "fixture@example.test");
        Git("config", "user.name", "Fixture");
        Write(Frontend, NpmJson("1.0.0"));
        Write("frontend/test-all.sh", "printf 'all frontend tests selected\\n'\n");
        Write(".agent-studio/prepare", "#!/bin/sh\nexit 0\n");
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [node]
            commands:
              prepare: .agent-studio/prepare
              build: [bash -c true]
              test: [bash frontend/test-all.sh, bash -c false]
              lint: []
            testSuites:
              - id: frontend-unit
                category: routine
                expectedDurationSeconds: 1
                command: bash frontend/test-all.sh
              - id: other-unit
                category: routine
                expectedDurationSeconds: 1
                command: bash -c false
            """);
        var baseline = Commit();
        Write(Frontend, NpmJson("2.0.0"));
        var subject = Commit();

        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"));
        var result = await new PreDevelopBuildGate(runner).RunAsync(new(_repository, subject, "package-gate-fixture")
        {
            DiffBaseSha = baseline,
        }, [Frontend], null, TimeSpan.FromMinutes(1), CancellationToken.None,
            postMergeLevel: TestExecutionLevels.CompileOnly);

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        var audit = Assert.IsType<TestSelectionAudit>(result.TestSelection);
        Assert.False(audit.FullSuiteRequired);
        Assert.Equal([FrontendTest], audit.SelectedCommands);
        Assert.Equal([FrontendTest], audit.AttemptedTestCommands);
        Assert.Contains($"package version changed: example-dependency 1.0.0 -> 2.0.0 in {Frontend}", audit.Reasons);
    }

    [Fact]
    public void Source_only_delivery_keeps_class_reference_narrowing()
    {
        WriteDotNetFixture();
        const string source = "backend/Store.cs";
        Write(source, "public class Store { }");
        Write("backend.Tests/StoreTests.cs", "public class StoreTests { [Fact] public void Reads() => _ = typeof(Store); }");
        Write("backend.Tests/OtherTests.cs", "public class OtherTests { [Fact] public void Reads() { } }");
        var plan = Plan([source], PackageVersionChanges.None);

        Assert.Equal(["StoreTests"], plan.Audit.SelectedTestClasses);
        Assert.Contains(Tests(plan), test => test.Contains("FullyQualifiedName~StoreTests", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Directory.Packages.props", "<Project><ItemGroup><PackageVersion Include=\"Example.Dependency\" Version=\"VERSION\" /></ItemGroup></Project>", "Example.Dependency")]
    [InlineData("Directory.Build.props", "<Project><ItemGroup><PackageReference Update=\"Example.Dependency\"><Version>VERSION</Version></PackageReference></ItemGroup></Project>", "Example.Dependency")]
    [InlineData("frontend/package-lock.json", "{\"lockfileVersion\":3,\"packages\":{\"node_modules/example-dependency\":{\"version\":\"VERSION\"}}}", "example-dependency")]
    [InlineData("frontend/package-lock.json", "{\"lockfileVersion\":1,\"dependencies\":{\"parent\":{\"version\":\"1.0.0\",\"dependencies\":{\"example-dependency\":{\"version\":\"VERSION\"}}}}}", "example-dependency")]
    [InlineData(NuGetLock, "{\"version\":1,\"dependencies\":{\"net10.0\":{\"Example.Dependency\":{\"type\":\"Transitive\",\"resolved\":\"VERSION\"}}}}", "Example.Dependency")]
    public void Version_changes_with_unmapped_consumers_require_the_full_suite(string path, string manifest, string package)
    {
        WriteDotNetFixture();
        var before = new Dictionary<string, string?> { [path] = manifest.Replace("VERSION", "1.0.0", StringComparison.Ordinal) };
        var after = new Dictionary<string, string?> { [path] = manifest.Replace("VERSION", "2.0.0", StringComparison.Ordinal) };
        Write(path, after[path]!);
        // Keep the lock file and remove its owning project from the generated map.
        if (path == NuGetLock) File.Delete(Path.Combine(_repository, Backend));

        var plan = Plan([path], PackageVersionChanges.Compare([path], before, after));

        Assert.True(plan.Audit.FullSuiteRequired);
        Assert.Contains(Whole(Unrelated), Tests(plan));
        Assert.Contains($"package version changed: {package} 1.0.0 -> 2.0.0 in {path}", plan.Audit.Reasons);
    }

    [Fact]
    public void Missing_base_is_a_full_suite_fallback()
    {
        WriteDotNetFixture();
        var plan = Plan([Backend], PackageVersionChanges.Read(_repository, null, null, [Backend]));

        Assert.True(plan.Audit.FullSuiteRequired);
        Assert.Contains(Whole(Unrelated), Tests(plan));
        Assert.Contains(plan.Audit.Reasons, reason => reason.Contains("immutable diff revisions are missing", StringComparison.Ordinal));
    }

    private StagedVerifyPlan Plan(string[] paths, PackageVersionChanges changes)
    {
        var declared = new VerifyPlan(new[] { Direct, Transitive, Unrelated }
            .Select(project => new VerifyCommand(VerifyEcosystem.DotNet, VerifyCommandKind.Test, "", Whole(project))).ToArray(),
            VerifyPlan.SourceAutoDiscovery);
        return DeterministicTestScope.Plan(_repository, declared, paths, null, null, "integration",
            TestExecutionLevels.WorkPackage, GeneratedTestProjectMap.Generate(_repository, declared),
            new DotNetReferenceSelection(), changes);
    }

    private void WriteDotNetFixture()
    {
        Write(Backend, BackendProject("1.0.0"));
        Write("consumer/Consumer.csproj", Project("../" + Backend));
        Write(Direct, Project("../" + Backend, tests: true));
        Write(Transitive, Project("../consumer/Consumer.csproj", tests: true));
        Write(Unrelated, Project(null, tests: true));
    }

    private static string Project(string? reference, bool tests = false)
        => $"<Project><PropertyGroup><IsTestProject>{tests.ToString().ToLowerInvariant()}</IsTestProject></PropertyGroup>"
            + (reference is null ? "" : $"<ItemGroup><ProjectReference Include=\"{reference}\" /></ItemGroup>")
            + "</Project>";

    private static string BackendProject(string version)
        => $"""<Project><ItemGroup><PackageReference Include="Example.Dependency" Version="{version}" /></ItemGroup></Project>""";

    private static string NuGetJson(string version)
        => """{"version":1,"dependencies":{"net10.0":{"Example.Dependency":{"type":"Direct","resolved":"VERSION"}}}}"""
            .Replace("VERSION", version, StringComparison.Ordinal);

    private static string NpmJson(string version)
        => """{"name":"frontend","dependencies":{"example-dependency":"VERSION"}}"""
            .Replace("VERSION", version, StringComparison.Ordinal);

    private static string Whole(string project) => $"dotnet test {project} --filter Category!=MachineBound";

    private static IEnumerable<string> Tests(StagedVerifyPlan plan)
        => plan.Commands.Where(command => command.Kind == VerifyCommandKind.Test).Select(command => command.Command);

    private void Write(string path, string content)
    {
        var absolute = Path.Combine(_repository, path);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content);
    }

    private string Commit()
    {
        Git("add", ".");
        Git("commit", "-qm", "fixture delivery");
        return Git("rev-parse", "HEAD");
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repository,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output.Trim();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
