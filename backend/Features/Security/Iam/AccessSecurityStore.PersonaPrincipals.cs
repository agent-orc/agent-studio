using AgentStudio.Personas;

namespace AgentStudio.Security;

/// <summary>Persona identities use the operator session and standing-grant policy (PT-D10 B).</summary>
public sealed partial class AccessSecurityStore
{
    public static readonly TimeSpan MaxPersonaOccurrenceLifetime = TimeSpan.FromMinutes(30);

    internal string? ModelWatchPrincipal() => InstallationPersonaPrincipal(InstallationModelWatch.RoleId);

    internal IDisposable? TryGuardAssignmentPublication(Func<bool> authorised)
        => AssignmentPublicationGuard.TryEnter(_gate, authorised: authorised);

    internal string? InstallationPersonaPrincipal(string role)
    {
        if (OperatorKillRequested) return null;
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.FirstOrDefault(candidate =>
                candidate.Origin == ServiceAccountOrigins.Persona && candidate.DisabledAt is null
                && candidate.PersonaWorkspaceId == InstallationModelWatch.ScopeId
                && candidate.PersonaRoleId == role);
            return account?.CreatedBy is { } owner && ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner)
                && state.StandingGrants.Any(grant => grant.PrincipalId == account.Id && OperatorPolicy.IsLive(grant, Now)
                    && grant.Operations.Contains(OperatorOperationIds.PersonaReportPublish)
                    && (role is InstallationMeasurements.OperationsRole or InstallationAssignments.Chief
                        || grant.Operations.Contains(OperatorOperationIds.PersonaProposalDraft)))
                ? account.Id : null;
        }
    }

    /// <summary>
    /// Live standing-grant operations of the workspace's fleet-operator persona account when
    /// <paramref name="accountId"/> is that account; empty for any other caller (no impersonation).
    /// </summary>
    internal IReadOnlySet<string> FleetOperatorOperations(string accountId, string workspaceId)
    {
        if (OperatorKillRequested) return new HashSet<string>();
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.FirstOrDefault(candidate => candidate.Id == accountId
                && candidate.Origin == ServiceAccountOrigins.Persona && candidate.DisabledAt is null
                && candidate.PersonaWorkspaceId == workspaceId && candidate.PersonaRoleId == FleetOperatorPolicy.RoleId);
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
                && account.DisabledAt is null && account.PersonaWorkspaceId == InstallationModelWatch.ScopeId
                && account.Origin == ServiceAccountOrigins.Persona && account.CreatedBy is { } owner && owners.Contains(owner)
                && account.PersonaProjects is { } projects && (projects.Contains("*") || projects.Contains(project)))
                && OperatorPolicy.Decide(OperatorOperationCatalog.Find(OperatorOperationIds.PersonaProposalDraft),
                    principal, new OperatorGrantTarget(Project: project), state.StandingGrants, Now,
                    (left, right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase)).Admitted;
        }
    }

    public ServiceAccount? FindPersonaPrincipal(string workspaceId, string personaId)
    {
        lock (_gate)
            return StateLocked().ServiceAccounts.FirstOrDefault(account => account.Origin == ServiceAccountOrigins.Persona
                && account.PersonaWorkspaceId == workspaceId && MatchesPersona(account, personaId));
    }

    /// <summary>Admission checks the current grant before reserving a runner slot.</summary>
    public bool HasLivePersonaGrant(string workspaceId, string personaId, string? operation = null)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var account = state.ServiceAccounts.FirstOrDefault(candidate => candidate.Origin == ServiceAccountOrigins.Persona
                && candidate.PersonaWorkspaceId == workspaceId && MatchesPersona(candidate, personaId)
                && candidate.DisabledAt is null);
            return account is not null && (operation is null || account.CreatedBy is { } owner
                    && ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner))
                && state.StandingGrants.Any(grant => grant.PrincipalId == account.Id
                    && OperatorPolicy.IsLive(grant, Now) && (operation is null || grant.Operations.Contains(operation)));
        }
    }

    public bool PersonaProjectsCover(string principalId, IReadOnlyList<string> requested,
        Func<string, string, bool> sameProject)
    {
        lock (_gate)
        {
            var projects = StateLocked().ServiceAccounts.FirstOrDefault(account => account.Id == principalId)?.PersonaProjects;
            return projects is not null && (projects.Contains("*") || requested.All(project =>
                projects.Any(allowed => sameProject(allowed, project))));
        }
    }

    /// <summary>Activation's consumed step-up authorizes this one principal and its one T1 grant.</summary>
    public ServiceAccount ActivatePersonaPrincipal(string workspaceId, PersonaActivationV1 activation, string ownerId)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var existing = next.ServiceAccounts.FirstOrDefault(account => account.Origin == ServiceAccountOrigins.Persona
                && account.PersonaWorkspaceId == workspaceId && MatchesPersona(account, activation.InstanceId ?? activation.PersonaId));
            var now = Now;
            var account = existing is null ? new ServiceAccount
            {
                Id = "opa_persona_" + Guid.NewGuid().ToString("N"), Name = activation.DisplayName ?? activation.Descriptor.Title,
                Description = activation.Descriptor.Charter, CreatedAt = now, CreatedBy = ownerId,
                Origin = ServiceAccountOrigins.Persona, PersonaWorkspaceId = workspaceId, PersonaInstanceId = activation.InstanceId,
                PersonaId = activation.PersonaId, PersonaRoleId = activation.RoleId ?? activation.Descriptor.Id,
                PersonaProjects = [.. activation.Scope.Projects], Sessions = [],
                SteeringActivationRevision = activation.Steering is null ? null : activation.ActivationRevision,
            } : existing with
            {
                DisabledAt = null, Name = activation.DisplayName ?? activation.Descriptor.Title, Description = activation.Descriptor.Charter,
                CreatedBy = ownerId, PersonaInstanceId = activation.InstanceId, PersonaRoleId = activation.RoleId ?? activation.Descriptor.Id,
                PersonaProjects = [.. activation.Scope.Projects],
                SteeringActivationRevision = activation.Steering is null ? null : activation.ActivationRevision,
            };
            if (existing is null) next.ServiceAccounts.Add(account);
            else next.ServiceAccounts[next.ServiceAccounts.IndexOf(existing)] = account;
            var oldGrants = existing is null ? [] : RevokeAgentGrantsLocked(next, account.Id, now, ownerId,
                "persona activation replaced");
            // The existing role catalogue is a route floor. The persona grant remains the operation authority.
            if (!next.RoleBindings.Any(binding => binding.PrincipalId == account.Id && binding.Role == IamRoles.OperatorAgent))
            {
                var place = activation.Place;
                var scope = place?.Kind == PersonaPlaces.Project && activation.Steering is null
                    ? IamScope.ForProject(place.Id) : IamScope.Workspace;
                next.RoleBindings.Add(NewBinding(IamPrincipalKind.ServiceAccount, account.Id,
                    new IamGrantRequest(IamRoles.OperatorAgent, scope), IamBindingSources.RoleAssignment, ownerId));
            }
            // Dispatcher grants stay in its narrow allow list until PT-15 imports them.
            // Observe-only dispatchers have no generic IAM write grant.
            var operations = activation.Operations.Where(id => id != OperatorOperationIds.Observe
                && !AgentStudio.Dispatch.DispatcherCapabilities.Operations.Contains(id)).ToList();
            var grant = operations.Count == 0 ? null : NewPersonaGrant(account.Id,
                ValidateGrantOperations(operations), activation.Scope.Projects, ownerId, now);
            if (grant is not null) next.StandingGrants.Add(grant);
            SaveLocked(next);
            foreach (var oldGrant in oldGrants) AuditPersonaGrant(ownerId, "standing-grant.revoke", oldGrant);
            AppendIamAudit(ownerId, existing is null ? "persona-principal.create" : "persona-principal.enable",
                "persona-principal", account.Id, new { workspaceId, activation.PersonaId, account.PersonaRoleId });
            if (grant is not null) AuditPersonaGrant(ownerId, "standing-grant.create", grant);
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
                candidate.Origin == ServiceAccountOrigins.Persona &&
                candidate.PersonaRoleId == SteeringPolicy.Id && candidate.PersonaWorkspaceId == request.WorkspaceId &&
                candidate.DisabledAt is null && candidate.SteeringActivationRevision == request.ActivationRevision &&
                candidate.PersonaProjects is [var project] && project == request.ProjectId);
            if (account?.CreatedBy is not { } owner ||
                !ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(owner))
                return false;

            return AdmitGrantLocked(account.Id, operation, new(Project: request.ProjectId),
                (left, right) => left == right, recordUse).Admitted;
        }
    }

    /// <summary>The platform alone calls this when it admits an occurrence; no public session-start route exists.</summary>
    public (ServiceAccount Principal, OperatorAgentSession Session, string Secret) MintPersonaOccurrenceSession(
        string workspaceId, string personaId, string occurrenceId, int minutes = 30)
    {
        if (workspaceId == InstallationModelWatch.ScopeId)
            throw new SecurityOperationException(403, "installation-persona-session-refused",
                "Installation duties use server-side observations.");
        if (string.IsNullOrWhiteSpace(occurrenceId) || occurrenceId.Length > 128 || minutes is < 1 or > 30)
            throw new SecurityOperationException(400, "invalid-occurrence", "An occurrence id and a lifetime of 1 to 30 minutes are required.");
        RequireNoOperatorKillRequest();
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var account = ActivePersonaLocked(next, workspaceId, personaId);
            if (account.SteeringActivationRevision is not null)
                throw new SecurityOperationException(403, "steering-session-refused",
                    "Steering uses server-side scoped admission.");
            var now = Now;
            if (!next.StandingGrants.Any(grant => grant.PrincipalId == account.Id && OperatorPolicy.IsLive(grant, now)))
                throw new SecurityOperationException(403, OperatorPolicyReasons.GrantRequired, "The persona has no live grant.");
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
            AppendIamAudit(account.CreatedBy, "persona-session.start", PersonaAuditTargetKind,
                $"{workspaceId}/{personaId}", new { sessionId, occurrenceId, session.ExpiresAt });
            return (account, session, secret);
        }
    }

    public void StopPersonaPrincipal(string workspaceId, string personaId, string ownerId, string reason)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var account = next.ServiceAccounts.FirstOrDefault(candidate => candidate.Origin == ServiceAccountOrigins.Persona
                && candidate.PersonaWorkspaceId == workspaceId && MatchesPersona(candidate, personaId));
            if (account is null) return;
            var now = Now;
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(account)] = DisabledLocked(account, now, ownerId);
            var grants = RevokeAgentGrantsLocked(next, account.Id, now, ownerId, reason);
            SaveLocked(next);
            foreach (var grant in grants) AuditPersonaGrant(ownerId, "standing-grant.revoke", grant);
            AppendIamAudit(ownerId, "persona-principal.stop", "persona-principal", account.Id,
                new { account.Id, reason });
        }
    }

    public IReadOnlyList<string> StopAllPersonaPrincipals(string workspaceId, string ownerId)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var targets = next.ServiceAccounts.Where(account => account.Origin == ServiceAccountOrigins.Persona
                && account.PersonaWorkspaceId == workspaceId).ToList();
            var now = Now;
            var grants = new List<StandingGrant>();
            foreach (var account in targets)
            {
                next.ServiceAccounts[next.ServiceAccounts.IndexOf(account)] = DisabledLocked(account, now, ownerId);
                grants.AddRange(RevokeAgentGrantsLocked(next, account.Id, now, ownerId, "persona team stopped"));
            }
            SaveLocked(next);
            foreach (var grant in grants) AuditPersonaGrant(ownerId, "standing-grant.revoke", grant);
            AppendIamAudit(ownerId, "persona.stop-all", PersonaAuditTargetKind, workspaceId,
                new { principalIds = targets.Select(account => account.Id).ToList(), grantIds = grants.Select(grant => grant.Id).ToList() });
            return targets.Select(account => account.Id).ToList();
        }
    }

    public IReadOnlyList<StandingGrant> RenewPersonaTeamGrants(string workspaceId, IReadOnlyCollection<string> activePersonaIds,
        HumanPrincipal owner)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, owner.User.Id);
            var accounts = activePersonaIds.Distinct(StringComparer.Ordinal)
                .Select(id => ActivePersonaLocked(next, workspaceId, id)).ToList();
            ConsumeStepUpLocked(next, owner);
            var now = Now;
            var renewed = new List<StandingGrant>();
            foreach (var account in accounts)
            {
                var grant = next.StandingGrants.Where(candidate => candidate.PrincipalId == account.Id
                        && candidate.RevokedAt is null)
                    .OrderByDescending(candidate => candidate.IssuedAt).FirstOrDefault();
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
                    var replacement = NewPersonaGrant(account.Id, grant.Operations,
                        grant.Scope.Projects ?? account.PersonaProjects ?? ["*"], owner.User.Id, now);
                    next.StandingGrants.Add(replacement);
                    renewed.Add(replacement);
                }
            }
            SaveLocked(next);
            foreach (var grant in renewed) AuditPersonaGrant(owner.User.Id,
                grant.RenewedAt == now ? "standing-grant.renew" : "standing-grant.create", grant);
            AppendIamAudit(owner.User.Id, "persona.grants.renew-team", PersonaAuditTargetKind, workspaceId,
                new { grantIds = renewed.Select(grant => grant.Id).ToList() });
            return renewed;
        }
    }

    private static bool MatchesPersona(ServiceAccount account, string id)
        => account.PersonaInstanceId == id || account.PersonaId == id;

    internal void BindPersonaInstance(string workspaceId, string historicalId, string instanceId)
    {
        lock (_gate)
        {
            var current = StateLocked();
            var index = current.ServiceAccounts.FindIndex(account => account.Origin == ServiceAccountOrigins.Persona
                && account.PersonaWorkspaceId == workspaceId && account.PersonaId == historicalId);
            if (index < 0 || current.ServiceAccounts[index].PersonaInstanceId == instanceId) return;
            var next = Copy(current);
            next.ServiceAccounts[index] = next.ServiceAccounts[index] with { PersonaInstanceId = instanceId };
            SaveLocked(next);
        }
    }

    private static ServiceAccount ActivePersonaLocked(SecurityState state, string workspaceId, string personaId)
        => state.ServiceAccounts.FirstOrDefault(account => account.Origin == ServiceAccountOrigins.Persona
                && account.PersonaWorkspaceId == workspaceId && MatchesPersona(account, personaId) && account.DisabledAt is null)
           ?? throw new SecurityOperationException(404, "persona-principal-not-found", "Active persona principal not found.");

    private static StandingGrant NewPersonaGrant(string principalId, IReadOnlyList<string> operations,
        IReadOnlyList<string> projects, string ownerId, DateTime now)
        => new()
        {
            Id = "sgr_" + Guid.NewGuid().ToString("N"), PrincipalId = principalId, Operations = [.. operations],
            Scope = new StandingGrantScope(OperatorScopeKinds.Workspace, Projects: [.. projects]),
            RatePerHour = DefaultStandingGrantRatePerHour,
            IssuedBy = ownerId, IssuedAt = now, ExpiresAt = now.AddDays(DefaultStandingGrantDays),
            Reason = "Persona role activation",
        };

    private void AuditPersonaGrant(string actor, string action, StandingGrant grant)
        => AppendIamAudit(actor, action, "standing-grant", grant.Id,
            new { grant.PrincipalId, grant.Operations, grant.Scope, grant.ExpiresAt, grant.RevokeReason });
}
