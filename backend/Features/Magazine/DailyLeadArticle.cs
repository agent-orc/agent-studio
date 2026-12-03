using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.Magazine;

/// <summary>Text an authorized publisher has cleared for the article's entire audience.</summary>
public sealed record DailyLeadContribution(string Kind, string Title, string Detail,
    string? Reason = null, string? Effect = null, string? Receipt = null, long? Cursor = null,
    string? Reverses = null, string? Handoff = null, string? Subject = null, string? Actor = null,
    string? RecordedChoice = null)
{
    internal static IReadOnlyList<DailyLeadContribution> Validate(IReadOnlyList<DailyLeadContribution>? entries)
    {
        if (entries is null) return [];
        if (entries.Count > 20 || entries.Any(entry => entry is null
            || entry.Kind is not ("decision" or "recommendation" or "handoff" or "update")
            || string.IsNullOrWhiteSpace(entry.Title) || string.IsNullOrWhiteSpace(entry.Detail)
            || entry.Cursor is <= 0 || entry.Receipt is not null && entry.Cursor is not null
            || new[] { entry.Title, entry.Detail, entry.Reason, entry.Effect, entry.Receipt,
                    entry.Reverses, entry.Handoff, entry.Subject, entry.Actor, entry.RecordedChoice }
                .OfType<string>().Any(value => value.Length > 800 || value.Contains('\0')
                    || CredentialRedactor.ContainsToken(value))))
            throw new MagazineException(400, "magazine-daily-contribution-invalid",
                "Provide up to 20 daily contributions with a known kind, title and detail, and a single journal reference per decision.");
        return entries.ToArray();
    }
}

/// <summary>Publishes the workspace edition from public copy and scoped corroborating records.</summary>
public sealed class DailyLeadArticle
{
    private readonly MagazineStore magazine;
    private readonly OperatorCoordinationStore journal;
    private readonly ProjectRegistry projects;
    private readonly DecisionDeskPersonSteps personSteps;
    private readonly ILogger<DailyLeadArticle> logger;

    internal DailyLeadArticle(MagazineStore magazine, OperatorCoordinationStore journal, ProjectRegistry projects,
        DecisionDeskPersonSteps personSteps, ILogger<DailyLeadArticle> logger)
    {
        this.magazine = magazine;
        this.journal = journal;
        this.projects = projects;
        this.personSteps = personSteps;
        this.logger = logger;
    }

    internal const string Principal = "system:magazine-daily";
    private const string Prefix = "daily-lead-";

    internal static bool ReservedSlug(string slug) => slug.StartsWith(Prefix, StringComparison.Ordinal)
        && DateOnly.TryParseExact(slug[Prefix.Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _);

    internal async Task<MagazineArticle> PublishAsync(MagazineScope scope, DateOnly date, TimeZoneInfo zone,
        CancellationToken ct)
    {
        var stamp = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var slug = Prefix + stamp;
        if (magazine.Get(scope, slug, 1) is { } existing) return RequireLead(existing);

        var start = WeeklyIssueComposer.Cutoff(date.AddDays(-1), zone);
        var end = WeeklyIssueComposer.Cutoff(date, zone);
        bool InWindow(DateTime at) => at > start && at <= end;

        var workspaceProjects = projects.List().Where(project => !project.Archived
            && project.WorkspaceId == scope.Id).ToArray();
        var articles = magazine.Snapshot(scope)
            .Where(item => !ReservedSlug(item.Head.Slug)).ToDictionary(item => item.Head.Slug,
                item => item.Revisions.Where(revision => revision.At <= end && revision.Kind is "decision-brief" or "report")
                    .ToArray(), StringComparer.Ordinal);
        var decisions = new List<(DateTime At, long Cursor, string Text)>();
        var ownerSteps = new List<string>();
        var recommendations = new List<string>();
        var updates = new List<(DateTime At, string Text)>();
        var (journalRows, journalUnavailable) = await ReadJournalAsync(workspaceProjects, start, end, ct);

        var usedRows = new HashSet<long>();
        var seenReceipts = new HashSet<string>(StringComparer.Ordinal);
        var seenHandoffs = new HashSet<string>(StringComparer.Ordinal);
        var citedAccounts = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (sourceSlug, revisions) in articles)
        {
            var revision = revisions.LastOrDefault();
            if (revision is null || !InWindow(revision.At)) continue;
            var source = Cite(scope.ToString(), sourceSlug, revision.Revision, revision.Title);
            foreach (var contribution in revision.DailyContributions)
            {
                ct.ThrowIfCancellationRequested();
                var text = $"{Text(contribution.Title)}. {Text(contribution.Detail)}";
                switch (contribution.Kind)
                {
                    case "decision":
                        var recordedChoice = contribution.RecordedChoice ?? contribution.Detail;
                        var recorded = journalRows.FirstOrDefault(row =>
                            (row.Decision?.Choice ?? row.Text) == recordedChoice && (contribution.Receipt is { } receipt
                                ? row.Decision?.ReceiptId == receipt || row.AuditIds.Contains(receipt, StringComparer.Ordinal)
                                : row.Cursor == contribution.Cursor));
                        if (recorded is null)
                            updates.Add((revision.At, $"Decision account awaiting journal evidence. {text} {source}"));
                        else if (AddDecision(recorded, contribution, source))
                            citedAccounts.Add(sourceSlug);
                        break;
                    case "handoff":
                        var handoff = contribution.Handoff;
                        var step = handoff is not null && contribution.Subject is { } subject && !seenHandoffs.Contains(handoff)
                            ? await personSteps.ReadPublishedHostStep(handoff, subject, workspaceProjects, ct) : null;
                        if (step is { Status: "required", Kind: "runner-principal" or "host-enrollment", Surface: { } surface }
                            && step.Subject == contribution.Subject && step.Instruction == contribution.Detail)
                        {
                            seenHandoffs.Add(handoff!);
                            ownerSteps.Add($"**{Text(step.Title)}.** {Text(contribution.Subject!)}. "
                                + $"{Text(contribution.Detail)} [{Text(surface.Label)}]({FlowLink(surface.Href)}). "
                                + $"Required authority: {Text(step.Actor ?? "Owner")}. Completion: {Text(step.Success)} {source}");
                        }
                        else if (handoff is null || !seenHandoffs.Contains(handoff))
                            updates.Add((revision.At, $"Owner step unconfirmed. {Text(contribution.Title)}. {source}"));
                        break;
                    case "recommendation":
                        recommendations.Add($"{text} {source}");
                        break;
                    case "update":
                        updates.Add((revision.At, $"{text} {source}"));
                        break;
                }
            }

            foreach (var suggestion in revision.Items.Where(item => item.NeedsOwner))
                recommendations.Add($"{Text(suggestion.Headline)}. {Text(suggestion.Proposal)} {source}");
        }

        // DD-07 can attach an exact older revision. The link proves publication, not
        // clearance to copy private actor names, card keys, audit IDs or journal text.
        foreach (var row in journalRows.OrderBy(row => row.TimeUtc).ThenBy(row => row.Cursor))
        {
            if (row.Article is not { } link || row.ArticleRestricted || link.Scope != scope.ToString()
                || !articles.TryGetValue(link.Slug, out var revisions)
                || revisions.FirstOrDefault(revision => revision.Revision == link.Revision) is not { } revision) continue;
            if (AddDecision(row, null, Cite(link.Scope, link.Slug, link.Revision, revision.Title)))
                citedAccounts.Add(link.Slug);
        }

        foreach (var (sourceSlug, revisions) in articles)
        {
            if (revisions.LastOrDefault() is not { } revision || !InWindow(revision.At)
                || revision.DailyContributions.Count != 0 || citedAccounts.Contains(sourceSlug)) continue;

            // Existing OP-16 accounts and other free-text publications are citations.
            // Their prose does not establish a receipt or a currently protected step.
            var source = Cite(scope.ToString(), sourceSlug, revision.Revision, revision.Title);
            updates.Add((revision.At, $"Published account. {source} Details verified by the daily lead: unknown."));
        }

        var body = new StringBuilder()
            .AppendLine($"Coverage: {start:u} through {end:u}.")
            .AppendLine();
        if (journalUnavailable)
            body.AppendLine("Some scoped decision journal evidence was unavailable.").AppendLine();
        Section("Decisions taken", decisions.OrderBy(decision => decision.At).ThenBy(decision => decision.Cursor)
            .Select(decision => decision.Text).ToArray(), "No workspace-published decision could be confirmed from the available journal evidence.");
        Section("Owner steps", ownerSteps, "No protected owner step was verified for this issue.");
        if (recommendations.Count > 0) Section("Pending recommendations", recommendations, "");
        Section("Chronology", updates.OrderBy(update => update.At).Select(update => $"{update.At:u} • {update.Text}").ToList(),
            "No routine updates or additional accounts were available.");
        var title = $"Workspace daily brief · {stamp}";
        var summary = "Decisions taken, verified owner steps, and the day’s chronology.";
        ct.ThrowIfCancellationRequested();
        try
        {
            return magazine.Upsert(scope, slug, new(title, summary, body.ToString(), "decision-brief", null, []),
                Principal, expectedRevision: null).Article;
        }
        catch (MagazineException ex) when (ex.Code == "if-match-required" && magazine.Get(scope, slug, 1) is { } winner)
        {
            return RequireLead(winner);
        }

        bool AddDecision(OperatorLogEntry row, DailyLeadContribution? copy, string source)
        {
            if (!usedRows.Add(row.Cursor)) return false;
            IReadOnlyList<string> ids = row.Decision is { } receipt ? [receipt.ReceiptId] : row.AuditIds;
            if (ids.Any(id => seenReceipts.Contains(id))) return false;
            seenReceipts.UnionWith(ids);
            // Identity fields from a private record are rendered only if the
            // precise value is already present in the workspace-published text.
            string PublicValue(string value) => copy is not null &&
                new[] { copy.Title, copy.Detail, copy.Reason, copy.Effect, copy.Actor }.OfType<string>()
                    .Any(field => field.Contains(value, StringComparison.Ordinal))
                ? Text(value) : "unknown";
            string[] PublicIdentifiers(IEnumerable<string> values) => values.Where(value => value.Length is > 0 and <= 120)
                .Select(PublicValue).Where(value => value != "unknown").Take(8).ToArray();
            var actor = copy?.Actor == row.Actor ? Text(row.Actor) : PublicValue(row.Actor);
            var cards = PublicIdentifiers(row.CardKeys);
            var audits = PublicIdentifiers(row.AuditIds);
            var choice = copy is null ? "unknown in structured evidence" : Text(copy.Detail);
            var reason = copy?.Reason is { } why ? Text(why) : "unknown";
            var effect = copy?.Effect is { } observed ? Text(observed) : "unknown";
            var reversal = copy?.Reverses is { } prior ? $" Reported reversal of {Text(prior)}." : "";
            var time = copy is null ? "unknown in published evidence" : row.TimeUtc.ToString("u", CultureInfo.InvariantCulture);
            var keys = cards.Length == 0 ? "" : $" Cards: {string.Join(", ", cards)}.";
            var audit = audits.Length == 0 ? "" : $" Audit: {string.Join(", ", audits)}.";
            var heading = copy is null ? "Recorded decision" : Text(copy.Title);
            decisions.Add((row.TimeUtc, row.Cursor, $"**{heading}.** Time: {time}. Actor: {actor}. Choice: {choice}. "
                + $"Reason: {reason}. Observed effect: {effect}.{reversal}{keys}{audit} {source} "
                + "[Open Decision Desk](#/decision-desk)."));
            return true;
        }

        void Section(string heading, IReadOnlyList<string> lines, string empty)
        {
            body.AppendLine("## " + heading).AppendLine();
            if (lines.Count == 0) body.AppendLine(empty);
            var bytes = 0;
            var shown = 0;
            foreach (var line in lines)
            {
                bytes += Encoding.UTF8.GetByteCount(line) + 4;
                if (bytes > MagazineLimits.MaxBodyBytes / 5) break;
                body.AppendLine("- " + line);
                shown++;
            }
            if (lines.Count > shown) body.AppendLine($"\n{lines.Count - shown} additional entries in the source records.");
            body.AppendLine();
        }
    }

    private async Task<(IReadOnlyList<OperatorLogEntry> Rows, bool Unavailable)> ReadJournalAsync(
        IReadOnlyList<ProjectRecord> workspaceProjects, DateTime start, DateTime end, CancellationToken ct)
    {
        var journalRows = new List<OperatorLogEntry>();
        var journalUnavailable = false;
        // A journal entry alone never authorizes redistributing its content.
        foreach (var project in workspaceProjects)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                long after = 0;
                while (true)
                {
                    var page = await journal.ReadAsync(project.DisplayName, after, deadline.Token, project, kind: "decided");
                    if (page.Count == 0) break;
                    journalRows.AddRange(page.Where(row => row.TimeUtc > start && row.TimeUtc <= end && row.Kind == "decided"
                        && ProjectAccessAuthorization.Matches(project, row.Project)));
                    var next = page[^1].Cursor;
                    if (next <= after) throw new IOException("The decision journal cursor did not advance.");
                    after = next;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
                or JsonException or InvalidOperationException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                journalUnavailable = true;
                logger.LogWarning(ex, "Daily lead could not read a scoped journal");
            }
        }

        return (journalRows, journalUnavailable);
    }

    internal static string RevisionLink(string scope, string slug, int revision)
        => $"#/magazine/{Uri.EscapeDataString(scope)}/{Uri.EscapeDataString(slug)}/{revision}";

    private static string Cite(string scope, string slug, int revision, string title)
        => $"[Source: {Text(title)}]({RevisionLink(scope, slug, revision)})";

    private static string FlowLink(string href) => href.StartsWith('/') ? "#" + href : href;

    private static string Text(string value)
    {
        var escaped = new StringBuilder();
        foreach (var ch in value.Take(800))
        {
            if (char.IsControl(ch)) { escaped.Append(' '); continue; }
            if (ch is >= '!' and <= '~' && !char.IsAsciiLetterOrDigit(ch)) escaped.Append('\\');
            escaped.Append(ch);
        }
        return escaped.ToString().Trim();
    }

    private static MagazineArticle RequireLead(MagazineArticle article)
        => article is { Kind: "decision-brief", Author.Principal: Principal } ? article
            : throw new MagazineException(409, "magazine-daily-lead-conflict", "The dated daily lead slug is already in use.");
}
