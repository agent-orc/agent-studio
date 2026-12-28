using AgentStudio.Management;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Watcher;

namespace AgentStudio.Deploy;

public sealed record StudioVersionMessage(string Id, string Event, string Text, DateTimeOffset AtUtc);

/// <summary>AGT-5539: gives the deploy service the texts for its messages and shows the finished messages in the activity feed.</summary>
public sealed class StudioVersionMessages(StudioVersionStore store, DeployRecordStore records, InstanceDeployService instance,
    TaskScannerService scanner, AgentStudio.Registry.WorkspaceRegistry workspaces, WorkspaceSettingsService workspaceSettings,
    StudioBackupService backups, OrchestratorLog log, WatcherActivityProjector activity, TimeProvider clock,
    ILogger<StudioVersionMessages> logger)
{
    public StudioVersionMessageContentResponse Content(string commit, string liveCommit)
        => new(AgentStudio.Operator.OperatorNowReader.Zone(workspaces, workspaceSettings).Id,
            store.Read().Summaries.LastOrDefault(item => item.Commit == commit)?.Text, Cards(commit, liveCommit), Backup());

    private StudioVersionMessageCardResponse[]? Cards(string commit, string liveCommit)
    {
        if (records.CardRange(instance.SourceProject, liveCommit, commit).Keys is not { } keys) return null;
        var wanted = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return scanner.ScanAllJobsWithArchive().Where(task => task.Key is { } key && wanted.Contains(key))
            .DistinctBy(task => task.Key, StringComparer.OrdinalIgnoreCase)
            .OrderBy(task => task.Key, StringComparer.OrdinalIgnoreCase)
            .Select(task => StudioVersionMessagePolicy.Card(task.Title, task.ShortVersion, task.TaskType)).ToArray();
    }

    private StudioVersionMessageBackupResponse? Backup()
    {
        try
        {
            return StudioBackupService.NewestGood(backups.List()) is { } newest
                ? StudioVersionMessagePolicy.Backup(newest.CreatedAt, newest.Verification?.Outcome) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or BackupException)
        {
            logger.LogWarning(error, "The backups cannot be read for the message about a new version");
            return null;
        }
    }

    public void Summarize(string commit, string text, string actor)
        => store.Change(actor, "studio-version.summary", commit, new { Text = text }, state =>
            DeployOutcome<StudioVersionState>.Ok(StudioVersionMessagePolicy.WithSummary(state,
                new(commit, text, actor, clock.GetUtcNow()))));

    /// <summary>
    /// Adds the message to the activity feed of the Studio project, so that only its readers see the card texts.
    /// The same ID is added once. False means that it is not stored.
    /// </summary>
    public bool Accept(StudioVersionMessage message)
    {
        var project = instance.SourceProject;
        var path = scanner.GetWatchPaths()
            .FirstOrDefault(item => string.Equals(item.Name, project, StringComparison.OrdinalIgnoreCase))?.Path
            ?? activity.WorkspaceWatchPath();
        if (path is null) return false;
        return log.Append(path, StudioVersionMessagePolicy.Entry(message),
            entry => entry.Topic == OrchestratorLogTopics.StudioVersion && entry.ReceiptId == message.Id);
    }
}
