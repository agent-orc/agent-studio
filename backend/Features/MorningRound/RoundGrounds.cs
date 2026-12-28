using System.Globalization;
using System.Text.RegularExpressions;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Deploy;
using AgentStudio.Goals;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.Tokens;

namespace AgentStudio.MorningRound;

/// <summary>The collected grounds of one session. <paramref name="Values"/> are the member's own current facts by id.</summary>
internal sealed record RoundCollection(IReadOnlyList<RoundFact> Facts, RoundMaterial Material, IReadOnlyDictionary<string, string> Values);

/// <summary>The own values of a member in an earlier round.</summary>
internal sealed record RoundPast(DateOnly Date, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// Reads what a member knows for its text (AGT-5544): its key figure through the services behind the routes of
/// the page, its goals, its open decisions, its last report and the cards these name.
/// </summary>
internal sealed partial class RoundGrounds(DecisionBriefList decisions, DeployService deploy, ProjectOperationsService operations,
    ProjectBugsService bugs, ProjectCycleTimeService cycleTime, QuotaService quota, GoalService goals, GoalStateService goalStates,
    TeamMemberItemStore items, TeamMemberReportStore reports, StudioDecisionStore records, TaskScannerService scanner,
    MorningRoundService rounds, IConfiguration configuration, TimeProvider clock, ILogger<RoundGrounds> logger)
{
    private const int MaxGoals = 4;
    private const int MaxDecisions = 6;
    private const int MaxReportLines = 4;
    private static readonly AccessViewer Everything = new(null, null, false);

    /// <summary>The language of the texts: the one of the installation's readers, and German without one. A workspace has none of its own.</summary>
    internal static string LanguageOf(IConfiguration configuration)
        => configuration["Cards:ReaderLanguage"]?.Trim() is { Length: > 0 and <= 60 } language ? language : "German";

    internal string Language => LanguageOf(configuration);

    /// <summary>The grounds of a member, or null while the task board is not loaded after a start.</summary>
    internal async Task<RoundCollection?> CollectAsync(ProjectRecord project, TeamMemberActivationV1 member, DateOnly date,
        RoundPast? previous, RoundPast? lastWeek, CancellationToken ct)
    {
        if (await decisions.ReadFor(Everything, ct) is not { } waiting) return null;
        var zone = rounds.Zone(project);
        var role = RoundTeam.RoleOf(member);
        var facts = new RoundFacts();
        ReadFigure(role, project, waiting, zone, facts);

        var ownGoals = Read("goals", facts, () => Goals(project, member, facts), []);
        var open = Read("decisions", facts, () => Decisions(project, member, waiting, zone, facts), []);
        var report = Read("last report", facts, () => LastReport(project, member, zone, facts), null);
        var cards = Read("cards", facts, () => Cards(project, facts), []);
        var values = facts.Values;

        Compare(facts, previous, lastWeek, date);
        var colleagues = role == RoundTeam.ChiefOfStaff
            ? Read<IReadOnlyList<RoundColleague>>("texts of the others", facts, () => Colleagues(project, date, facts), []) : null;
        if (colleagues is not null) cards = Cards(project, facts);
        return new(facts.Facts, new RoundMaterial(Language, facts.Meanings)
        {
            Cards = cards, Goals = ownGoals, Decisions = open, LastReport = report, Unreadable = facts.Unreadable,
            PreviousText = Read("previous text", facts, () => PreviousText(project, member, date), null), Colleagues = colleagues,
        }, values);
    }

    /// <summary>
    /// The grounds of a session that may object (AGT-5547): the member's own figure and goals, and the main sentence
    /// and sources of each other text. Null while the task board is not loaded after a start.
    /// </summary>
    internal async Task<RoundCollection?> CollectForObjectionAsync(ProjectRecord project, TeamMemberActivationV1 member,
        IReadOnlyList<RoundMember> others, CancellationToken ct)
    {
        if (await decisions.ReadFor(Everything, ct) is not { } waiting) return null;
        var facts = new RoundFacts();
        ReadFigure(RoundTeam.RoleOf(member), project, waiting, rounds.Zone(project), facts);
        var ownGoals = Read("goals", facts, () => Goals(project, member, facts), []);
        var values = facts.Values;
        var statements = others.Select(other => Statement(other, facts)).ToArray();
        var cards = Read("cards", facts, () => Cards(project, facts), []);
        return new(facts.Facts, new RoundMaterial(Language, facts.Meanings)
        {
            Cards = cards, Goals = ownGoals, Unreadable = facts.Unreadable, Statements = statements,
        }, values);
    }

    /// <summary>The main sentence of a colleague. Its sources become facts, so an objection can name them.</summary>
    private static RoundStatement Statement(RoundMember other, RoundFacts facts)
    {
        var text = other.Text!;
        foreach (var fact in text.Facts.Where(fact => text.Say.Contains($"{{f:{fact.Id}}}", StringComparison.Ordinal))) Quote(other.RoleId, fact, facts);
        for (var index = 0; index < text.Sources.Count; index++)
        {
            var source = text.Sources[index];
            if (source.Kind == RoundSourceKinds.Card) facts.Card(source.Ref);
            facts.Add(new(source.Kind == RoundSourceKinds.Card ? "card." + RoundFacts.Part(source.Ref) : $"{other.RoleId}.source.{index + 1}",
                source.Kind, source.Ref), "");
        }
        return new(other.InstanceId!, other.RoleId, Quoted(other.RoleId, text.Say, facts), text.Mark, text.Sources);
    }

    private void ReadFigure(string role, ProjectRecord project, WaitingDecisions waiting, TimeZoneInfo zone, RoundFacts facts)
    {
        var now = clock.GetUtcNow();
        switch (role)
        {
            case RoundTeam.ChiefOfStaff:
                RoundFigures.Questions(facts, waiting, project.Id, zone);
                break;
            case RoundTeam.ReleaseManager:
                Figure("deploys", () =>
                {
                    DeployPage<Deployment> Page(string state, DateTime? since, int limit)
                        => deploy.DeploymentPage(project.DisplayName, null, state, since, 0, limit) ?? throw Unknown();
                    var week = now.UtcDateTime.AddDays(-7);
                    RoundFigures.Deploys(facts, Page(DeploymentStates.Succeeded, week, 1), Page(DeploymentStates.Failed, week, 1));
                    if (Page(DeploymentStates.Succeeded, null, 1).Items is not [var live]) return;
                    var metrics = Read("errors since the switch", facts, () => operations.Read(project.DisplayName)?.Environments
                        .FirstOrDefault(row => row.Environment.Id == live.EnvironmentId)?.Metrics, null);
                    RoundFigures.Live(facts, live, deploy.Releases(project.DisplayName)?.FirstOrDefault(release => release.Id == live.ReleaseId), metrics, zone);
                });
                break;
            case RoundTeam.DeploymentHosting:
                Figure("environments", () => RoundFigures.Environments(facts,
                    (operations.Read(project.DisplayName) ?? throw Unknown()).Environments, zone));
                break;
            case RoundTeam.QualityLead:
                Figure("bugs", () =>
                {
                    // The page and the service count bugs per UTC day.
                    var today = DateOnly.FromDateTime(now.UtcDateTime);
                    RoundFigures.Bugs(facts, bugs.Read(project.Id, today.AddDays(-7), today) ?? throw Unknown());
                });
                break;
            case RoundTeam.ReviewLead:
                Figure("review", () => RoundFigures.Review(facts, cycleTime.Build(project.Id, "7d", now.UtcDateTime) ?? throw Unknown()));
                RoundFigures.Accept(facts, waiting, project.Id);
                break;
            case RoundTeam.CostController:
                Figure("quota", () =>
                {
                    if (!Quota(facts, now.UtcDateTime, zone)) throw new InvalidDataException("No subscription reports a weekly quota.");
                });
                break;
        }

        void Figure(string name, Action read) => Read<object?>(name, facts, () => { read(); return null; }, null);

        InvalidDataException Unknown() => new($"The project {project.Id} is unknown to the source of this figure.");
    }

    private bool Quota(RoundFacts facts, DateTime now, TimeZoneInfo zone)
    {
        var report = quota.GetCached();
        var expected = new Dictionary<UsageCliWindow, double>();
        var clis = report.Snapshots.Select(snapshot =>
        {
            var cli = UsageCockpitEndpoints.ProjectCli(snapshot, report.TtlSeconds, primary: false, now, limited: null, limitSourceAvailable: false);
            foreach (var (window, source) in cli.Windows.Zip(snapshot.Windows))
                if (SelectionQuotaMath.Project(source, now, 100) is { } projection) expected.TryAdd(window, projection.ProjectedUsedPct);
            return cli;
        }).ToArray();
        return RoundFigures.Quota(facts, clis, expected, now, zone);
    }

    /// <summary>The open goals the member leads; a goal without a team lead belongs to its answering member, as on the page.</summary>
    private IReadOnlyList<RoundGoal> Goals(ProjectRecord project, TeamMemberActivationV1 member, RoundFacts facts)
    {
        if (goals.List(project.Id) is not { } list || member.Handle is null) return [];
        var own = goalStates.WithStates(project.Id, list).Items.Where(goal =>
                goal.State is not ("draft" or "rejected" or "achieved" or "closed" or "dropped")
                && (goal.TeamLeadInstance ?? (goal.TeamLeadRole is null ? goal.Owner : null)) == member.Handle)
            .Take(MaxGoals).ToArray();
        foreach (var goal in own)
        {
            void Add(string part, string value, string form, string meaning)
                => facts.Add(new($"goal.{RoundFacts.Part(goal.Key)}.{part}", RoundSourceKinds.Goal, goal.Key, value, form), $"Goal {goal.Key}: {meaning}");
            Add("state", goal.ComputedState ?? goal.State, RoundFactForms.Text, "its state.");
            if (goal.Milestones.Length > 0)
            {
                Add("steps", goal.Milestones.Length.ToString(CultureInfo.InvariantCulture), RoundFactForms.Number, "all steps.");
                Add("steps-reached", goal.Milestones.Count(step => step.State == "reached").ToString(CultureInfo.InvariantCulture),
                    RoundFactForms.Number, "reached steps.");
            }
            if (DateOnly.TryParseExact(goal.TargetDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                Add("due", goal.TargetDate!, RoundFactForms.Date, "its target day.");
        }
        return own.Select(goal => new RoundGoal(goal.Key, RoundFacts.Cut(goal.Title, RoundFacts.MaxTitle), goal.ComputedState ?? goal.State)).ToArray();
    }

    /// <summary>The member's own open decisions, for the chief of staff every question that waits; the earliest deadline first.</summary>
    private IReadOnlyList<RoundDecision> Decisions(ProjectRecord project, TeamMemberActivationV1 member, WaitingDecisions waiting,
        TimeZoneInfo zone, RoundFacts facts)
    {
        var chief = RoundTeam.RoleOf(member) == RoundTeam.ChiefOfStaff;
        var requests = items.List(project.WorkspaceId).Where(item => item.Kind == TeamMemberItemKinds.DecisionRequest
                && TeamMemberItemStates.IsDecidable(item.State) && (item.Project is null || item.Project == project.Id || item.Project == project.DisplayName))
            .ToArray();
        var open = requests.Where(item => member.OwnsRecord(item.TeamMemberId, item.InstanceId))
            .Select(item => (Decision: Request(item), item.DeadlineUtc)).ToList();
        if (chief)
            open.AddRange(RoundFigures.Waiting(waiting, project.Id, DecisionBriefGroups.Questions).Select(item => (Question(item),
                item.SubjectKind == "record" ? requests.FirstOrDefault(request => request.DecisionId == item.SubjectKey)?.DeadlineUtc : null)));
        return open.DistinctBy(row => row.Decision.SubjectKey, StringComparer.Ordinal).OrderBy(row => row.DeadlineUtc ?? DateTime.MaxValue)
            .Take(MaxDecisions).Select(row =>
            {
                var key = row.Decision.SubjectKey;
                if (row.DeadlineUtc is { } deadline)
                    facts.Add(new($"decision.{RoundFacts.Part(key)}.deadline", RoundSourceKinds.Figure, "decision:" + key,
                        RoundFigures.Day(deadline, zone), RoundFactForms.Date), $"The deadline of decision {key}.");
                facts.CardsIn(row.Decision.Question);
                facts.CardsIn(row.Decision.Text);
                return row.Decision;
            }).ToArray();
    }

    private RoundDecision Request(TeamMemberItemV1 item)
        => item.DecisionId is { } id && records.Read(id) is { } record ? Recorded(record, item.Body, item.RecommendedOption)
            : new(item.DecisionId ?? item.Id, RoundFacts.Cut(item.Title, RoundFacts.MaxTitle), RoundFacts.Cut(item.Body, RoundFacts.MaxText), [],
                item.RecommendedOption is { } option ? RoundFacts.Cut(option, RoundFacts.MaxTitle) : null);

    private RoundDecision Question(DecisionBriefItem item)
        => item.SubjectKind == "record" && records.Read(item.SubjectKey) is { } record ? Recorded(record, item.ShortText, item.Recommended)
            : new(item.SubjectKey, RoundFacts.Cut(item.Title, RoundFacts.MaxTitle), RoundFacts.Cut(item.ShortText, RoundFacts.MaxText), [], item.Recommended);

    private static RoundDecision Recorded(StudioDecisionRecord record, string text, string? recommended)
        => new(record.Id, RoundFacts.Cut(record.Question, RoundFacts.MaxTitle), RoundFacts.Cut(text, RoundFacts.MaxText),
            record.Options.Take(RoundTextValidator.MaxDecisionNotes).Select(option => new RoundOption(option.Id, RoundFacts.Cut(option.Label, RoundFacts.MaxTitle))).ToArray(),
            recommended is null ? null : RoundFacts.Cut(recommended, RoundFacts.MaxTitle));

    private RoundLastReport? LastReport(ProjectRecord project, TeamMemberActivationV1 member, TimeZoneInfo zone, RoundFacts facts)
    {
        var report = reports.List(project.WorkspaceId).Where(row => row.IsCompleted && member.OwnsRecord(row.TeamMemberId, row.InstanceId))
            .MaxBy(row => row.PublishedAtUtc);
        if (report is null) return null;
        var sentences = new[] { report.StatusReason }.Concat(report.OpenItems.Select(item => item.Title))
            .Where(text => !string.IsNullOrWhiteSpace(text)).Take(MaxReportLines).Select(text => RoundFacts.Cut(text, RoundFacts.MaxText)).ToArray();
        foreach (var sentence in sentences) facts.CardsIn(sentence);
        facts.Add(new("report.last", RoundSourceKinds.Report, report.Id, RoundFigures.Day(report.PublishedAtUtc, zone), RoundFactForms.Date),
            "The day of your last regular report.");
        return new(report.Id, report.Status, sentences);
    }

    /// <summary>The named cards that belong to this project. Only they become facts, so a text names no other card.</summary>
    private IReadOnlyList<RoundCard> Cards(ProjectRecord project, RoundFacts facts)
    {
        var cards = new List<RoundCard>();
        foreach (var name in facts.CardKeys)
        {
            if (scanner.FindPublishedJob(name) is not { } card || !WatchPathComparison.PathsEqual(card.WatchPath, project.StorageLocation)) continue;
            var key = card.Key ?? card.Id;
            facts.Add(new("card." + RoundFacts.Part(key), RoundSourceKinds.Card, key), "");
            cards.Add(new(key, RoundFacts.Cut(card.Title, RoundFacts.MaxTitle), card.State));
        }
        return cards;
    }

    /// <summary>Adds the value of the round before and of a week ago to every number of the figure.</summary>
    internal static void Compare(RoundFacts facts, RoundPast? previous, RoundPast? lastWeek, DateOnly date)
    {
        var current = facts.Facts.Where(fact => fact.Kind == RoundSourceKinds.Figure
            && (fact.Form == RoundFactForms.Number || fact.Id is "review.median" or "review.longest")).ToArray();
        if (previous is not null)
            facts.Figure("round.previous-date", "round", previous.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                previous.Date == date.AddDays(-1) ? "The day of the round before, yesterday." : "The day of the round before. It was not yesterday.", RoundFactForms.Date);
        foreach (var fact in current)
        {
            if (previous?.Values.GetValueOrDefault(fact.Id) is { Length: > 0 } before)
                facts.Figure(fact.Id + ".previous", fact.Ref, before, $"{fact.Id} in the round before.", fact.Form);
            if (lastWeek?.Values.GetValueOrDefault(fact.Id) is { Length: > 0 } week)
                facts.Figure(fact.Id + ".last-week", fact.Ref, week, $"{fact.Id} in the round a week ago.", fact.Form);
        }
    }

    /// <summary>
    /// The texts of the other five of this day. Their placeholders and facts carry the role in front,
    /// because two members may use one id for different values.
    /// </summary>
    private IReadOnlyList<RoundColleague> Colleagues(ProjectRecord project, DateOnly date, RoundFacts facts)
    {
        var colleagues = new List<RoundColleague>();
        foreach (var member in rounds.Read(project, date)?.Members.Where(member => member.RoleId != RoundTeam.ChiefOfStaff) ?? [])
        {
            string Own(string? text) => Quoted(member.RoleId, text, facts);
            foreach (var fact in member.Text?.Facts ?? []) Quote(member.RoleId, fact, facts);
            var parts = member.Text?.Report?.Parts;
            colleagues.Add(member.Text is { } text
                ? new(member.RoleId, member.State, Own(text.Say), text.Mark, text.Details.Select(Own).ToArray(),
                    text.Report is { } report ? Own(report.Title) : null, parts is null ? null : Own(parts.Next), parts is null ? null : Own(parts.Unknown))
                : new(member.RoleId, member.State, null, null, [], null, null, null));
        }
        return colleagues;
    }

    private static void Quote(string roleId, RoundFact fact, RoundFacts facts)
        => facts.Add(fact with { Id = roleId + "." + fact.Id }, $"{roleId}: {fact.Id}");

    /// <summary>The words of another member with the role in front of each placeholder; the cards they name are noted.</summary>
    private static string Quoted(string roleId, string? text, RoundFacts facts)
    {
        facts.CardsIn(text);
        return Placeholder().Replace(text ?? "", match => $"{{f:{roleId}.{match.Groups[1].Value}}}");
    }

    private string? PreviousText(ProjectRecord project, TeamMemberActivationV1 member, DateOnly date)
        => Enumerable.Range(1, 7).Select(days => rounds.Read(project, date.AddDays(-days))?.Members
                .FirstOrDefault(row => row.InstanceId == RoundTeam.InstanceOf(member))?.Text)
            .FirstOrDefault(text => text is not null) is { } text
                ? Placeholder().Replace(text.Say, match => text.Facts.FirstOrDefault(fact => fact.Id == match.Groups[1].Value)?.Value ?? "") : null;

    /// <summary>One source that cannot be read costs the text one figure, not the whole round.</summary>
    private T Read<T>(string name, RoundFacts facts, Func<T> read, T missing)
    {
        try { return read(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "morning-round-source-unreadable source={Source}", name);
            facts.Unread(name);
            return missing;
        }
    }

    [GeneratedRegex(@"\{f:([A-Za-z0-9][A-Za-z0-9._-]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
