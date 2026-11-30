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
                    """),
                ("ProofTests.cs", """
                    namespace Fixtures;
                    public sealed partial class ProofTests
                    {
                        [Fact] public void UntaggedProcess() => Harness.Start();
                        [Fact] public void UntaggedListener() => Harness.Listen();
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
        Assert.Equal(["Fixtures.ProofTests.UntaggedListener", "Fixtures.ProofTests.UntaggedProcess"], violations);
    }

    [Fact]
    public void Every_process_test_names_the_program_it_starts()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var testProjects = Directory.EnumerateDirectories(root)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly))
            .Where(TestSelectionPlanner.IsTestProject)
            .Select(project => Path.GetRelativePath(root, project).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Contains("backend.Tests/OrchestratorApi.Tests.csproj", testProjects);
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
