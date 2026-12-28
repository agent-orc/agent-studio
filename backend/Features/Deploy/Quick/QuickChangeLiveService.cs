using AgentStudio.Gates;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5567, AGT-5571: switches the Beta or the Master to a checked quick change,
/// follows the normal way of its card and takes the change back after a red
/// result. The Master of the running Studio is not switched here. Every round reads
/// the stored releases, runs and evidence again, so a restart continues where
/// the last round stopped.
/// </summary>
public sealed class QuickChangeLiveService(DeployService deploy, DeployStore store, QuickChangeLiveVersion live,
    MissingQuickChanges history, QuickCheckOutputStore outputs, QuickChangeEvidence evidence, TaskScannerService scanner, TimeProvider clock,
    ILogger<QuickChangeLiveService> logger)
{
    internal const string Cancelled = "The deploy of this change was cancelled.";
    internal const string NoFiles = "The built files of the short check are no longer stored.";

    /// <summary>How long a Staging release that does not contain a change is not read again.</summary>
    internal static readonly TimeSpan ReadBetaAgainAfter = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Dictionary<(string Project, string CardKey), (string ReleaseId, DateTime AtUtc)> _notInBeta = [];

    internal static string DidNotStart(string target)
        => $"The {QuickReleasePolicy.NameOf(target)} did not start with this change. Studio puts the version before back.";

    /// <summary>One round over all quick changes.</summary>
    public void Advance(CancellationToken ct = default)
    {
        lock (_gate)
        {
            foreach (var project in scanner.GetWatchPaths().Select(entry => entry.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                Try(project, Advance);
                Try(project, CloseMaster);
            }
        }
    }

    private void Try(string project, Action<string> step)
    {
        try { step(project); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Quick changes of {Project} could not be advanced; the next round tries again", project);
        }
    }

    private void Advance(string project)
    {
        NoteBeta(project);
        var open = Records(project).Where(record => record.State is QuickChangeStates.CheckGreen or QuickChangeStates.Live).ToArray();
        if (open.Length == 0) return;
        var cards = Cards(project);

        foreach (var record in open.Where(record => record.State == QuickChangeStates.CheckGreen)) Follow(record);
        foreach (var record in Records(project).Where(record => record is { State: QuickChangeStates.Live, Reason: null }))
            Watch(record, cards[record.CardKey].FirstOrDefault());
        foreach (var record in Records(project).Where(record => record is { State: QuickChangeStates.Live, Reason: not null }))
            TakeBack(record);
        // A change that is on its way out must not become the base of the next one at the same target.
        var leaving = Records(project).Where(record => record is { State: QuickChangeStates.Live, Reason: not null })
            .Select(record => record.Target).ToHashSet(StringComparer.Ordinal);
        foreach (var record in Records(project).Where(record => record.State == QuickChangeStates.CheckGreen
                     && !leaving.Contains(record.Target)))
            Switch(record, cards[record.CardKey].FirstOrDefault());
    }

    private ILookup<string, TaskInfo> Cards(string project)
        => scanner.ScanAllJobsWithArchive()
            .Where(card => string.Equals(card.ProjectName, project, StringComparison.OrdinalIgnoreCase))
            .ToLookup(card => string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// AGT-5585: a checked change to the Master of the running Studio does not go
    /// live yet. Its result still ends the open change, so that it does not hold
    /// back the next one for good. Everywhere else the normal round closes it.
    /// </summary>
    private void CloseMaster(string project)
    {
        if (!live.IsStudio(project)) return;
        var open = store.ReadQuickChanges(project).Where(record => record is
            { Target: QuickMarkTargets.Master, State: QuickChangeStates.CheckGreen, TestedAtUtc: null }).ToArray();
        if (open.Length == 0) return;
        var cards = Cards(project);
        foreach (var record in open)
            switch (QuickChangeWatchPolicy.Decide(evidence.Read(record, cards[record.CardKey].FirstOrDefault())))
            {
                case { State: QuickChangeStates.Tested }: Save(record with { TestedAtUtc = Now }, record.State, null); break;
                case { State: QuickChangeStates.TakenBack } red: Save(record, QuickChangeStates.Refused, red.Reason); break;
            }
    }

    /// <summary>
    /// A change of the Master reaches the Beta through the integration branch.
    /// Its record says so once a healthy Staging release contains the card.
    /// </summary>
    private void NoteBeta(string project)
    {
        var waiting = Records(project).Where(record => record is { Target: QuickMarkTargets.Master, Live: not null, InBeta: null,
            State: QuickChangeStates.Live or QuickChangeStates.Tested }).ToArray();
        if (waiting.Length == 0 || deploy.HealthyBeta(project) is not { } beta) return;
        foreach (var record in waiting)
        {
            var key = (project, record.CardKey);
            if (_notInBeta.TryGetValue(key, out var read) && read.ReleaseId == beta.Release.Id
                && Now - read.AtUtc < ReadBetaAgainAfter) continue;
            if (history.Contains(record, beta.Release.CommitSha) == true)
            {
                Save(record with { InBeta = new(beta.Release.Id, beta.AtUtc) }, record.State, record.Reason);
                _notInBeta.Remove(key);
            }
            else _notInBeta[key] = (beta.Release.Id, Now);
        }
    }

    /// <summary>Reads how the deploy of a change ended that Studio already queued.</summary>
    private void Follow(QuickChangeRecord record)
    {
        if (deploy.QuickSwitch(record.Project, record.CardKey, record.QuickCommit!) is not { } queued) return;
        switch (queued.Run.State)
        {
            case DeploymentStates.Succeeded:
                Save(record with
                {
                    Live = new(queued.Release.Id, queued.Run.FinishedAtUtc ?? Now, queued.Release.Quick!.PreviousReleaseId, queued.Address),
                }, QuickChangeStates.Live, null);
                break;
            case DeploymentStates.Failed:
                Save(record, QuickChangeStates.Refused, DidNotStart(record.Target));
                break;
            case DeploymentStates.Cancelled:
                Save(record, QuickChangeStates.Refused, Cancelled);
                break;
        }
    }

    private void Watch(QuickChangeRecord record, TaskInfo? card)
    {
        if (QuickChangeWatchPolicy.Decide(evidence.Read(record, card)) is not { } verdict) return;
        // The reason is stored before the rollback starts: a later round finishes it,
        // also when the evidence is gone because the card was coded again.
        if (verdict.State == QuickChangeStates.TakenBack) Save(record, record.State, verdict.Reason);
        else Save(record, verdict.State, null);
    }

    /// <summary>
    /// Takes the change back with every change that was built on it. The records
    /// change only when the target runs none of them any more.
    /// </summary>
    private void TakeBack(QuickChangeRecord root)
    {
        if (Records(root.Project).First(record => record.CardKey == root.CardKey).State != QuickChangeStates.Live) return;
        var affected = new List<(QuickChangeRecord Record, string Reason)> { (root, root.Reason!) };
        var live = Records(root.Project).Where(record => record.State is QuickChangeStates.Live or QuickChangeStates.Tested).ToArray();
        for (var i = 0; i < affected.Count; i++)
        {
            var below = affected[i].Record;
            affected.AddRange(live.Where(record => affected.All(item => item.Record.CardKey != record.CardKey)
                    && string.Equals(record.BaseCommit, below.QuickCommit, StringComparison.OrdinalIgnoreCase)).ToArray()
                .Select(record => (record, QuickChangeWatchPolicy.BuiltOn(below.CardKey))));
        }
        var result = deploy.TakeBackQuickReleases(root.Project, affected.Select(item => item.Record.Live!.ReleaseId).ToHashSet(),
            root.Live!.PreviousReleaseId, $"Quick change {root.CardKey} taken back: {root.Reason}");
        if (result is { Kind: DeployOutcomeKind.Ok, Value: null })
        {
            // The root goes last: after a stop in between, the next round finds the rest through it.
            foreach (var (record, reason) in Enumerable.Reverse(affected)) Save(record, QuickChangeStates.TakenBack, reason);
        }
        else if (result.Kind != DeployOutcomeKind.Ok && result.Reason != DeployService.WaitForTarget)
            logger.LogWarning("Quick change of {CardKey} could not be taken back: {Error}", root.CardKey, result.Error);
    }

    private void Switch(QuickChangeRecord record, TaskInfo? card)
    {
        if (deploy.QuickSwitch(record.Project, record.CardKey, record.QuickCommit!) is not null) return;
        if (QuickChangeWatchPolicy.Decide(evidence.Read(record, card)) is { State: QuickChangeStates.TakenBack } red)
        {
            Save(record, QuickChangeStates.Refused, red.Reason);
            return;
        }
        if (record.Check?.RunId is not { } run || outputs.Open(run, QuickCheckRuns.SiteFile) is not { } site)
        {
            Save(record, QuickChangeStates.Refused, NoFiles);
            return;
        }
        // A record from before AGT-5571 does not name the person yet; the mark is fixed since the delivery.
        if (record.MarkedBy is null && card?.Quick is { } mark) store.SaveQuickChange(record = record with { MarkedBy = mark.By });
        DeployOutcome<Release> outcome;
        try
        {
            outcome = deploy.CreateQuickRelease(record.Project, record.CardKey, record.QuickCommit!, site,
                () => live.Read(record.Project, record.Target));
        }
        catch (DeployQuotaRefusedException refused)
        {
            Save(record, QuickChangeStates.Refused, refused.Message);
            return;
        }
        if (outcome.Kind == DeployOutcomeKind.Ok)
            logger.LogInformation("quick-change card={CardKey} release={Release} queued for {Target}", record.CardKey, outcome.Value!.Version, record.Target);
        else if (outcome.Reason != DeployService.WaitForTarget)
            Save(record, QuickChangeStates.Refused, outcome.Error);
    }

    private IEnumerable<QuickChangeRecord> Records(string project)
        => store.ReadQuickChanges(project).Where(record => record.QuickCommit is not null
            && (record.Target == QuickMarkTargets.Beta || !live.IsStudio(project)));

    private void Save(QuickChangeRecord record, string state, string? reason)
    {
        store.SaveQuickChange(record with
        {
            State = state, Reason = reason,
            States = state == record.State ? record.States : [.. record.States, new(state, Now)],
        });
        logger.LogInformation("quick-change card={CardKey} state={State} release={Release} reason={Reason}",
            record.CardKey, state, record.Live?.ReleaseId, reason);
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
