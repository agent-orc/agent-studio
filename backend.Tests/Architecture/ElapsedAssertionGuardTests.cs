using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentStudio.Tests.Architecture;

public sealed class ElapsedAssertionGuardTests
{
    private const string BaselinePath = "backend.Tests/Architecture/Fixtures/elapsed-assertion-baseline.txt";

    [Fact]
    [Trait("Category", "Guard")]
    public void Routine_backend_tests_do_not_add_elapsed_time_pass_conditions()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var baseline = File.ReadLines(Path.Combine(root, BaselinePath))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split(' ', 2))
            .ToDictionary(parts => parts[1], parts => int.Parse(parts[0]), StringComparer.Ordinal);
        var trees = CSharpSourceScanner.SourceFiles(root, "backend.Tests")
            .Select(path => CSharpSyntaxTree.ParseText(CSharpSourceScanner.Read(path),
                path: CSharpSourceScanner.Relative(root, path)));
        var findings = FindElapsedAssertions(trees)
            .GroupBy(finding => finding.Test)
            .ToDictionary(group => group.Key, group => group.Select(finding => finding.Line).ToArray());
        var violations = findings.Where(pair => pair.Value.Length > baseline.GetValueOrDefault(pair.Key))
            .Select(pair => $"{pair.Value.Length} {pair.Key} (lines {string.Join(", ", pair.Value)})")
            .Concat(baseline.Where(pair => (findings.GetValueOrDefault(pair.Key)?.Length ?? 0) < pair.Value)
                .Select(pair => $"Shrink the baseline for {pair.Key} to {findings.GetValueOrDefault(pair.Key)?.Length ?? 0}."))
            .ToArray();

        Assert.True(violations.Length == 0,
            "Use a completion signal with a bounded wait, or mark an intentional latency measurement MachineBound.\n  "
            + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));")]
    [InlineData("var measured = clock.ElapsedMilliseconds; var fast = measured < baseline / 2; Assert.True(fast);")]
    [InlineData("Assert.True(narrow.DurationMs < full.DurationMs);")]
    [InlineData("Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.Zero, limit);")]
    [InlineData("Assert.All(reads, read => Assert.True(read.ElapsedMs < limit));")]
    public void Rejects_raw_and_relative_elapsed_assertions(string statement)
    {
        var tree = ParseFixture($$"""
            public class RoutineTests
            {
                [Fact]
                public void Read() { {{statement}} }
            }
            """);

        Assert.Equal("Fixture.cs::RoutineTests.Read", Assert.Single(FindElapsedAssertions([tree])).Test);
    }

    [Fact]
    public void Allows_diagnostics_hang_guards_and_machine_bound_tests()
    {
        var tree = ParseFixture("""
            using System.Diagnostics;
            public class MixedTests
            {
                private const string Machine = "MachineBound";

                [Fact]
                public async Task Read()
                {
                    var clock = Stopwatch.StartNew();
                    await completion.Task.WaitAsync(TimeSpan.FromMinutes(1));
                    Assert.True(signal.Wait(TimeSpan.FromMinutes(1)));
                    Assert.True(result.Ok, $"Read took {clock.ElapsedMilliseconds} ms");
                    output.WriteLine($"Read took {clock.ElapsedMilliseconds} ms");
                    Assert.Equal(expected, fakeClock.GetElapsedTime(start));
                    Assert.Equal(1200, syntheticReceipt.DurationMs);
                    Assert.True(syntheticReceipt.DurationMs >= 0);
                }

                [Fact, Trait("Category", Machine)]
                public void Benchmark() => Assert.True(clock.Elapsed < limit);
            }

            [Trait("Category", "MachineBound")]
            public class BenchmarkBase { }

            public class BenchmarkTests : BenchmarkBase
            {
                [Theory]
                public void Benchmark() => Assert.True(clock.Elapsed < limit);
            }
            """);

        Assert.Empty(FindElapsedAssertions([tree]));
    }

    private static SyntaxTree ParseFixture(string source) => CSharpSyntaxTree.ParseText(
        "using Xunit;\nusing System;\nusing System.Threading.Tasks;\n" + source, path: "Fixture.cs");

    private sealed record Finding(string Test, int Line);

    private static IEnumerable<Finding> FindElapsedAssertions(IEnumerable<SyntaxTree> trees)
    {
        // Bind declarations and attributes only. The test bodies are inspected as syntax,
        // so the guard does not need to reference the product or resolve fixture helpers.
        var references = new[]
            {
                typeof(object).Assembly, typeof(FactAttribute).Assembly, typeof(TraitAttribute).Assembly,
                typeof(SkippableFactAttribute).Assembly, System.Reflection.Assembly.Load("System.Runtime"),
                System.Reflection.Assembly.Load("netstandard"),
            }
            .Select(assembly => assembly.Location).Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("ElapsedAssertionScan", trees, references);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var source = tree.GetText().ToString();
            if (!source.Contains("Elapsed", StringComparison.Ordinal)
                && !source.Contains("DurationMs", StringComparison.Ordinal)
                && !source.Contains("GetTimestamp", StringComparison.Ordinal))
                continue;

            foreach (var method in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var assertions = FindTimingConditions(method).ToArray();
                if (assertions.Length == 0
                    || compilation.GetSemanticModel(tree).GetDeclaredSymbol(method) is not { } symbol
                    || !IsTest(symbol) || IsMachineBound(symbol))
                    continue;

                var test = $"{tree.FilePath}::{symbol.ContainingType.ToDisplayString()}.{symbol.Name}";
                foreach (var assertion in assertions)
                    yield return new Finding(test, tree.GetLineSpan(assertion.Span).StartLinePosition.Line + 1);
            }
        }
    }

    private static bool IsTest(IMethodSymbol method)
    {
        foreach (var attribute in method.GetAttributes())
        for (var type = attribute.AttributeClass; type is not null; type = type.BaseType)
        {
            if (type.ToDisplayString() == "Xunit.FactAttribute")
                return true;
        }
        return false;
    }

    private static bool IsMachineBound(IMethodSymbol method)
    {
        for (var member = method; member is not null; member = member.OverriddenMethod)
        {
            if (HasMachineBoundTrait(member)) return true;
        }
        for (var type = method.ContainingType; type is not null; type = type.BaseType)
        {
            if (HasMachineBoundTrait(type)) return true;
        }
        return HasMachineBoundTrait(method.ContainingAssembly);

        static bool HasMachineBoundTrait(ISymbol symbol) => symbol.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString() == "Xunit.TraitAttribute"
            && attribute.ConstructorArguments is [{ Value: "Category" }, { Value: "MachineBound" }]);
    }

    private static IEnumerable<InvocationExpressionSyntax> FindTimingConditions(MethodDeclarationSyntax method)
    {
        var values = method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Where(variable => variable.Initializer is not null)
            .Select(variable => (Name: variable.Identifier.ValueText, Value: variable.Initializer!.Value))
            .Concat(method.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                .Where(assignment => assignment.Left is IdentifierNameSyntax)
                .Select(assignment => (Name: ((IdentifierNameSyntax)assignment.Left).Identifier.ValueText,
                    Value: assignment.Right)))
            .ToLookup(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);

        foreach (var assertion in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (assertion.Expression is not MemberAccessExpressionSyntax access
                || access.Expression is not (IdentifierNameSyntax { Identifier.ValueText: "Assert" }
                    or MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Assert" }
                    or AliasQualifiedNameSyntax { Name.Identifier.ValueText: "Assert" }))
                continue;

            var argumentCount = access.Name.Identifier.ValueText switch
            {
                "True" or "False" => 1,
                "Equal" or "NotEqual" => 2,
                "InRange" or "NotInRange" => 3,
                _ => 0,
            };
            var checkDuration = access.Name.Identifier.ValueText is "InRange" or "NotInRange";
            if (assertion.ArgumentList.Arguments
                .Where(argument => argument.NameColon?.Name.Identifier.ValueText != "userMessage")
                .Take(argumentCount)
                .Any(argument => UsesTiming(argument.Expression, checkDuration, [])))
                yield return assertion;
        }

        bool UsesTiming(SyntaxNode node, bool checkDuration, HashSet<string> expanding)
        {
            if (node is InterpolatedStringExpressionSyntax) return false;
            if (node is MemberAccessExpressionSyntax member)
            {
                var name = member.Name.Identifier.ValueText;
                if (name is "Elapsed" or "ElapsedMs" or "ElapsedMilliseconds" or "ElapsedTicks")
                    return true;
                if (name is "GetElapsedTime" or "GetTimestamp"
                    && member.Expression is (IdentifierNameSyntax { Identifier.ValueText: "Stopwatch" }
                        or MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Stopwatch" }))
                    return true;
                if (name == "DurationMs") return checkDuration;
            }
            if (node is IdentifierNameSyntax identifier
                && (identifier.Parent is not MemberAccessExpressionSyntax access || access.Name != identifier))
            {
                var name = identifier.Identifier.ValueText;
                if (!expanding.Add(name)) return false;
                var timed = values[name].Any(value => UsesTiming(value, checkDuration, expanding));
                expanding.Remove(name);
                if (timed) return true;
            }
            if (node is BinaryExpressionSyntax comparison && comparison.Kind() is
                SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression)
            {
                // Receipt durations are data, so a nonnegative invariant is routine.
                checkDuration |= !IsZero(comparison.Left) && !IsZero(comparison.Right);
            }
            return node.ChildNodes().Any(child => UsesTiming(child, checkDuration, expanding));
        }

        static bool IsZero(ExpressionSyntax expression)
            => expression is LiteralExpressionSyntax literal && literal.Token.ValueText == "0";
    }
}
