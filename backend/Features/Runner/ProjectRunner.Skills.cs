using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

internal sealed record LocalSkillRun(RunSkillSelection Selection, string? BaseSha,
    CliExecution? InitialTurn = null, IReadOnlyList<RunSkillCandidate>? Extension = null, string? Session = null);

public partial class ProjectRunner
{
    private const string LocalSkillRunPath = "intake/local-skill-run.json";
    private static readonly JsonSerializerOptions SkillJson = new(JsonSerializerDefaults.Web);

    private static void SaveSkillRun(TaskInfo task, LocalSkillRun run) =>
        RunSkillSelection.WriteAtomic(Path.Combine(task.FolderPath, LocalSkillRunPath), run);

    private static LocalSkillRun? ReadSkillRun(TaskInfo task)
    {
        var path = Path.Combine(task.FolderPath, LocalSkillRunPath);
        return File.Exists(path) ? JsonSerializer.Deserialize<LocalSkillRun>(File.ReadAllText(path), SkillJson) : null;
    }

    private void RecordLocalSkillLaunch(TaskInfo task, RunSkillSelection selection)
    {
        try
        {
            selection.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "delivered");
            _versions?.TryImportSkillReceipts(task);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Skill launch evidence could not be written for {JobId}; recovery or completion retries it.", task.Id);
        }
    }

    private async Task<(bool Started, string? Failure, CliExecution Execution)> CheckSkillDeliveryAsync(
        TaskInfo task, string jobKey, ActiveRun run, LocalSkillRun skillRun, CliExecution execution)
    {
        if (skillRun.BaseSha is null || !run.IsWorktreeRun || LocalStopRequested(task.Id)
            || execution.Status != RunStatuses.Completed)
            return (false, null, execution);

        var cli = _router.Get(run.CliType);
        var directory = run.WorktreePath!;
        var selection = skillRun.Selection;
        var completingExtension = skillRun.InitialTurn is { } initial && initial.StartedAt != execution.StartedAt;
        if (completingExtension)
        {
            execution = execution with
            {
                StartedAt = skillRun.InitialTurn!.StartedAt,
                DurationSeconds = (execution.StartedAt - skillRun.InitialTurn.StartedAt).TotalSeconds
                    + (execution.DurationSeconds ?? 0),
            };
            if (cli.GetCapturedSessionId(jobKey) is { } captured && captured != skillRun.Session)
            {
                selection.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed",
                    "skill-extension-session-changed", skillRun.Extension!
                        .Where(entry => entry.Reason == RunSkillSelection.Extension).ToArray());
                return (false, MonolithTransitionAdapter.SkillDeliveryFailure(
                    "skill-extension-session-changed", skillRun.Extension!), execution);
            }
            var revision = selection.Revise(skillRun.Extension!);
            selection.WriteReceipt(TaskPaths.ResultsDir(task.FolderPath), revision);
            selection = selection with { Receipt = revision };
        }

        if (!selection.Receipt.Candidates.Any(candidate => candidate.Reason == "excluded-trigger"))
            return (false, null, execution);

        IReadOnlyList<string> paths;
        try
        {
            var integrationBranch = TaskIntegrationBranch.Name(_git.ResolveIntegrationBranch(
                run.RepositoryRoot ?? directory, _projectSettings.Get(ConfiguredName).IntegrationBranch));
            paths = _git.ReadSkillDeliveryPaths(directory, skillRun.BaseSha, integrationBranch);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Developer skill delivery diff could not be read for {JobId}", task.Id);
            selection.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", "skill-delivery-diff-unavailable");
            return (false, "skill-delivery-diff-unavailable", execution);
        }
        var entries = MonolithTransitionAdapter.CheckSkillDelivery(selection, paths);
        if (entries.Count == 0) return (false, null, execution);

        var failure = AiOperatorDecisionGateway.AdmitSkills(selection, entries);
        if (failure is not null)
        {
            selection.WriteReceipt(TaskPaths.ResultsDir(task.FolderPath), selection.Revise(
                entries.Where(entry => entry.Reason != RunSkillSelection.Extension).ToArray()));
            selection.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", failure.Code, failure.Skills);
            return (false, MonolithTransitionAdapter.SkillDeliveryFailure(failure.Code, entries, failure), execution);
        }
        var extensions = entries.Where(entry => entry.Reason == RunSkillSelection.Extension).ToArray();
        if (extensions.Length == 0)
        {
            selection.WriteReceipt(TaskPaths.ResultsDir(task.FolderPath), selection.Revise(entries));
            return (false, null, execution);
        }
        if (MonolithTransitionAdapter.NextSkillExtension(selection) is null)
        {
            var reason = MonolithTransitionAdapter.SkillDeliveryFailure(
                "The last skill extension changed paths requiring another skill.", entries);
            selection.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", reason, extensions);
            return (false, reason, execution);
        }

        var session = cli.GetCapturedSessionId(jobKey) ?? run.Plan?.SessionToResume;
        if (!cli.IsCompatibleSessionName(session))
        {
            var reason = MonolithTransitionAdapter.SkillDeliveryFailure(
                "The skill extension requires the original CLI session.", entries);
            selection.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", reason, extensions);
            return (false, reason, execution);
        }

        var stopGate = _localAuthorityTaskKeys.TryGetValue(task.Id, out var authorityKey)
            ? _localRunClaims?.StopGate(authorityKey) : null;
        if (stopGate is not null) await stopGate.WaitAsync();
        try
        {
            if (LocalStopRequested(task.Id)) return (false, null, execution);
            var prompt = selection.ExtensionPrompt(entries);
            WriteCliLog(task, cli);

            // The revised selection carries the skills of earlier extensions into the next check.
            var extending = skillRun with { Selection = selection, InitialTurn = execution, Extension = entries, Session = session };
            SaveSkillRun(task, extending);
            run.SkillRun = extending;
            var (started, error) = await cli.StartAsync(task.Id, jobKey, prompt, run.WorkingDirectory ?? directory,
                session, true, execution.Model, execution.ThinkingLevel, jobFolderPath: task.FolderPath,
                permissionMode: _projectSettings.ResolveCliMode(ConfiguredName, cli.CliType).Mode,
                contextMode: _projectSettings.ResolveContextMode(ConfiguredName, cli.CliType, task.ContextMode).Mode,
                environment: run.Preparation?.Environment, ct: CancellationToken.None);
            if (started is not null) return (true, null, execution);
            var reason = MonolithTransitionAdapter.SkillDeliveryFailure(
                $"Could not start the skill extension. {error}", entries);
            selection.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", reason, extensions);
            return (false, reason, execution);
        }
        finally { stopGate?.Release(); }
    }

    private async Task FailSkillRunAsync(TaskInfo task, string reason)
    {
        _logger.LogWarning("Developer skill check blocked {JobId}: {Reason}", task.Id, reason);
        await _humanReviewEscalation.EscalateAsync(task.Id, task.WatchPath, ProjectName,
            HumanReviewEscalationCategories.AgentBlocked, reason, CancellationToken.None, expectedSourceState: task.State);
    }
}
