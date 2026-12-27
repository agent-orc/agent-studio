using AgentStudio.TeamMembers;

namespace AgentStudio.Security;

/// <summary>Team member identities use the operator session and standing-grant policy (PT-D10 B).</summary>
public sealed partial class AccessSecurityStore
{
    public static readonly TimeSpan MaxTeamMemberOccurrenceLifetime = TimeSpan.FromMinutes(30);

    internal string? ModelWatchPrincipal() => InstallationTeamMemberPrincipal(InstallationModelWatch.RoleId);

    internal IDisposable? TryGuardAssignmentPublication(Func<bool> authorised)
        => AssignmentPublicationGuard.TryEnter(_gate, authorised: authorised);

    internal string? InstallationTeamMemberPrincipal(string role)
    {
        if (OperatorKillRequested) return null;
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.FirstOrDefault(candidate =>
                candidate.Origin == ServiceAccountOrigins.TeamMember && candidate.DisabledAt is null
                && candidate.TeamMemberWorkspaceId == InstallationModelWatch.ScopeId
                && candidate.TeamMemberRoleId == role);
            return account?.CreatedBy is { } owner && ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner)
                && state.StandingGrants.Any(grant => grant.PrincipalId == account.Id && OperatorPolicy.IsLive(grant, Now)
                    && grant.Operations.Contains(OperatorOperationIds.TeamMemberReportPublish)
                    && (role is InstallationMeasurements.OperationsRole or InstallationAssignments.Chief
                        || grant.Operations.Contains(OperatorOperationIds.TeamMemberProposalDraft)))
                ? account.Id : null;
        }
    }

    /// <summary>
    /// Live standing-grant operations of the workspace's fleet-operator team member account when
    /// <paramref name="accountId"/> is that account; empty for any other caller (no impersonation).
    /// </summary>
    internal IReadOnlySet<string> FleetOperatorOperations(string accountId, string workspaceId)
    {
        if (OperatorKillRequested) return new HashSet<string>();
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.FirstOrDefault(candidate => candidate.Id == accountId
                && candidate.Origin == ServiceAccountOrigins.TeamMember && candidate.DisabledAt is null
                && candidate.TeamMemberWorkspaceId == workspaceId && candidate.TeamMemberRoleId == FleetOperatorPolicy.RoleId);
            if (account?.CreatedBy is not { } owner
                || !ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner))
                return new HashSet<string>();
            var now = Now;
            return state.StandingGrants.Where(grant => grant.PrincipalId == account.Id && OperatorPolicy.IsLive(grant, now))
                .SelectMany(grant => grant.Operations).ToHashSet(StringComparer.Ordinal);
        }
    }

    internal bool CanDraftInstallationAssignment(string requester, string principal, string project)
    {
        if (OperatorKillRequested) return false;
        lock (_gate)
        {
            var state = StateLocked();
            var owners = ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups);
            return owners.Contains(requester) && state.ServiceAccounts.Any(account => account.Id == principal
                && account.DisabledAt is null && account.TeamMemberWorkspaceId == InstallationModelWatch.ScopeId
                && account.Origin == ServiceAccountOrigins.TeamMember && account.CreatedBy is { } owner && owners.Contains(owner)
                && account.TeamMemberProjects is { } projects && (projects.Contains("*") || projects.Contains(project)))
                && OperatorPolicy.Decide(OperatorOperationCatalog.Find(OperatorOperationIds.TeamMemberProposalDraft),
                    principal, new OperatorGrantTarget(Project: project), state.StandingGrants, Now,
                    (left, right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase)).Admitted;
        }
    }

    public ServiceAccount? FindTeamMemberPrincipal(string workspaceId, string teamMemberId)
    {
        lock (_gate)
            return StateLocked().ServiceAccounts.FirstOrDefault(account => account.Origin == ServiceAccountOrigins.TeamMember
                && account.TeamMemberWorkspaceId == workspaceId && MatchesTeamMember(account, teamMemberId));
    }

    /// <summary>Admission checks the current grant before reserving a runner slot.</summary>
    public bool HasLiveTeamMemberGrant(string workspaceId, string teamMemberId, string? operation = null)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.FirstOrDefault(candidate => candidate.Origin == ServiceAccountOrigins.TeamMember
                && candidate.TeamMemberWorkspaceId == workspaceId && MatchesTeamMember(candidate, teamMemberId)
                && candidate.DisabledAt is null);
            return account is not null && (operation is null || account.CreatedBy is { } owner
                    && ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner))
                && state.StandingGrants.Any(grant => grant.PrincipalId == account.Id
                    && OperatorPolicy.IsLive(grant, Now) && (operation is null || grant.Operations.Contains(operation)));
        }
    }

    /// <summary>
    /// The permission of every enabled team member account of the workspace by instance id (AGT-5397):
    /// its live grant, or else its newest one. A member that never held a grant is not listed.
    /// </summary>
    internal IReadOnlyDictionary<string, TeamMemberPermission> TeamMemberPermissions(string workspaceId, DateTime now)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var grants = state.StandingGrants.ToLookup(grant => grant.PrincipalId, StringComparer.Ordinal);
            var permissions = new Dictionary<string, TeamMemberPermission>(StringComparer.Ordinal);
            foreach (var account in state.ServiceAccounts.Where(account => account.Origin == ServiceAccountOrigins.TeamMember
                         && account.TeamMemberWorkspaceId == workspaceId && account.DisabledAt is null))
            {
                var permission = TeamMemberPermission.FromGrants(grants[account.Id], now);
                if (permission is null) continue;
                var id = account.TeamMemberInstanceId
                    ?? TeamMemberActivationStore.InstanceKey(workspaceId, account.TeamMemberId ?? account.Id);
                permissions[id] = permission;
            }
            return permissions;
        }
    }

    public bool TeamMemberProjectsCover(string principalId, IReadOnlyList<string> requested,
        Func<string, string, bool> sameProject)
    {
        lock (_gate)
        {
            var projects = StateLocked().ServiceAccounts.FirstOrDefault(account => account.Id == principalId)?.TeamMemberProjects;
            return projects is not null && (projects.Contains("*") || requested.All(project =>
                projects.Any(allowed => sameProject(allowed, project))));
        }
    }

    /// <summary>Whether a team member needs a standing grant for the operation; a member without one never gets a grant.</summary>
    internal static bool NeedsTeamMemberGrant(string operation)
        => operation != OperatorOperationIds.Observe && operation != OperatorOperationIds.DistributionApply
            && !AgentStudio.Dispatch.DispatcherCapabilities.Operations.Contains(operation);

    /// <summary>Activation's consumed step-up authorizes this one principal and its one T1 grant.</summary>
    public ServiceAccount ActivateTeamMemberPrincipal(string workspaceId, TeamMemberActivationV1 activation, string ownerId)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var existing = next.ServiceAccounts.FirstOrDefault(account => account.Origin == ServiceAccountOrigins.TeamMember
                && account.TeamMemberWorkspaceId == workspaceId && MatchesTeamMember(account, activation.InstanceId ?? activation.TeamMemberId));
            var now = Now;
            var account = existing is null ? new ServiceAccount
            {
                Id = "opa_persona_" + Guid.NewGuid().ToString("N"), Name = activation.DisplayName ?? activation.Descriptor.Title,
                Description = activation.Descriptor.Charter, CreatedAt = now, CreatedBy = ownerId,
                Origin = ServiceAccountOrigins.TeamMember, TeamMemberWorkspaceId = workspaceId, TeamMemberInstanceId = activation.InstanceId,
                TeamMemberId = activation.TeamMemberId, TeamMemberRoleId = activation.RoleId ?? activation.Descriptor.Id,
                TeamMemberProjects = [.. activation.Scope.Projects], Sessions = [],
                SteeringActivationRevision = activation.Steering is null ? null : activation.ActivationRevision,
            } : existing with
            {
                DisabledAt = null, Name = activation.DisplayName ?? activation.Descriptor.Title, Description = activation.Descriptor.Charter,
                CreatedBy = ownerId, TeamMemberInstanceId = activation.InstanceId, TeamMemberRoleId = activation.RoleId ?? activation.Descriptor.Id,
                TeamMemberProjects = [.. activation.Scope.Projects],
                SteeringActivationRevision = activation.Steering is null ? null : activation.ActivationRevision,
            };
            if (existing is null) next.ServiceAccounts.Add(account);
            else next.ServiceAccounts[next.ServiceAccounts.IndexOf(existing)] = account;
            var oldGrants = existing is null ? [] : RevokeAgentGrantsLocked(next, account.Id, now, ownerId,
                "team member activation replaced");
            // The existing role catalogue is a route floor. The team member grant remains the operation authority.
            if (!next.RoleBindings.Any(binding => binding.PrincipalId == account.Id && binding.Role == IamRoles.OperatorAgent))
            {
                var place = activation.Place;
                var scope = place?.Kind == TeamMemberPlaces.Project && activation.Steering is null
                    ? IamScope.ForProject(place.Id) : IamScope.Workspace;
                next.RoleBindings.Add(NewBinding(IamPrincipalKind.ServiceAccount, account.Id,
                    new IamGrantRequest(IamRoles.OperatorAgent, scope), IamBindingSources.RoleAssignment, ownerId));
            }
            // Dispatcher grants stay in its narrow allow list until PT-15 imports them.
            // Observe-only dispatchers have no generic IAM write grant.
            var probation = TeamMemberActivationStore.IsHiringShadow(activation);
            var allowed = probation
                ? activation.Operations.Where(id => id is "team-member.report.publish" or "team-member.item.publish")
                : activation.Operations;
            // AGT-5247: the Quota steward applies distribution moves only through the team decision coordinator,
            // which checks the round's allowed set; its grant never reaches the operator move routes.
            var operations = allowed.Where(NeedsTeamMemberGrant).ToList();
            var grant = operations.Count == 0 ? null : NewTeamMemberGrant(account.Id,
                ValidateGrantOperations(operations), activation.Scope.Projects, ownerId, now,
                probation ? MaxStandingGrantDays : DefaultStandingGrantDays);
            if (grant is not null) next.StandingGrants.Add(grant);
            SaveLocked(next);
            foreach (var oldGrant in oldGrants) AuditTeamMemberGrant(ownerId, "standing-grant.revoke", oldGrant);
            AppendIamAudit(ownerId, existing is null ? "team-member-principal.create" : "team-member-principal.enable",
                "team-member-principal", account.Id, new { workspaceId, activation.TeamMemberId, account.TeamMemberRoleId });
            if (grant is not null) AuditTeamMemberGrant(ownerId, "standing-grant.create", grant);
            return account;
        }
    }

    internal bool AdmitSteeringGrant(SteeringRequest request, bool recordUse)
    {
        lock (_gate)
        {
            if (OperatorKillRequested || !SteeringPolicy.Operations.Contains(request.Operation) ||
                OperatorOperationCatalog.Find(request.Operation) is not { Tier: OperatorTier.T1 } operation)
                return false;
            var state = StateLocked();
            var account = state.ServiceAccounts.FirstOrDefault(candidate => candidate.Id == request.PrincipalId &&
                candidate.Origin == ServiceAccountOrigins.TeamMember &&
                candidate.TeamMemberRoleId == SteeringPolicy.Id && candidate.TeamMemberWorkspaceId == request.WorkspaceId &&
                candidate.DisabledAt is null && candidate.SteeringActivationRevision == request.ActivationRevision &&
                candidate.TeamMemberProjects is [var project] && project == request.ProjectId);
            if (account?.CreatedBy is not { } owner ||
                !ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner))
                return false;

            return AdmitGrantLocked(account.Id, operation, new(Project: request.ProjectId),
                (left, right) => left == right, recordUse).Admitted;
        }
    }

    /// <summary>The platform alone calls this when it admits an occurrence; no public session-start route exists.</summary>
    public (ServiceAccount Principal, OperatorAgentSession Session, string Secret) MintTeamMemberOccurrenceSession(
        string workspaceId, string teamMemberId, string occurrenceId, int minutes = 30)
    {
        if (workspaceId == InstallationModelWatch.ScopeId)
            throw new SecurityOperationException(403, "installation-team-member-session-refused",
                "Installation duties use server-side observations.");
        if (string.IsNullOrWhiteSpace(occurrenceId) || occurrenceId.Length > 128 || minutes is < 1 or > 30)
            throw new SecurityOperationException(400, "invalid-occurrence", "An occurrence id and a lifetime of 1 to 30 minutes are required.");
        RequireNoOperatorKillRequest();
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var account = ActiveTeamMemberLocked(next, workspaceId, teamMemberId);
            if (account.SteeringActivationRevision is not null)
                throw new SecurityOperationException(403, "steering-session-refused",
                    "Steering uses server-side scoped admission.");
            var now = Now;
            if (!next.StandingGrants.Any(grant => grant.PrincipalId == account.Id && OperatorPolicy.IsLive(grant, now)))
                throw new SecurityOperationException(403, OperatorPolicyReasons.GrantRequired, "The team member has no live grant.");
            if (!ActiveOwnerIds(next.Users, next.RoleBindings, next.Groups).Contains(account.CreatedBy!))
                throw new SecurityOperationException(403, "owner-required", "The activating Owner is no longer active.");
            var sessionId = Guid.NewGuid().ToString("N");
            var secret = $"{OperatorSessionTokenPrefix}.{sessionId}.{PasswordSecretHasher.RandomToken()}";
            var session = new OperatorAgentSession
            {
                Id = sessionId, Name = "Occurrence " + occurrenceId, OccurrenceId = occurrenceId,
                SecretHash = PasswordSecretHasher.HashSecret(secret), CreatedAt = now,
                CreatedBy = account.CreatedBy!, ExpiresAt = now.AddMinutes(minutes),
            };
            account = account with { Sessions = [.. account.Sessions ?? [], session] };
            next.ServiceAccounts[next.ServiceAccounts.FindIndex(candidate => candidate.Id == account.Id)] = account;
            SaveLocked(next);
            AppendIamAudit(account.CreatedBy, "team-member-session.start", TeamMemberAuditTargetKind,
                $"{workspaceId}/{teamMemberId}", new { sessionId, occurrenceId, session.ExpiresAt });
            return (account, session, secret);
        }
    }

    public void StopTeamMemberPrincipal(string workspaceId, string teamMemberId, string ownerId, string reason)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var account = next.ServiceAccounts.FirstOrDefault(candidate => candidate.Origin == ServiceAccountOrigins.TeamMember
                && candidate.TeamMemberWorkspaceId == workspaceId && MatchesTeamMember(candidate, teamMemberId));
            if (account is null) return;
            var now = Now;
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(account)] = DisabledLocked(account, now, ownerId);
            var grants = RevokeAgentGrantsLocked(next, account.Id, now, ownerId, reason);
            SaveLocked(next);
            foreach (var grant in grants) AuditTeamMemberGrant(ownerId, "standing-grant.revoke", grant);
            AppendIamAudit(ownerId, "team-member-principal.stop", "team-member-principal", account.Id,
                new { account.Id, reason });
        }
    }

    public IReadOnlyList<string> StopAllTeamMemberPrincipals(string workspaceId, string ownerId)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var targets = next.ServiceAccounts.Where(account => account.Origin == ServiceAccountOrigins.TeamMember
                && account.TeamMemberWorkspaceId == workspaceId).ToList();
            var now = Now;
            var grants = new List<StandingGrant>();
            foreach (var account in targets)
            {
                next.ServiceAccounts[next.ServiceAccounts.IndexOf(account)] = DisabledLocked(account, now, ownerId);
                grants.AddRange(RevokeAgentGrantsLocked(next, account.Id, now, ownerId, "team member team stopped"));
            }
            SaveLocked(next);
            foreach (var grant in grants) AuditTeamMemberGrant(ownerId, "standing-grant.revoke", grant);
            AppendIamAudit(ownerId, "team-member.stop-all", TeamMemberAuditTargetKind, workspaceId,
                new { principalIds = targets.Select(account => account.Id).ToList(), grantIds = grants.Select(grant => grant.Id).ToList() });
            return targets.Select(account => account.Id).ToList();
        }
    }

    /// <summary>
    /// Renews every member with an active identity and names the others in <c>SkippedIds</c>. It never creates or
    /// enables an identity, and it consumes the step-up only when at least one member has one.
    /// </summary>
    public (IReadOnlyList<StandingGrant> Renewed, IReadOnlyList<string> SkippedIds) RenewTeamMemberTeamGrants(
        string workspaceId, IReadOnlyCollection<string> activeTeamMemberIds, HumanPrincipal owner)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, owner.User.Id);
            var members = activeTeamMemberIds.Distinct(StringComparer.Ordinal)
                .Select(id => (Id: id, Account: FindActiveTeamMemberLocked(next, workspaceId, id))).ToList();
            var accounts = members.Select(member => member.Account).OfType<ServiceAccount>().ToList();
            var skippedIds = members.Where(member => member.Account is null).Select(member => member.Id).ToList();
            if (accounts.Count == 0) throw TeamMemberPrincipalNotFound();
            ConsumeStepUpLocked(next, owner);
            var now = Now;
            var renewed = new List<StandingGrant>();
            foreach (var account in accounts)
            {
                var grant = CurrentGrantLocked(next, account.Id);
                if (grant is null) continue;
                if (OperatorPolicy.IsLive(grant, now))
                {
                    var updated = grant with { ExpiresAt = now.AddDays(DefaultStandingGrantDays), RenewedAt = now,
                        RenewedBy = owner.User.Id };
                    next.StandingGrants[next.StandingGrants.IndexOf(grant)] = updated;
                    renewed.Add(updated);
                }
                else
                {
                    var replacement = NewTeamMemberGrant(account.Id, grant.Operations,
                        grant.Scope.Projects ?? account.TeamMemberProjects ?? ["*"], owner.User.Id, now);
                    next.StandingGrants.Add(replacement);
                    renewed.Add(replacement);
                }
            }
            SaveLocked(next);
            foreach (var grant in renewed) AuditTeamMemberGrant(owner.User.Id,
                grant.RenewedAt == now ? "standing-grant.renew" : "standing-grant.create", grant);
            AppendIamAudit(owner.User.Id, "team-member.grants.renew-team", TeamMemberAuditTargetKind, workspaceId,
                new { grantIds = renewed.Select(grant => grant.Id).ToList(), skippedIds });
            return (renewed, skippedIds);
        }
    }

    /// <summary>
    /// When the first current grant of the given members ends, over the grants a team renewal extends. A past
    /// time means that a member already lost its permission. Null when no member holds a grant.
    /// </summary>
    public DateTime? TeamMemberPermissionEnd(string workspaceId, IReadOnlyCollection<string> activeTeamMemberIds)
    {
        lock (_gate)
        {
            var state = StateLocked();
            return state.ServiceAccounts.Where(account => account.Origin == ServiceAccountOrigins.TeamMember
                    && account.TeamMemberWorkspaceId == workspaceId && account.DisabledAt is null
                    && activeTeamMemberIds.Any(id => MatchesTeamMember(account, id)))
                .Min(account => CurrentGrantLocked(state, account.Id)?.ExpiresAt);
        }
    }

    private static StandingGrant? CurrentGrantLocked(SecurityState state, string principalId)
        => state.StandingGrants.Where(grant => grant.PrincipalId == principalId && grant.RevokedAt is null)
            .OrderByDescending(grant => grant.IssuedAt).FirstOrDefault();

    private static bool MatchesTeamMember(ServiceAccount account, string id)
        => account.TeamMemberInstanceId == id || account.TeamMemberId == id;

    /// <summary>
    /// Gives an account from before the member ids its instance id. An account with an id keeps it, and a second
    /// account never gets an id that another account already carries.
    /// </summary>
    internal void BindTeamMemberInstance(string workspaceId, string historicalId, string instanceId)
    {
        lock (_gate)
        {
            var current = StateLocked();
            bool InWorkspace(ServiceAccount account) => account.Origin == ServiceAccountOrigins.TeamMember
                && account.TeamMemberWorkspaceId == workspaceId;
            if (current.ServiceAccounts.Any(account => InWorkspace(account) && account.TeamMemberInstanceId == instanceId)) return;
            var index = current.ServiceAccounts.FindIndex(account => InWorkspace(account)
                && account.TeamMemberId == historicalId && account.TeamMemberInstanceId is null);
            if (index < 0) return;
            var next = Copy(current);
            next.ServiceAccounts[index] = next.ServiceAccounts[index] with { TeamMemberInstanceId = instanceId };
            SaveLocked(next);
        }
    }

    private static ServiceAccount? FindActiveTeamMemberLocked(SecurityState state, string workspaceId, string teamMemberId)
        => state.ServiceAccounts.FirstOrDefault(account => account.Origin == ServiceAccountOrigins.TeamMember
                && account.TeamMemberWorkspaceId == workspaceId && MatchesTeamMember(account, teamMemberId) && account.DisabledAt is null);

    private static ServiceAccount ActiveTeamMemberLocked(SecurityState state, string workspaceId, string teamMemberId)
        => FindActiveTeamMemberLocked(state, workspaceId, teamMemberId) ?? throw TeamMemberPrincipalNotFound();

    internal const string TeamMemberPrincipalNotFoundCode = "team-member-principal-not-found";

    private static SecurityOperationException TeamMemberPrincipalNotFound()
        => new(404, TeamMemberPrincipalNotFoundCode, "Active team member principal not found.");

    private static StandingGrant NewTeamMemberGrant(string principalId, IReadOnlyList<string> operations,
        IReadOnlyList<string> projects, string ownerId, DateTime now, int days = DefaultStandingGrantDays)
        => new()
        {
            Id = "sgr_" + Guid.NewGuid().ToString("N"), PrincipalId = principalId, Operations = [.. operations],
            Scope = new StandingGrantScope(OperatorScopeKinds.Workspace, Projects: [.. projects]),
            RatePerHour = DefaultStandingGrantRatePerHour,
            IssuedBy = ownerId, IssuedAt = now, ExpiresAt = now.AddDays(days),
            Reason = "Team member role activation",
        };

    private void AuditTeamMemberGrant(string actor, string action, StandingGrant grant)
        => AppendIamAudit(actor, action, "standing-grant", grant.Id,
            new { grant.PrincipalId, grant.Operations, grant.Scope, grant.ExpiresAt, grant.RevokeReason });
}
