using System.Text.RegularExpressions;
using AgentStudio.Security;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// A pattern for provider keys must not match inside a word (AGT-5682). Eight
/// backend files each held a copy without a left boundary, and the status of a
/// card named the page <c>task-class-routing</c> as
/// <c>ta[omitted: secret]</c>. New code uses <see cref="CredentialPattern"/>.
/// </summary>
[Trait("Category", "Guard")]
public sealed partial class CredentialPatternGuardTests
{
    /// <summary>Every project whose code runs in an installation.</summary>
    private static readonly string[] ProductionFolders =
    [
        "backend", "runner", "contracts", "orchestration-decisions", "orchestrator-engine", "task-server",
        "cli-hosting", "gate-slots", "retention", "studio-bff", "operations-agent", "operations-server",
        "setup", "update-service", "demo-replay-runner", "companion",
    ];

    /// <summary>
    /// Its one key pattern is the <c>grep</c> of a shell script that reads the
    /// token the CLI has just printed. It hides nothing.
    /// </summary>
    private const string SignInScript = "backend/Features/Management/ClaudeSignIn.cs";
    private const string TokenExtraction = """token=$(grep -Eo 'sk-ant-[A-Za-z0-9_-]{10,}' "$out_tmp" | tail -n1)""";

    [Fact]
    public void Provider_key_patterns_have_a_left_boundary()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var patterns = 0;
        var violations = new List<string>();
        foreach (var folder in ProductionFolders)
        {
            var files = CSharpSourceScanner.SourceFiles(root, folder).ToList();
            Assert.True(files.Count > 0, $"{folder} holds no C# source; correct the folder list of this guard.");
            foreach (var file in files)
            {
                var source = CSharpSourceScanner.Read(file);
                if (!PossibleKeyWithClass().IsMatch(source)) continue;
                var name = CSharpSourceScanner.Relative(root, file);
                var found = KeyPatterns(source, name);
                patterns += found.Count;
                violations.AddRange(found.Where(pattern => !pattern.Bounded)
                    .Select(pattern => $"{name}:{pattern.Line}"));
            }
        }

        Assert.True(patterns > 0, "The guard found no provider key pattern at all, not even CredentialPattern.");
        Assert.True(violations.Count == 0,
            "This pattern matches a provider key inside a word such as task-class-routing. Use "
            + "AgentStudio.Security.CredentialPattern, or put (?<![A-Za-z0-9_-]) before the key part:\n  "
            + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("""new Regex(@"(?i)(?:sk-[a-z0-9_-]{12,}|gh[opusr]_[a-z0-9_]{12,})")""", false)]
    [InlineData("""new Regex("sk-[A-Za-z0-9]{20,}")""", false)]
    [InlineData("""new Regex(@"sk-ant-[A-Za-z0-9_\-]+")""", false)]
    [InlineData("""new Regex(@"sk-(?:proj-|svcacct-)?\w{20,}")""", false)]
    [InlineData("""new Regex(@"(?i)(?:sk-[a-z0-9_-]{12,}" + @"|bearer\s+\S+)")""", false)]
    [InlineData("""new Regex($@"(?:{Other}|sk-[a-z0-9_-]{{12,}})")""", false)]
    [InlineData("""new Regex(Start + @"sk-[a-z0-9_-]{12,})")""", false)]
    [InlineData("""new Regex(@"(?<![A-Za-z0-9_-])sk-[a-z0-9_-]{12,}")""", true)]
    [InlineData("""new Regex(@"(?<![A-Za-z0-9])(?:AKIA[0-9A-Z]{16}|sk-(?:proj-)?[A-Za-z0-9_-]{32,})")""", true)]
    [InlineData("""new Regex(@"\b(?:sk-[A-Za-z0-9_\-]{6,}|[A-Za-z0-9_\-]{40,})\b")""", true)]
    public void The_guard_judges_a_pattern_by_what_it_matches(string expression, bool bounded)
        => Assert.Equal(bounded, Assert.Single(KeyPatterns($"class C {{ object _ = {expression}; }}")).Bounded);

    [Theory]
    [InlineData("""text.Replace("sk-", "")""")]
    [InlineData("""text + "sk-ant-[REDACTED]" """)]
    [InlineData("""text.Contains("task-server")""")]
    [InlineData("""text /* sk-[a-z0-9_-]{12,} */""")]
    public void The_guard_ignores_text_that_is_no_key_pattern(string expression)
        => Assert.Empty(KeyPatterns($"class C {{ object _ = {expression}; }}"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_the_sign_in_token_extraction_is_exempt(bool extractionFirst)
    {
        var script = CSharpSourceScanner.Read(Path.Combine(CSharpSourceScanner.RepoRoot(), SignInScript));
        Assert.False(Assert.Single(KeyPatterns(script)).Bounded);
        const string copy = """class C { string pattern = @"sk-[a-z0-9_-]{12,}"; }""";
        var source = extractionFirst ? script + "\n" + copy : copy + "\n" + script;
        var violation = Assert.Single(KeyPatterns(source, SignInScript));
        Assert.False(violation.Bounded);
        Assert.Equal(copy, source.Split('\n')[violation.Line - 1]);
    }

    private sealed record KeyPattern(int Line, bool Bounded);

    /// <summary>The string expressions of the source that match a provider key when used as a pattern.</summary>
    private static List<KeyPattern> KeyPatterns(string source, string? name = null)
    {
        var found = new List<KeyPattern>();
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var node in root.DescendantNodes(node => !IsText(node)).Where(IsText))
        {
            var text = Text(node);
            if (name == SignInScript)
                text = text.Replace(TokenExtraction, string.Empty, StringComparison.Ordinal);
            if (!KeyWithClass().IsMatch(text)) continue;
            if (Judge(text) is not { } bounded) continue;
            found.Add(new(node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, bounded));
        }
        return found;
    }

    private static bool? Judge(string pattern)
    {
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(5)); }
        catch (ArgumentException)
        {
            // Part of a pattern that is put together elsewhere: only a boundary
            // directly before the key counts.
            return KeyWithClass().Matches(pattern).All(match =>
                BoundaryAtEnd().IsMatch(pattern[..match.Index]));
        }
        var body = string.Concat(Enumerable.Repeat("a1b2c3d4", 6));
        var keys = new[] { "", "ant-oat01-", "proj-", "svcacct-" }.Select(kind => "sk-" + kind + body)
            .Where(key => regex.Match(key) is { Success: true, Index: 0 }).ToList();
        if (keys.Count == 0) return null;
        return keys.All(key => regex.Matches("ta" + key).All(match => match.Index != 2));
    }

    private static bool IsText(SyntaxNode node) => node switch
    {
        LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.StringLiteralExpression),
        InterpolatedStringExpressionSyntax => true,
        BinaryExpressionSyntax sum => sum.IsKind(SyntaxKind.AddExpression)
            && (IsText(sum.Left) || IsText(sum.Right)),
        _ => false,
    };

    /// <summary>The value of a string expression; the parts that only the compiler knows stay empty.</summary>
    private static string Text(SyntaxNode node) => node switch
    {
        LiteralExpressionSyntax literal => literal.Token.ValueText,
        InterpolatedStringExpressionSyntax interpolated => string.Concat(interpolated.Contents
            .OfType<InterpolatedStringTextSyntax>().Select(part => part.TextToken.ValueText)),
        BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression) => Text(sum.Left) + Text(sum.Right),
        _ => string.Empty,
    };

    /// <summary>A key prefix followed by a character class or a group.</summary>
    [GeneratedRegex(@"sk-(?:[a-z0-9]+-)*(?:\[|\(|\\[wSd]|\.[*+{])", RegexOptions.IgnoreCase)]
    private static partial Regex KeyWithClass();

    /// <summary>The same in source text, where a backslash can be doubled; it saves parsing every file that names a task.</summary>
    [GeneratedRegex(@"sk-(?:[a-z0-9]+-)*[\[(\\.]", RegexOptions.IgnoreCase)]
    private static partial Regex PossibleKeyWithClass();

    [GeneratedRegex(@"(?:\(\?<!\[[^\]]+\]\)|\\b)(?:\(\?:)?\z")]
    private static partial Regex BoundaryAtEnd();
}
