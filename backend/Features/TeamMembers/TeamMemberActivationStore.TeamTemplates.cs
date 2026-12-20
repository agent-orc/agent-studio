using AgentStudio.Git;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record PendingTeamPublication(string Receipt, IReadOnlyList<TeamMemberActivationV1> Members);

public sealed partial class TeamMemberActivationStore
{
    private string? _publishingTemplate;

    internal T WithTemplatePlan<T>(TeamScope scope, IReadOnlyList<TeamTemplateMember> slots, StudioUser owner,
        Func<IReadOnlyDictionary<string, TeamMemberActivationV1>, T> action,
        IReadOnlyDictionary<string, AgentStudio.Benchmarks.BenchMemberSettings>? benchmark = null,
        string? grantOwner = null, IReadOnlySet<string>? planningSlots = null)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(scope.WorkspaceId));
            var place = new TeamMemberPlace(scope.ProjectId is null ? TeamMemberPlaces.Workspace : TeamMemberPlaces.Project,
                scope.ProjectId ?? scope.WorkspaceId);
            var plan = new Dictionary<string, TeamMemberActivationV1>(StringComparer.Ordinal);
            var handles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var slot in slots)
            {
                if (slot.RoleId == SteeringPolicy.Id)
                    throw new SecurityOperationException(409, "team-template-steering", "Steering requires its own activation preview.");
                var (source, descriptor, digest) = Descriptor(state, slot.RoleId);
                var settings = slot.Settings;
                var route = benchmark?.GetValueOrDefault(slot.Id);
                if (route is not null)
                {
                    descriptor = descriptor with { Skills = route.Skills, Model = descriptor.Model with { Thinking = route.Level } };
                    digest = TeamMemberDescriptorDigest.Compute(descriptor);
                }
                var member = BuildActivation(state, new(settings.Attributes, settings.Allowance, settings.Scope),
                    owner.Id, source, descriptor, digest, null, null, place, null, preview: true, reservedHandles: handles,
                    startsActive: route is not null && planningSlots?.Contains(slot.Id) == true);
                if (route is not null)
                    member = member with { BenchmarkSettings = route, ActivatedBy = grantOwner ?? owner.Id };
                plan.Add(slot.Id, member);
                handles.Add(member.Handle!);
                state = state with { Activations = [.. state.Activations, member] };
            }
            return action(plan);
        }
    }

    internal void ValidateTemplatePlan(string workspace, IReadOnlyList<TeamMemberActivationV1> members)
    {
        lock (_gate)
        {
            var state = StateLocked(Workspace(workspace));
            foreach (var member in members)
            {
                ValidatePlacement(state, member.Descriptor, member.Place!, null);
                ValidatePool(state, "", member.Allowance);
                state = state with { Activations = [.. state.Activations, member] };
            }
        }
    }

    internal string? PublishTemplatePlan(string workspace, IReadOnlyList<TeamMemberActivationV1> members,
        HumanPrincipal owner, StudioDataRepository data, StudioDataSnapshot snapshot,
        IReadOnlyDictionary<string, string?> changes, string message, bool benchmarkAuthorized = false)
    {
        lock (_gate)
        lock (data.Gate)
        {
            if (members.Count == 0) return data.Write(snapshot.CommitSha, changes, StudioDataAuthor.For(owner.User), message);
            if (data.Observe().CommitSha != snapshot.CommitSha)
                throw new SecurityOperationException(409, "team-data-changed", "Studio data changed during publishing. Check the draft and try again.");
            ValidateTemplatePlan(workspace, members);
            var state = StateLocked(Workspace(workspace));
            // The local receipt ref moves in the same ref transaction as the team commit.
            // A restart can tell whether to discard the staged members or finish activation.
            data.EnsureRepository();
            var reference = PublicationRef(workspace);
            var previousReceipt = ReadPublicationReceipt(data.Root, reference);
            if (!benchmarkAuthorized) _security.ConsumeTeamMemberActivationStepUp(owner);
            var receipt = StudioDataGit.Run(data.Root, ["hash-object", "-w", "--stdin"], Guid.NewGuid().ToString("N")).Trim();
            var updates = StudioDataGit.RefUpdate(reference, receipt, previousReceipt);
            SaveLocked(state with { PendingPublication = new(receipt, members) });
            string? commit;
            try
            {
                _publishingTemplate = workspace;
                commit = data.Write(snapshot.CommitSha, changes, StudioDataAuthor.For(owner.User), message, updates);
            }
            finally
            {
                _publishingTemplate = null;
                RecoverTeamPublication(LoadLocked(workspace));
            }
            return commit;
        }
    }

    private static string PublicationRef(string workspace) => "refs/agent-studio/team-publications/" + workspace;

    private bool PublicationCommitted(string workspace, PendingTeamPublication pending) =>
        _studioDataRoot is { } root && ReadPublicationReceipt(root, PublicationRef(workspace)) == pending.Receipt;

    private static string? ReadPublicationReceipt(string root, string reference)
    {
        if (GitRefFiles.TryResolve(root, reference, out var receipt) == GitRefFileAnswer.Unknown)
            throw new IOException("The local Studio data publication receipt could not be read.");
        return receipt;
    }

    private TeamMemberWorkspaceStateV1 RecoverTeamPublication(TeamMemberWorkspaceStateV1 state)
    {
        if (state.PendingPublication is not { } pending || _publishingTemplate == state.WorkspaceId) return state;
        var next = state with { PendingPublication = null };
        if (PublicationCommitted(state.WorkspaceId, pending))
        {
            foreach (var member in pending.Members)
            {
                if (_security.FindTeamMemberPrincipal(state.WorkspaceId, member.InstanceId!) is null)
                    _security.ActivateTeamMemberPrincipal(state.WorkspaceId, member, member.ActivatedBy);
            }
            next = next with { Activations = [.. state.Activations, .. pending.Members] };
        }
        SaveLocked(next);
        if (next.Activations.Count != state.Activations.Count)
            foreach (var member in pending.Members)
                AuditActivation(state.WorkspaceId, member, null);
        return next;
    }
}
