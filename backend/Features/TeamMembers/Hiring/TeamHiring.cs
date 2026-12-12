using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

internal sealed class TeamHiring(PeoplePartner partner, HiringStore store,
    TeamMemberActivationStore activations, TeamDefinitionEditor editor, TeamMemberGoals goals, TeamMemberNotesService notes,
    StudioDataRepository data, ITokenPricing pricing)
{
    private readonly object _gate = new();

    internal (HiringShortlist List, HiringCandidate Candidate) Select(TeamScope scope, HiringSelection selection)
    {
        if (selection.Id is not { Length: 32 } || store.Read(scope, selection.Id) is not { } list ||
            list.Candidates.FirstOrDefault(candidate => candidate.Id == selection.Candidate) is not { } candidate)
            throw new SecurityOperationException(404, "hiring-candidate-not-found", "This candidate is unavailable for the selected team.");
        return (list, candidate);
    }

    internal HiringResult Hire(TeamScope scope, HiringSelection selection, HumanPrincipal owner)
    {
        lock (_gate)
        {
            var (list, candidate) = Select(scope, selection);
            var answers = list.Answers;
            var state = editor.Load(scope, owner.User);
            var existing = activations.Instances(scope.WorkspaceId).FirstOrDefault(member => member.Hiring?.ShortlistId == list.Id);
            if (existing is { Hiring.Onboarded: true })
            {
                if (existing.Hiring!.Candidate != candidate.Id)
                    throw new SecurityOperationException(409, "hiring-shortlist-used", "This shortlist already produced a hire.");
                return new(TeamDefinitionEditor.Member(existing), existing.Hiring.DraftGoal, state);
            }
            var reporter = Reporter(state, answers.ReportsTo);
            if (candidate.WeeklyUsd > answers.WeeklyBudgetUsd)
                throw new SecurityOperationException(409, "hiring-budget-exceeded", "This candidate's estimated weekly cost exceeds the budget.");
            var place = new TeamMemberPlace(scope.ProjectId is null ? TeamMemberPlaces.Workspace : TeamMemberPlaces.Project, answers.PlaceId);
            var role = activations.List(scope.WorkspaceId).TeamMembers.FirstOrDefault(row => row.Id == answers.RoleId);
            if (role is null || existing is null && !partner.Roles(state).Any(row => row.Id == role.Id))
                throw new SecurityOperationException(409, "hiring-role-unavailable", "This role has no open place. Generate a fresh shortlist.");
            var project = existing?.Hiring?.GoalProject ?? DraftProject(scope, role.Descriptor);
            var terms = new TeamMemberHiring(list.Id, candidate.Id, answers.Focus, answers.Limits, candidate.Model,
                candidate.Level, candidate.RhythmDays, answers.WeeklyBudgetUsd, answers.ReportsTo, answers.Autonomy,
                project, partner.Now.AddDays(7));
            var member = activations.Hire(scope.WorkspaceId, new(answers.RoleId, place, candidate.Name,
                Attributes: new(Autonomy: answers.Autonomy, Thoroughness: candidate.Thoroughness),
                Allowance: Allowance(answers.WeeklyBudgetUsd, candidate.Model, candidate.RhythmDays, role.Descriptor.Budget),
                Reason: "Hired through the People partner."), terms, list.RoleRevision, owner);
            PublishTeam(scope, member, reporter, owner.User);
            var draft = member.Hiring!.GoalProject is null ? null :
                goals.PublishDraft(member, scope.WorkspaceId, "hiring:" + list.Id, member.Hiring.Goal());
            member = activations.FinishOnboarding(scope.WorkspaceId, member.InstanceId!, draft, owner);
            return new(TeamDefinitionEditor.Member(member), draft, editor.Load(scope, owner.User));
        }
    }

    internal TeamEditorMember Review(TeamScope scope, HiringReview review, HumanPrincipal owner)
    {
        lock (_gate)
        {
            var member = activations.FindInstance(scope.WorkspaceId, review.MemberId ?? "");
            var state = editor.Load(scope, owner.User);
            if (member?.Hiring is not { } hirer || !state.Definition.Members.Contains(member.InstanceId) ||
                member.Place?.Id != (scope.ProjectId ?? scope.WorkspaceId))
                throw new SecurityOperationException(404, "hiring-member-not-found", "This hire was not found in the selected team.");
            if (review.Choice is not ("keep" or "adjust" or "retire"))
                throw PeoplePartner.InvalidAnswers();
            if (hirer.LastReviewedReport == review.ReportId && member.History.Last().Action == "probation-" + review.Choice)
                return TeamDefinitionEditor.Member(member);
            if (!hirer.IsShadow || review.ReportId is null || partner.ReviewReport(scope, member)?.Id != review.ReportId)
                throw new SecurityOperationException(409, "hiring-review-not-ready", "Review the first eligible regular Shadow report before choosing an outcome.");
            HiringAdjustment? adjustment = null;
            if (review.Choice == "adjust")
            {
                PeoplePartner.ValidateTerms(review.Autonomy, review.RhythmDays ?? 0, review.WeeklyBudgetUsd ?? 0);
                var reportsTo = review.ReportsTo ?? hirer.ReportsTo;
                var limits = review.Limits ?? hirer.Limits;
                if (reportsTo == member.InstanceId || PeoplePartner.InvalidLine(limits, 500))
                    throw PeoplePartner.InvalidAnswers();
                Reporter(state, reportsTo);
                adjustment = new(review.Autonomy!, review.RhythmDays!.Value, review.WeeklyBudgetUsd!.Value, reportsTo, limits.Trim(),
                    Allowance(review.WeeklyBudgetUsd.Value, hirer.Model, review.RhythmDays.Value, member.Descriptor.Budget));
            }
            return TeamDefinitionEditor.Member(activations.ReviewHire(scope.WorkspaceId, member.InstanceId!, review.ReportId,
                review.Choice, adjustment, owner, updated => PublishAdjustment(scope, updated, owner.User)));
        }
    }

    private TeamMemberAllowanceOverrideV1 Allowance(decimal usd, string model, int days, TeamMemberBudgetV1 role)
    {
        var rate = pricing.EstimateRequest(model, 1, 0, 0, 0, 1, partner.Now);
        var price = rate.PriceBasis;
        if (!rate.ModelKnown || price is not { Currency: "USD", OutputPerMillion: > 0 })
            throw new SecurityOperationException(503, "hiring-pricing-unavailable", "Candidate model prices are unavailable.");
        var perMillion = new[] { price.InputPerMillion, price.OutputPerMillion, price.CacheReadPerMillion, price.CacheWritePerMillion }.Max();
        return new((int)Math.Min(role.TokensPerWeek, decimal.Floor(usd * 1_000_000 / perMillion)),
            SessionsPerWeek: Math.Min(role.SessionsPerWeek, (7 + days - 1) / days), InvestigationsPerWeek: 0);
    }

    private string? DraftProject(TeamScope scope, TeamMemberDescriptorV1 role) =>
        partner.Projects(scope).FirstOrDefault(project =>
            (role.Scope.Projects.Contains("*") || role.Scope.Projects.Contains(project.Id) || role.Scope.Projects.Contains(project.DisplayName))
            && !(role.Scope.ExcludedPaths ?? []).Any(path => GoalServicePath.StartsWith(path, StringComparison.Ordinal)))?.Id;

    private const string GoalServicePath = AgentStudio.Goals.GoalService.Folder + "/";

    private TeamEditorMember? Reporter(TeamEditorState state, string reporter) => reporter == "owner" ? null :
        state.Members.FirstOrDefault(member => member.Id == reporter && state.Definition.Members.Contains(member.Id) &&
            member.State is TeamMemberStates.Active or TeamMemberStates.Shadow) ??
        throw new SecurityOperationException(409, "hiring-relation-changed", "The reporting line changed. Generate a fresh shortlist.");

    private void PublishAdjustment(TeamScope scope, TeamMemberActivationV1 member, StudioUser owner)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var path = AppointmentPath(scope, member.InstanceId!);
        var body = Appointment(member.Hiring!);
        if (snapshot.Files.GetValueOrDefault(path) == body) return;
        var team = TeamDefinitionEditor.Definition(snapshot, scope) ??
            throw new SecurityOperationException(409, "hiring-team-changed", "The published team changed. Reload the team before reviewing the hire.");
        if (!team.Members.Contains(member.InstanceId))
            throw new SecurityOperationException(409, "hiring-member-not-found", "This hire left the published team.");
        var relations = team.Relations.Where(relation => relation.From != member.InstanceId ||
            relation.Kind != TeamRelation.ReportsTo).ToList();
        if (member.Hiring!.ReportsTo != "owner")
            relations.Add(new(TeamRelation.ReportsTo, member.InstanceId!, member.Hiring.ReportsTo));
        var adjusted = team with { Relations = relations };
        if (editor.Issues(scope, adjusted, snapshot).FirstOrDefault(TeamDefinitionValidator.IsError) is { } issue)
            throw new SecurityOperationException(409, "hiring-team-changed", issue.Message);
        data.Write(snapshot.CommitSha, new Dictionary<string, string?>
        {
            [path] = body,
            [scope.Path] = JsonSerializer.Serialize(adjusted, TeamDefinition.Json),
        }, StudioDataAuthor.For(owner), $"Adjust {member.Name}'s appointment");
    }

    private static string AppointmentPath(TeamScope scope, string id) =>
        scope.Path[..^"team.json".Length] + $"members/{id}/appointment.json";

    private static string Appointment(TeamMemberHiring hire) => JsonSerializer.Serialize(new
    {
        hire.Focus, hire.Limits, hire.Model, hire.Level, hire.RhythmDays, hire.WeeklyBudgetUsd, hire.ReportsTo, hire.Autonomy,
        draftGoal = hire.GoalProject is null ? hire.Goal() : null,
    }, TeamDefinition.Json);

    private void PublishTeam(TeamScope scope, TeamMemberActivationV1 member, TeamEditorMember? reporter, StudioUser owner)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var prior = TeamDefinitionEditor.Definition(snapshot, scope) ?? new(1, [], [], []);
        var id = member.InstanceId!;
        var profile = AppointmentPath(scope, id);
        if (prior.Members.Contains(id) && snapshot.Files.ContainsKey(profile)) return;
        var definition = prior with
        {
            Members = prior.Members.Contains(id) ? prior.Members : [.. prior.Members, id],
            Relations = reporter is null ? prior.Relations : [.. prior.Relations, new(TeamRelation.ReportsTo, id, reporter.Id)],
        };
        var issues = editor.Issues(scope, definition, snapshot);
        if (issues.FirstOrDefault(TeamDefinitionValidator.IsError) is { } issue)
            throw new SecurityOperationException(409, "hiring-team-changed", issue.Message);
        var changes = new Dictionary<string, string?>
        {
            [scope.Path] = JsonSerializer.Serialize(definition, TeamDefinition.Json),
            [profile] = Appointment(member.Hiring!),
        };
        if (snapshot.Files.ContainsKey(TeamTemplateOrigin.PathFor(scope)) && !snapshot.Files.ContainsKey(scope.Path))
            changes[TeamTemplateOrigin.PathFor(scope)] = null;
        if (reporter is not null && activations.FindInstance(scope.WorkspaceId, reporter.Id) is { } source)
        {
            var preferences = source.Place?.Kind == TeamMemberPlaces.Project && notes.IsAvailable(source)
                ? notes.Read(source) : notes.WorkspacePreferences(scope.WorkspaceId, source);
            var copied = preferences.Select(row => row.Note).Where(note => note.Kind == TeamMemberNote.OwnerPreference).ToArray();
            if (copied.Length != 0)
            {
                var path = scope.ProjectId is { } project ? TeamMemberNotesData.PathFor(scope.WorkspaceId, project, member.Handle!)
                    : TeamMemberNotesData.WorkspacePreferences(scope.WorkspaceId, id);
                if (!snapshot.Files.ContainsKey(path)) changes[path] = TeamMemberNotesMarkdown.Render(copied);
            }
        }
        data.Write(snapshot.CommitSha, changes, StudioDataAuthor.For(owner), $"Onboard {member.Name}");
    }
}
