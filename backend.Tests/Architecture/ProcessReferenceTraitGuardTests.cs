using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// AGT-3108: the deferred Remote Review plan selects the test classes that
/// start a changed process-level program by their <c>ProcessReference</c>
/// trait. A missing trait would let a change to that program skip its only
/// process test; a stale one would select a class for nothing. The rules live
/// in <see cref="ProcessReferenceTraitGuard"/>; its failure fixtures are in
/// <see cref="DotNetReferenceSelectionTests"/>.
/// </summary>
public sealed class ProcessReferenceTraitGuardTests
{
    [Fact]
    [Trait("Category", "Guard")]
    public void New_backend_process_proofs_declare_their_machine_boundary()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var project = Path.Combine(root, "backend.Tests", "OrchestratorApi.Tests.csproj");
        var baseline = File.ReadLines(Path.Combine(root, "backend.Tests", "Architecture", "Fixtures", "machine-bound-process-baseline.txt"))
            .Where(line => line.Length > 0 && !line.StartsWith('#')).ToHashSet(StringComparer.Ordinal);
        var actual = MachineBoundProcessGuard.FindRoutineProcessTests(ProcessReferenceTraitGuard.ReadSources(root, project));
        var added = actual.Except(baseline, StringComparer.Ordinal).ToArray();
        var resolved = baseline.Except(actual, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        Assert.True(added.Length == 0 && resolved.Length == 0,
            "Add a method-level MachineBound trait or replace the real boundary with a deterministic fixture:\n"
            + string.Join("\n", added) + "\nRemove resolved entries from machine-bound-process-baseline.txt:\n"
            + string.Join("\n", resolved));
    }

    [Fact]
    public void Machine_boundary_follows_helpers_without_flagging_in_memory_tests()
    {
        var violations = MachineBoundProcessGuard.FindRoutineProcessTests(
            [
                ("Harness.cs", """
                    namespace Fixtures;
                    internal static class Harness
                    {
                        public static void Start() => Launch();
                        private static void Launch() => Process.Start("git");
                        public static void Listen() => builder.UseKestrel();
                        public static void InMemory() => builder.UseTestServer();
                    }
                    internal interface IFixture
                    {
                        void Start() => Harness.Start();
                    }
                    internal interface IDerivedFixture : IFixture;
                    internal sealed class DerivedFixture : IDerivedFixture;
                    """),
                ("ProofTests.cs", """
                    namespace Fixtures;
                    public sealed partial class ProofTests
                    {
                        [Fact] public void UntaggedProcess() => Harness.Start();
                        [Fact] public void UntaggedListener() => Harness.Listen();
                        [Fact] public void UntaggedInterfaceProcess()
                        {
                            IDerivedFixture fixture = new DerivedFixture();
                            fixture.Start();
                        }
                        [Theory, Trait("Category", "MachineBound")]
                        public void TaggedProcess() => Harness.Start();
                        [Fact] public void InMemory() => Harness.InMemory();
                        [Fact] public void SourceText() => Assert.Contains("git", "Process.Start(\"git\")");
                        // [Fact] public void Comment() => Harness.Start();
                    }
                    [Trait("Category", "MachineBound")]
                    public abstract class MachineProof;
                    public sealed class InheritedProofTests : MachineProof
                    {
                        [Fact] public void TaggedListener() => Harness.Listen();
                    }
                    """),
            ]);
        Assert.Equal([
            "Fixtures.ProofTests.UntaggedInterfaceProcess",
            "Fixtures.ProofTests.UntaggedListener",
            "Fixtures.ProofTests.UntaggedProcess",
        ], violations);
    }

    [Fact]
    public void Machine_boundary_follows_an_instance_returned_by_a_factory()
    {
        var violations = MachineBoundProcessGuard.FindRoutineProcessTests(
            [
                ("Fixture.cs", """
                    using System.Diagnostics;

                    namespace Fixtures;
                    internal sealed class ProcessFixture
                    {
                        public static ProcessFixture Create() => new();
                        public void Start() => Process.Start("git");
                        public void InMemory() { }
                    }
                    """),
                ("ProofTests.cs", """
                    using Fixtures;

                    namespace Proofs;
                    public sealed class ProofTests
                    {
                        [Fact] public void UntaggedProcess()
                        {
                            var fixture = ProcessFixture.Create();
                            fixture.Start();
                        }

                        [Fact] public void UntaggedInlineProcess() => ProcessFixture.Create().Start();

                        [Fact] public void InMemory()
                        {
                            var fixture = ProcessFixture.Create();
                            fixture.InMemory();
                        }

                        [Fact] public void InlineInMemory() => ProcessFixture.Create().InMemory();

                        [Fact] public void UntaggedConditionalProcess() => ProcessFixture.Create()?.Start();

                        [Fact, Trait("Category", "MachineBound")]
                        public void TaggedProcess() => ProcessFixture.Create().Start();

                        [Fact] public void UntaggedCallsTaggedTest() => TaggedProcess();
                    }
                    """),
            ]);
        Assert.Equal([
            "Proofs.ProofTests.UntaggedCallsTaggedTest",
            "Proofs.ProofTests.UntaggedConditionalProcess",
            "Proofs.ProofTests.UntaggedInlineProcess",
            "Proofs.ProofTests.UntaggedProcess",
        ], violations);
    }

    [Fact]
    public void Machine_boundary_follows_fixture_properties_and_target_typed_processes()
    {
        var violations = MachineBoundProcessGuard.FindRoutineProcessTests(
            [
                ("Fixture.cs", """
                    using System.Diagnostics;

                    namespace Fixtures;
                    internal sealed class ProcessFixture
                    {
                        public void Start() => Process.Start("git");
                        public void InMemory() { }
                    }
                    internal sealed class Host
                    {
                        public ProcessFixture Fixture { get; } = new();
                        public string Output { get { Process.Start("git"); return ""; } }
                    }
                    """),
                ("ProofTests.cs", """
                    using System.Diagnostics;
                    using Fixtures;

                    namespace Proofs;
                    public sealed class ProofTests
                    {
                        private ProcessFixture Fixture { get; } = new();
                        private Host Host { get; } = new();
                        [Fact] public void UntaggedPropertyProcess() => Fixture.Start();
                        [Fact] public void UntaggedNestedPropertyProcess() => Host.Fixture.Start();
                        [Fact] public void UntaggedGetterProcess() => _ = new Host().Output;
                        [Fact] public void UntaggedTargetTypedProcess()
                        {
                            Process process = new();
                            process.Start();
                        }
                        [Fact] public void InMemory() => Host.Fixture.InMemory();
                    }
                    """),
            ]);
        Assert.Equal([
            "Proofs.ProofTests.UntaggedGetterProcess",
            "Proofs.ProofTests.UntaggedNestedPropertyProcess",
            "Proofs.ProofTests.UntaggedPropertyProcess",
            "Proofs.ProofTests.UntaggedTargetTypedProcess",
        ], violations);
    }

    [Fact]
    public void Machine_boundary_inherits_only_from_the_resolved_base_class()
    {
        var violations = MachineBoundProcessGuard.FindRoutineProcessTests(
            [
                ("MachineProof.cs", """
                    namespace Machine;
                    [Trait("Category", "MachineBound")]
                    public abstract class Proof;
                    """),
                ("RoutineProof.cs", """
                    namespace Routine;
                    public abstract class Proof;
                    """),
                ("ProofTests.cs", """
                    using System.Diagnostics;
                    using Routine;
                    using MachineProof = Machine.Proof;

                    namespace Proofs;
                    public sealed class RoutineTests : Proof
                    {
                        [Fact] public void UntaggedProcess() => Process.Start("git");
                    }

                    public sealed class MachineTests : MachineProof
                    {
                        [Fact] public void TaggedProcess() => Process.Start("git");
                    }
                    """),
            ]);
        Assert.Equal(["Proofs.RoutineTests.UntaggedProcess"], violations);
    }

    [Fact]
    public void Machine_boundary_follows_the_bound_overload_and_using_static_helpers()
    {
        var violations = MachineBoundProcessGuard.FindRoutineProcessTests(
            [
                ("Harness.cs", """
                    using System.Diagnostics;
                    namespace Fixtures;
                    internal static class Harness
                    {
                        public static void Run(string program) => Process.Start(program);
                        public static void Run(int value) { }
                    }
                    """),
                ("ProofTests.cs", """
                    using static Fixtures.Harness;
                    namespace Proofs;
                    public sealed class ProofTests
                    {
                        [Fact] public void UntaggedStaticImport() => Run("git");
                        [Fact] public void DeterministicOverload() => Run(1);
                        [Fact] public void QualifiedDeterministicOverload() => Fixtures.Harness.Run(1);
                    }

                    public sealed class LocalProofTests
                    {
                        private static void Run(string program) => Fixtures.Harness.Run(program);

                        [Fact] public void DeterministicLocalOverload()
                        {
                            Run(1);
                            static void Run(int value) { }
                        }

                        [Fact] public void UntaggedLocalProof() => Run("git");
                    }
                    """),
            ]);
        Assert.Equal([
            "Proofs.LocalProofTests.UntaggedLocalProof",
            "Proofs.ProofTests.UntaggedStaticImport",
        ], violations);
    }

    [Fact]
    public void Machine_boundary_follows_helpers_that_call_each_other()
    {
        var violations = MachineBoundProcessGuard.FindRoutineProcessTests(
            [
                ("Harness.cs", """
                    using System.Diagnostics;
                    namespace Fixtures;
                    internal static class Harness
                    {
                        public static void Ping(int depth) => Pong(depth - 1);
                        public static void Pong(int depth)
                        {
                            if (depth > 0) Ping(depth);
                            else Process.Start("git");
                        }
                        public static void QuietPing(int depth) => QuietPong(depth - 1);
                        public static void QuietPong(int depth)
                        {
                            if (depth > 0) QuietPing(depth);
                        }
                    }
                    """),
                ("ProofTests.cs", """
                    using Fixtures;
                    namespace Proofs;
                    public sealed class ProofTests
                    {
                        [Fact] public void UntaggedPing() => Harness.Ping(2);
                        [Fact] public void UntaggedPong() => Harness.Pong(2);
                        [Fact] public void InMemoryPing() => Harness.QuietPing(2);
                        [Fact] public void InMemoryPong() => Harness.QuietPong(2);
                    }
                    """),
            ]);
        Assert.Equal([
            "Proofs.ProofTests.UntaggedPing",
            "Proofs.ProofTests.UntaggedPong",
        ], violations);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_process_test_names_the_program_it_starts()
    {
        var root = CSharpSourceScanner.RepoRoot();
        // backend.Tests holds one project per area once it is split (AGT-4750).
        var testProjects = Directory.EnumerateDirectories(root)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj",
                Path.GetFileName(directory) == "backend.Tests" ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
            .Where(TestSelectionPlanner.IsTestProject)
            .Select(project => Path.GetRelativePath(root, project).Replace('\\', '/'))
            .Where(project => !project.Split('/').Any(segment => segment is "bin" or "obj"))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Contains(testProjects, project => project.StartsWith("backend.Tests/", StringComparison.Ordinal));
        Assert.Contains("task-server.Tests/TaskServer.Tests.csproj", testProjects);

        var violations = testProjects
            .SelectMany(project => ProcessReferenceTraitGuard.Check(root, project))
            .ToList();

        Assert.True(
            violations.Count == 0,
            "A test class that starts the built output of a ReferenceOutputAssembly=\"false\" project "
            + "carries [Trait(\"ProcessReference\", \"<ProjectFileName>\")], and only for such a project:\n  "
            + string.Join("\n  ", violations));
    }
}
