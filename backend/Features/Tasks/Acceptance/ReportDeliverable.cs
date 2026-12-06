namespace AgentStudio.Tasks;

/// <summary>
/// The primary deliverable of a research card: one HTML document at
/// <c>results/report.html</c> (AGT-2417 convention). The lightweight report
/// pipeline, Review results, and completion share this one check, so no path
/// reviews or completes a research card without its report (AGT-3565).
/// </summary>
public static class ReportDeliverable
{
    public const string ResearchReportPath = "results/report.html";
    public const string ResearchRequirement = "a valid HTML document at " + ResearchReportPath;
    internal const string DeliverySummaryFile = "status.md";
    internal const int DeliverySummaryCharacters = 16_000;

    public static string ResearchReportFile(string folder)
        => Path.Combine(TaskPaths.ResultsDir(folder), "report.html");

    internal static bool IsResultFile(string path)
        => File.Exists(path)
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
            && (File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.ReparsePoint) == 0;

    internal static string ReadDeliverySummary(string folder)
    {
        var path = Path.Combine(TaskPaths.ResultsDir(folder), DeliverySummaryFile);
        try
        {
            if (!IsResultFile(path)) return string.Empty;
            var text = BoundedFileRead.ReadHeadText(path, (DeliverySummaryCharacters + 1) * 4);
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return text.Length <= DeliverySummaryCharacters
                ? text : text[..DeliverySummaryCharacters] + "\n... (truncated)";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "ReportDeliverable: delivery summary could not be read");
            return string.Empty;
        }
    }

    internal static string? DeliverySummaryNotice(TaskInfo task)
        => TaskModes.Normalize(task.Mode) == TaskModes.Research && ReadDeliverySummary(task.FolderPath).Length == 0
            ? "Research delivery has no readable results/status.md summary. Add a short summary and link the result files."
            : null;

    /// <summary>True when <c>results/report.html</c> is a complete HTML document.</summary>
    public static bool HasResearchReport(string folder)
    {
        var path = ResearchReportFile(folder);
        try
        {
            if (!IsResultFile(path)) return false;
            var content = File.ReadAllText(path);
            return IsResearchReportHtml(content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "ReportDeliverable: an unreadable report counts as missing");
            return false;
        }
    }

    internal static bool IsResearchReportHtml(string content) =>
        content.Contains("<html", StringComparison.OrdinalIgnoreCase)
        && content.Contains("</html>", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The missing required report of the card, or null when it has one or
    /// its mode requires none. Only research has a strict primary report.
    /// </summary>
    public static string? MissingRequiredReport(TaskInfo task)
        => TaskModes.Normalize(task.Mode) == TaskModes.Research && !HasResearchReport(task.FolderPath)
            ? ResearchRequirement
            : null;
}
