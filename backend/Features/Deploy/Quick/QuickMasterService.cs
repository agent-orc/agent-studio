using System.Text.Json;
using AgentStudio.Gates;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>What the program gets. It sets the link from <c>previousSiteSha256</c> to <c>siteSha256</c>; null means no link.</summary>
public sealed record QuickMasterJobOffer(string Id, string Kind, string CardKey, string? SiteSha256,
    string? PreviousSiteSha256, string ExpectedLiveCommit, string? ServerCommit = null, string? PreviousServerCommit = null,
    string? BaseCommit = null, QuickChangeCheck? ShortCheck = null);

/// <param name="State"><c>switching</c> directly before the link changes, then <c>succeeded</c>, <c>failed</c> or <c>busy</c>.</param>
/// <param name="CurrentSiteSha256">The version the link points to now; null without a link.</param>
public sealed record QuickMasterReport(string? State, string? CurrentSiteSha256 = null, string? Reason = null, string? ServerCommit = null);

/// <summary>
/// AGT-5570: quick changes in the Master of Studio itself. Studio cannot write
/// the interface it runs with, so it offers one job at a time to the program
/// studio-quick on its host. Each job is stored before the program sees it, and
/// each can run twice, so a restart of either side continues where it stopped.
/// </summary>
public sealed partial class QuickMasterService(DeployService deploy, DeployStore store, InstanceDeployService instance,
    QuickCheckOutputStore outputs, QuickChangeEvidence evidence, TaskScannerService scanner, TimeProvider clock,
    ILogger<QuickMasterService> logger)
{
    internal const string Switch = "switch";
    internal const string TakeBack = "take-back";
    internal const string Actor = "studio-quick";
    private const int LongestReason = 300;

    private readonly object _gate = new();

    internal QuickChangeRecord? Undo(QuickChangeService quick, string project, string key, string name, string[] above)
    {
        lock (_gate) return QuickRollback.Request(store, quick, project, key, name, above);
    }

    /// <param name="Records">The quick changes with the target Master.</param>
    /// <param name="Live">Those the interface consists of, in the order they went live.</param>
    private sealed record View(string Project, InstanceDeployOverlay Studio, IReadOnlyList<QuickChangeRecord> Records,
        IReadOnlyList<QuickChangeRecord> Live)
    {
        public string? Commit => Studio.ReleaseUncertain ? null : Live.LastOrDefault()?.QuickCommit ?? Studio.ServerCommit;
        public string? Link => Live.LastOrDefault() is { } tip
            ? tip.Server && !tip.AlsoInterface ? tip.Live!.PreviousSiteSha256 : tip.Check?.SiteSha256
            : null;
    }

    /// <summary>One round: reads what review, integration and tests say, and names the reason a change waits for.</summary>
    public void Advance()
    {
        lock (_gate)
        {
            if (Read() is not { } view || !view.Records.Any(IsOpen) || view.Records.Any(IsSwitching)) return;
            var cards = Cards(view.Project);
            foreach (var record in view.Records.Where(record => record is { State: QuickChangeStates.Live, Reason: null }))
                if (QuickChangeWatchPolicy.Decide(evidence.Read(record, cards[record.CardKey].FirstOrDefault())) is { } verdict)
                    // The reason is stored first: the take back goes on also when the evidence is gone.
                    if (verdict.State == QuickChangeStates.TakenBack) Save(record, record.State, verdict.Reason);
                    else Save(record, verdict.State, null);
            view = Read()!;
            // A deploy already replaced the change, so there is no link to change.
            foreach (var record in view.Records.Where(record => QuickRollback.Pending(record)
                         && !IsSwitching(record) && !view.Live.Contains(record)))
                Save(record, QuickChangeStates.TakenBack, record.Reason);
            foreach (var waiting in Waiting(view))
            {
                var record = waiting;
                // AGT-5585: a result closes the change also while another condition holds it back,
                // so that it does not lower the figure of the target for good.
                switch (QuickChangeWatchPolicy.Decide(evidence.Read(record, cards[record.CardKey].FirstOrDefault())))
                {
                    case { State: QuickChangeStates.TakenBack } red:
                        Refuse(record, new(red.Reason!, true));
                        continue;
                    case { State: QuickChangeStates.Tested } when record.TestedAtUtc is null:
                        record = Save(record with { TestedAtUtc = Now }, record.State, record.Reason);
                        break;
                }
                var refusal = Refusal(view, record, cards)
                    ?? (instance.QuickProgramAsks ? null : new(QuickMasterPolicy.NoProgram, false));
                if (refusal is not null) Refuse(record, refusal);
                else if (record.Reason is not null && IsDue(record)) Save(record, record.State, null);
            }
        }
    }

    /// <summary>The next job, or null. Every question counts as a sign of life of the program.</summary>
    public QuickMasterJobOffer? Claim()
    {
        instance.QuickProgramAsked();
        lock (_gate)
        {
            if (Read() is not { } view) return null;
            // The program stopped after it began. It gets the same job, also when the link is already set.
            if (view.Records.FirstOrDefault(IsSwitching) is { } open) return Offer(open);
            // The lowest red change takes everything above it along. A new change waits until it is gone.
            if (view.Live.FirstOrDefault(QuickRollback.Pending) is { } red)
                return IsDue(red) ? Begin(view, red, TakeBack, red.Live!.PreviousSiteSha256) : null;
            if (Waiting(view).FirstOrDefault(record => record.Job is
                    { ServerCommit: not null, State: QuickMasterJobStates.Offered }) is { } offered)
                return Offer(offered);
            ILookup<string, TaskInfo>? cards = null;
            foreach (var record in Waiting(view).Where(IsDue))
            {
                if (Refusal(view, record, cards ??= Cards(view.Project)) is { } refusal) Refuse(record, refusal);
                else return Begin(view, record, Switch,
                    record.Server && !record.AlsoInterface ? view.Link : record.Check!.SiteSha256);
            }
            return null;
        }
    }

    /// <summary>
    /// The path of the built files of an open job. Ok without a value: they are
    /// no longer stored, or the job only removes the link.
    /// </summary>
    public DeployOutcome<string?> Site(string id)
    {
        lock (_gate)
        {
            if (Read() is not { } view || Find(view, id) is not { Job: { } job } record || !IsOpenJob(record)) return Unknown<string?>();
            return DeployOutcome<string?>.Ok(view.Records
                .Where(record => job.SiteSha256 is not null && record.Check?.SiteSha256 == job.SiteSha256 && record.Check.RunId is not null)
                .Select(record => outputs.Open(record.Check!.RunId!, QuickCheckRuns.SiteFile)).FirstOrDefault(path => path is not null));
        }
    }

    /// <summary>Stores how far a job is. The value is the state of the job; the same report twice changes nothing.</summary>
    public DeployOutcome<string> Report(string id, QuickMasterReport report)
    {
        if (report.State is not ("trial" or "waiting" or "restart" or "switching" or "succeeded" or "failed" or "busy"))
            return DeployOutcome<string>.Invalid("Unknown quick change report state.");
        lock (_gate)
        {
            if (Read() is not { } view || Find(view, id) is not { Job: { } job } record) return Unknown<string>();
            if (!IsOpenJob(record))
                return job.State == (report.State == "busy" ? QuickMasterJobStates.Failed : report.State)
                    ? DeployOutcome<string>.Ok(job.State) : DeployOutcome<string>.Conflict("This job has already ended.");
            if (report.State is "trial" or "waiting" or "restart")
                return RecordStep(view, record, job, report.State);
            if (report.State == "succeeded" && job.ServerCommit is { } commit
                && (!QuickMasterPolicy.Same(commit, report.ServerCommit) || !QuickMasterPolicy.Same(commit, view.Studio.ServerCommit)))
                return DeployOutcome<string>.Conflict("The expected server commit is not healthy yet.");
            switch (report.State)
            {
                case "switching" when job.ServerCommit is not null && job.State == QuickMasterJobStates.Switching:
                    return DeployOutcome<string>.Ok(job.State);
                case "switching":
                    return Confirm(view, record, job, report.CurrentSiteSha256);
                case "succeeded" when job.ServerCommit is not null && job.Step != "restart":
                    return DeployOutcome<string>.Conflict("Report the restart before confirming the healthy version.");
                case "succeeded" when job.State != QuickMasterJobStates.Switching:
                    return DeployOutcome<string>.Conflict("Report switching before the link changes.");
                case "succeeded" when job.ServerCommit is not null && report.CurrentSiteSha256 != job.SiteSha256:
                    return DeployOutcome<string>.Conflict(QuickMasterPolicy.LinkChanged);
                case "succeeded" when report.CurrentSiteSha256 == job.SiteSha256:
                    Finish(view, record, job);
                    return DeployOutcome<string>.Ok(QuickMasterJobStates.Succeeded);
                case "succeeded":
                    Fail(record, job, QuickMasterPolicy.LinkChanged, false);
                    return DeployOutcome<string>.Conflict(QuickMasterPolicy.LinkChanged);
                case "busy" when job.State == QuickMasterJobStates.Switching:
                    // The program stopped in the switch before, so the link may be set. Only this job can end that.
                    if (job.Kind == Switch) Save(record, record.State, QuickMasterPolicy.DeployRunning);
                    return DeployOutcome<string>.Ok(job.State);
                default:
                    Fail(record, job, report.State == "busy" ? QuickMasterPolicy.DeployRunning : Clean(report.Reason), report.State == "busy");
                    return DeployOutcome<string>.Ok(QuickMasterJobStates.Failed);
            }
        }
    }

    /// <summary>The commit of the interface when a quick change makes it differ from the server; null otherwise.</summary>
    public string? InterfaceCommit()
    {
        try
        {
            if (Read() is not { } view) return null;
            var web = view.Live.LastOrDefault(item => !item.Server || item.AlsoInterface)?.QuickCommit
                ?? view.Live.FirstOrDefault()?.BaseCommit;
            return QuickMasterPolicy.Same(web, view.Studio.ServerCommit) ? null : web;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            // The version must stay readable: checks of a deploy depend on it.
            logger.LogWarning(exception, "The quick changes of Studio are unreadable, so the version names only the server");
            return null;
        }
    }

    // ---- The job ------------------------------------------------------------

    private QuickMasterJobOffer? Begin(View view, QuickChangeRecord record, string kind, string? site)
    {
        // An older offer that never began loses its ID here, so a late report of it changes nothing.
        var job = new QuickMasterJob(Guid.NewGuid().ToString("N"), kind, site, view.Link,
            view.Live.LastOrDefault()?.QuickCommit ?? view.Studio.ServerCommit!, QuickMasterJobStates.Offered, Now);
        IEnumerable<QuickChangeRecord> affected = kind == Switch ? [record]
            : view.Live.SkipWhile(item => item.CardKey != record.CardKey);
        var server = affected.FirstOrDefault(item => item.Server);
        if (server is not null)
        {
            job = job with
            {
                PreviousServerCommit = view.Studio.ServerCommit,
                ServerCommit = kind == Switch ? server.QuickCommit : server.Live!.PreviousServerCommit,
            };
            if (job.PreviousServerCommit is null || job.ServerCommit is null) return null;
            if (kind == Switch && !QuickMasterPolicy.Same(job.PreviousServerCommit, record.CheckedServerBase))
                return null;
        }
        return Offer(Save(record with { Job = job }, record.State, kind == TakeBack ? record.Reason : null));
    }

    private static QuickMasterJobOffer Offer(QuickChangeRecord record)
        => new(record.Job!.Id, record.Job.Kind, record.CardKey, record.Job.SiteSha256, record.Job.PreviousSiteSha256,
            record.Job.ExpectedLiveCommit, record.Job.ServerCommit, record.Job.PreviousServerCommit,
            record.Job.ServerCommit is null ? null : record.CheckedServerBase,
            record.Job.ServerCommit is not null && record.Job.Kind == Switch ? record.Check : null);

    /// <summary>The last look before the link changes. The program holds the deploy lock, so nothing else changes it.</summary>
    private DeployOutcome<string> Confirm(View view, QuickChangeRecord record, QuickMasterJob job, string? current)
    {
        var expected = current == job.PreviousSiteSha256;
        if (job.ServerCommit is not null && (!expected
            || !QuickMasterPolicy.Same(view.Studio.ServerCommit, job.PreviousServerCommit)))
        {
            Fail(record, job, QuickMasterPolicy.BaseChanged, false);
            return DeployOutcome<string>.Conflict(QuickMasterPolicy.BaseChanged);
        }
        if (job.Kind == TakeBack)
        {
            // Without this change on the host there is nothing to take back.
            if (job.ServerCommit is null && !expected && current != job.SiteSha256)
            {
                Finish(view, record, job);
                return DeployOutcome<string>.Conflict(QuickMasterPolicy.NoLongerLive);
            }
        }
        else
        {
            var began = job.State == QuickMasterJobStates.Switching;
            // Undo can win the race between the offer and the host taking the deploy lock.
            if (!began && view.Live.Any(QuickRollback.Pending))
            {
                Fail(record, job, QuickMasterPolicy.DeployRunning, true);
                return DeployOutcome<string>.Conflict(QuickMasterPolicy.DeployRunning);
            }
            var refusal = !began ? Refusal(view, record, Cards(view.Project))
                : !QuickMasterPolicy.Same(view.Commit, job.ExpectedLiveCommit) ? new(QuickMasterPolicy.BaseChanged, true) : null;
            if (refusal is null && !expected && !(began && current == job.SiteSha256))
                refusal = new(QuickMasterPolicy.LinkChanged, true);
            if (refusal is not null)
            {
                Refuse(record with { Job = Ended(job, QuickMasterJobStates.Failed, refusal.Reason) }, refusal);
                return DeployOutcome<string>.Conflict(refusal.Reason);
            }
        }
        Save(record with { Job = job with { State = QuickMasterJobStates.Switching, AtUtc = Now } }, record.State, record.Reason);
        return DeployOutcome<string>.Ok(QuickMasterJobStates.Switching);
    }

    private void Finish(View view, QuickChangeRecord record, QuickMasterJob job)
    {
        if (job.ServerCommit is not null) _restartUntil = DateTime.MinValue;
        var done = record with { Job = Ended(job, QuickMasterJobStates.Succeeded) };
        if (job.Kind == Switch)
        {
            Audit(record, "quick-change-live", $"Quick change {record.CardKey} is live in Master at commit {record.QuickCommit}.");
            Save(done with { Live = new(null, Now, null, null) { PreviousSiteSha256 = job.PreviousSiteSha256,
                PreviousServerCommit = job.PreviousServerCommit } }, QuickChangeStates.Live, null);
            return;
        }
        Audit(record, "quick-change-taken-back", $"Quick change {record.CardKey} taken back: {record.Reason}");
        var above = QuickRollback.Affected(record, view.Records).Select(item => item.Record).ToArray();
        // The root goes last: after a stop in between, the next round finds the rest through it.
        for (var i = above.Length - 1; i > 0; i--)
            Save(above[i], QuickChangeStates.TakenBack, QuickChangeWatchPolicy.BuiltOn(above[i - 1].CardKey));
        Save(done, QuickChangeStates.TakenBack, record.Reason);
    }

    private void Fail(QuickChangeRecord record, QuickMasterJob job, string problem, bool again)
    {
        if (job.ServerCommit is not null) _restartUntil = DateTime.MinValue;
        var ended = record with { Job = Ended(job, QuickMasterJobStates.Failed, problem) };
        logger.LogWarning("quick-change card={CardKey} job={Kind} failed: {Problem}", record.CardKey, job.Kind, problem);
        // A take back keeps its cause and is tried again until the change is gone.
        if (job.Kind == TakeBack) Save(ended, record.State, record.Reason);
        else Refuse(ended, new(problem, !again));
    }

    private QuickMasterJob Ended(QuickMasterJob job, string state, string? problem = null)
        => job with { State = state, AtUtc = Now, Problem = problem };

    // ---- Reads and writes ---------------------------------------------------

    private View? Read()
    {
        if (instance.SourceProject is not { } source || instance.Overlay(source) is not { } studio) return null;
        var project = deploy.ResolveDeploySettingsProject(source) ?? source;
        var records = store.ReadQuickChanges(project)
            .Where(record => record is { Target: QuickMarkTargets.Master, QuickCommit: not null }).ToArray();
        return new(project, studio, records,
            QuickMasterPolicy.LiveChanges(studio.ServerCommit, studio.InterfaceSwitchedAtUtc, records));
    }

    private ILookup<string, TaskInfo> Cards(string project) => scanner.ScanAllJobsWithArchive()
        .Where(card => string.Equals(card.ProjectName, project, StringComparison.OrdinalIgnoreCase))
        .ToLookup(card => string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key, StringComparer.OrdinalIgnoreCase);

    private QuickMasterPolicy.Refusal? Refusal(View view, QuickChangeRecord record, ILookup<string, TaskInfo> cards)
        => record.Server && !QuickMasterPolicy.Same(view.Studio.ServerCommit, record.CheckedServerBase)
            ? new(QuickMasterPolicy.BaseChanged, true)
            : record.Server && deploy.DeploySettings(view.Project)?.QuickScope != QuickScopes.InterfaceAndServer
            ? new("The Owner has not enabled short checks for the server.", true)
            : QuickMasterPolicy.SwitchRefusal(deploy.DeploySettings(view.Project) ?? store.ReadSettings(view.Project),
                view.Studio.DeployRunning, view.Commit, record.BaseCommit)
            ?? (QuickChangeWatchPolicy.Decide(evidence.Read(record, cards[record.CardKey].FirstOrDefault())) is
                { State: QuickChangeStates.TakenBack } red ? new(red.Reason!, true)
                : record.Check is not { RunId: { } run, SiteSha256: not null } || outputs.Open(run, QuickCheckRuns.SiteFile) is null
                    ? new(QuickChangeLiveService.NoFiles, true) : null);

    private void Refuse(QuickChangeRecord record, QuickMasterPolicy.Refusal refusal)
        => Save(record, refusal.Final ? QuickChangeStates.Refused : record.State, refusal.Reason);

    private QuickChangeRecord Save(QuickChangeRecord record, string state, string? reason)
    {
        var saved = record with
        {
            State = state, Reason = reason,
            States = state == record.State ? record.States : [.. record.States, new(state, Now)],
        };
        // The reason a change waits for is decided every round and seldom changes.
        if (store.ReadQuickChanges(record.Project).FirstOrDefault(item => item.CardKey == record.CardKey) is { } stored
            && (stored.State, stored.Reason, stored.Job, stored.Live, stored.TestedAtUtc)
                == (state, reason, saved.Job, saved.Live, saved.TestedAtUtc)) return saved;
        store.SaveQuickChange(saved);
        logger.LogInformation("quick-change card={CardKey} target=master state={State} job={Kind}:{JobState} reason={Reason}",
            saved.CardKey, state, saved.Job?.Kind, saved.Job?.State, reason);
        return saved;
    }

    private void Audit(QuickChangeRecord record, string action, string detail)
        => store.AppendAudit(record.Project, [new(Now, Actor, action, null, null, InstanceDeployService.EnvironmentId, detail)]);

    private static IEnumerable<QuickChangeRecord> Waiting(View view)
        => view.Records.Where(record => record.State == QuickChangeStates.CheckGreen && !IsSwitching(record))
            .OrderBy(record => record.States[0].AtUtc);

    private static QuickChangeRecord? Find(View view, string id) => view.Records.FirstOrDefault(record => record.Job?.Id == id);

    private static bool IsOpen(QuickChangeRecord record) => record.State is QuickChangeStates.CheckGreen or QuickChangeStates.Live || QuickRollback.Pending(record);

    private static bool IsSwitching(QuickChangeRecord record) => record.Job?.State == QuickMasterJobStates.Switching;

    // Older records can retain an offer after a final refusal or a replacement deploy.
    private static bool IsOpenJob(QuickChangeRecord record)
        => IsSwitching(record) || record.Job is { State: QuickMasterJobStates.Offered } job
            && (job.Kind == Switch ? record.State == QuickChangeStates.CheckGreen : QuickRollback.Pending(record));

    private bool IsDue(QuickChangeRecord record)
        => record.Job is not { State: QuickMasterJobStates.Failed } failed || Now - failed.AtUtc >= QuickMasterPolicy.RetryAfter;

    private static DeployOutcome<T> Unknown<T>() => DeployOutcome<T>.NotFound("Studio has no such open job.");

    private static string Clean(string? reason)
    {
        var text = new string((reason ?? "").Select(character => char.IsControl(character) ? ' ' : character).ToArray()).Trim();
        return text.Length == 0 ? "The program studio-quick reported a failure without a reason."
            : text.Length <= LongestReason ? text : text[..LongestReason];
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
