using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

internal sealed class TeamHiring(PeoplePartner partner, HiringStore store,
    TeamMemberActivationStore activations, TeamDefinitionEditor editor, TeamMemberGoals goals, TeamMemberNotesService notes,
    StudioDataRepository data, ITokenPricing pricing, TeamChangeLog changes, StudioDecisionStore decisions,
    TeamRetirements retirements)
{

    internal (HiringShortlist List, HiringCandidate Candidate) Select(TeamScope scope, HiringSelection selection)
    {
        if (selection.Id is not { Length: 32 } || store.Read(scope, selection.Id) is not { } list ||
            list.Candidates.FirstOrDefault(candidate => candidate.Id == selection.Candidate) is not { } candidate)
            throw new SecurityOperationException(404, "hiring-candidate-not-found", "This candidate is unavailable for the selected team.");
        return (list, candidate);
    }

    internal object Hire(TeamScope scope, HiringSelection selection, TeamActor actor)
    {
        lock (changes.Gate) return Confirm(scope, selection, actor, null);
    }

    internal StudioDecisionRecord Approve(StudioDecisionRecord record, HumanPrincipal owner, string? comment = null)
    {
        if (comment?.Trim() is { Length: > 4000 })
            throw new SecurityOperationException(400, "reason-too-long", "The comment has at most 4000 characters.");
        var reason = string.Join(' ', new[] { "The Owner approved the estimated weekly cost.", comment?.Trim() }
            .Where(text => !string.IsNullOrEmpty(text)));
        lock (changes.Gate)
        {
            record = decisions.Read(record.Id)!;
            if (record.Status == StudioDecisionStatuses.Decided && record.Choice == "approve") return record;
            if (record.Status != StudioDecisionStatuses.Open || record.Timeline[0].TeamHireApproval is not { } approval)
                throw new SecurityOperationException(409, "hiring-approval-unavailable", "This hiring decision is already settled.");
            var scope = new TeamScope(approval.WorkspaceId, approval.ProjectId);
            var actor = TeamActor.Owner(owner) with { MemberId = approval.RequestedBy };
            Confirm(scope, new(approval.ShortlistId, approval.CandidateId, approval.Rights, record.Timeline[0].Reasons), actor, record.Id);
            decisions.ResolveOpen(record.Id, StudioDecisionWriter.Step("owner-approved-team-hire", partner.Now,
                "approve", reason, "human:" + owner.User.Id, "owner"));
            return decisions.Read(record.Id)!;
        }
    }

    private object Confirm(TeamScope scope, HiringSelection selection, TeamActor actor, string? approvalId)
    {
        var (list, candidate) = Select(scope, selection);
        var answers = list.Answers;
        var state = editor.Load(scope, actor.Name);
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        var top = actor.MemberId is null || approvalId is not null ? null
            : TeamAuthority.Require(actor, state.Definition, members, TeamAuthority.Hire);
        var rights = selection.Rights ?? [];
        var approvalSource = StudioDecisionWriter.Source("team-hire-approval", scope.Path, list.Id);
        var pendingId = decisions.FindId(approvalSource);
        if (pendingId is not null && decisions.Read(pendingId)!.Timeline[0].TeamHireApproval is { } pending
            && (pending.CandidateId != candidate.Id || !pending.Rights.SequenceEqual(rights)))
            throw new SecurityOperationException(409, "hiring-shortlist-used", "This shortlist already has a hiring decision.");
        var existing = activations.Instances(scope.WorkspaceId).FirstOrDefault(member => member.Hiring?.ShortlistId == list.Id);
        var source = existing?.Hiring?.ChangeSource ??
            StudioDecisionWriter.Source("team-change", scope.Path, "hire", list.Id, actor.Identity);
        if (existing is not null && (existing.Hiring!.Candidate != candidate.Id
            || !(existing.Hiring.TeamRights ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(rights)))
            throw new SecurityOperationException(409, "hiring-shortlist-used", "This shortlist already produced a different hire.");
        if (existing is { Hiring.Onboarded: true })
        {
            var decision = decisions.FindId(source);
            if (decision is null && changes.Intent(source) is { } retry)
                decision = FinishHire(source, retry, existing, state.Definition, state.Version);
            return new HiringResult(TeamDefinitionEditor.Member(existing), existing.Hiring!.DraftGoal, state, decision);
        }
        if (pendingId is not null && approvalId != pendingId)
            return new HiringPendingApproval(pendingId);
        var reportsTo = actor.MemberId is { } hirer && answers.ReportsTo == TeamDecisionRight.Owner ? hirer : answers.ReportsTo;
        var reporter = Reporter(state, reportsTo);
        if (reporter is null && state.Definition.Rights.Any(entry =>
            TeamAuthority.IsDelegated(entry.DecisionKind) && entry.Right == TeamDecisionRight.Alone))
            throw new SecurityOperationException(409, "hiring-relation-changed",
                "Choose a reporting member to keep the team's published grants in effect.");
        if (candidate.WeeklyUsd > answers.WeeklyBudgetUsd)
            throw new SecurityOperationException(409, "hiring-budget-exceeded", "This candidate's estimated weekly cost exceeds the budget.");
        var place = new TeamMemberPlace(scope.ProjectId is null ? TeamMemberPlaces.Workspace : TeamMemberPlaces.Project, answers.PlaceId);
        var role = activations.List(scope.WorkspaceId).TeamMembers.FirstOrDefault(row => row.Id == answers.RoleId);
        if (role is null || existing is null && !partner.Roles(state).Any(row => row.Id == role.Id))
            throw new SecurityOperationException(409, "hiring-role-unavailable", "This role has no open place. Generate a fresh shortlist.");
        var grantable = TeamMemberAutonomy.Grantable(role.Descriptor, answers.Autonomy);
        if (rights.Distinct(StringComparer.Ordinal).Count() != rights.Count
            || rights.Any(right => right is null || TeamAuthority.IsDelegated(right) ||
                !TeamDefinitionValidator.CanDelegate(right) || !grantable.Contains(right) ||
                top is not null && !TeamAuthority.Holds(state.Definition, top, right)))
            throw new SecurityOperationException(403, "hiring-right-denied", "A hire can receive only rights held by the hirer and allowed by its Agent role.");
        var reason = TeamChangeLog.Reason(selection.Reason, answers.Focus);
        var weekly = changes.WeeklyCost(scope, state.Definition, members);
        if (existing is null && top is not null && approvalId is null &&
            (state.Definition.WeeklyBudgetUsd is not { } budget || weekly + candidate.WeeklyUsd > budget))
        {
            var approval = new StudioTeamHireApproval(scope.WorkspaceId, scope.ProjectId, list.Id, candidate.Id,
                candidate.Name, candidate.WeeklyUsd, weekly, state.Definition.WeeklyBudgetUsd, rights, top.InstanceId!);
            var step = StudioDecisionWriter.Step("team-hire-approval", partner.Now, null, reason,
                actor.Identity, actor.Kind, StudioDecisionStatuses.Open) with { TeamHireApproval = approval };
            return new HiringPendingApproval(decisions.Create(approvalSource, scope.ProjectId,
                $"Approve hiring {candidate.Name} above the team budget", [new("approve", "Approve hire")],
                new() { TeamMemberIds = [top.InstanceId!] }, step)!);
        }
        var project = existing?.Hiring?.GoalProject ?? DraftProject(scope, role.Descriptor);
        var terms = new TeamMemberHiring(list.Id, candidate.Id, answers.Focus, answers.Limits, candidate.Model,
            candidate.Level, candidate.RhythmDays, answers.WeeklyBudgetUsd, reportsTo, answers.Autonomy,
            project, partner.Now.AddDays(7), EstimatedWeeklyUsd: candidate.WeeklyUsd, TeamRights: rights, ChangeSource: source);
        var allowance = Allowance(answers.WeeklyBudgetUsd, candidate.Model, candidate.RhythmDays, role.Descriptor.Budget);
        var intent = changes.Prepare(source, actor,
            new(scope.WorkspaceId, scope.ProjectId, "hire", TeamChangeLog.Snapshot(state.Version is null ? null : state.Definition),
                null, candidate.WeeklyUsd, BeforeVersion: state.Version),
            $"Hire {candidate.Name}", reason);
        var member = activations.Hire(scope.WorkspaceId, new(answers.RoleId, place, candidate.Name,
            Attributes: new(Autonomy: answers.Autonomy, Thoroughness: candidate.Thoroughness),
            Allowance: allowance, Reason: "Hired through the People partner."), terms, list.RoleRevision, actor);
        var (definition, version) = PublishTeam(scope, member, reporter, rights, actor, state.Version);
        var draft = member.Hiring!.GoalProject is null ? null :
            goals.PublishDraft(member, scope.WorkspaceId, "hiring:" + list.Id, member.Hiring.Goal());
        member = activations.FinishOnboarding(scope.WorkspaceId, member.InstanceId!, draft, actor);
        var published = editor.Load(scope, actor.Name);
        var decisionId = FinishHire(source, intent, member, definition, version);
        return new HiringResult(TeamDefinitionEditor.Member(member), draft, published, decisionId);
    }

    private string FinishHire(string source, TeamChangeIntent intent, TeamMemberActivationV1 member,
        TeamDefinition definition, string? version) =>
        changes.Finish(source, intent, intent.Change with
        {
            After = TeamChangeLog.Snapshot(definition), MemberId = member.InstanceId,
            AfterVersion = version, MemberHistoryCount = member.History.Count,
        });

    internal TeamEditorMember Review(TeamScope scope, HiringReview review, HumanPrincipal owner)
    {
        lock (changes.Gate)
        {
            var member = activations.FindInstance(scope.WorkspaceId, review.MemberId ?? "");
            var state = editor.Load(scope, owner.User);
            if (member?.Hiring is not { } hirer || !state.Definition.Members.Contains(member.InstanceId) ||
                member.Place?.Id != (scope.ProjectId ?? scope.WorkspaceId))
                throw new SecurityOperationException(404, "hiring-member-not-found", "This hire was not found in the selected team.");
            if (review.Choice is not ("keep" or "adjust" or "retire"))
                throw PeoplePartner.InvalidAnswers();
            var repeated = hirer.LastReviewedReport == review.ReportId && member.History.Last().Action == "probation-" + review.Choice;
            if (repeated && review.Choice != "retire") return TeamDefinitionEditor.Member(member);
            if (!repeated && (!hirer.IsShadow || review.ReportId is null || partner.ReviewReport(scope, member)?.Id != review.ReportId))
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
            TeamMemberActivationV1 Apply() => activations.ReviewHire(scope.WorkspaceId, member.InstanceId!, review.ReportId!,
                review.Choice, adjustment, owner, updated => PublishAdjustment(scope, updated, owner.User));
            var result = review.Choice == "retire"
                ? retirements.Record(scope, member, TeamActor.Owner(owner), "Retired after Shadow probation.", Apply, state.Definition)
                : Apply();
            return TeamDefinitionEditor.Member(result);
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

    private (TeamDefinition Definition, string? Version) PublishTeam(TeamScope scope, TeamMemberActivationV1 member,
        TeamEditorMember? reporter, IReadOnlyList<string> rights, TeamActor actor, string? expectedVersion)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var prior = TeamDefinitionEditor.Definition(snapshot, scope) ?? new(1, [], [], []);
        var id = member.InstanceId!;
        var profile = AppointmentPath(scope, id);
        var version = editor.Version(snapshot, scope);
        if (prior.Members.Contains(id) && snapshot.Files.ContainsKey(profile)) return (prior, version);
        if (version != expectedVersion)
            throw new SecurityOperationException(409, "hiring-team-changed", "The published team changed during the confirmation. Reload the team and retry.");
        var definition = prior with
        {
            Members = prior.Members.Contains(id) ? prior.Members : [.. prior.Members, id],
            Relations = reporter is null ? prior.Relations : [.. prior.Relations, new(TeamRelation.ReportsTo, id, reporter.Id)],
            Rights = [.. prior.Rights, .. rights.Select(right => new TeamDecisionRight(right, TeamDecisionRight.Alone, member.Handle!, scope))],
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
        var commit = data.Write(snapshot.CommitSha, changes, TeamDefinitionEditor.Author(actor), $"Onboard {member.Name}");
        return (definition, commit);
    }
}
