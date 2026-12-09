using AgentStudio.Runner;

namespace AgentStudio.Tasks;

public static partial class LeaseEndpoints
{
    private static RunSpecDto AddPromptEnrichment(RunSpecDto runSpec, string? enrichmentContext)
        => runSpec with
        {
            ModeFraming = PromptEnrichmentService.ComposeModeFraming(
                runSpec.ModeFraming,
                enrichmentContext),
        };

    private static RunSpecDto AddPersistedPromptEnrichment(RunSpecDto runSpec, TaskInfo task)
    {
        try
        {
            var report = PromptEnrichmentService.ReadReport(task.FolderPath);
            if (report is null || report.Status != PromptEnrichmentStatuses.Enriched)
                return runSpec;
            var contextPath = Path.Combine(
                task.FolderPath,
                IntakeRunner.EnrichedContextRelativePath.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(contextPath)
                ? AddPromptEnrichment(runSpec, File.ReadAllText(contextPath))
                : runSpec;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "AddPersistedPromptEnrichment: replay uses base mode framing");
            return runSpec;
        }
    }
}
