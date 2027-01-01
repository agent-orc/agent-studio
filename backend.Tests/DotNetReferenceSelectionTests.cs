using AgentStudio.Gates;
using System.Text;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tests.Architecture;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3085: the deferred Remote Review plan selects the .NET test classes
/// that name a changed type instead of the whole impacted test project. The
/// planner is pure here: temp-directory fixtures, an in-memory overlay and
/// index memo, a fake clock, and no git process.
/// </summary>
public sealed class DotNetReferenceSelectionTests : IDisposable
{
    private const string Project = "backend.Tests/OrchestratorApi.Tests.csproj";
    private const string TaskServerTests = "task-server.Tests/TaskServer.Tests.csproj";
    private const string TaskServerProcessReference =
        """<ProjectReference Include="../task-server/TaskServer.csproj" ReferenceOutputAssembly="false" />""";
    private const string WholeProjectCommand =
        "dotnet test \"backend.Tests/OrchestratorApi.Tests.csproj\" --filter Category!=MachineBound";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "reference-selection-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new();

    public DotNetReferenceSelectionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void ProductionDiff_SelectsTheTestClassThatNamesTheChangedType()
    {
        FooServiceFixture();

        var quick = BuildTestGateRunner.ServerTests(_root, BackendVerifyPlan(), ["backend/Features/Foo/FooService.cs"]);
        Assert.Contains("FullyQualifiedName~FooServiceTests", Assert.Single(quick));

        var result = Plan(["backend/Features/Foo/FooService.cs"]);

        Assert.Equal(
            "dotnet test \"backend.Tests/OrchestratorApi.Tests.csproj\" --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~FooServiceTests)\"",
            DotNetTestCommand(result));
        Assert.Equal(["FooServiceTests"], result.Audit.SelectedTestClasses);
        Assert.Equal(TestExecutionLevels.WorkPackage, result.Audit.Level);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fast_review_reads_the_old_type_after_source_deletion_or_rename(bool rename)
    {
        BackendRepository();
        const string original = "backend/OriginalStore.cs";
        const string renamed = "backend/RenamedStore.cs";
        Unrelated("OriginalStoreTests", "RenamedStoreTests");
        Write("backend.Tests/IntegrationProbe.cs",
            "public class IntegrationProbe { [Fact] public void Reads() => _ = typeof(OriginalStore); }");
        var paths = rename ? new[] { original, renamed } : [original];
        var selection = FastScope(paths, Overlay(new Dictionary<string, string?>
        {
            [original] = null,
            [renamed] = rename ? "public class RenamedStore { }" : null,
        }) with
        {
            BeforeOverlay = removed =>
            {
                Assert.Equal([original], removed);
                return new(new Dictionary<string, string?> { [original] = "public class OriginalStore { }" });
            },
        });

        Assert.Contains("OriginalStoreTests", selection.Audit.SelectedTestClasses);
        Assert.Contains("IntegrationProbe", selection.Audit.SelectedTestClasses);
        Assert.Equal(rename, selection.Audit.SelectedTestClasses.Contains("RenamedStoreTests"));
    }

    [Fact]
    public void Fast_review_counts_distinct_sources_and_merges_partial_class_traits_and_references()
    {
        BackendRepository();
        const string production = "backend/ChangedStore.cs";
        const string part = "backend.Tests/Probe.Helper.cs";
        Write(production, "public class ChangedStore { }");
        Write("backend.Tests/Probe.cs", "public partial class Probe { [Fact] public void Runs() { } }");
        Write(part, "public partial class Probe { private ChangedStore? _store; }");
        Write("backend.Tests/TimingProbe.cs", "public partial class TimingProbe { [Fact] public void Runs() { } }");
        Write("backend.Tests/TimingProbe.Traits.cs", """
            [Trait("Category", "MachineBound")]
            public partial class TimingProbe { private ChangedStore? _store; }
            """);
        for (var index = 0; index < 31; index++)
            Write($"backend.Tests/Others{index}.cs",
                $"public class Probe{index} {{ [Fact] public void Runs() => _ = typeof(ChangedStore); }}\n"
                + $"public class Alternate{index} {{ [Fact] public void Runs() => _ = typeof(ChangedStore); }}\n");

        var narrow = FastScope([production]);
        Assert.Equal(63, narrow.Audit.SelectedTestClasses.Count);
        Assert.Contains("Probe", narrow.Audit.SelectedTestClasses);
        Assert.DoesNotContain("TimingProbe", narrow.Audit.SelectedTestClasses);

        Write("backend.Tests/Probe.Extra.cs", "public partial class Probe { [Fact] public void Extra() { } }");
        var broad = FastScope([production, part]);
        // A changed helper-only part makes its runnable class mandatory and
        // keeps both parts outside the optional time budget.
        Assert.Equal(narrow.Audit.SelectedTestClasses, broad.Audit.SelectedTestClasses);
        var expanded = FastScope([production]);
        Assert.Equal(narrow.Audit.SelectedTestClasses, expanded.Audit.SelectedTestClasses);
        Assert.Contains(expanded.Audit.Reasons, reason => reason.Contains("backend.Tests/Probe.Extra.cs", StringComparison.Ordinal));

        Write("backend.Tests/Probe.cs", "public partial class Probe { [Fact] public void Runs() => _ = typeof(ChangedStore); }");
        var oneDirectPart = FastScope([production]);
        Assert.Equal(narrow.Audit.SelectedTestClasses, oneDirectPart.Audit.SelectedTestClasses);
    }

    [Fact, Trait("Category", "Guard")]
    public void AGT_5639_selects_the_operator_decision_policy_from_the_contracts_diff()
    {
        BackendRepository();
        var root = AgentStudio.TestSupport.RepositoryRoot.Find();
        const string contracts = "backend/Features/Operator/Decisions/OperatorDecisionContracts.cs";
        const string policy = "backend.Tests/OperatorDecisionPolicyTests.cs";
        Write(contracts, File.ReadAllText(Path.Combine(root, contracts)));
        Write(policy, File.ReadAllText(Path.Combine(root, policy)));
        for (var index = 0; index < 41; index++)
            Write($"backend.Tests/Caller{index}.cs", TheorySource($"Caller{index}", "OperatorDecisionTypes", 100));

        var plan = FastScope([contracts]);

        Assert.Contains("OperatorDecisionPolicyTests", plan.Audit.SelectedTestClasses);
        Assert.Contains(plan.Commands, command => command.Command.Contains(
            "FullyQualifiedName~OperatorDecisionPolicyTests", StringComparison.Ordinal));
        Assert.Contains(plan.Audit.Reasons, reason => reason.Contains("selected " + policy, StringComparison.Ordinal));
    }

    [Fact]
    public void Fast_review_ranks_42_sources_by_specificity_and_cost_and_replays_the_same_digest()
    {
        BackendRepository();
        const string path = "backend/DecisionContracts.cs";
        Write(path, "public class CommonType { }\npublic class RareType { }");
        Write("backend.Tests/SpecificTests.cs", TheorySource("SpecificTests", "RareType", 1));
        for (var index = 0; index < 41; index++)
            Write($"backend.Tests/Caller{index:D2}.cs",
                TheorySource($"Caller{index:D2}", "CommonType", index == 0 ? 200 : 100));

        var plan = FastScope([path]);
        var replay = FastScope([path]);

        Assert.Equal(30, plan.Audit.SelectedTestClasses.Count);
        Assert.Contains("SpecificTests", plan.Audit.SelectedTestClasses);
        Assert.Contains("Caller29", plan.Audit.SelectedTestClasses);
        Assert.DoesNotContain("Caller00", plan.Audit.SelectedTestClasses);
        Assert.DoesNotContain("Caller30", plan.Audit.SelectedTestClasses);
        Assert.Contains(plan.Audit.Reasons, reason => reason.Contains("30 optional files", StringComparison.Ordinal)
            && reason.Contains("12 deferred", StringComparison.Ordinal) && reason.Contains("580.2", StringComparison.Ordinal));
        for (var index = 0; index < 41; index++)
            Assert.Contains(plan.Audit.Reasons, reason => reason.Contains($"backend.Tests/Caller{index:D2}.cs", StringComparison.Ordinal)
                && reason.Contains(index is > 0 and <= 29 ? "selected" : "deferred", StringComparison.Ordinal));
        Assert.Equal(plan.Commands.Select(command => command.Command), replay.Commands.Select(command => command.Command));
        Assert.Equal(plan.Audit.Reasons, replay.Audit.Reasons);
        Assert.Equal(plan.Audit.Digest, replay.Audit.Digest);
    }

    [Fact]
    public void AGT_5785_impacted_tests_audit_replays_the_same_cut_the_planner_used_at_other_time_limits()
    {
        BackendRepository();
        const string path = "backend/DecisionContracts.cs";
        Write(path, "public class CommonType { }\npublic class RareType { }");
        Write("backend.Tests/SpecificTests.cs", TheorySource("SpecificTests", "RareType", 1));
        for (var index = 0; index < 41; index++)
            Write($"backend.Tests/Caller{index:D2}.cs",
                TheorySource($"Caller{index:D2}", "CommonType", index == 0 ? 200 : 100));

        var plan = FastScope([path]);
        var audit = plan.Audit.ImpactedTests;
        Assert.NotNull(audit);
        Assert.Equal(42, audit!.TotalMatchedFiles);
        Assert.Equal(42, audit.Files.Count);
        Assert.All(audit.Files, file => Assert.False(file.PartOfChange));
        // No partial classes in this fixture: every rank is unique and 1-based.
        Assert.Equal(Enumerable.Range(1, 42), audit.Files.Select(file => file.Order).Order());
        var specific = Assert.Single(audit.Files, file => file.Path == "backend.Tests/SpecificTests.cs");
        Assert.Equal(1, specific.Order);
        Assert.Equal(1, specific.Cases);
        Assert.Contains(specific.MatchedTypes, type => type.Type == "RareType" && type.TestFileCount == 1);
        Assert.Equal(10, audit.TimeLimitMinutes);
        Assert.Equal(580.2m, audit.SelectedSeconds);
        Assert.Equal(30, audit.SelectedFiles);
        Assert.Equal(0.2m, specific.EstimatedSeconds);
        Assert.Equal(40m, audit.Files.Single(file => file.Path.EndsWith("Caller00.cs", StringComparison.Ordinal)).EstimatedSeconds);
        Assert.Equal(plan.Audit.SelectedTestClasses.Order(StringComparer.Ordinal),
            audit.Files.Where(file => file.Selected == true).SelectMany(file => file.Classes).Order(StringComparer.Ordinal));

        var declared = BackendVerifyPlan();
        var reasons = new List<string>();
        var candidates = PerCardVerifyPlanner.DotNetReviewCandidates(_root, declared, [path],
            new DotNetReferenceSelection { Time = _clock }, reasons);

        foreach (var limitMinutes in new[] { 2, 5, 10, 20 })
        {
            var fromStoredAudit = DotNetReviewCut.Selected(audit.Files, limitMinutes);
            var fromPlanner = DotNetReviewBudget.Select(candidates, limitMinutes)
                .Selected.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(fromPlanner.Order(StringComparer.Ordinal), fromStoredAudit.Order(StringComparer.Ordinal));
        }

        // At the limit the review actually used, the replayed cut names exactly
        // the classes the review selected.
        var byPath = audit.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var atReviewLimit = DotNetReviewCut.Selected(audit.Files, audit.TimeLimitMinutes)
            .Select(selectedPath => byPath[selectedPath].Classes.Single());
        Assert.Equal(plan.Audit.SelectedTestClasses.Order(StringComparer.Ordinal),
            atReviewLimit.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Mandatory_only_change_still_has_an_impacted_tests_audit_with_its_own_row()
    {
        BackendRepository();
        const string path = "backend.Tests/FooTests.cs";
        Write(path, "namespace AgentStudio.Tests;\npublic sealed class FooTests\n{\n    [Fact]\n    public void Runs() { }\n}\n");

        // The change touches only the test file itself: nothing else in the suite names a
        // changed type, so the closest-first ranking has nothing to order — the audit must
        // still report the mandatory row rather than disappear entirely.
        var plan = FastScope([path]);
        var audit = plan.Audit.ImpactedTests;

        Assert.NotNull(audit);
        var row = Assert.Single(audit!.Files);
        Assert.True(row.PartOfChange);
        Assert.True(row.ChangedSource);
        Assert.True(row.Selected);
        Assert.Equal(path, row.Path);
        Assert.Equal(1, audit.TotalMatchedFiles);
    }

    [Fact]
    public void Partial_class_at_cap_stays_together_and_keeps_its_decision()
    {
        var parts = Enumerable.Range(1, 2).Select(i =>
            new DotNetReviewFile("Tests", $"Partial{i}.cs", ["Partial"], [], 400000) { Order = 1 }).ToArray();
        var mandatory = Enumerable.Range(1, 499).Select(i =>
            new DotNetReviewFile("Tests", $"Mandatory{i}.cs", [$"T{i}"], [], 200)).ToArray();
        DotNetFastReviewCandidates project = new("Tests", [], new Dictionary<string, string[]>(), [],
            new Dictionary<string, string[]>(), parts, new Dictionary<string, int>()) { MandatoryFiles = mandatory };
        var budget = DotNetReviewBudget.Select([project]);
        var planned = mandatory.Select(file => (file.Project, file.Classes.Single())).ToHashSet();
        var audit = PerCardVerifyPlanner.BuildImpactedTestsAudit([project], budget, planned, [])!;
        Assert.Equal(499, audit.Files.Count);
        Assert.Equal(501, audit.TotalMatchedFiles);
        Assert.Equal(499, audit.SelectedFiles);
        Assert.All(audit.Files, file => Assert.True(file.Selected));
    }

    [Theory]
    [InlineData(248, true, "597.8")]
    [InlineData(249, false, "600.2")]
    public void Fast_review_charges_nested_cases_to_the_outer_filter_at_their_own_rates(
        int inlineRows, bool selected, string seconds)
    {
        BackendRepository();
        const string path = "backend/Change.cs";
        Write(path, "public class Change { }");
        Write("backend.Tests/Container.cs", $$"""
            public class Container
            {
                public abstract class ServerBase
                {
                    private TestHostFactory _host = new();
                    [Fact] public void Inherited() { }
                }
                public class Hosted : ServerBase
                {
                    [Theory]{{string.Concat(Enumerable.Repeat("[InlineData(0)]", inlineRows))}}
                    public void Runs(int value) => _ = typeof(Change);
                }
                public class Local
                {
                    [Fact] public void Runs() { }
                }
            }
            """);

        var plan = FastScope([path]);

        Assert.Equal(selected, plan.Audit.SelectedTestClasses.Contains("Container"));
        var decision = selected ? "selected" : "deferred";
        Assert.Contains($"fast .NET review: {decision} backend.Tests/Container.cs (estimated {seconds} s)", plan.Audit.Reasons);
    }

    [Fact]
    public void Fast_review_skips_an_oversized_inherited_host_and_continues_to_an_exact_fit()
    {
        BackendRepository();
        const string path = "backend/Change.cs";
        Write(path, "public class Rare { }\npublic class Common { }");
        Write("backend.Tests/ServerBase.cs", "public abstract class ServerBase { private TestHostFactory _host = new(); }");
        Write("backend.Tests/Heavy.cs", TheorySource("Heavy", "Rare", 251, " : ServerBase"));
        for (var index = 0; index < 15; index++)
            Write($"backend.Tests/Small{index}.cs", TheorySource($"Small{index}", "Common", 200));
        Write("backend.Tests/CommonTests.cs", TheorySource("CommonTests", "Common", 10));

        var plan = FastScope([path]);

        Assert.DoesNotContain("Heavy", plan.Audit.SelectedTestClasses);
        Assert.Contains("CommonTests", plan.Audit.SelectedTestClasses);
        Assert.Equal(16, plan.Audit.SelectedTestClasses.Count);
        Assert.Contains(plan.Audit.Reasons, reason => reason.Contains("deferred", StringComparison.Ordinal)
            && reason.Contains("backend.Tests/Heavy.cs", StringComparison.Ordinal) && reason.Contains("602.4", StringComparison.Ordinal));
        Assert.Contains(plan.Audit.Reasons, reason => reason.Contains("600.0", StringComparison.Ordinal));
    }

    private static string TheorySource(string name, string reference, int rows, string bases = "")
        => $"public class {name}{bases}\n{{\n[Theory]{string.Concat(Enumerable.Repeat("[InlineData(0)]", rows))}\n"
            + $"public void Runs(int value) => _ = typeof({reference});\n}}";

    private StagedVerifyPlan FastScope(IReadOnlyList<string> paths, DotNetReferenceSelection? reference = null)
    {
        var declared = BackendVerifyPlan();
        var existing = TestSelectionPlanner.Plan(_root, declared, paths, null,
            PerCardVerifyPlanner.Lane, TestExecutionLevels.BuildOnly);
        return PerCardVerifyPlanner.WithDotNetReviewSelection(_root, declared, existing, paths,
            reference ?? new DotNetReferenceSelection { Time = _clock }, useBudgetedScope: true);
    }

    [Fact]
    public void Closure_CarriesAFixtureToTheTestClassThatUsesIt()
    {
        BackendRepository();
        Write("backend/FooService.cs", "namespace AgentStudio;\npublic sealed class FooService { }\n");
        Write("backend.Tests/FooFixture.cs", """
            namespace AgentStudio.Tests;
            internal sealed class FooFixture
            {
                public FooService Service { get; } = new();
            }
            """);
        Write("backend.Tests/QuxTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class QuxTests
            {
                [Fact]
                public void Uses() => _ = new FooFixture();
            }
            """);
        Unrelated("BarTests", "BazTests");

        var result = Plan(["backend/FooService.cs"]);

        Assert.Equal(["QuxTests"], result.Audit.SelectedTestClasses);
        Assert.DoesNotContain("FooFixture", DotNetTestCommand(result));
        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.Equal(2, audit.ClosureDepth);
        Assert.Equal(["backend.Tests/FooFixture.cs", "backend.Tests/QuxTests.cs"], audit.SelectedFiles);
    }

    [Fact]
    public void BaseClass_SelectsTheDerivedTestClassInAnotherFile()
    {
        BackendRepository();
        Write("backend/StoreService.cs", "namespace AgentStudio;\npublic sealed class StoreService { }\n");
        Write("backend.Tests/AbstractStoreTests.cs", """
            namespace AgentStudio.Tests;
            public abstract class AbstractStoreTests
            {
                [Fact]
                public void Stores() => _ = new StoreService();
            }
            """);
        Write("backend.Tests/JsonStoreTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class JsonStoreTests : AbstractStoreTests { }
            """);
        Unrelated("BarTests", "BazTests");

        var result = Plan(["backend/StoreService.cs"]);

        // The abstract base cannot run on its own; its facts run as the derived class.
        Assert.Equal(["JsonStoreTests"], result.Audit.SelectedTestClasses);
    }

    [Fact]
    public void NestedType_IsNotASeed()
    {
        BackendRepository();
        Write("backend/FooService.cs", """
            namespace AgentStudio;
            public sealed class FooService
            {
                public sealed record Options(int Limit);
            }
            """);
        Write("backend.Tests/FooServiceTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class FooServiceTests
            {
                private sealed record Options(string Name);

                [Fact]
                public void Runs() => _ = new FooService();
            }
            """);
        Write("backend.Tests/OptionsUserTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class OptionsUserTests
            {
                [Fact]
                public void Reads() => _ = new Options();
            }
            """);
        Unrelated("BarTests");

        var result = Plan(["backend/FooService.cs"]);

        Assert.Equal(["FooServiceTests"], result.Audit.SelectedTestClasses);
        Assert.DoesNotContain("Options", Assert.Single(result.Audit.ReferenceSelections).SeedTypes);
    }

    [Fact]
    public void ChangedAttribute_SelectsAFileThatUsesItsShortForm()
    {
        BackendRepository();
        Write("backend/FooAttribute.cs", """
            namespace AgentStudio;
            public sealed class FooAttribute : System.Attribute { }
            """);
        Write("backend.Tests/MarkedTests.cs", """
            namespace AgentStudio.Tests;
            [Foo]
            public sealed class MarkedTests
            {
                [Fact]
                public void Marked() { }
            }
            """);
        Unrelated("BarTests");

        var result = Plan(["backend/FooAttribute.cs"]);

        Assert.Equal(["MarkedTests"], result.Audit.SelectedTestClasses);
    }

    [Fact]
    public void ChangedFixture_RunsTheWholeTestProject()
    {
        BackendRepository();
        Write("backend.Tests/Fixtures/TempRepository.cs", """
            namespace AgentStudio.Tests;
            internal sealed class TempRepository { }
            """);
        Write("backend.Tests/UsesRepositoryTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class UsesRepositoryTests
            {
                [Fact]
                public void Uses() => _ = new TempRepository();
            }
            """);
        Unrelated("BarTests", "BazTests");

        var result = Plan(["backend.Tests/Fixtures/TempRepository.cs"]);

        Assert.Empty(result.Audit.SelectedTestClasses);
        Assert.Equal(WholeProjectCommand, DotNetTestCommand(result));
        Assert.Contains(result.Audit.ReferenceSelections, audit =>
            audit.FallbackReason?.Contains("shared test infrastructure changed", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("attribute")]
    [InlineData("element")]
    public void ProcessLevelReference_SelectsTheClassesThatStartTheProgram(string form)
    {
        var reference = form == "attribute"
            ? TaskServerProcessReference
            : """
              <ProjectReference Include="..\task-server\TaskServer.csproj">
                <ReferenceOutputAssembly>false</ReferenceOutputAssembly>
              </ProjectReference>
              """;
        TaskServerFixture(reference);

        var result = Plan(["task-server/LeaseStore.cs"]);

        // LeaseStoreTests names a type of the changed program, but the test
        // project cannot compile against it, so only the trait selects.
        Assert.Equal(
            "dotnet test \"backend.Tests/OrchestratorApi.Tests.csproj\" --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~ConnectorNegativeMatrixTests)\"",
            DotNetTestCommand(result));
        Assert.Equal(["ConnectorNegativeMatrixTests"], result.Audit.SelectedTestClasses);
        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.Null(audit.FallbackReason);
        Assert.Empty(audit.SeedTypes);
        Assert.Equal(
            ["process-level reference TaskServer: 1 class (ConnectorNegativeMatrixTests)"],
            audit.ProcessReferences);
        Assert.Equal(
            "work package: 1 of 4 test classes selected (1 files, closure depth 0); "
            + "process-level reference TaskServer: 1 class (ConnectorNegativeMatrixTests)",
            audit.Summary);
        Assert.Contains(audit.Summary, result.Audit.Reasons);
    }

    [Fact]
    public void CompiledTaskServerReference_SelectsTheConnectorProcessTest()
    {
        TaskServerFixture("""<ProjectReference Include="../task-server/TaskServer.csproj" Aliases="TaskServerAssembly" />""",
            connectorTrait: false);

        var result = Plan(["task-server/LeaseStore.cs"]);

        Assert.Contains("ConnectorNegativeMatrixTests", result.Audit.SelectedTestClasses);
        Assert.Contains("FullyQualifiedName~ConnectorNegativeMatrixTests", DotNetTestCommand(result));
        Assert.Equal(["compiled TaskServer process launch: ConnectorNegativeMatrixTests"],
            Assert.Single(result.Audit.ReferenceSelections).ProcessReferences);
    }

    /// <summary>
    /// AGT-4750: after the split an area test project takes the Task Server
    /// reference from backend.Tests/Directory.Build.props and declares
    /// ConnectorNegativeMatrixTests under its own name.
    /// </summary>
    [Fact]
    public void SplitAreaProjectWithSharedReferences_SelectsTheConnectorProcessTest()
    {
        const string area = "backend.Tests/Operations/OrchestratorApi.Operations.Tests.csproj";
        Write("backend/OrchestratorApi.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("task-server/TaskServer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        Write("task-server/LeaseStore.cs", "namespace AgentStudio.TaskServer;\npublic sealed class LeaseStore { }\n");
        Write("backend.Tests/Directory.Build.props", """
            <Project>
              <ItemGroup>
                <ProjectReference Include="$(MSBuildThisFileDirectory)..\backend\OrchestratorApi.csproj" />
                <ProjectReference Include="$(MSBuildThisFileDirectory)..\task-server\TaskServer.csproj" Aliases="TaskServerAssembly" />
              </ItemGroup>
            </Project>
            """);
        Write(area, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        foreach (var name in new[] { "ConnectorNegativeMatrixTests", "BarTests", "BazTests" })
        {
            Write($"backend.Tests/Operations/{name}.cs",
                $"namespace AgentStudio.Tests;\npublic sealed class {name}\n{{\n    [Fact]\n    public void Runs() {{ }}\n}}\n");
        }
        var verify = new VerifyPlan([
            new(VerifyEcosystem.Custom, VerifyCommandKind.Test, "",
                $"dotnet test {area} --no-build --filter Category!=MachineBound"),
        ], VerifyPlan.SourceProjectDefinition);

        var result = TestSelectionPlanner.Plan(_root, verify, ["task-server/LeaseStore.cs"], policy: null,
            "remote-review", TestExecutionLevels.WorkPackage, new DotNetReferenceSelection { Time = _clock });

        Assert.Equal(["ConnectorNegativeMatrixTests"], result.Audit.SelectedTestClasses);
        Assert.StartsWith($"dotnet test \"{area}\"", DotNetTestCommand(result));
    }

    [Fact]
    public void ProcessLevelAndProductionDiff_SelectsTheUnionOfTraitAndReferenceSelection()
    {
        TaskServerFixture(TaskServerProcessReference);
        Write("backend/Features/Foo/FooService.cs", "namespace AgentStudio.Foo;\npublic sealed class FooService { }\n");
        Write("backend.Tests/FooServiceTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class FooServiceTests { [Fact] public void Runs() => _ = new FooService(); }
            """);
        Unrelated("QuxTests", "QuuxTests");

        var result = Plan(["backend/Features/Foo/FooService.cs", "task-server/LeaseStore.cs"]);

        Assert.Equal(
            "dotnet test \"backend.Tests/OrchestratorApi.Tests.csproj\" --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~ConnectorNegativeMatrixTests"
            + "|FullyQualifiedName~FooServiceTests)\"",
            DotNetTestCommand(result));
        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.Equal(["FooService"], audit.SeedTypes);
        Assert.Equal(
            ["backend.Tests/ConnectorNegativeMatrixTests.cs", "backend.Tests/FooServiceTests.cs"],
            audit.SelectedFiles);
        Assert.EndsWith(
            "by reference to 1 changed types in 1 files; "
            + "process-level reference TaskServer: 1 class (ConnectorNegativeMatrixTests)",
            audit.Summary);
    }

    [Fact]
    public void ProcessLevelReference_KeepsNonMachineBoundTraitClassesOfTheChangedProjectOnly()
    {
        TaskServerFixture(TaskServerProcessReference
            + """<ProjectReference Include="../studio-bff/StudioBff.csproj" ReferenceOutputAssembly="false" />""");
        Write("studio-bff/StudioBff.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("backend.Tests/TaskServerTopologyTests.cs", """
            namespace AgentStudio.Tests;
            [Trait("Category", "MachineBound")]
            [Trait("ProcessReference", "TaskServer")]
            public sealed class TaskServerTopologyTests { [Fact] public void Starts() { } }
            """);
        Write("backend.Tests/BffProcessTests.cs", """
            namespace AgentStudio.Tests;
            [Trait("ProcessReference", "StudioBff")]
            public sealed class BffProcessTests { [Fact] public void Starts() { } }
            """);
        Unrelated("QuxTests", "QuuxTests", "CorgeTests");

        var result = Plan(["task-server/LeaseStore.cs"]);

        Assert.Equal(["ConnectorNegativeMatrixTests"], result.Audit.SelectedTestClasses);
        Assert.Equal(
            ["process-level reference TaskServer: 1 class (ConnectorNegativeMatrixTests), "
                + "1 MachineBound dropped (TaskServerTopologyTests)"],
            Assert.Single(result.Audit.ReferenceSelections).ProcessReferences);
    }

    [Fact]
    public void ProcessLevelReference_WithOnlyMachineBoundTraitClassesGetsNoCommand()
    {
        TaskServerFixture(TaskServerProcessReference, connectorMachineBound: true);

        var result = Plan(["task-server/LeaseStore.cs"]);

        Assert.DoesNotContain(result.Commands, command => command.Command.StartsWith("dotnet test", StringComparison.Ordinal));
        var unselected = Assert.Single(result.Audit.Candidates, candidate => candidate.Command.Command == WholeProjectCommand);
        Assert.DoesNotContain(unselected.Id, result.Audit.SelectedCandidateIds);
        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.Equal(
            "process-level reference TaskServer: only MachineBound classes (ConnectorNegativeMatrixTests); no command",
            audit.FallbackReason);
        Assert.Contains($"{Project}: {audit.FallbackReason}", result.Audit.Reasons);
    }

    [Fact]
    public void BackendOnlyDiff_GivesTaskServerTestsNoCommandAndNamesTheReason()
    {
        FooServiceFixture();
        Write("task-server/TaskServer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(TaskServerTests, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\task-server\TaskServer.csproj" />
                <ProjectReference Include="..\backend\OrchestratorApi.csproj" ReferenceOutputAssembly="false" />
              </ItemGroup>
            </Project>
            """);
        Write("task-server.Tests/ScenarioTests.cs", """
            namespace TaskServer.Tests;
            [Trait("Category", "MachineBound")]
            [Trait("ProcessReference", "OrchestratorApi")]
            public sealed class ScenarioTests { [Fact] public void Boots() { } }
            """);
        Write("task-server.Tests/StoreTests.cs", """
            namespace TaskServer.Tests;
            public sealed class StoreTests { [Fact] public void Stores() { } }
            """);

        var result = Plan(["backend/Features/Foo/FooService.cs"]);

        Assert.Equal(
            "dotnet test \"backend.Tests/OrchestratorApi.Tests.csproj\" --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~FooServiceTests)\"",
            DotNetTestCommand(result));
        var audit = Assert.Single(result.Audit.ReferenceSelections, item => item.TestProject == TaskServerTests);
        Assert.Equal(
            "process-level reference OrchestratorApi: only MachineBound classes (ScenarioTests); no command",
            audit.FallbackReason);
        Assert.Contains(
            $"{TaskServerTests}: process-level reference OrchestratorApi: only MachineBound classes "
                + "(ScenarioTests); no command",
            result.Audit.Reasons);
        Assert.Contains(result.Audit.Candidates, candidate =>
            candidate.Command.Command.StartsWith($"dotnet test \"{TaskServerTests}\"", StringComparison.Ordinal)
            && candidate.Reasons.Count == 0);
    }

    [Fact]
    public void ProcessLevelReference_WithoutATraitClassGetsNoCommand()
    {
        BackendRepository(TaskServerProcessReference);
        Write("task-server/TaskServer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Unrelated("BarTests", "BazTests");

        var result = Plan(["task-server/Program.cs"]);

        Assert.DoesNotContain(result.Commands, command => command.Command.StartsWith("dotnet test", StringComparison.Ordinal));
        Assert.Equal(
            "process-level reference TaskServer: no test class carries "
                + "[Trait(\"ProcessReference\", \"TaskServer\")]; no command",
            Assert.Single(result.Audit.ReferenceSelections).FallbackReason);
    }

    [Fact]
    public void CombinedSelectionAboveHalfOfTheClasses_KeepsTheWholeProject()
    {
        TaskServerFixture(TaskServerProcessReference);
        Write("backend/Features/Foo/FooService.cs", "namespace AgentStudio.Foo;\npublic sealed class FooService { }\n");
        Write("backend.Tests/FooServiceTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class FooServiceTests { [Fact] public void Runs() => _ = new FooService(); }
            """);
        foreach (var name in new[] { "SecondProcessTests", "ThirdProcessTests" })
        {
            Write($"backend.Tests/{name}.cs", $$"""
                namespace AgentStudio.Tests;
                [Trait("ProcessReference", "TaskServer")]
                public sealed class {{name}} { [Fact] public void Starts() { } }
                """);
        }

        var result = Plan(["backend/Features/Foo/FooService.cs", "task-server/LeaseStore.cs"]);

        // Each part alone stays under half of the seven classes; together they do not.
        AssertWholeProject(result, "4 of 7 test classes selected, more than half of the project");
        Assert.Equal(
            ["process-level reference TaskServer: 3 classes "
                + "(ConnectorNegativeMatrixTests, SecondProcessTests, ThirdProcessTests)"],
            Assert.Single(result.Audit.ReferenceSelections).ProcessReferences);
    }

    [Fact]
    public void WithoutTheParameter_AProcessLevelChangeStillRunsTheWholeProject()
    {
        TaskServerFixture(TaskServerProcessReference);

        var result = TestSelectionPlanner.Plan(
            _root, BackendVerifyPlan(), ["task-server/LeaseStore.cs"], policy: null,
            "remote-review", TestExecutionLevels.WorkPackage);

        Assert.Equal(WholeProjectCommand, DotNetTestCommand(result));
        Assert.Empty(result.Audit.SelectedTestClasses);
        Assert.Empty(result.Audit.ReferenceSelections);
    }

    [Fact]
    public void Guard_FlagsAClassThatStartsAProcessLevelProgramWithoutTheTrait()
    {
        TaskServerFixture(TaskServerProcessReference);
        Write("backend.Tests/DirectLaunchTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class DirectLaunchTests
            {
                [Fact]
                public void Starts() => BuiltProcessLauncher.StartBuilt(".", "task-server", "task-server.dll");
            }
            """);
        Write("backend.Tests/ServerHarness.cs", """
            namespace AgentStudio.Tests;
            internal sealed class ServerHarness
            {
                public static object Start() => StartBuilt(".", "task-server", "task-server.dll");
            }
            """);
        Write("backend.Tests/HelperLaunchTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class HelperLaunchTests { [Fact] public void Starts() => ServerHarness.Start(); }
            """);
        Write("backend.Tests/UnnamedLaunchTests.cs", """
            namespace AgentStudio.Tests;
            [Trait("ProcessReference", "TaskServer")]
            public sealed class UnnamedLaunchTests
            {
                [Fact]
                public void Starts() => BuiltProcessLauncher.StartBuilt(".", "task-server", AssemblyFromSettings());
            }
            """);

        var violations = ProcessReferenceTraitGuard.Check(_root, Project);

        Assert.Equal(
            [
                "backend.Tests/DirectLaunchTests.cs: DirectLaunchTests starts task-server.dll without "
                    + "[Trait(\"ProcessReference\", \"TaskServer\")]",
                "backend.Tests/HelperLaunchTests.cs: HelperLaunchTests starts task-server.dll without "
                    + "[Trait(\"ProcessReference\", \"TaskServer\")]",
                "backend.Tests/UnnamedLaunchTests.cs: UnnamedLaunchTests calls BuiltProcessLauncher.StartBuilt "
                    + "but names no output assembly literal, so its ProcessReference trait cannot be checked",
            ],
            violations);
    }

    [Fact]
    public void Guard_FlagsATraitForAProjectWithoutAProcessLevelReference()
    {
        TaskServerFixture(TaskServerProcessReference);
        Write("backend.Tests/StaleTraitTests.cs", """
            namespace AgentStudio.Tests;
            [Trait("ProcessReference", "StudioBff")]
            [Trait("ProcessReference", "OrchestratorApi")]
            public sealed class StaleTraitTests { [Fact] public void Runs() { } }
            """);

        var violations = ProcessReferenceTraitGuard.Check(_root, Project);

        Assert.Equal(
            [
                "backend.Tests/StaleTraitTests.cs: StaleTraitTests carries a stale "
                    + "[Trait(\"ProcessReference\", \"OrchestratorApi\")]; backend.Tests/OrchestratorApi.Tests.csproj "
                    + "does not reference that project with ReferenceOutputAssembly=\"false\"",
                "backend.Tests/StaleTraitTests.cs: StaleTraitTests carries a stale "
                    + "[Trait(\"ProcessReference\", \"StudioBff\")]; backend.Tests/OrchestratorApi.Tests.csproj "
                    + "does not reference that project with ReferenceOutputAssembly=\"false\"",
            ],
            violations);
    }

    [Fact]
    public void Guard_AcceptsATraitedLauncherAndAnOrdinaryReferenceLaunch()
    {
        TaskServerFixture(TaskServerProcessReference);
        // The test project compiles against the backend, so starting its
        // output needs no trait: the reference selection already reaches it.
        Write("backend.Tests/BackendProcessTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class BackendProcessTests
            {
                [Fact]
                public void Starts() => BuiltProcessLauncher.StartBuilt(".", "backend", "OrchestratorApi.dll");
            }
            """);

        Assert.Empty(ProcessReferenceTraitGuard.Check(_root, Project));
    }

    [Fact]
    public void ChangedProjectFile_KeepsTheWholeProject()
    {
        FooServiceFixture();

        AssertWholeProject(
            Plan(["backend/OrchestratorApi.csproj", "backend/Features/Foo/FooService.cs"]),
            "non-C# input changed: backend/OrchestratorApi.csproj");
    }

    [Fact]
    public void ChangedNonCSharpTestInput_KeepsTheWholeProject()
    {
        FooServiceFixture();
        Write("backend.Tests/Fixtures/sample.json", "{}");

        AssertWholeProject(
            Plan(["backend.Tests/Fixtures/sample.json"]),
            "non-C# input changed: backend.Tests/Fixtures/sample.json");
    }

    [Fact]
    public void RepositoryBuildInput_KeepsTheWholeProject()
    {
        FooServiceFixture();
        Write("Directory.Build.props", "<Project />");

        AssertWholeProject(
            Plan(["Directory.Build.props", "backend/Features/Foo/FooService.cs"]),
            "repository-level build input changed: Directory.Build.props");
    }

    [Theory]
    [InlineData("backend/Host/EndpointMapping.cs")]
    [InlineData("backend/Program.cs")]
    public void CompositionRoot_KeepsTheWholeProject(string path)
    {
        FooServiceFixture();
        Write(path, "namespace AgentStudio.Host;\npublic static class EndpointMapping { }\n");

        AssertWholeProject(Plan([path]), $"composition root changed: {path}");
    }

    [Fact]
    public void ChangedFileWithoutTopLevelType_KeepsTheWholeProject()
    {
        FooServiceFixture();
        Write("backend/GlobalUsings.cs", "global using System.Text;\n");

        AssertWholeProject(
            Plan(["backend/GlobalUsings.cs"]),
            "changed file declares no top-level type: backend/GlobalUsings.cs");
    }

    [Fact]
    public void DeletedFile_KeepsTheWholeProject()
    {
        FooServiceFixture();

        var result = Plan(
            ["backend/Features/Foo/Removed.cs"],
            Overlay(new Dictionary<string, string?> { ["backend/Features/Foo/Removed.cs"] = null }));

        AssertWholeProject(result, "changed file was deleted: backend/Features/Foo/Removed.cs");
    }

    [Fact]
    public void SelectionAboveHalfOfTheClasses_KeepsTheWholeProject()
    {
        BackendRepository();
        Write("backend/FooService.cs", "namespace AgentStudio;\npublic sealed class FooService { }\n");
        Write("backend.Tests/FirstTests.cs", "public sealed class FirstTests { FooService _s = new(); }\n");
        Write("backend.Tests/SecondTests.cs", "public sealed class SecondTests { FooService _s = new(); }\n");
        Unrelated("BarTests");

        var result = Plan(["backend/FooService.cs"]);

        AssertWholeProject(result, "2 of 3 test classes selected, more than half of the project");
        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.Equal(["FooService"], audit.SeedTypes);
    }

    [Fact]
    public void FilterAbove16Kilobytes_KeepsTheWholeProject()
    {
        BackendRepository();
        Write("backend/FooService.cs", "namespace AgentStudio;\npublic sealed class FooService { }\n");
        var referencing = new StringBuilder("namespace AgentStudio.Tests;\n");
        var unrelated = new StringBuilder("namespace AgentStudio.Tests;\n");
        for (var index = 0; index < 400; index++)
        {
            referencing.Append($"public sealed class ReferencingTheChangedServiceNumber{index:000}Tests ")
                .Append("{ FooService _s = new(); }\n");
            unrelated.Append($"public sealed class UnrelatedNumber{index:000}Tests {{ }}\n");
        }
        unrelated.Append("public sealed class UnrelatedLastTests { }\n");
        Write("backend.Tests/Referencing.cs", referencing.ToString());
        Write("backend.Tests/Unrelated.cs", unrelated.ToString());

        var result = Plan(["backend/FooService.cs"]);

        AssertWholeProject(result, "filter of 400 classes is");
        Assert.Contains("above 16384", Assert.Single(result.Audit.ReferenceSelections).FallbackReason);
    }

    [Fact]
    public void EmptySelection_GetsNoCommandAndNamesTheReason()
    {
        BackendRepository();
        Write("backend/RunnerReleaseIdentity.cs", "namespace AgentStudio;\ninternal static class RunnerReleaseIdentity { }\n");
        Unrelated("BarTests", "BazTests");

        var result = Plan(["backend/RunnerReleaseIdentity.cs"]);

        Assert.DoesNotContain(result.Commands, command => command.Command.StartsWith("dotnet test", StringComparison.Ordinal));
        var unselected = Assert.Single(result.Audit.Candidates, candidate => candidate.Command.Command == WholeProjectCommand);
        Assert.DoesNotContain(unselected.Id, result.Audit.SelectedCandidateIds);
        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.Equal(
            "no test class references the changed types; the batch gate runs the full suite",
            audit.FallbackReason);
        Assert.Contains(result.Audit.Reasons, reason =>
            reason == "backend.Tests/OrchestratorApi.Tests.csproj: no test class references the changed types; "
                + "the batch gate runs the full suite");
    }

    [Fact]
    public void Overlay_SuppliesFilesThatExistOnlyInTheDelivery()
    {
        BackendRepository();
        Unrelated("BarTests", "BazTests");
        var reads = new List<IReadOnlyList<string>>();
        var overlay = new DotNetReferenceSelection
        {
            Overlay = paths =>
            {
                reads.Add(paths);
                return new DotNetSourceOverlay(new Dictionary<string, string?>
                {
                    ["backend/NewService.cs"] = "namespace AgentStudio;\npublic sealed class NewService { }\n",
                    ["backend.Tests/Services/NewServiceTests.cs"] = """
                        namespace AgentStudio.Tests;
                        public sealed class NewServiceTests { [Fact] public void Runs() => _ = new NewService(); }
                        """,
                });
            },
            Time = _clock,
        };

        var result = Plan(["backend/NewService.cs", "backend.Tests/Services/NewServiceTests.cs"], overlay);

        Assert.Equal(["NewServiceTests"], result.Audit.SelectedTestClasses);
        var read = Assert.Single(reads);
        Assert.Equal(["backend.Tests/Services/NewServiceTests.cs", "backend/NewService.cs"], read);
        Assert.Contains("NewService", Assert.Single(result.Audit.ReferenceSelections).SeedTypes);
    }

    [Fact]
    public void OverlayReadFailure_KeepsTheWholeProject()
    {
        FooServiceFixture();

        var thrown = Plan(["backend/Features/Foo/FooService.cs"], new DotNetReferenceSelection
        {
            Overlay = _ => throw new InvalidOperationException("cat-file died"),
            Time = _clock,
        });
        var reported = Plan(["backend/Features/Foo/FooService.cs"],
            Overlay(failure: "output exceeds the cap"));

        AssertWholeProject(thrown, "delivery overlay could not be read: cat-file died");
        AssertWholeProject(reported, "delivery overlay could not be read: output exceeds the cap");
    }

    [Fact]
    public void MixedDiff_SelectsTheUnionOfBothSelections()
    {
        FooServiceFixture();
        Write("backend.Tests/Gate/GateTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class GateTests { [Fact] public void Runs() { } }
            """);
        Write("backend.Tests/Gate/GateSiblingTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class GateSiblingTests { [Fact] public void Runs() { } }
            """);
        Unrelated("FirstTests", "SecondTests", "ThirdTests");

        var result = Plan(["backend.Tests/Gate/GateTests.cs", "backend/Features/Foo/FooService.cs"]);

        Assert.Equal(["FooServiceTests", "GateSiblingTests", "GateTests"], result.Audit.SelectedTestClasses);
    }

    [Fact]
    public void Memo_BuildsTheIndexOncePerTestProject()
    {
        FooServiceFixture();
        var memo = new Dictionary<string, DotNetTestIndex>(StringComparer.Ordinal);
        var builds = 0;
        var selection = new DotNetReferenceSelection
        {
            IndexMemo = (project, build) =>
            {
                if (memo.TryGetValue(project, out var hit)) return hit;
                builds++;
                return memo[project] = build();
            },
            Time = _clock,
        };

        var first = Plan(["backend/Features/Foo/FooService.cs"], selection);
        var second = Plan(["backend/Features/Foo/FooService.cs"], selection);

        Assert.Equal(1, builds);
        Assert.Equal(first.Audit.SelectedTestClasses, second.Audit.SelectedTestClasses);
        Assert.Equal([Project], memo.Keys);
    }

    [Fact]
    public void Audit_RecordsTheSelectionLineAndThePlanBuildTime()
    {
        FooServiceFixture();
        var selection = new DotNetReferenceSelection
        {
            Overlay = paths =>
            {
                _clock.Advance(TimeSpan.FromMilliseconds(250));
                return new DotNetSourceOverlay(paths.ToDictionary(
                    path => path,
                    path => (string?)File.ReadAllText(Path.Combine(_root, path))));
            },
            Time = _clock,
        };

        var result = Plan(["backend/Features/Foo/FooService.cs"], selection);

        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.Equal(
            "work package: 1 of 2 test classes selected (1 files, closure depth 1) "
            + "by reference to 1 changed types in 1 files",
            audit.Summary);
        Assert.Equal(["FooService"], audit.SeedTypes);
        Assert.Equal(["backend/Features/Foo/FooService.cs"], audit.SeedFiles);
        Assert.Equal(2, audit.TotalClasses);
        Assert.Null(audit.FallbackReason);
        Assert.Equal(TimeSpan.FromMilliseconds(250), result.Audit.PlanBuildTime);
        Assert.Contains("reference selection plan built in 250 ms", result.Audit.Reasons);
        Assert.Contains(audit.Summary, result.Audit.Reasons);
        Assert.Contains(result.Audit.Candidates, candidate =>
            candidate.TestClasses.SequenceEqual(["FooServiceTests"])
            && candidate.Reasons.Contains(audit.Summary));
    }

    [Fact]
    public void WithoutTheParameter_TheWholeProjectStillRuns()
    {
        FooServiceFixture();

        var result = TestSelectionPlanner.Plan(
            _root, BackendVerifyPlan(), ["backend/Features/Foo/FooService.cs"], policy: null,
            "remote-review", TestExecutionLevels.WorkPackage);

        Assert.Equal(WholeProjectCommand, DotNetTestCommand(result));
        Assert.Empty(result.Audit.SelectedTestClasses);
        Assert.Empty(result.Audit.ReferenceSelections);
        Assert.Null(result.Audit.PlanBuildTime);
    }

    [Fact]
    public void FullLevel_IgnoresTheParameter()
    {
        FooServiceFixture();

        var result = TestSelectionPlanner.Plan(
            _root, BackendVerifyPlan(), ["backend/Features/Foo/FooService.cs"], policy: null,
            "remote-review", TestExecutionLevels.Full, new DotNetReferenceSelection { Time = _clock });

        Assert.Contains(result.Commands, command =>
            command.Command == "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound");
        Assert.Empty(result.Audit.SelectedTestClasses);
    }

    [Fact]
    public void Scanner_FindsTopLevelTypesAndTestClasses()
    {
        var file = DotNetSourceScanner.Scan("backend.Tests/Sample.cs", """
            namespace AgentStudio.Tests;
            public sealed partial class GateFlakyRerunPolicyTests { }
            internal sealed record Probe(int Value);
            public readonly record struct Point(int X);
            internal interface IClock { }
            public enum Mode { A }
            public sealed class Behavior
            {
                [SkippableFact]
                public void Runs() { var hex = 0x1F; }

                private sealed class Nested { }
            }
            public static class Helpers { }
            """);

        Assert.Equal(
            ["GateFlakyRerunPolicyTests", "Probe", "Point", "IClock", "Mode", "Behavior", "Helpers"],
            file.DeclaredTypes);
        Assert.Equal(["GateFlakyRerunPolicyTests", "Behavior"], file.TestClasses);
        Assert.DoesNotContain("x1F", file.Tokens);
        Assert.Contains("Nested", file.Tokens);
    }

    private StagedVerifyPlan Plan(IReadOnlyList<string> changedFiles, DotNetReferenceSelection? selection = null)
        => TestSelectionPlanner.Plan(
            _root, BackendVerifyPlan(), changedFiles, policy: null,
            "remote-review", TestExecutionLevels.WorkPackage,
            selection ?? new DotNetReferenceSelection { Time = _clock });

    private DotNetReferenceSelection Overlay(
        IReadOnlyDictionary<string, string?>? files = null,
        string? failure = null)
        => new()
        {
            Overlay = _ => new DotNetSourceOverlay(files ?? new Dictionary<string, string?>(), failure),
            Time = _clock,
        };

    private static string DotNetTestCommand(StagedVerifyPlan result)
        => Assert.Single(result.Commands, command =>
            command.Command.StartsWith("dotnet test", StringComparison.Ordinal)).Command;

    private static void AssertWholeProject(StagedVerifyPlan result, string reason)
    {
        Assert.Equal(WholeProjectCommand, DotNetTestCommand(result));
        Assert.Empty(result.Audit.SelectedTestClasses);
        var audit = Assert.Single(result.Audit.ReferenceSelections);
        Assert.NotNull(audit.FallbackReason);
        Assert.StartsWith(reason, audit.FallbackReason);
        Assert.Contains(result.Audit.Reasons, line =>
            line.Contains(reason, StringComparison.Ordinal) && line.Contains(Project, StringComparison.Ordinal));
    }

    /// <summary>
    /// The OrchestratorApi.Tests shape of AGT-3108: a process-level reference
    /// to task-server, the one class that starts it, a class that names a
    /// task-server type anyway, and two unrelated classes.
    /// </summary>
    private void TaskServerFixture(string reference, bool connectorMachineBound = false,
        bool connectorTrait = true)
    {
        BackendRepository(reference);
        Write("task-server/TaskServer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><AssemblyName>task-server</AssemblyName></PropertyGroup>
            </Project>
            """);
        Write("task-server/LeaseStore.cs", "namespace AgentStudio.TaskServer;\npublic sealed class LeaseStore { }\n");
        var machineBound = connectorMachineBound ? "[Trait(\"Category\", \"MachineBound\")]\n" : "";
        var processTrait = connectorTrait ? "[Trait(\"ProcessReference\", \"TaskServer\")]\n" : "";
        Write("backend.Tests/ConnectorNegativeMatrixTests.cs", $$"""
            namespace AgentStudio.Tests;
            [Collection("serial")]
            {{machineBound}}{{processTrait}}
            public sealed class ConnectorNegativeMatrixTests
            {
                [Fact]
                public void Starts() => BuiltProcessLauncher.StartBuilt(".", "task-server", "task-server.dll");
            }
            """);
        Write("backend.Tests/LeaseStoreTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class LeaseStoreTests { [Fact] public void Runs() => _ = new LeaseStore(); }
            """);
        Unrelated("BarTests", "BazTests");
    }

    private void FooServiceFixture()
    {
        BackendRepository();
        Write("backend/Features/Foo/FooService.cs", """
            namespace AgentStudio.Foo;
            public sealed class FooService
            {
                public sealed record Options(int Limit);
            }
            """);
        Write("backend.Tests/FooServiceTests.cs", """
            namespace AgentStudio.Tests;
            public sealed class FooServiceTests
            {
                [Fact]
                public void Runs() => _ = new FooService();
            }
            """);
        Unrelated("BarTests");
    }

    private void Unrelated(params string[] classes)
    {
        foreach (var name in classes)
        {
            Write($"backend.Tests/{name}.cs",
                $"namespace AgentStudio.Tests;\npublic sealed class {name}\n{{\n    [Fact]\n    public void Runs() {{ }}\n}}\n");
        }
    }

    private void BackendRepository(string extraReference = "")
    {
        Write("backend/OrchestratorApi.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(Project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\backend\OrchestratorApi.csproj" />
                {extraReference}
              </ItemGroup>
            </Project>
            """);
    }

    private static VerifyPlan BackendVerifyPlan()
        => new([
            new(VerifyEcosystem.Custom, VerifyCommandKind.Build, "", "dotnet build agent-taskboard.sln --no-restore"),
            new(VerifyEcosystem.Custom, VerifyCommandKind.Test, "",
                "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound"),
        ], VerifyPlan.SourceProjectDefinition);

    private void Write(string relativePath, string contents)
    {
        var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }
}
