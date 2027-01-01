using Microsoft.Extensions.Logging;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// AGT-4975: version capture of coding runs, kept beside the runner lifecycle so the
/// registry hotspot ProjectRunner.cs only carries the wiring.
/// </summary>
public partial class ProjectRunner
{
    private readonly AgentStudio.DecisionRecords.StudioDecisionStore? _versions;

    /// <summary>
    /// AGT-4975: a coding run stores the versions it knows when its CLI starts (team, prompt
    /// template, model and platform) under its own run id. The set is not put into the prompt.
    /// </summary>
    private void StartCodingRunVersions(TaskInfo info, string jobId, string? template, string? cliType,
        string? model, string? thinking, string? runKey, RunSkillSelection? skills, string? baseCommit, string? platformRules)
    {
        if (_versions?.Capture is not { } capture) return;
        var now = DateTime.UtcNow;
        try
        {
            capture.StartCodingRun(info.ProjectName ?? ProjectName, jobId,
                runKey ?? now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                template, cliType, model, thinking, skills, now,
                AgentStudio.Tasks.BriefVersionStore.ReadCurrent(info.FolderPath), info.Mode, baseCommit, platformRules,
                File.Exists(Path.Combine(info.FolderPath, "prompt.md")) ? File.ReadAllText(Path.Combine(info.FolderPath, "prompt.md")) : null);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Coding run versions could not be stored for {Project}/{JobId}", ProjectName, jobId);
        }
    }
}
