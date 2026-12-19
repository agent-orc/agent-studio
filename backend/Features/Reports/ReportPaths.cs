namespace AgentStudio.Reports;

public static class ReportPaths
{
    public const string WorkspaceProjectKey = "_workspace";

    public static string ProjectDir(ReportKind kind, string workspaceRoot, string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        var directory = kind switch
        {
            ReportKind.Analysis => "analysis",
            ReportKind.Drift => "drift",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return Path.Combine(workspaceRoot, "logs", directory, project);
    }

    public static string IndexFile(ReportKind kind, string workspaceRoot, string project) =>
        Path.Combine(ProjectDir(kind, workspaceRoot, project), "index.jsonl");

    public static string MarkdownFile(ReportKind kind, string workspaceRoot, string project, string reportId) =>
        Path.Combine(ProjectDir(kind, workspaceRoot, project), $"{reportId}.md");

    public static string JsonSidecarFile(ReportKind kind, string workspaceRoot, string project, string reportId) =>
        Path.Combine(ProjectDir(kind, workspaceRoot, project), $"{reportId}.json");
}
