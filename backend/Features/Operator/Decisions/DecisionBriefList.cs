using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.DecisionRecords;
using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;

namespace AgentStudio.Operator;

internal static class DecisionBriefGroups
{
    internal const string Questions = "questions";
    internal const string Accept = "accept";
    internal const string Stuck = "stuck";
}

/// <summary>The team member that asks: its instance, the workspace that holds its items, its name and the title of its role.</summary>
internal sealed record DecisionBriefMember(string WorkspaceId, string InstanceId, string RoleId, string Name, string Role);

/// <summary>
/// One waiting item. <see cref="SubjectKind"/>, <see cref="SubjectKey"/>, <see cref="Project"/> and
/// <see cref="DecisionId"/> select its detail; kind <c>record</c> names a decision record and kind
/// <c>team-member-item</c> a decision request of <see cref="Member"/> instead.
/// The occurrence ID starts with the occurrence type of the attention list.
/// </summary>
internal sealed record DecisionBriefItem(string OccurrenceId, string SubjectKind, string SubjectKey, string Group,
    string Title, string ShortText, DateTime WaitingSince)
{
    /// <summary>The whole title for a reader on the server (AGT-5599); the answer sends <see cref="Title"/> only.</summary>
    [JsonIgnore]
    public string? FullTitle { get; init; }
    public string? Project { get; init; }
    public string? ProjectName { get; init; }
    public string? CardKey { get; init; }
    public string? DecisionId { get; init; }
    /// <summary>Other cards that wait for this answer; a finished card does not wait.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int HeldCards { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Choices { get; init; }
    /// <summary>AGT-5594: the choices by their labels, as far as the question names them. The daily update reads them out; the answer does not have them.</summary>
    [JsonIgnore]
    internal IReadOnlyList<string> ChoiceLabels { get; init; } = [];
    /// <summary>Label of the recommended choice.</summary>
    public string? Recommended { get; init; }
    public DecisionBriefMember? Member { get; init; }
    /// <summary>The options of a decision request, shortened like the title; the item has them in full.</summary>
    public IReadOnlyList<string>? Options { get; init; }
    /// <summary>When the answer is due, for a question that has a date.</summary>
    public DateTime? DueAt { get; init; }
    /// <summary>AGT-5592: what the date means, one short sentence; present exactly when <see cref="DueAt"/> is.</summary>
    public string? DueReason { get; init; }
    /// <summary>AGT-5490: why a finished card waits for the Owner; null outside that group.</summary>
    public DecisionBriefOwnerReason? OwnerReason { get; init; }
}

/// <param name="CheckHref">The page of a later green full check that contains the delivery, or null.</param>
internal sealed record DecisionBriefOwnerReason(string Sentence, bool Selectable, string? CheckHref);

internal sealed record DecisionBriefCounts(int Questions, int Accept, int Stuck);

/// <summary>An answer of the last seven days in a document, with the step its cards have reached (AGT-5557).</summary>
internal sealed record DecisionBriefAnswered(string Id, string Project, string ProjectName, string Title, string Answer,
    DateTime AnsweredAt, string Step);

/// <summary>
/// <see cref="Unread"/> counts the project document catalogues and Dossiers that could not be read.
/// <see cref="Answers"/> wait for nobody and are in no count.
/// </summary>
internal sealed record DecisionBriefAnswer(DecisionBriefCounts Counts, IReadOnlyList<DecisionBriefItem> Items, int Unread,
    IReadOnlyList<DecisionBriefAnswered> Answers);

/// <summary>
/// What waits for one person, longest wait first. <see cref="UnreadProjects"/> are the projects whose
/// Dossier questions are missing because their documents are not loaded.
/// </summary>
internal sealed record WaitingDecisions(IReadOnlyList<DecisionBriefItem> Items, int Unread,
    IReadOnlyList<string> UnreadProjects);

/// <summary>
/// AGT-5395: <c>GET /api/operator/attention/brief</c>, everything that waits for this person in plain
/// text, longest wait first. It joins the decisions of the attention list, the open Dossier questions,
/// the team decisions and the decision requests of team members; notices are not part of it.
/// </summary>
internal sealed class DecisionBriefList(OperatorAttentionReadModel attention, DecisionDeskReadModel desk,
    StudioDecisionStore records, ProjectRegistry projects, TaskScannerService scanner, AccessSecurityStore security,
    DecisionDeskPersonSteps personSteps, WorkspaceRegistry workspaces, TeamMemberItemStore memberItems,
    TeamMemberActivationStore activations, GoalService goals,
    DecisionProgressService progress, TimeProvider clock, StudioDesignReferrals referrals,
    SubAppReviews reviews)
{
    private static readonly TimeSpan RecentAnswers = TimeSpan.FromDays(7);

    /// <summary>The answer shortens its titles and texts together until it fits; the detail has the full text.</summary>
    internal const int MaxBytes = 58_000;
    internal const string MemberRequest = "team-member-item";
    private const int TitleLimit = 120;
    /// <summary>Below this title length a crowded answer leaves the options out.</summary>
    private const int OptionsFrom = 80;
    /// <summary>The fixed owner sentences stay whole; only a quoted finding gets shorter.</summary>
    private const int OwnerSentenceMinimum = 100;
    private static readonly (int Text, int Title)[] Limits =
        [(DecisionShortText.Limit + PlainReasonCatalog.MissingLimit, TitleLimit), (DecisionShortText.Limit, TitleLimit), (220, TitleLimit), (160, 100), (110, 90), (80, 80), (60, 60), (40, 40), (30, 30)];
    // The body is JSON for a script, never markup, so quotes and accents stay one character.
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal async Task<byte[]> Read(HttpContext context, CancellationToken ct)
    {
        var waiting = await Waiting(context, ct);
        return Write(waiting.Items, waiting.Unread, Answered(context));
    }

    /// <summary>
    /// What became of the last answers, newest first, from the projects this person may read. A project whose
    /// cards or documents cannot be read shows none, so its answers never hide what waits.
    /// </summary>
    private DecisionBriefAnswered[] Answered(AccessViewer viewer)
    {
        if (personSteps.UsesStandalone) return [];
        var since = clock.GetUtcNow().UtcDateTime - RecentAnswers;
        return projects.List().Where(project => !project.Archived && desk.CanRead(viewer, project))
            .SelectMany(project => (DecisionDeskBrief.ReadOptional(() => progress.Recent(project, since)) ?? []).Select(answer => new DecisionBriefAnswered(
                $"{project.Id}|{answer.Document.Id}|{answer.DecisionId}", project.Id, project.DisplayName,
                Title(answer.Title), Title(answer.Answer), answer.AnsweredAtUtc, answer.Step)))
            .OrderByDescending(answer => answer.AnsweredAt).ToArray();
    }

    /// <summary>The same list for a reader on the server that needs the items and not the answer (AGT-5599).</summary>
    internal async Task<WaitingDecisions> Waiting(HttpContext context, CancellationToken ct)
        => Join(context, (await attention.Read(context, ct)).Items, ct, includeReviews: true);

    /// <summary>
    /// The same list for a person who sends no request (AGT-5446). Null until the task board is
    /// loaded after a start, because its cards would be missing. It refreshes a changed board first:
    /// without an open browser nobody else may have read it since the change.
    /// </summary>
    internal async Task<WaitingDecisions?> ReadFor(AccessViewer viewer, CancellationToken ct)
    {
        if (!personSteps.UsesStandalone)
        {
            if (!scanner.TryAcquireBoardRead(out _)) return null;
            scanner.ScanAllJobs();
        }
        return Join(viewer, (await attention.Read(viewer, ct)).Items, ct);
    }

    private WaitingDecisions Join(AccessViewer viewer, IReadOnlyList<OperatorAttentionItem> open, CancellationToken ct, bool includeReviews = false)
    {
        var known = new Dictionary<string, IReadOnlyList<GoalView>>(StringComparer.Ordinal);
        var items = open.Where(item => item.IsDecision).Select(item => Item(item, known)).ToList();
        var unread = 0;
        var unreadProjects = new List<string>();
        if (!personSteps.UsesStandalone)
        {
            foreach (var project in projects.List().Where(project => !project.Archived && desk.CanRead(viewer, project)))
            {
                var missing = new List<string>();
                var questions = desk.OpenDossierQuestions(viewer, project, missing, ct, published: true);
                if (questions is null) unreadProjects.Add(project.Id);
                unread += questions is null ? 1 : missing.Count;
                items.AddRange((questions ?? []).Select(question => Dossier(project, question.Workbench, question.Detail, known)));
            }
            var owner = StudioDecisionContext.Owner(viewer, security) is not null;
            // Only interactive reads include reviews. The background push reader sends no reminder.
            if (owner && includeReviews) items.AddRange(reviews.Waiting());
            items.AddRange(StudioDecisionEndpoints.TeamEntries(viewer, records, projects, owner, referrals)
                .Where(entry => owner && entry.Pinned && (entry.Approval is not null || entry.AddresseeKind == "owner"))
                .Select(entry => records.Read(entry.Id)).OfType<StudioDecisionRecord>()
                .Where(record => record.Status == StudioDecisionStatuses.Open).Select(record => Record(record, known)));
            // Only the Owner can answer a request, so nobody else sees it here.
            foreach (var workspace in owner ? workspaces.List() : [])
            {
                var requests = DecisionDeskBrief.ReadOptional(() => MemberRequests(workspace.Id));
                if (requests is null) unread++;
                items.AddRange(requests ?? []);
            }
        }
        return new(items.OrderBy(item => item.WaitingSince).ThenBy(item => item.OccurrenceId, StringComparer.Ordinal).ToArray(),
            unread, unreadProjects);
    }

    internal static byte[] Write(IReadOnlyList<DecisionBriefItem> items, int unread = 0, IReadOnlyList<DecisionBriefAnswered>? answers = null)
    {
        // What waits comes before what is answered: the answers take at most what the items leave.
        for (var recent = answers ?? []; ; recent = recent.Take(recent.Count / 2).ToArray())
            if (Shorten(items, unread, recent) is var written && (written.Length <= MaxBytes || recent.Count == 0)) return written;
    }

    private static byte[] Shorten(IReadOnlyList<DecisionBriefItem> items, int unread, IReadOnlyList<DecisionBriefAnswered> answers)
    {
        int Count(string group) => items.Count(item => item.Group == group);
        var counts = new DecisionBriefCounts(Count(DecisionBriefGroups.Questions), Count(DecisionBriefGroups.Accept),
            Count(DecisionBriefGroups.Stuck));
        byte[] answer = [];
        foreach (var (text, title) in Limits)
        {
            answer = JsonSerializer.SerializeToUtf8Bytes(new DecisionBriefAnswer(counts,
                items.Select(item => item with
                {
                    Title = DecisionShortText.Cut(item.Title, title),
                    DueReason = item.DueReason is null ? null : DecisionShortText.Cut(item.DueReason, title),
                    ShortText = DecisionShortText.Cut(item.ShortText, text),
                    Recommended = item.Recommended is null ? null : DecisionShortText.Cut(item.Recommended, title),
                    Options = title < OptionsFrom ? null : item.Options?.Select(option => DecisionShortText.Cut(option, title)).ToArray(),
                    OwnerReason = item.OwnerReason is { } reason
                        ? reason with { Sentence = DecisionShortText.Cut(reason.Sentence, Math.Max(text, OwnerSentenceMinimum)) } : null,
                    WaitingSince = item.WaitingSince.AddTicks(-(item.WaitingSince.Ticks % TimeSpan.TicksPerSecond)),
                }).ToArray(), unread,
                answers.Select(item => item with { Title = DecisionShortText.Cut(item.Title, title), Answer = DecisionShortText.Cut(item.Answer, title) })
                    .ToArray()), Wire);
            if (answer.Length <= MaxBytes) break;
        }
        return answer;
    }

    /// <summary>The date of a milestone that waits for one of these cards. It reads published goals only, so it starts no Git.</summary>
    private DecisionDue? Milestone(ProjectRecord? project, IEnumerable<string?> keys, Dictionary<string, IReadOnlyList<GoalView>> known)
    {
        if (project is null) return null;
        var cards = keys.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(key => scanner.FindJob(key, project.StorageLocation)).OfType<TaskInfo>()
            .Where(card => card.Goal?.Milestone is not null).ToArray();
        if (cards.Length == 0) return null;
        if (!known.TryGetValue(project.Id, out var views))
            known[project.Id] = views = goals.ListPublished(project.Id)?.Items ?? [];
        return DecisionDue.Milestone(cards, views);
    }

    private DecisionBriefItem Item(OperatorAttentionItem item, Dictionary<string, IReadOnlyList<GoalView>> known)
    {
        var project = item.Project is null ? null
            : projects.FindByIdOrDisplayName(item.Project) ?? projects.FindByShortCode(item.Project);
        var group = item.Type switch
        {
            OperatorDecisionTypes.HumanReviewReady => DecisionBriefGroups.Accept,
            OperatorDecisionTypes.EscalationOpened => DecisionBriefGroups.Stuck,
            _ => DecisionBriefGroups.Questions,
        };
        var card = project is not null && item.CardKey is not null && DecisionDeskReadModel.IsCardDecision(item.Type)
            ? scanner.FindJob(item.CardKey, project.StorageLocation) : null;
        var native = item.Type == OperatorDecisionTypes.DecisionCardOpened ? card?.Decision : null;
        var parked = group == DecisionBriefGroups.Stuck ? card?.ParkedBlocker?.Decision : null;
        var advised = item.OwnerOptions?.FirstOrDefault(option => option.Recommended)?.Label
            ?? native?.Options.FirstOrDefault(option => string.Equals(option.Id, native.RecommendedOptionId,
                StringComparison.OrdinalIgnoreCase))?.Label
            ?? parked?.Options.FirstOrDefault(option => option.Recommended)?.Label;
        var question = FirstText(native?.Question, parked?.Question, card?.Title, item.Title, item.Reason);
        var blocked = native is null ? item.Cards : [.. native.Dependants ?? [], .. native.AppliesTo ?? []];
        var due = DecisionDue.Earliest(item.Due, DecisionDue.Requested(native?.DueDate),
            Milestone(project, [item.CardKey, .. blocked], known));
        return new(item.Id, card is null ? "attention" : "card", card is null ? item.Id : item.CardKey!, group,
            Title(question),
            native is null ? item.PlainReason : PlainReason.OfCard(card!), item.ObservedAt)
        {
            FullTitle = DecisionShortText.Plain(question),
            OwnerReason = item.OwnerAcceptance is { } owner ? new(owner.Sentence, owner.Selectable, owner.LaterCheck?.Href) : null,
            Project = project?.Id ?? item.Project,
            ProjectName = project?.DisplayName ?? item.Project,
            CardKey = item.CardKey,
            HeldCards = card is null ? 0 : blocked.Distinct(StringComparer.OrdinalIgnoreCase)
                .Count(key => !string.Equals(key, item.CardKey, StringComparison.OrdinalIgnoreCase)
                    && (project is null || scanner.FindJob(key, project.StorageLocation) is not { } waiting
                        || !DecisionDeskReadModel.IsFinished(waiting))),
            Choices = item.OwnerOptions?.Count ?? native?.Options.Count ?? parked?.Options.Count
                ?? (group == DecisionBriefGroups.Accept || item.RequiresPersonalApproval ? 2 : 0),
            ChoiceLabels = [.. item.OwnerOptions?.Select(option => option.Label) ?? native?.Options.Select(option => option.Label)
                ?? parked?.Options.Select(option => option.Label) ?? []],
            Recommended = Label(advised),
            DueAt = due?.AtUtc,
            DueReason = due?.Reason,
        };
    }

    private DecisionBriefItem Dossier(ProjectRecord project, WorkbenchListItem workbench, DecisionDeskDetail detail,
        Dictionary<string, IReadOnlyList<GoalView>> known)
    {
        var due = DecisionDue.Earliest(DecisionDue.Requested(detail.DueAt?.UtcDateTime),
            Milestone(project, (detail.WhatWaits.Value ?? []).Select(wait => wait.Key), known));
        return new(detail.OccurrenceId, detail.SubjectKind, detail.SubjectKey, DecisionBriefGroups.Questions,
            Title(FirstText(detail.Question, detail.Title)), DecisionShortText.Of(workbench.Summary, workbench.Title), workbench.UpdatedAtUtc)
        {
            FullTitle = DecisionShortText.Plain(FirstText(detail.Question, detail.Title)),
            Project = project.Id,
            ProjectName = project.DisplayName,
            CardKey = workbench.Key,
            DecisionId = detail.DecisionId,
            HeldCards = detail.WhatWaits.Value?.Count(wait => !wait.Finished) ?? 0,
            Choices = detail.Options.Count,
            ChoiceLabels = [.. detail.Options.Select(option => option.Label)],
            Recommended = Label(detail.Options.FirstOrDefault(option => option.Id == detail.Recommendation.Value?.OptionId)?.Label),
            DueAt = due?.AtUtc,
            DueReason = due?.Reason,
        };
    }

    private DecisionBriefItem Record(StudioDecisionRecord record, Dictionary<string, IReadOnlyList<GoalView>> known)
    {
        var first = record.Timeline[0];
        var project = record.Project is null ? null : projects.FindById(record.Project);
        var due = Milestone(project, record.Places.CardKeys, known);
        return new("record|" + record.Id, "record", record.Id, DecisionBriefGroups.Questions,
            Title(record.Question), DecisionShortText.Of(first.Reasons, record.Question), first.AtUtc)
        {
            FullTitle = DecisionShortText.Plain(record.Question),
            Project = project?.Id,
            ProjectName = project?.DisplayName,
            Choices = record.Options.Count,
            ChoiceLabels = [.. record.Options.Select(option => option.Label)],
            DueAt = due?.AtUtc,
            DueReason = due?.Reason,
        };
    }

    private DecisionBriefItem[] MemberRequests(string workspaceId)
        => memberItems.List(workspaceId)
            .Where(item => item.Kind == TeamMemberItemKinds.DecisionRequest && TeamMemberItemStates.IsDecidable(item.State))
            .Select(item => MemberItem(workspaceId, item, activations.FindByRecordKey(workspaceId, item.TeamMemberId),
                item.Project is null ? null : projects.FindByIdOrDisplayName(item.Project)))
            .OfType<DecisionBriefItem>().ToArray();

    /// <summary>Null when the request cannot be answered any more: its member is retired or its project archived.</summary>
    internal static DecisionBriefItem? MemberItem(string workspaceId, TeamMemberItemV1 item, TeamMemberActivationV1? member, ProjectRecord? project)
    {
        if (member?.State == TeamMemberStates.Retired || project?.Archived == true) return null;
        var role = member?.Descriptor.Title ?? item.RoleId;
        var due = DecisionDue.Requested(item.DeadlineUtc);
        return new($"{MemberRequest}|{item.Id}", MemberRequest, item.Id, DecisionBriefGroups.Questions,
            Title(item.Title), DecisionShortText.Of(item.Summary ?? item.Body, item.Title), item.CreatedAtUtc)
        {
            Project = project?.Id ?? item.Project,
            ProjectName = project?.DisplayName ?? item.Project,
            Choices = item.Options?.Count ?? 0,
            ChoiceLabels = item.Options ?? [],
            DueAt = due?.AtUtc,
            DueReason = due?.Reason,
            Recommended = Label(item.RecommendedOption),
            Options = item.Options?.Select(option => Title(option)).ToArray(),
            Member = new(workspaceId, item.InstanceId!, item.RoleId, member?.Name ?? member?.DisplayName ?? role, role),
        };
    }

    private static string Title(string? text) => DecisionShortText.Cut(DecisionShortText.Plain(text), TitleLimit);

    private static string? Label(string? text)
        => DecisionShortText.Cut(DecisionShortText.Plain(text), TitleLimit) is { Length: > 0 } label ? label : null;

    private static string? FirstText(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
