using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Review;

/// <summary>Values of <see cref="CardTestFile.Kind"/>.</summary>
public static class CardTestKinds
{
    public const string Server = "server";
    public const string Interface = "interface";
    public const string Browser = "browser";
    public const string Scripts = "scripts";
}

/// <summary>One declared test: its name as written and the 1-based line that holds the name.</summary>
internal sealed record TestDeclaration(string Name, int Line);

/// <summary>
/// Reads the tests a source file declares (AGT-5863): xUnit facts and theories,
/// <c>it</c> and <c>test</c> calls of TypeScript and JavaScript, and Python
/// <c>def test_</c> functions. Text inside comments and strings never counts.
/// A theory is one test, however many cases it has. Pure.
/// </summary>
internal static class TestDeclarations
{
    private static readonly string[] ScriptSuffixes =
        [".test.mjs", ".spec.mjs", ".test.js", ".spec.js", ".test.cjs", ".spec.cjs"];

    /// <summary>The kind of a path that can declare tests, or null for every other file.</summary>
    internal static string? KindOf(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (name.EndsWith(".py", StringComparison.Ordinal))
            return name.StartsWith("test_", StringComparison.Ordinal) || name.EndsWith("_test.py", StringComparison.Ordinal)
                || name.EndsWith(".test.py", StringComparison.Ordinal) ? CardTestKinds.Scripts : null;
        if (ScriptSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.Ordinal))) return CardTestKinds.Scripts;
        if (name.EndsWith(".spec.ts", StringComparison.Ordinal) || name.EndsWith(".test.ts", StringComparison.Ordinal))
            return path.StartsWith("e2e/", StringComparison.Ordinal) || path.Contains("/e2e/", StringComparison.Ordinal)
                ? CardTestKinds.Browser : CardTestKinds.Interface;
        return name.EndsWith(".cs", StringComparison.Ordinal) && CodeQualityMetrics.RepositoryFiles.IsTestFile(path)
            ? CardTestKinds.Server : null;
    }

    /// <summary>
    /// True when the name alone says the file holds tests. A test project also
    /// has fixtures and helpers, which count only when they declare a test.
    /// </summary>
    internal static bool IsNamedTestFile(string path)
        => !path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith("Tests.cs", StringComparison.Ordinal);

    internal static IReadOnlyList<TestDeclaration> Read(string path, string content)
        => path.EndsWith(".cs", StringComparison.Ordinal) ? CSharp(content)
            : path.EndsWith(".py", StringComparison.Ordinal) ? Python(content)
            : new ScriptTestReader(content).Read();

    private static List<TestDeclaration> CSharp(string content)
    {
        var tree = CSharpSyntaxTree.ParseText(content);
        return tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.AttributeLists.SelectMany(list => list.Attributes).Any(IsTestAttribute))
            .Select(method => new TestDeclaration(method.Identifier.ValueText,
                tree.GetLineSpan(method.Identifier.Span).StartLinePosition.Line + 1))
            .ToList();
    }

    /// <summary><c>Fact</c>, <c>Theory</c> and attributes derived from them by name, such as <c>SkippableFact</c>.</summary>
    private static bool IsTestAttribute(AttributeSyntax attribute)
    {
        var name = attribute.Name is QualifiedNameSyntax qualified ? qualified.Right.Identifier.ValueText : attribute.Name.ToString();
        if (name.EndsWith("Attribute", StringComparison.Ordinal)) name = name[..^"Attribute".Length];
        return name.EndsWith("Fact", StringComparison.Ordinal) || name.EndsWith("Theory", StringComparison.Ordinal);
    }

    private static List<TestDeclaration> Python(string content)
    {
        var tests = new List<TestDeclaration>();
        var line = 1;
        var lineStart = true;
        for (var i = 0; i < content.Length;)
        {
            if (lineStart && PythonTest(content, i) is { } name) tests.Add(new TestDeclaration(name, line));
            lineStart = false;
            var c = content[i];
            if (c == '\n')
            {
                line++;
                lineStart = true;
                i++;
            }
            else if (c == '#')
            {
                while (i < content.Length && content[i] != '\n') i++;
            }
            else if (c is '"' or '\'')
            {
                var end = PythonStringEnd(content, i);
                for (; i < end; i++) if (content[i] == '\n') line++;
            }
            else i++;
        }
        return tests;
    }

    private static string? PythonTest(string content, int start)
    {
        var end = content.IndexOf('\n', start);
        var words = content[start..(end < 0 ? content.Length : end)].TrimStart();
        if (words.StartsWith("async ", StringComparison.Ordinal)) words = words["async ".Length..].TrimStart();
        if (!words.StartsWith("def ", StringComparison.Ordinal)) return null;
        words = words["def ".Length..].TrimStart();
        var open = words.IndexOf('(');
        var name = open < 0 ? "" : words[..open].TrimEnd();
        return name.StartsWith("test_", StringComparison.Ordinal) ? name : null;
    }

    private static int PythonStringEnd(string content, int start)
    {
        var quote = content[start];
        var triple = content.AsSpan(start).StartsWith([quote, quote, quote]);
        for (var i = start + (triple ? 3 : 1); i < content.Length; i++)
        {
            if (content[i] == '\\') { i++; continue; }
            if (!triple && content[i] == '\n') return i;
            if (content[i] != quote) continue;
            if (!triple) return i + 1;
            if (content.AsSpan(i).StartsWith([quote, quote, quote])) return i + 3;
        }
        return content.Length;
    }
}

/// <summary>Finds <c>it(...)</c> and <c>test(...)</c> calls with a small lexer that skips comments, strings, templates and regular expressions.</summary>
internal sealed class ScriptTestReader(string text)
{
    /// <summary>Modifiers that still declare a test; any other member (<c>describe</c>, <c>use</c>, <c>step</c>) does not.</summary>
    private static readonly HashSet<string> Modifiers = new(StringComparer.Ordinal)
        { "only", "skip", "fixme", "fails", "fail", "concurrent", "sequential", "todo", "each", "for" };

    private static readonly HashSet<string> BeforeRegex = new(StringComparer.Ordinal)
        { "return", "typeof", "case", "in", "of", "void", "delete", "await", "yield", "do", "else" };

    internal IReadOnlyList<TestDeclaration> Read()
    {
        var tests = new List<TestDeclaration>();
        var previous = "";
        for (var i = 0; i < text.Length;)
        {
            if (IsNameStart(text[i]) && previous != "." && previous != "function")
            {
                var end = NameEnd(i);
                if (text[i..end] is "it" or "test" && Declaration(end) is { } found)
                {
                    tests.Add(new TestDeclaration(found.Name, 1 + text.AsSpan(0, found.At).Count('\n')));
                    i = found.At;
                    previous = "(";
                    continue;
                }
            }
            i = Next(i, ref previous);
        }
        return tests;
    }

    /// <summary>The title of the call that starts after <c>it</c> or <c>test</c>, or null when it declares no test.</summary>
    private (string Name, int At)? Declaration(int i)
    {
        var titleMustBeText = false;
        i = SkipBlank(i);
        while (i < text.Length && text[i] == '.')
        {
            i = SkipBlank(i + 1);
            var end = NameEnd(i);
            var modifier = text[i..end];
            if (!Modifiers.Contains(modifier)) return null;
            // test.skip(condition, 'reason') inside a body is no declaration.
            titleMustBeText |= modifier is "skip" or "fixme" or "fail";
            i = SkipBlank(end);
            if (modifier is not ("each" or "for")) continue;
            if (i < text.Length && text[i] == '<') i = SkipBlank(GenericEnd(i));
            if (i >= text.Length || text[i] is not ('(' or '`')) return null;
            var table = ".";
            i = SkipBlank(text[i] == '(' ? Balanced(i) : Next(i, ref table));
        }
        if (i >= text.Length || text[i] != '(') return null;
        i = SkipBlank(i + 1);
        if (i >= text.Length || text[i] == ')') return null;
        var at = i;
        if (text[i] is '\'' or '"' or '`') return (Title(i), at);
        if (titleMustBeText) return null;
        // A title from a variable keeps its expression; a call without a second argument is no test.
        var previous = "(";
        while (i < text.Length && text[i] is not (',' or ')')) i = text[i] is '(' or '[' or '{' ? Balanced(i) : Next(i, ref previous);
        return i < text.Length && text[i] == ',' ? (text[at..i].Trim(), at) : null;
    }

    /// <summary>A literal title, joined with the literals added to it.</summary>
    private string Title(int i)
    {
        var title = new StringBuilder();
        while (true)
        {
            var previous = "(";
            var end = Next(i, ref previous);
            var body = text[(i + 1)..Math.Max(i + 1, end - 1)];
            for (var c = 0; c < body.Length; c++)
            {
                if (body[c] == '\\' && c + 1 < body.Length) c++;
                title.Append(body[c]);
            }
            i = SkipBlank(end);
            if (i >= text.Length || text[i] != '+') return title.ToString();
            i = SkipBlank(i + 1);
            if (i >= text.Length || text[i] is not ('\'' or '"' or '`')) return title.ToString();
        }
    }

    /// <summary>The end of the lexical element at <paramref name="i"/>; <paramref name="previous"/> becomes that element unless it is blank.</summary>
    private int Next(int i, ref string previous)
    {
        var c = text[i];
        if (char.IsWhiteSpace(c)) return i + 1;
        if (SkipBlank(i) is var blank && blank > i) return blank;
        if (IsNameStart(c))
        {
            var end = NameEnd(i);
            previous = text[i..end];
            return end;
        }
        var before = previous;
        previous = c.ToString();
        if (c is '\'' or '"') return QuotedEnd(i, c);
        if (c == '`') return TemplateEnd(i);
        if (c == '/' && StartsRegex(before)) return RegexEnd(i);
        return i + 1;
    }

    private static bool StartsRegex(string before)
        => before.Length == 0 || BeforeRegex.Contains(before)
            || before.Length == 1 && "(,=:[!&|?{};+-*%<>~^".Contains(before[0]);

    private int SkipBlank(int i)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) i++;
            else if (At(i, "//")) i = Find("\n", i);
            else if (At(i, "/*")) i = Math.Min(text.Length, Find("*/", i + 2) + 2);
            else break;
        }
        return i;
    }

    private int QuotedEnd(int i, char quote)
    {
        for (i++; i < text.Length && text[i] != '\n'; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == quote) return i + 1;
        }
        return Math.Min(i, text.Length);
    }

    private int TemplateEnd(int i)
    {
        for (i++; i < text.Length; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == '`') return i + 1;
            else if (At(i, "${")) i = Balanced(i + 1) - 1;
        }
        return text.Length;
    }

    private int RegexEnd(int start)
    {
        var inClass = false;
        for (var i = start + 1; i < text.Length && text[i] != '\n'; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == '[') inClass = true;
            else if (text[i] == ']') inClass = false;
            else if (text[i] == '/' && !inClass) return i + 1;
        }
        return start + 1;
    }

    /// <summary>The position after the bracket that closes the one at <paramref name="i"/>.</summary>
    private int Balanced(int i)
    {
        var depth = 0;
        var previous = "";
        while (i < text.Length)
        {
            var c = text[i];
            i = Next(i, ref previous);
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}' && --depth == 0) return i;
        }
        return text.Length;
    }

    /// <summary>The end of a type argument list; an arrow in a function type is not its end.</summary>
    private int GenericEnd(int i)
    {
        var depth = 0;
        var previous = ".";
        while (i < text.Length)
        {
            var c = text[i];
            var arrow = c == '>' && text[i - 1] == '=';
            i = Next(i, ref previous);
            if (c == '<') depth++;
            else if (c == '>' && !arrow && --depth == 0) return i;
        }
        return text.Length;
    }

    private bool At(int i, string value) => string.CompareOrdinal(text, i, value, 0, value.Length) == 0;
    private int Find(string value, int from)
        => from >= text.Length || text.IndexOf(value, from, StringComparison.Ordinal) is not (>= 0 and var at) ? text.Length : at;
    private static bool IsNameStart(char c) => char.IsLetter(c) || c is '_' or '$';
    private int NameEnd(int i)
    {
        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '$')) i++;
        return i;
    }
}
