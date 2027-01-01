using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// Keeps forced garbage collections out of the big backend test process
/// (AGT-5706). A forced collection stops every thread until the whole heap is
/// marked. A full run holds more than 10 GB, so one test that collects twice
/// per attempt stopped all others for longer than their 30 second waits, while
/// the child processes they waited for kept running. Tests that need a
/// collection live in <c>backend.Isolated.Tests</c>, a process with a small
/// heap. Classes with a <c>MachineBound</c> test may collect: the gate never
/// runs those tests next to others.
/// </summary>
public sealed class ForcedCollectionGuardTests
{
    private static readonly string[] SharedProcessSources = ["backend.Tests", "testsupport"];

    [Fact]
    [Trait("Category", "Guard")]
    public void Backend_tests_do_not_stop_the_shared_test_process_with_a_forced_collection()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var violations = SharedProcessSources
            .SelectMany(folder => CSharpSourceScanner.SourceFiles(root, folder))
            .SelectMany(file => ForcedCollections(CSharpSourceScanner.Read(file))
                .Select(found => $"{CSharpSourceScanner.Relative(root, file)}:{found}"))
            .ToArray();

        Assert.True(violations.Length == 0,
            "A forced collection stops every test of the process; move the test to backend.Isolated.Tests:\n  "
            + string.Join("\n  ", violations));
    }

    [Fact]
    public void Guard_flags_every_form_of_a_forced_collection_and_accepts_the_rest()
    {
        const string fixture = """
            public class LeakTests
            {
                [Fact]
                public void Collects()
                {
                    GC.Collect();
                    System.GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    GC.WaitForPendingFinalizers();
                    GC.GetTotalMemory(true);
                    GC.GetTotalMemory(forceFullCollection: true);
                }

                [Fact]
                public void Reads()
                {
                    GC.KeepAlive("GC.Collect()"); // GC.Collect();
                    GC.GetTotalMemory(false);
                    GC.CollectionCount(2);
                }
            }

            public class SoakTests
            {
                [Fact]
                [Trait("Category", "MachineBound")]
                public void Soaks() => Settle();

                private static void Settle() => GC.Collect();
            }
            """;

        Assert.Equal(
            ["6: GC.Collect", "7: GC.Collect", "8: GC.WaitForPendingFinalizers", "9: GC.GetTotalMemory", "10: GC.GetTotalMemory"],
            ForcedCollections(fixture));
    }

    private static IReadOnlyList<string> ForcedCollections(string source)
    {
        if (!source.Contains("GC.", StringComparison.Ordinal)) return [];
        return CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(ForcesCollection)
            .Where(call => !call.Ancestors().OfType<TypeDeclarationSyntax>().Any(HasMachineBoundTest))
            .Select(call => $"{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: GC.{Method(call)}")
            .ToArray();
    }

    private static bool ForcesCollection(InvocationExpressionSyntax call)
        => call.Expression is MemberAccessExpressionSyntax access
           && access.Expression.ToString().Split('.')[^1] == "GC"
           && (Method(call) is "Collect" or "WaitForPendingFinalizers"
               || Method(call) == "GetTotalMemory"
               && !call.ArgumentList.Arguments[0].Expression.IsKind(SyntaxKind.FalseLiteralExpression));

    private static string Method(InvocationExpressionSyntax call)
        => ((MemberAccessExpressionSyntax)call.Expression).Name.Identifier.Text;

    private static bool HasMachineBoundTest(TypeDeclarationSyntax type)
        => type.AttributeLists.Concat(type.Members.SelectMany(member => member.AttributeLists))
            .SelectMany(list => list.Attributes)
            .Any(attribute => attribute.Name.ToString() == "Trait"
                              && attribute.ArgumentList?.Arguments.ToString() == "\"Category\", \"MachineBound\"");
}
