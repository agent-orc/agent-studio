using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>
/// Computes the board of the morning round (AGT-5603): for each of the six roles three key figures, a comparison and
/// the data of its widgets, from what Studio has stored. The member writes texts, never these figures.
/// </summary>
internal sealed class RoundBoardService(RoundTeamSource team, RoundDeploySource deploys, RoundQualitySource quality,
    RoundWorkSource work, RoundQuotaSource quota, RoundReadingCache cache, RoundFigureStore figures, RoundChoiceStore choices,
    TaskScannerService scanner, ProjectRegistry projects, WorkspaceSettingsService settings, IConfiguration configuration,
    ILogger<RoundBoardService> logger, TimeProvider? time = null)
{
    /// <summary>An answer waits this long for its sources; what is not read by then comes with the next answer.</summary>
    private readonly TimeSpan _budget = TimeSpan.FromMilliseconds(configuration.GetValue("MorningRound:SourceBudgetMs", 1500));

    /// <summary>The board of today; null for an unknown project.</summary>
    internal async Task<RoundBoardResponse?> Read(string projectName, AccessViewer viewer)
    {
        if (ProjectWikiSourceResolver.ResolveProject(projectName, scanner, projects) is not { } project) return null;
        var clock = Clock(project);
        var facts = await Facts(project, clock, viewer, fresh: false, _budget);
        var expired = Record(project, clock, facts, replace: false);
        var input = new RoundBoardInput(project.Id, clock, facts, Stored(project, clock, -1), Stored(project, clock, -7), expired);
        var chosen = Choices(project);
        return new(clock.Today, [.. RoundWidgetCatalog.Roles.Select(role =>
        {
            var board = Build(role.RoleId, input);
            var choice = RoundChoicePolicy.Effective(role, chosen.GetValueOrDefault(role.RoleId));
            return new RoundBoardMember(role.RoleId, facts.Staff.Facts?.InstanceByRole.GetValueOrDefault(role.RoleId),
                board.Key, board.Comparison, board.Widgets, choice.Overview, choice.Report);
        })]);
    }

    /// <summary>
    /// Stores the choice of one role and returns it, or the refusal; null for an unknown project or role.
    /// </summary>
    /// <exception cref="InvalidDataException">The stored choices cannot be read, so nothing was changed.</exception>
    internal (RoundChoice? Stored, (string Code, string Error)? Refusal)? Choose(string projectName, string roleId, RoundWidgetChoice? wanted)
    {
        if (ProjectWikiSourceResolver.ResolveProject(projectName, scanner, projects) is not { } project
            || RoundWidgetCatalog.Find(roleId) is not { } role) return null;
        if (RoundChoicePolicy.Refusal(role, wanted) is { } refusal) return (null, refusal);
        var choice = new RoundChoice(wanted!.Overview!, wanted.Report!);
        choices.Write(project.WorkspaceId, project.Id, roleId, choice);
        return (choice, null);
    }

    /// <summary>
    /// Stores the values at the end of a round, over those of the first read of the day. Nobody asks for this read,
    /// so the questions, which depend on the person, keep their stored value.
    /// </summary>
    /// <exception cref="OperationCanceledException">Cancelled before the sources were read; nothing was stored.</exception>
    internal async Task RecordRoundEnd(ProjectRecord project, CancellationToken ct)
    {
        var clock = Clock(project);
        var facts = await Facts(project, clock, viewer: null, fresh: true, Timeout.InfiniteTimeSpan, ct);
        ct.ThrowIfCancellationRequested();
        Record(project, clock, facts, replace: true);
    }

    private RoundClock Clock(ProjectRecord project)
        => new((time ?? TimeProvider.System).GetUtcNow().UtcDateTime, TeamMemberSchedulingService.WorkspaceZone(settings, project.WorkspaceId));

    private static RoundRoleBoard Build(string roleId, RoundBoardInput input) => roleId switch
    {
        RoundWidgetCatalog.ChiefOfStaff => ChiefOfStaffBoard.Build(input),
        RoundWidgetCatalog.ReleaseManager => ReleaseManagerBoard.Build(input),
        RoundWidgetCatalog.Hosting => HostingBoard.Build(input),
        RoundWidgetCatalog.QualityLead => QualityLeadBoard.Build(input),
        RoundWidgetCatalog.ReviewLead => ReviewLeadBoard.Build(input),
        RoundWidgetCatalog.CostController => CostControllerBoard.Build(input),
        _ => throw new ArgumentOutOfRangeException(nameof(roleId), roleId, "The role has no board."),
    };

    private async Task<RoundBoardFacts> Facts(ProjectRecord project, RoundClock clock, AccessViewer? viewer, bool fresh, TimeSpan budget,
        CancellationToken ct = default)
    {
        // The deploy area knows a project by the name of its watch path.
        var name = ProjectCycleTimeService.ResolveWatchPath(scanner, projects, project.Id)?.Name ?? project.DisplayName;
        var reads = new List<Task>();
        RoundReadingCache.Pending<T> Start<T>(string key, string subject, Func<Task<T>> read) where T : class
        {
            var pending = cache.Start(key, subject, clock.NowUtc, fresh, read);
            reads.Add(pending.Read);
            return pending;
        }
        RoundReadingCache.Pending<T> Of<T>(string source, string subject, Func<T> read) where T : class
            => Start($"{source}|{project.Id}", subject, () => Task.FromResult(read()));

        var questions = viewer is null ? null : Start($"questions|{project.Id}|{viewer.Human?.User.Id}", "The open questions", () => team.Questions(project, viewer));
        var goals = Of("goals", "The goals", () => team.Goals(project.DisplayName));
        var runs = Of("deploys", "The deploys", () => deploys.Deploys(name));
        var release = Of("release", "The facts of the waiting release", () => deploys.Release(project, name));
        var next = Of("next-release", "The cards that wait for a deploy", () => deploys.NextRelease(project, name));
        var systems = Of("systems", "The systems", () => deploys.Systems(name));
        var hosts = Start("hosts", "The readings of the servers", () => work.Hosts(clock));
        var checks = Of("checks", "The finished reviews", () => work.Checks(project, clock));
        var bugs = Of("bugs", "The bugs", () => quality.Bugs(project, clock));
        var testRuns = Of("test-runs", "The full test runs", () => quality.TestRuns(project, clock));
        var testCounts = Of("test-counts", "The test counts", () => quality.TestCounts(project, clock));
        var queue = Of("queue", "The cards in review", () => work.Queue(project, clock));
        var waits = Of("review-waits", "The waits before a review", () => work.ReviewWaits(project, clock));
        var week = Start("quota", "The week quotas", () => Task.FromResult(quota.Quota(clock)));
        var split = Of("quota-split", "The tokens of the week", () => quota.Split(project));
        var staff = Of("staff", "The team members", () => team.Staff(project));
        // The real clock limits the wait: a slow disk does not care which time the board is computed for.
        await Task.WhenAny(Task.WhenAll(reads).WaitAsync(ct), Task.Delay(budget, CancellationToken.None));
        return new(questions?.Now ?? new(clock.NowUtc, null, "The open questions are read for a person only."), goals.Now, runs.Now, release.Now,
            next.Now, systems.Now, hosts.Now, checks.Now, bugs.Now, testRuns.Now, testCounts.Now, queue.Now, waits.Now, week.Now, split.Now, staff.Now);
    }

    /// <summary>Adds the values of today to the stored day and returns the expired quotas it knows.</summary>
    private IReadOnlyList<ExpiredQuota> Record(ProjectRecord project, RoundClock clock, RoundBoardFacts facts, bool replace)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        ChiefOfStaffBoard.Collect(facts, clock, values);
        HostingBoard.Collect(facts, values);
        CostControllerBoard.Collect(facts, values);
        var expired = (facts.Quota.Facts?.Subscriptions ?? []).SelectMany(week => CostControllerBoard.Expired(week, clock.NowUtc)).ToArray();
        try
        {
            return figures.Record(project.WorkspaceId, project.Id, clock.Today, values, expired, replace).ExpiredQuotas;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The board of today is computed; only a later comparison misses this day.
            logger.LogError(exception, "morning-round-figures-not-stored project={Project}", project.Id);
            return expired;
        }
    }

    private RoundFigureDay? Stored(ProjectRecord project, RoundClock clock, int days)
        => figures.Read(project.WorkspaceId, project.Id, clock.Today.AddDays(days), clock.Today);

    private IReadOnlyDictionary<string, RoundChoice> Choices(ProjectRecord project)
    {
        try
        {
            return choices.Read(project.WorkspaceId, project.Id);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // The figures do not depend on the choice, so the board comes with the default one.
            logger.LogError(exception, "morning-round-choice-unreadable project={Project}", project.Id);
            return new Dictionary<string, RoundChoice>();
        }
    }
}
