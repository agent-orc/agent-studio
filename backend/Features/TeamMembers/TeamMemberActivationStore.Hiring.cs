using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberActivationStore
{
    internal string[] PreviewHiringNames(string workspace, TeamMemberPlace place, string roleId, int count)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspace));
            var (_, role, _) = Descriptor(state, roleId);
            var used = UsedNames(state, place);
            var strategy = Strategy(_namingSettings?.Read(), state, place);
            var names = new string[count];
            for (var index = 0; index < count; index++)
            {
                names[index] = TeamMemberNames.Next(strategy, ShortRole(role), PlaceLabel(place), used);
                used.Add(names[index]);
            }
            return names;
        }
    }

    internal TeamMemberActivationV1 Hire(string workspace, TeamMemberCreateRequest request,
        TeamMemberHiring hiring, string roleRevision, TeamActor actor)
    {
        _security.RequireTeamMemberOwner(actor.OwnerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspace));
            if (state.Activations.FirstOrDefault(member => member.Hiring?.ShortlistId == hiring.ShortlistId) is { } member)
            {
                if (member.Hiring!.Candidate != hiring.Candidate || member.State is TeamMemberStates.Retired or TeamMemberStates.Inactive)
                    throw new SecurityOperationException(409, "hiring-shortlist-used", "This shortlist already produced a hire.");
                return Project(member, Now);
            }
            if (Descriptor(state, request.RoleId).Descriptor.Revision != roleRevision)
                throw new SecurityOperationException(409, "hiring-role-changed", "The role changed. Generate a fresh shortlist.");
            return Activate(workspace, request.RoleId, new(request.Attributes, request.Allowance, request.Scope, request.Reason),
                actor.OwnerId, actor.Human is { } owner ? () => _security.ConsumeTeamMemberActivationStepUp(owner) : null,
                requestedPlace: request.Place,
                identity: new(request.DisplayName), hiring: hiring);
        }
    }

    internal TeamMemberActivationV1 FinishOnboarding(string workspace, string instanceId, string? draft, TeamActor actor)
    {
        _security.RequireTeamMemberOwner(actor.OwnerId);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspace));
            var current = ActivationOf(state, instanceId) ?? throw NotActive();
            if (current.Hiring is not { Onboarded: false } hiring) return current;
            if (current.State != TeamMemberStates.Shadow) throw NotActive();
            var updated = current with { Hiring = hiring with { Onboarded = true, DraftGoal = draft } };
            SaveLocked(state with { Activations = Replace(state.Activations, updated) });
            return updated;
        }
    }

    internal TeamMemberActivationV1 ReviewHire(string workspace, string instanceId, string reportId,
        string choice, HiringAdjustment? adjustment, HumanPrincipal owner, Action<TeamMemberActivationV1> publishAdjustment)
    {
        _security.RequireTeamMemberOwner(owner);
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspace));
            var current = ActivationOf(state, instanceId) ?? throw NotActive();
            if (current.Hiring?.LastReviewedReport == reportId && current.History.Last(change => change.Action != TeamMemberActivationEventV1.Adopted).Action == "probation-" + choice)
                return current;
            if (current is not { State: TeamMemberStates.Shadow, Hiring: { Onboarded: true, Kept: false } hire })
                throw NotActive();
            var now = Now;
            var nextState = choice switch { "keep" => TeamMemberStates.Active, "retire" => TeamMemberStates.Retired, _ => TeamMemberStates.Shadow };
            var updated = current with { State = nextState, Hiring = hire with
                { Kept = choice == "keep", LastReviewedReport = reportId } };
            if (adjustment is not null)
            {
                var nextHire = updated.Hiring! with
                {
                    Autonomy = adjustment.Autonomy, RhythmDays = adjustment.RhythmDays,
                    WeeklyBudgetUsd = adjustment.WeeklyBudgetUsd, ReportsTo = adjustment.ReportsTo, Limits = adjustment.Limits,
                    ReviewFromUtc = now.AddDays(7),
                };
                var settings = current.Settings with
                {
                    Attributes = current.Settings.Attributes! with { Autonomy = adjustment.Autonomy },
                    Allowance = adjustment.Allowance,
                };
                var descriptor = nextHire.Apply(current.Descriptor);
                var (attributes, allowance, scope) = Effective(descriptor, settings, "hiring-answers-invalid");
                ValidatePool(state, current.TeamMemberId, allowance);
                updated = updated with
                {
                    Descriptor = descriptor, DescriptorDigest = TeamMemberDescriptorDigest.Compute(descriptor),
                    ActivationRevision = current.ActivationRevision + 1, Hiring = nextHire, Settings = settings,
                    Attributes = attributes, Allowance = allowance, Scope = scope,
                    Operations = TeamMemberAutonomy.Grantable(descriptor, attributes.Autonomy),
                };
                _security.ConsumeTeamMemberActivationStepUp(owner);
                publishAdjustment(updated);
                _security.ActivateTeamMemberPrincipal(workspace, updated, owner.User.Id);
            }
            if (choice == "keep")
            {
                _security.ConsumeTeamMemberActivationStepUp(owner);
                _security.ActivateTeamMemberPrincipal(workspace, updated, owner.User.Id);
                updated = updated with { ShadowUntil = now, ActivationRevision = current.ActivationRevision + 1 };
            }
            if (choice == "retire")
            {
                _security.StopTeamMemberPrincipal(workspace, instanceId, owner.User.Id, "probation retired");
                updated = updated with { DeactivatedAt = now };
            }
            updated = updated with
            {
                History = [.. current.History, new TeamMemberActivationEventV1(now, owner.User.Id, "probation-" + choice,
                    nextState, updated.ActivationRevision, updated.DescriptorRevision, updated.DescriptorDigest, reportId)],
            };
            SaveLocked(state with { Activations = Replace(state.Activations, updated) });
            return updated;
        }
    }

    internal static bool IsHiringShadow(TeamMemberActivationV1 activation) => activation.Hiring is { IsShadow: true };

    private static void RequireNormalLifecycle(TeamMemberActivationV1 current)
    {
        if (IsHiringShadow(current))
            throw new SecurityOperationException(409, "hiring-probation-active", "Use the hiring review to change a probationary appointment.");
    }
}
