using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

internal sealed class PeoplePartner(TeamMemberCatalogue catalogue, TeamDefinitionEditor editor,
    TeamMemberActivationStore activations, TeamMemberReportStore reports, TeamMemberSchedulingService scheduling,
    GoalService goals, ProjectRegistry projects, WorkspaceRegistry workspaces, HiringStore store,
    ITokenPricing pricing, TimeProvider clock)
{
    internal const string RoleId = "people-partner";
    internal const string StandardModel = InstallationMeasurements.StandardModel;
    internal const int TrialInputTokens = 4_000;
    internal const int TrialOutputTokens = 1_200;
    internal TeamMemberDescriptorV1 Role => catalogue.Find(RoleId)!.Descriptor;
    internal DateTime Now => clock.GetUtcNow().UtcDateTime;

    internal HiringBrief Brief(TeamScope scope, StudioUser owner)
    {
        var state = editor.Load(scope, owner);
        var projectsInTeam = Projects(scope);
        var place = new TeamMemberPlace(scope.ProjectId is null ? TeamMemberPlaces.Workspace : TeamMemberPlaces.Project,
            scope.ProjectId ?? scope.WorkspaceId);
        var gaps = Scan(scope, state.Definition);
        var projectConstraints = projectsInTeam.SelectMany(project => goals.List(project.Id)?.Items ?? [])
            .Where(goal => goal.HardLimit && goal.State is not ("draft" or "retired"))
            .Select(goal => goal.Title).FirstOrDefault();
        var roles = Roles(state);
        var gap = gaps.FirstOrDefault();
        var role = roles.FirstOrDefault(row => row.Id == gap?.RoleId) ?? roles.FirstOrDefault();
        var managerIds = state.Definition.Relations.Where(relation => relation.Kind == TeamRelation.ReportsTo)
            .Select(relation => relation.From).ToHashSet(StringComparer.Ordinal);
        var managers = state.Members.Where(member => state.Definition.Members.Contains(member.Id) &&
                member.State is TeamMemberStates.Active or TeamMemberStates.Shadow)
            .OrderBy(member => managerIds.Contains(member.Id)).ThenBy(member => member.Name, StringComparer.Ordinal)
            .Select(member => new HiringChoice(member.Id, member.Name)).Prepend(new("owner", state.Owner)).ToArray();
        var range = SimilarCosts(scope, state.Members, role?.Id);
        var focus = gap?.Summary ?? "Improve coverage of the team's current goals and report progress.";
        var suggested = role is null ? null : new HiringAnswers(focus, role.Id, place.Id, TeamMemberAutonomy.Propose,
            7, Math.Max(1, (decimal)Math.Ceiling(range.High ?? 1)), managers.Skip(1).FirstOrDefault()?.Id ?? "owner",
            projectConstraints is null ? "Never change cards, settings, or team authority without Owner approval."
                : $"Never breach this Guardrail: {projectConstraints}.");
        var pending = activations.Instances(scope.WorkspaceId).Where(member =>
                member.Place == place && member.State == TeamMemberStates.Shadow && member.Hiring is { Onboarded: false })
            .Select(member => new HiringPending(member.Hiring!.ShortlistId, member.Hiring.Candidate, member.Name!)).ToArray();
        return new(Role.Title, gap, suggested, roles,
            [new(place.Id, projectsInTeam.FirstOrDefault(project => project.Id == place.Id)?.DisplayName
                ?? workspaces.Find(scope.WorkspaceId)?.DisplayName ?? place.Id)],
            managers, range.Low, range.High, Probations(scope, state), pending);
    }

    private IReadOnlyList<HiringProbation> Probations(TeamScope scope, TeamEditorState state)
    {
        var memberIds = state.Definition.Members.ToHashSet(StringComparer.Ordinal);
        return activations.Instances(scope.WorkspaceId)
            .Where(member => member.State == TeamMemberStates.Shadow && member.Hiring is { Onboarded: true, Kept: false } &&
                member.InstanceId is { } id && memberIds.Contains(id) && member.Place?.Id == (scope.ProjectId ?? scope.WorkspaceId))
            .Select(member =>
            {
                var hire = member.Hiring!;
                return new HiringProbation(member.InstanceId!, member.Name!, hire.ReviewFromUtc,
                    ReviewReport(scope, member)?.Id,
                    new(hire.Focus, member.RoleId!, member.Place!.Id, hire.Autonomy, hire.RhythmDays,
                        hire.WeeklyBudgetUsd, hire.ReportsTo, hire.Limits));
            }).ToArray();
    }

    internal TeamMemberReportRecordV1? ReviewReport(TeamScope scope, TeamMemberActivationV1 member)
    {
        var receipts = scheduling.Receipts(scope.WorkspaceId).Where(row => row.InstanceId == member.InstanceId &&
                row.WakeCause == "base-rhythm" && row.TriggerKinds.Contains("cadence") &&
                row.ClaimedAtUtc >= member.ActivatedAt && row.ActivationRevision == member.ActivationRevision)
            .Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        return reports.List(scope.WorkspaceId).Where(report => report.InstanceId == member.InstanceId &&
                report.State == "shadow" && report.PublishedAtUtc >= member.Hiring!.ReviewFromUtc &&
                receipts.Contains(report.OccurrenceKey))
            .OrderBy(report => report.PublishedAtUtc).FirstOrDefault();
    }

    internal IReadOnlyList<HiringGap> Scan(TeamScope scope, TeamDefinition definition)
    {
        var placeId = scope.ProjectId ?? scope.WorkspaceId;
        var active = activations.Instances(scope.WorkspaceId).Where(member =>
            member.State is TeamMemberStates.Active or TeamMemberStates.Shadow).ToArray();
        var team = active.Where(member => definition.Members.Contains(member.InstanceId)).ToArray();
        var placed = active.Where(member => member.Place?.Id == placeId).ToArray();
        var gaps = new List<HiringGap>();
        foreach (var project in Projects(scope))
        {
            foreach (var goal in goals.List(project.Id)?.Items ?? [])
            {
                if (goal.State is not ("active" or "breached") || goal.Owner.Equals("owner", StringComparison.OrdinalIgnoreCase) ||
                    active.Any(member => member.InstanceId == goal.OwnerInstanceId || member.Handle == goal.Owner ||
                        member.PreviousHandles.Contains(goal.Owner) ||
                        member.Place?.Kind == TeamMemberPlaces.Workspace && member.RoleId == goal.Owner))
                    continue;
                gaps.Add(new("unowned-goal", $"Take responsibility for {goal.Title}.", "product-manager", project.Id));
            }
        }
        foreach (var role in catalogue.Entries.Select(row => row.Descriptor).Where(role =>
                     role.AllowsPlace(scope.ProjectId is null ? TeamMemberPlaces.Workspace : TeamMemberPlaces.Project) &&
                     role.Report.Template == DepartmentReport.Template))
        {
            if (placed.All(member => member.RoleId != role.Id))
                gaps.Add(new("unstaffed-department", $"Staff the {role.Title} department and report on its coverage.", role.Id));
        }
        var reported = reports.List(scope.WorkspaceId).Where(report => report.IsCompleted &&
            report.PublishedAtUtc >= Now.AddDays(-14)).Select(report => report.InstanceId).ToHashSet();
        // The Organisation department reports monthly, so a two-week gap is its normal rhythm.
        foreach (var topic in team.Where(member => !OrganisationDepartment.Is(member))
                     .GroupBy(member => member.Descriptor.Aspect, StringComparer.Ordinal))
        {
            if (topic.All(member => !reported.Contains(member.InstanceId)))
                gaps.Add(new("unreported-topic", $"Restore regular reporting on {topic.Key}.", topic.First().RoleId));
        }
        store.SaveGaps(scope, gaps, Now);
        return gaps;
    }

    internal HiringShortlist Shortlist(TeamScope scope, HiringAnswers answers, StudioUser owner)
    {
        var brief = Brief(scope, owner);
        if (InvalidLine(answers.Focus, 200) || InvalidLine(answers.Limits, 500) || !brief.Roles.Any(role => role.Id == answers.RoleId) ||
            !brief.Places.Any(place => place.Id == answers.PlaceId) || !brief.Managers.Any(manager => manager.Id == answers.ReportsTo))
            throw InvalidAnswers();
        ValidateTerms(answers.Autonomy, answers.RhythmDays, answers.WeeklyBudgetUsd);
        var role = editor.Load(scope, owner).Roles.Single(row => row.Id == answers.RoleId);
        var place = new TeamMemberPlace(scope.ProjectId is null ? TeamMemberPlaces.Workspace : TeamMemberPlaces.Project, answers.PlaceId);
        var names = activations.PreviewHiringNames(scope.WorkspaceId, place, role.Id, 3);
        var members = activations.List(scope.WorkspaceId).Instances.Select(TeamDefinitionEditor.Member).ToArray();
        var range = SimilarCosts(scope, members, role.Id);
        var id = Guid.NewGuid().ToString("N");
        var candidates = new[]
        {
            Candidate("lean", names[0], role.Title, StandardModel, "low", Math.Min(7, answers.RhythmDays + 2), 2, answers, range.Mean),
            Candidate("balanced", names[1], role.Title, StandardModel, "medium", answers.RhythmDays, 3, answers, range.Mean),
            Candidate("thorough", names[2], role.Title, "gpt-6.2-astra", "high", Math.Max(1, answers.RhythmDays - 2), 5, answers, range.Mean),
        };
        var result = new HiringShortlist(id, answers with { Focus = answers.Focus.Trim(), Limits = answers.Limits.Trim() },
            candidates, role.Revision);
        store.Save(scope, result);
        return result;
    }

    internal static bool InvalidLine(string? text, int limit) =>
        string.IsNullOrWhiteSpace(text) || text.Length > limit || text.Any(char.IsControl);

    private HiringCandidate Candidate(string id, string name, string role, string model, string level, int days,
        int score, HiringAnswers answers, double? costPerRun)
    {
        var rate = pricing.EstimateRequest(model, TrialInputTokens, score * 400, 0, 0, TrialInputTokens, Now);
        var reference = pricing.EstimateRequest(StandardModel, TrialInputTokens, TrialOutputTokens, 0, 0, TrialInputTokens, Now);
        if (!rate.ModelKnown || !reference.ModelKnown || reference.Total <= 0)
            throw new SecurityOperationException(503, "hiring-pricing-unavailable", "Candidate model prices are unavailable.");
        var perRun = costPerRun is { } observed ? (decimal)observed * rate.Total / reference.Total : rate.Total;
        var weekly = decimal.Round(perRun * 7 / days, 4);
        var trial = pricing.EstimateRequest(model, TrialInputTokens, TrialOutputTokens, 0, 0, TrialInputTokens, Now);
        var note = id switch
        {
            "lean" => "I chose a lower reasoning level and a slower rhythm for focused checks with a lower weekly cost.",
            "balanced" => "I kept your requested rhythm and chose a medium level for regular coverage with room to weigh evidence.",
            _ => "I chose a higher level and a shorter rhythm for closer follow-up and a more detailed evidence review.",
        };
        return new(id, name, role, model, level, days, answers.Autonomy, score,
            Math.Round(7d / days, 1), weekly, trial.ModelKnown ? trial.Total : null,
            costPerRun is null ? "Published model rates" : "Measured sessions for similar members", note);
    }

    private (double? Low, double? High, double? Mean) SimilarCosts(TeamScope scope, IReadOnlyList<TeamEditorMember> members, string? role)
    {
        var ids = members.Where(member => member.RoleId == role).Select(member => member.Id).ToHashSet();
        var start = TeamMemberSchedulingService.WeekStart(Now).AddDays(-28);
        var costs = scheduling.Receipts(scope.WorkspaceId).Where(row => row.FinishedAtUtc >= start &&
                row.State == TeamMemberOccurrenceStates.Completed && ids.Contains(row.InstanceId) && row.Tokens > 0 &&
                row.UsageMetered != false)
            .Select(row => (Row: row, Cost: row.CostUsd ?? TeamMemberStatsProjection.Price(row, pricing)))
            .Where(row => row.Cost is not null).ToArray();
        if (costs.Length == 0) return (null, null, null);
        var completeWeek = TeamMemberSchedulingService.WeekStart(Now);
        var weeks = costs.Where(row => row.Row.CreatedAtUtc < completeWeek)
            .GroupBy(row => (row.Row.InstanceId, TeamMemberSchedulingService.WeekStart(row.Row.CreatedAtUtc)))
            .Select(group => group.Sum(row => row.Cost)).ToArray();
        return (weeks.Min(), weeks.Max(), costs.Average(row => row.Cost));
    }

    internal HiringChoice[] Roles(TeamEditorState state) => state.Roles.Where(role => role.AvailableSlots > 0 &&
            catalogue.Find(role.Id)?.Descriptor is { Kind: TeamMemberKinds.TeamMember } descriptor &&
            descriptor.Id != CardStewardRole.Id && descriptor.Id != FleetOperatorPolicy.RoleId &&
            descriptor.Operations.Contains("team-member.report.publish"))
        .OrderBy(role => role.Title, StringComparer.Ordinal).Select(role => new HiringChoice(role.Id, role.Title)).ToArray();

    internal ProjectRecord[] Projects(TeamScope scope) => projects.List()
        .Where(project => !project.Archived && project.WorkspaceId == scope.WorkspaceId &&
            (scope.ProjectId is null || scope.ProjectId == project.Id)).OrderBy(project => project.Id, StringComparer.Ordinal).ToArray();

    internal static void ValidateTerms(string? autonomy, int days, decimal budget)
    {
        if (autonomy is not (TeamMemberAutonomy.Observe or TeamMemberAutonomy.Propose) ||
            days is < 1 or > 7 || budget is <= 0 or > 1_000)
            throw InvalidAnswers();
    }

    internal static SecurityOperationException InvalidAnswers() =>
        new(400, "hiring-answers-invalid", "Complete the six questions with a valid role, place, autonomy, rhythm, budget and reporting line.");
}
