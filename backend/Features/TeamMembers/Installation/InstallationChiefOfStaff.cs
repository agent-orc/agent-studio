using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Magazine;
using AgentStudio.Operator;
using AgentStudio.Security;
using AgentStudio.TaskServer;

namespace AgentStudio.TeamMembers;

public sealed class InstallationChiefOfStaff
{
    internal const string Role = InstallationAssignments.Chief;
    private const string Duty = InstallationMeasurements.Decisions;
    private const string Scope = InstallationModelWatch.ScopeId;

    private readonly InstallationModelWatch _installation;
    private readonly AccessSecurityStore _security;
    private readonly TeamMemberSchedulingService _scheduling;
    private readonly DecisionDeskReadModel _desk;
    private readonly DecisionDeskJournal _projection;
    private readonly OperatorCoordinationStore _journal;
    private readonly MagazineStore _magazine;
    private readonly StudioDecisionStore _decisions;
    private readonly ILogger<InstallationChiefOfStaff> _logger;
    private readonly SemaphoreSlim _sweep = new(1, 1);
    private (int Activation, DateTime Hour, DateTime Daily, DateTime Weekly)? _lastComposition;

    internal InstallationChiefOfStaff(InstallationModelWatch installation, AccessSecurityStore security,
        TeamMemberSchedulingService scheduling, DecisionDeskReadModel desk, DecisionDeskJournal projection,
        OperatorCoordinationStore journal, MagazineStore magazine, ILogger<InstallationChiefOfStaff> logger,
        StudioDecisionStore decisions)
    {
        _installation = installation;
        _security = security;
        _scheduling = scheduling;
        _desk = desk;
        _projection = projection;
        _journal = journal;
        _magazine = magazine;
        _decisions = decisions;
        _logger = logger;
    }

    internal static DateTime Hour(DateTime now) => now.Date.AddHours(now.Hour);

    internal OperatorAttentionResponse ShowReminders(OperatorAttentionResponse current)
    {
        if (current.DecisionCount == 0) return current;
        var reminded = ActiveReminders();
        return current with
        {
            Items = current.Items.Select(item => item.IsDecision && reminded.Contains(item.Id)
                ? item with { Reason = Reminder(item.Reason) } : item).ToArray(),
        };
    }

    internal string ShowReminder(string id, string? dossierProject, string reason) =>
        ActiveReminders().Contains(InstallationDecision.Identity(id, dossierProject)) ? Reminder(reason) : reason;

    private static string Reminder(string reason) => "Overdue decision. " + reason;

    private HashSet<string> ActiveReminders()
    {
        if (_installation.CurrentActivation(Role) is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow }
            || _security.InstallationTeamMemberPrincipal(Role) is null) return [];
        var receipts = _scheduling.Receipts(Scope);
        var latest = receipts.Where(row => row.InstallationDuty?.Decisions is not null)
            .OrderByDescending(row => row.WindowEndUtc).ThenByDescending(row => row.CreatedAtUtc)
            .Select(row => row.InstallationDuty!.Decisions!).FirstOrDefault();
        var reminded = ReminderIds(receipts);
        reminded.IntersectWith(latest?.Overdue ?? []);
        return reminded;
    }

    internal async Task SweepAsync(DateTime now, CancellationToken ct)
    {
        if (!await _sweep.WaitAsync(0, ct)) return;
        try { await RunAsync(now, ct); }
        finally { _sweep.Release(); }
    }

    private async Task RunAsync(DateTime now, CancellationToken ct)
    {
        if (_installation.CurrentActivation(Role) is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow } activation
            || _security.InstallationTeamMemberPrincipal(Role) is not { } principal) return;

        var hour = Hour(now);
        var daily = InstallationEdition.LatestDue(now, weekly: false);
        var weekly = InstallationEdition.LatestDue(now, weekly: true);
        var slot = (activation.ActivationRevision, hour, daily.DueUtc, weekly.DueUtc);
        if (_lastComposition == slot) return;

        var receipts = _scheduling.Receipts(Scope);
        var previous = receipts.Where(row => row.InstallationDuty?.Decisions is not null)
            .OrderByDescending(row => row.WindowEndUtc).ThenByDescending(row => row.CreatedAtUtc).FirstOrDefault();

        if (previous?.WindowEndUtc != hour || previous.ActivationRevision != activation.ActivationRevision)
        {
            var watch = await _desk.ReadInstallationAsync(now, previous?.InstallationDuty?.Decisions,
                ReminderIds(receipts), ct);
            var prior = receipts.Where(row => row.WindowEndUtc == hour.AddHours(-24))
                .Select(row => row.InstallationDuty?.Decisions).OfType<InstallationDecisions>().LastOrDefault();
            var period = new MeasurementPeriod(hour.AddHours(-1), hour, hour);
            var goal = InstallationMeasurements.Evaluate(InstallationMeasurements.DecisionAge, period, now,
                AgeInput(watch), prior is null ? null : AgeInput(prior));
            var snapshot = new InstallationDutySnapshot(Duty, principal, period, "hourly",
                watch.Unavailable == 0 ? "covered" : "partial",
                watch.Unavailable == 0 ? [] : ["Some decision details were unavailable at reconciliation."],
                hour.AddHours(1), [goal], []) { Decisions = watch };
            var recorded = _installation.WithActiveDuty(Role, activation.ActivationRevision, principal,
                current => _scheduling.RecordInstallationDuty(current, now, snapshot));
            if (recorded is null) return;
            receipts = [.. receipts, recorded];
        }

        // Include previously published editions so late facts remain eligible after a restart.
        // Consult the full retained journal once per publication sweep, with bounded I/O.
        var existing = _magazine.List(MagazineScope.Installation, includeArchived: true)
            .Select(row => InstallationEdition.Parse(row.Slug)).OfType<InstallationEdition>();
        var editions = existing.Concat(new[] { daily, weekly }.Where(edition => edition.DueUtc >= activation.ActivatedAt))
            .Distinct().OrderBy(edition => edition.DueUtc).ToArray();
        if (editions.Length > 0)
        {
            var (rows, complete) = await ReadJournalAsync(editions.Min(edition => edition.Period.StartUtc), ct);
            var articles = _magazine.Snapshot(MagazineScope.Installation)
                .Where(row => !InstallationEdition.Reserved(row.Head.Slug)).ToArray();
            foreach (var edition in editions)
            {
                ct.ThrowIfCancellationRequested();
                var stored = _magazine.GetInstallationIssue(edition.Slug);
                var input = InstallationIssue.Compose(edition, receipts, rows, complete, articles, stored) with
                {
                    TeamChanges = _decisions.TeamChangeStories(null, edition.Period.StartUtc, edition.Period.CutoffUtc),
                };
                _installation.WithActiveDuty(Role, activation.ActivationRevision, principal, current =>
                {
                    _magazine.PublishInstallationIssue(input, current.TeamMemberId, principal);
                    return true;
                });
            }
        }
        _lastComposition = slot;
    }

    private static HashSet<string> ReminderIds(IEnumerable<TeamMemberOccurrenceReceipt> receipts) =>
        receipts.SelectMany(row => row.InstallationDuty?.Decisions?.Reminders ?? []).ToHashSet(StringComparer.Ordinal);

    private static MeasurementInput AgeInput(InstallationDecisions watch) =>
        new(watch.UrgentPast24Hours, watch.UrgentPast24Hours, 1 + watch.Unavailable, 1,
            watch.Unavailable == 0, watch.UrgentPast24Hours, watch.Open.Select(row => row.Id).ToArray());

    private async Task<(IReadOnlyList<InstallationRecordedDecision> Rows, bool Complete)> ReadJournalAsync(
        DateTime from, CancellationToken ct)
    {
        var rows = new List<InstallationRecordedDecision>();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await _projection.RecoverAsync(new DefaultHttpContext(), null, timeout.Token);
            long after = 0;
            while (true)
            {
                var page = await _journal.ReadAsync(null, after, timeout.Token, kind: "decided");
                if (page.Count == 0) return (rows, true);
                rows.AddRange(page.Where(row => row.TimeUtc >= from && row.Kind == "decided").Select(row =>
                {
                    var decision = row.Decision;
                    return new InstallationRecordedDecision(row.Cursor, row.TimeUtc, row.Project, decision?.ReceiptId,
                        decision?.OccurrenceId, decision?.Choice, decision?.Lane, row.Article);
                }));
                if (page[^1].Cursor <= after) throw new IOException("The decision journal cursor did not advance.");
                after = page[^1].Cursor;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException
            or JsonException or InvalidOperationException || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Installation decision journal coverage is partial");
            return (rows, false);
        }
    }
}

internal sealed record InstallationRecordedDecision(long Cursor, DateTime AtUtc, string Project,
    string? ReceiptId, string? OccurrenceId, string? Choice, string? Effect, OperatorJournalArticle? Article);
