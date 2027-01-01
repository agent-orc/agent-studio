namespace AgentStudio.CodeQualityMetrics;

/// <summary>Everything computed for one file at one commit; a superset of the public
/// <see cref="FileMetrics"/> record used internally to aggregate <see cref="PartSnapshot"/>.</summary>
public sealed record FileAnalysis(
    string Path,
    string PartKey,
    string Feature,
    bool IsTestFile,
    SourceLanguage Language,
    bool LineCountOnly,
    int Lines,
    int Branches,
    int CommentLines,
    int DuplicateLines,
    MethodAnalyzer.Summary Methods,
    ContentSignals.FileSignals Signals);
