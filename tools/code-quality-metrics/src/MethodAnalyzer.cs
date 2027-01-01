using System.Text.RegularExpressions;

namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 5 "Branches"/"Lines": a method is a brace-delimited block whose header is not a
/// control-flow keyword and not a type declaration. Walks the already comment/string-stripped text
/// (see <see cref="LineCounter"/>) once, tracking brace depth, to find method bodies, their line
/// count, their branch count and their deepest nesting. Lexical, not a parser: a best-effort reading
/// of the literal rule text in AGT-5781, scoped to member-shaped headers so lambdas and local blocks
/// are not each counted as a method.</summary>
public static partial class MethodAnalyzer
{
    public sealed record Summary(
        int MethodCount,
        int LongestMethodLines,
        int MostBranchesInMethod,
        int DeepestNesting,
        int MedianLinesPerMethod,
        int MethodsOver60Lines,
        int MethodsOver15Branches,
        int MethodsNestedOver4,
        int MethodsOver7Parameters);

    [GeneratedRegex(@"^(?:\[[^\]]*\]\s*)*" +
        @"(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|partial|extern|unsafe|new|readonly|export|default|get|set)\s+)*" +
        @"(?:function\s+)?[\w<>\[\],\.\?: ]*?(?<name>[\w$]+)\s*(?:<[^(){}]*>)?\s*\((?<args>[^(){}]*)\)\s*(?::\s*[^{};]+)?\s*(?:where\s+[^{};]+)?$",
        RegexOptions.Singleline)]
    private static partial Regex MethodHeader();

    private static readonly HashSet<string> ControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "for", "foreach", "while", "switch", "catch", "using", "lock", "try", "else",
        "fixed", "do", "class", "struct", "record", "interface", "enum", "namespace", "finally",
    };

    public static Summary Analyze(string strippedCode)
    {
        var newlineOffsets = NewlineOffsets(strippedCode);
        var frames = new List<(int Start, int BraceDepthAtStart)>();
        var braceDepth = 0;
        var methodStack = new Stack<(int Start, int NestingBase)>();
        var methods = new List<(int StartLine, int EndLine, int Branches, int MaxNesting, int Parameters)>();
        var headerStart = 0;
        for (var i = 0; i < strippedCode.Length; i++)
        {
            var c = strippedCode[i];
            if (c == '{')
            {
                var header = CollapseWhitespace(strippedCode[headerStart..i]).Trim();
                var match = MethodHeader().Match(header);
                var isMethod = match.Success && !ControlKeywords.Contains(LastWordBeforeParens(header));
                braceDepth++;
                if (isMethod) methodStack.Push((i, braceDepth));
                headerStart = i + 1;
            }
            else if (c == '}')
            {
                if (methodStack.Count > 0 && methodStack.Peek().NestingBase == braceDepth)
                {
                    var (start, nestingBase) = methodStack.Pop();
                    var body = strippedCode[start..(i + 1)];
                    // The method entry contributes one path even in a straight-line body.
                    var branches = 1 + LineCounter.CountBranches(body);
                    var maxNesting = MaxNesting(body);
                    var parameters = CountParameters(strippedCode, start);
                    var startLine = LineOf(newlineOffsets, start);
                    var endLine = LineOf(newlineOffsets, i);
                    methods.Add((startLine, endLine, branches, maxNesting, parameters));
                }
                braceDepth--;
                headerStart = i + 1;
            }
            else if (c is ';')
            {
                headerStart = i + 1;
            }
        }
        if (methods.Count == 0) return new Summary(0, 0, 0, 0, 0, 0, 0, 0, 0);
        var lineCounts = methods.Select(m => m.EndLine - m.StartLine + 1).OrderBy(x => x).ToArray();
        return new Summary(
            MethodCount: methods.Count,
            LongestMethodLines: lineCounts.Max(),
            MostBranchesInMethod: methods.Max(m => m.Branches),
            DeepestNesting: methods.Max(m => m.MaxNesting),
            MedianLinesPerMethod: Median(lineCounts),
            MethodsOver60Lines: methods.Count(m => m.EndLine - m.StartLine + 1 > 60),
            MethodsOver15Branches: methods.Count(m => m.Branches > 15),
            MethodsNestedOver4: methods.Count(m => m.MaxNesting > 4),
            MethodsOver7Parameters: methods.Count(m => m.Parameters > 7));
    }

    private static string LastWordBeforeParens(string header)
    {
        var parenIndex = header.IndexOf('(');
        var upTo = parenIndex >= 0 ? header[..parenIndex] : header;
        var words = Regex.Matches(upTo, @"[\w$]+").Select(m => m.Value).ToArray();
        return words.Length > 0 ? words[^1] : string.Empty;
    }

    private static int CountParameters(string strippedCode, int braceStart)
    {
        var headerEnd = braceStart;
        var close = strippedCode.LastIndexOf(')', headerEnd - 1);
        if (close < 0) return 0;
        var depth = 1;
        var open = close - 1;
        for (; open >= 0 && depth > 0; open--)
        {
            if (strippedCode[open] == ')') depth++;
            else if (strippedCode[open] == '(') depth--;
        }
        open++;
        var args = strippedCode[(open + 1)..close].Trim();
        if (args.Length == 0) return 0;
        var depthAngle = 0;
        var count = 1;
        foreach (var c in args)
        {
            if (c is '<' or '[' or '(') depthAngle++;
            else if (c is '>' or ']' or ')') depthAngle--;
            else if (c == ',' && depthAngle == 0) count++;
        }
        return count;
    }

    /// <summary>Deepest brace nesting inside a method body, relative to the method's own opening brace.</summary>
    private static int MaxNesting(string body)
    {
        var depth = 0;
        var max = 0;
        foreach (var c in body)
        {
            if (c == '{') { depth++; if (depth > max) max = depth; }
            else if (c == '}') depth--;
        }
        return max - 1; // Exclude the method's own wrapping brace.
    }

    private static int[] NewlineOffsets(string text)
    {
        var offsets = new List<int>();
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') offsets.Add(i);
        return offsets.ToArray();
    }

    private static int LineOf(int[] newlineOffsets, int charOffset)
    {
        var line = Array.BinarySearch(newlineOffsets, charOffset);
        return line >= 0 ? line : ~line;
    }

    private static string CollapseWhitespace(string text) => Regex.Replace(text, @"\s+", " ");

    private static int Median(int[] sorted)
        => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
