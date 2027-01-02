using System.Text.RegularExpressions;

namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 7 "Tests", "Error handling" and "Warnings": per-file signal counts aggregated into
/// <see cref="PartSnapshot"/>. Lexical heuristics over the raw or comment/string-stripped text, named
/// after the literal rule text rather than any single framework's API.</summary>
public static partial class ContentSignals
{
    public sealed record FileSignals(
        int TestMethods, int SkippedTests, int FixedWaits,
        bool StartsAServer, bool WithoutVisibleCheck,
        int EmptyCatchBlocks, int CatchesOfAnyError, int BlockingWaits, int SharedStaticState,
        int SuppressedWarnings, int BangOperator, int AnyType, int ImportantDeclarations, int TodoFixmeHack);

    [GeneratedRegex(@"\[Fact\b|\[Theory\b|\bit\(|\btest\(")]
    private static partial Regex TestMethodMarker();

    [GeneratedRegex(@"\[Fact\([^)]*Skip\s*=|\bxit\(|\bxdescribe\(|\bit\.skip\(|\.skip\(")]
    private static partial Regex SkippedTestMarker();

    [GeneratedRegex(@"Thread\.Sleep|Task\.Delay|waitForTimeout")]
    private static partial Regex FixedWaitMarker();

    [GeneratedRegex(@"WebApplicationFactory|TestServer\b|StartAsync\s*\(|\.Start\s*\(\s*\)")]
    private static partial Regex ServerStartMarker();

    [GeneratedRegex(@"Assert\.|\.Should\(\)|expect\s*\(|\.toBe\(|\.toEqual\(|\.toHaveBeenCalled")]
    private static partial Regex AssertionMarker();

    [GeneratedRegex(@"catch\s*(\([^)]*\))?\s*\{\s*\}")]
    private static partial Regex EmptyCatchMarker();

    [GeneratedRegex(@"catch\s*\{|catch\s*\(\s*(Exception|Error)\s+\w+\s*\)(?!\s*when)|catch\s*\(\s*(Exception|Error)\s*\)")]
    private static partial Regex CatchAnyMarker();

    [GeneratedRegex(@"\.Result\b|\.Wait\s*\(\s*\)|GetAwaiter\s*\(\s*\)\.GetResult\s*\(\s*\)")]
    private static partial Regex BlockingWaitMarker();

    [GeneratedRegex(@"\bstatic\s+(?!readonly\b)(?!const\b)(?!class\b)(?!void\b)(?!async\b)[A-Za-z_][\w<>\[\],\.\? ]*?\s[A-Za-z_]\w*\s*(=|;)")]
    private static partial Regex SharedStaticStateMarker();

    [GeneratedRegex(@"#pragma warning disable|SuppressMessage|eslint-disable|@ts-ignore|@ts-expect-error")]
    private static partial Regex SuppressedWarningMarker();

    [GeneratedRegex(@"(?<![=!])!(?!=)")]
    private static partial Regex BangOperatorMarker();

    [GeneratedRegex(@":\s*any\b|<any>|\bas\s+any\b")]
    private static partial Regex AnyTypeMarker();

    [GeneratedRegex(@"!important")]
    private static partial Regex ImportantMarker();

    [GeneratedRegex(@"\bTODO\b|\bFIXME\b|\bHACK\b")]
    private static partial Regex TodoMarker();

    public static FileSignals Analyze(string raw, string stripped, string commentText, bool isTestFile, SourceLanguage language)
    {
        var testMethods = isTestFile ? TestMethodMarker().Matches(stripped).Count : 0;
        var skipped = isTestFile ? SkippedTestMarker().Matches(stripped).Count : 0;
        var fixedWaits = isTestFile ? FixedWaitMarker().Matches(stripped).Count : 0;
        var startsServer = isTestFile && ServerStartMarker().IsMatch(stripped);
        var hasAssertion = AssertionMarker().IsMatch(stripped);
        return new FileSignals(
            TestMethods: testMethods,
            SkippedTests: skipped,
            FixedWaits: fixedWaits,
            StartsAServer: startsServer,
            WithoutVisibleCheck: isTestFile && !hasAssertion,
            EmptyCatchBlocks: EmptyCatchMarker().Matches(stripped).Count,
            CatchesOfAnyError: CatchAnyMarker().Matches(stripped).Count,
            BlockingWaits: BlockingWaitMarker().Matches(stripped).Count,
            SharedStaticState: SharedStaticStateMarker().Matches(stripped).Count,
            SuppressedWarnings: SuppressedWarningMarker().Matches(raw).Count,
            BangOperator: BangOperatorMarker().Matches(stripped).Count,
            AnyType: language == SourceLanguage.TypeScript ? AnyTypeMarker().Matches(stripped).Count : 0,
            ImportantDeclarations: ImportantMarker().Matches(raw).Count,
            TodoFixmeHack: TodoMarker().Matches(commentText).Count);
    }
}
