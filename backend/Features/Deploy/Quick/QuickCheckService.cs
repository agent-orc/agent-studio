using System.Collections.Concurrent;
using AgentStudio.Git;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5566: runs the short check of each prepared quick change and writes its
/// result into the record. It never touches the card, so the normal review goes
/// on beside it. A red check stays red; there is no second run.
/// </summary>
public sealed class QuickCheckService(DeployStore store, TaskScannerService scanner, GitService git,
    QuickCheckTransport transport, QuickCheckOutputStore outputs, TimeProvider clock, ILogger<QuickCheckService> logger)
{
    private readonly ConcurrentDictionary<string, Task> _active = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Begins or resumes every check that has no result yet. Checks run beside each other.</summary>
    public void StartOpen(CancellationToken ct = default)
    {
        foreach (var project in scanner.GetWatchPaths().Select(entry => entry.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var record in store.ReadQuickChanges(project).Where(IsOpen))
            {
                var key = record.Project + "/" + record.CardKey;
                if (_active.TryGetValue(key, out var running) && !running.IsCompleted) continue;
                _active[key] = Task.Run(() => CheckAsync(record, ct), CancellationToken.None);
            }
    }

    /// <summary>Completes when the checks that run now have ended.</summary>
    internal Task WhenIdleAsync() => Task.WhenAll(_active.Values);

    private static bool IsOpen(QuickChangeRecord record)
        => record.State is QuickChangeStates.Prepared or QuickChangeStates.Checking && record.QuickCommit is not null;

    private async Task CheckAsync(QuickChangeRecord record, CancellationToken ct)
    {
        try
        {
            var commit = record.QuickCommit!;
            var repo = git.ResolveRepoRootForProject(record.Project);
            if (record.State == QuickChangeStates.Prepared)
            {
                if (repo is null || git.ListFilesAtCommit(repo, commit, Path.GetDirectoryName(QuickCheckRuns.Script)!) is not { } scripts)
                {
                    if (Now - record.States[^1].AtUtc >= QuickCheckRuns.HostWait) End(record, new(QuickCheckPolicy.Unreadable, null), null);
                    return;
                }
                if (!scripts.Contains(QuickCheckRuns.Script))
                {
                    End(record, new(QuickCheckPolicy.NoScript, null), null);
                    return;
                }
                record = Save(record with
                {
                    State = QuickChangeStates.Checking, Check = QuickChangeCheck.Empty,
                    States = [.. record.States, new(QuickChangeStates.Checking, Now)],
                });
            }

            var startedAt = new DateTimeOffset(record.States.Last(entry => entry.State == QuickChangeStates.Checking).AtUtc, TimeSpan.Zero);
            QuickCheckOutcome outcome;
            try
            {
                outcome = await transport.RunAsync(new(record.Project, repo ?? "", commit, startedAt), record.Check?.RunId,
                    runId => record = Save(record with { Check = QuickChangeCheck.Empty with { RunId = runId } }), ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The run itself, if there is one, goes on. The next round reads it again.
                logger.LogWarning(exception, "Short check of {CardKey} was interrupted in Studio", record.CardKey);
                var waited = clock.GetUtcNow() - startedAt;
                if (waited >= QuickCheckTransport.LongestRun
                    || record.Check?.RunId is null && waited >= QuickCheckRuns.HostWait)
                    End(record, new(QuickCheckPolicy.NotFinished, null), null);
                return;
            }

            var files = outcome.RunId is { } finished ? outputs.Read(finished) : QuickCheckFiles.None;
            var verdict = QuickCheckPolicy.Decide(commit, outcome, files);
            if (record.Server && verdict.Green && !QuickCheckPolicy.ServerStepsPassed(files.Steps))
                verdict = new("The short check did not build the server and run its affected tests.", "affected");
            End(record, verdict, files);
            if (outcome.RunId is { } done) transport.Release(done);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Short check of {CardKey} could not be recorded; the next round tries again", record.CardKey);
        }
        catch (OperationCanceledException exception) when (ct.IsCancellationRequested)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "Short check: Studio stops; the next start waits for the same run");
        }
    }

    private void End(QuickChangeRecord record, QuickCheckVerdict verdict, QuickCheckFiles? files)
    {
        var state = verdict.Green ? QuickChangeStates.CheckGreen : QuickChangeStates.CheckRed;
        Save(record with
        {
            State = state, Reason = verdict.Reason, States = [.. record.States, new(state, Now)],
            Check = new(record.Check?.RunId, files?.SiteSha256, verdict.FailedStep, files?.Steps ?? [], files?.Pictures ?? []),
        });
    }

    private QuickChangeRecord Save(QuickChangeRecord record)
    {
        store.SaveQuickChange(record);
        logger.LogInformation("quick-check card={CardKey} state={State} run={RunId} commit={QuickCommit} site={SiteSha256} failedStep={FailedStep} reason={Reason}",
            record.CardKey, record.State, record.Check?.RunId, record.QuickCommit, record.Check?.SiteSha256, record.Check?.FailedStep, record.Reason);
        return record;
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
