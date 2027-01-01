namespace AgentStudio.Security;

/// <summary>
/// Operator agents (security model SM-1, decisions D1 and D11): a service
/// account of origin <see cref="ServiceAccountOrigins.OperatorAgent"/> whose
/// only credentials are child sessions. The Owner creates the agent, starts
/// each unbound session. Bound sessions choose a lifetime and renew their
/// certified key with the device key. Every request made with it is attributed to
/// <c>operator-agent:&lt;id&gt;/session:&lt;sid&gt;</c> and delegated by the
/// Owner who started the session.
/// </summary>
public sealed partial class AccessSecurityStore
{
    public const string OperatorSessionTokenPrefix = "oas";
    public OperatorDpopVerifier DpopVerifier { get; } = new();
    public string? ValidateOperatorProof(HttpRequest request, string token, string thumbprint)
        => DpopVerifier.Validate(request, token, thumbprint, _clock.GetUtcNow());

    /// <summary>The request item that names the key whose proof the access middleware verified.</summary>
    public const string ProofThumbprintItem = "OperatorSession.ProofThumbprint";

    /// <summary>
    /// Validates a proof from the bound key or, during its renewal grace, from the key the last
    /// renewal replaced (AGT-4734). The replaced key proves exactly one request: a <c>POST</c> to
    /// <see cref="OperatorSessionEndpoints.RenewPath"/>, which the renewal handler answers with the
    /// renewal Studio already holds (AGT-4813). On every other route and method only the bound key
    /// proves a request. <paramref name="thumbprint"/> names the key that proved it.
    /// </summary>
    public string? ValidateBoundOperatorProof(HttpRequest request, string token, ServiceAccountPrincipal principal, out string? thumbprint)
    {
        thumbprint = principal.BoundKeyThumbprint;
        if (thumbprint is null) return null;
        var refusal = ValidateOperatorProof(request, token, thumbprint);
        if (refusal != "dpop-key-mismatch" || principal.GraceKeyThumbprint is not { } grace || !IsRenewalRetry(request))
            return refusal;
        thumbprint = grace;
        return ValidateOperatorProof(request, token, grace);
    }

    /// <summary>The only request the key a renewal replaced may still prove: the renewal itself, retried.</summary>
    private static bool IsRenewalRetry(HttpRequest request)
    {
        var path = request.Path.Value ?? "";
        if (path.Length > 1) path = path.TrimEnd('/');
        return HttpMethods.IsPost(request.Method)
            && path.Equals(OperatorSessionEndpoints.RenewPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Null when the middleware already verified this request's proof for the session's key, else the proof check.</summary>
    public string? BoundOperatorProofRefusal(HttpContext context, string token, ServiceAccountPrincipal principal)
    {
        if (principal.BoundKeyThumbprint is null) return null;
        var verified = context.Items[ProofThumbprintItem] as string;
        if (verified is not null && verified == principal.BoundKeyThumbprint) return null;
        return ValidateBoundOperatorProof(context.Request, token, principal, out _);
    }
    public static readonly TimeSpan MaxOperatorSessionLifetime = TimeSpan.FromHours(8);

    public IReadOnlyList<ServiceAccount> ListOperatorAgents()
    {
        lock (_gate)
            return StateLocked().ServiceAccounts.Where(account => IsOperatorAgent(account) && !IsDrillPrincipal(account))
                .OrderBy(account => account.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ServiceAccount CreateOperatorAgent(CreateOperatorAgentRequest request, HumanPrincipal owner)
    {
        var ownerId = owner.User.Id;
        var name = ValidateName(request.Name, "operator agent");
        var description = ValidateDescription(request.Description);
        var grants = (request.Bindings ?? []).Select(grant => ValidateGrant(IamPrincipalKind.ServiceAccount, grant)).ToList();
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            if (next.ServiceAccounts.Any(account => IsOperatorAgent(account)
                && string.Equals(account.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new SecurityOperationException(409, "operator-agent-exists", "An operator agent with this name already exists.");
            var account = new ServiceAccount
            {
                Id = "opa_" + Guid.NewGuid().ToString("N"), Name = name, Description = description, CreatedAt = Now,
                CreatedBy = ownerId, Origin = ServiceAccountOrigins.OperatorAgent, Sessions = [],
            };
            var bindings = grants.Select(grant =>
                NewBinding(IamPrincipalKind.ServiceAccount, account.Id, grant, IamBindingSources.Manual, ownerId)).ToList();
            if (bindings.Count > 0)
                ConsumeStepUpLocked(next, owner, StepUpActions.OperatorAgentCreate, "Verify a second factor before creating an operator agent with a role.");
            next.ServiceAccounts.Add(account);
            next.RoleBindings.AddRange(bindings);
            SaveLocked(next);
            AppendIamAudit(ownerId, "operator-agent.create", "operator-agent", account.Id, new { account.Name });
            AuditBindings(ownerId, "binding.add", bindings);
            return account;
        }
    }

    /// <summary>Starts a session and returns its bearer once; the store keeps only its hash.</summary>
    public (ServiceAccount Agent, OperatorAgentSession Session, string Secret) StartOperatorSession(
        string agentId, StartOperatorSessionRequest request, HumanPrincipal owner)
    {
        var ownerId = owner.User.Id;
        var name = ValidateTokenName(request.Name);
        var lifetime = OperatorSessionLifetime(request.LifetimeHours);
        RequireNoOperatorKillRequest();
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var agent = ActiveOperatorAgentLocked(next, agentId);
            ConsumeStepUpLocked(next, owner, StepUpActions.OperatorSessionStart, "Verify a second factor before starting an operator session.");
            var now = Now;
            var sessionId = Guid.NewGuid().ToString("N");
            var secret = $"{OperatorSessionTokenPrefix}.{sessionId}.{PasswordSecretHasher.RandomToken()}";
            var session = new OperatorAgentSession
            {
                Id = sessionId, Name = name, SecretHash = PasswordSecretHasher.HashSecret(secret), CreatedAt = now,
                CreatedBy = ownerId, ExpiresAt = now + lifetime,
            };
            var updated = agent with { Sessions = [.. agent.Sessions ?? [], session] };
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = updated;
            SaveLocked(next);
            AppendIamAudit(ownerId, "operator-session.start", "operator-agent", agentId,
                new { sessionId, session.Name, session.ExpiresAt });
            return (updated, session, secret);
        }
    }

    /// <summary>Extends an active session to at most eight hours from now. Only an active Owner may renew.</summary>
    public OperatorAgentSession RenewOperatorSession(string agentId, string sessionId, RenewOperatorSessionRequest request, HumanPrincipal owner)
    {
        var ownerId = owner.User.Id;
        var lifetime = OperatorSessionLifetime(request.LifetimeHours);
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var agent = ActiveOperatorAgentLocked(next, agentId);
            var session = agent.Sessions?.FirstOrDefault(candidate => candidate.Id == sessionId)
                ?? throw new SecurityOperationException(404, "operator-session-not-found", "Operator session not found.");
            var now = Now;
            if (SessionEnded(next, session, now))
                throw new SecurityOperationException(409, "operator-session-ended",
                    "This session has ended. Start a new session instead.");
            if (session.Device is not null)
                throw new SecurityOperationException(409, "bound-session-renewal-required", "Bound sessions rotate their key through studio-op agent. Sign in again to change the lifetime.");
            ConsumeStepUpLocked(next, owner, StepUpActions.OperatorSessionRenew, "Verify a second factor before renewing an operator session.");
            var renewed = session with { ExpiresAt = now + lifetime, RenewedAt = now, RenewedBy = ownerId };
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = agent with
            {
                Sessions = agent.Sessions!.Select(candidate => candidate.Id == sessionId ? renewed : candidate).ToList(),
            };
            SaveLocked(next);
            AppendIamAudit(ownerId, "operator-session.renew", "operator-agent", agentId, new { sessionId, renewed.ExpiresAt });
            return renewed;
        }
    }

    public void RevokeOperatorSession(string agentId, string sessionId, string ownerId)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var agent = next.ServiceAccounts.FirstOrDefault(candidate => candidate.Id == agentId && IsOperatorAgent(candidate))
                ?? throw new SecurityOperationException(404, "operator-agent-not-found", "Operator agent not found.");
            if (agent.Sessions?.Any(session => session.Id == sessionId) != true)
                throw new SecurityOperationException(404, "operator-session-not-found", "Operator session not found.");
            var now = Now;
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = agent with
            {
                Sessions = agent.Sessions!.Select(session => session.Id == sessionId && session.RevokedAt is null
                    ? session with { RevokedAt = now, RevokedBy = ownerId, Classes = [], Elevation = null } : session).ToList(),
            };
            var cancelled = CancelOpenApprovalsLocked(next, approval => approval.PrincipalId == agentId && approval.SessionId == sessionId,
                now, "operator session revoked");
            SaveLocked(next);
            AppendIamAudit(ownerId, "operator-session.revoke", "operator-agent", agentId, new { sessionId });
            AuditCancelledApprovals(ownerId, cancelled);
        }
    }

    /// <summary>Disables the agent, revokes every session and standing grant, and cancels its open approvals.</summary>
    public void DisableOperatorAgent(string agentId, string ownerId)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, ownerId);
            var agent = next.ServiceAccounts.FirstOrDefault(candidate => candidate.Id == agentId && IsOperatorAgent(candidate))
                ?? throw new SecurityOperationException(404, "operator-agent-not-found", "Operator agent not found.");
            var now = Now;
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = DisabledLocked(agent, now, ownerId);
            var revoked = RevokeAgentGrantsLocked(next, agentId, now, ownerId, "operator agent disabled");
            var cancelled = CancelOpenApprovalsLocked(next, approval => approval.PrincipalId == agentId, now, "operator agent disabled");
            SaveLocked(next);
            AppendIamAudit(ownerId, "operator-agent.disable", "operator-agent", agentId, null);
            foreach (var grant in revoked)
                AppendIamAudit(ownerId, "standing-grant.revoke", "standing-grant", grant.Id,
                    new { grant.PrincipalId, grant.RevokeReason });
            AuditCancelledApprovals(ownerId, cancelled);
        }
    }

    /// <summary>
    /// Authenticates an <c>oas.*</c> session bearer. The session must be
    /// unrevoked and unexpired, its agent enabled, and the Owner who started it
    /// still an active Owner: a session never outlives its delegation.
    /// </summary>
    public ServiceAccountPrincipal? AuthenticateOperatorSession(string? bearer, bool recordUse = true)
    {
        if (!TryTokenParts(bearer, OperatorSessionTokenPrefix, out var sessionId)) return null;
        // An out-of-band kill refuses every session from the moment the command writes its latch.
        if (OperatorKillRequested) return null;
        lock (_gate)
        {
            var state = StateLocked();
            var now = Now;
            var agent = state.ServiceAccounts.FirstOrDefault(candidate => IsOperatorPrincipal(candidate)
                && candidate.Sessions?.Any(session => session.Id == sessionId) == true);
            var session = agent?.Sessions!.First(candidate => candidate.Id == sessionId);
            // A sign-in session has no bearer until the terminal collected it (ES-3).
            if (agent is null || session is null || agent.DisabledAt is not null || session.RevokedAt is not null
                || (IsOperatorAgent(agent) ? SessionEnded(state, session, now) : session.ExpiresAt <= now) || !ConfirmingPersonHasFactor(state, session) || string.IsNullOrEmpty(session.SecretHash)
                || !PasswordSecretHasher.VerifySecret(bearer!, session.SecretHash))
                return null;
            if (agent.Origin == ServiceAccountOrigins.TeamMember && session.OccurrenceId is null) return null;
            if (!ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(session.CreatedBy)) return null;
            if (recordUse && (session.LastUsedAt is null || now - session.LastUsedAt >= TimeSpan.FromMinutes(1)))
            {
                state.ServiceAccounts[state.ServiceAccounts.IndexOf(agent)] = agent with
                {
                    Sessions = agent.Sessions!.Select(candidate => candidate.Id == sessionId
                        ? candidate with { LastUsedAt = now } : candidate).ToList(),
                };
                SaveLocked(state);
            }
            return new ServiceAccountPrincipal(agent.Id, agent.Name, session.Id, agent.Origin, agent.CreatedBy,
                new AgentStudio.Shared.OperatorActor(agent.Id, session.Id, session.CreatedBy, agent.TeamMemberId),
                session.OccurrenceId, agent.TeamMemberWorkspaceId, agent.TeamMemberId, session.Device?.KeyThumbprint,
                session.Device?.PreviousKeyValidUntil > now ? session.Device.PreviousKeyThumbprint : null)
            {
                ScopedSteering = agent.SteeringActivationRevision is not null,
            };
        }
    }

    public static string OperatorSessionState(OperatorAgentSession session, DateTime now)
        => session.RevokedAt is not null ? OperatorSessionStates.Revoked
            : session.ExpiresAt <= now ? OperatorSessionStates.Expired
            : string.IsNullOrEmpty(session.SecretHash) ? OperatorSessionStates.Pending
            : OperatorSessionStates.Active;

    public OperatorAgentResponse ToOperatorAgentResponse(ServiceAccount agent)
    {
        var now = Now;
        var sessions = agent.Sessions ?? [];
        return new OperatorAgentResponse(agent.Id, agent.Name, agent.Description, agent.CreatedAt, agent.CreatedBy, agent.DisabledAt,
            sessions.OrderByDescending(session => session.CreatedAt)
                .Select(session => ToOperatorSessionResponse(agent.Id, session, now)).ToList(),
            (agent.Devices ?? []).OrderByDescending(device => device.LastConfirmedAt).Select(device =>
            {
                var own = sessions.Where(session => session.Device?.DeviceId == device.Id).ToList();
                return new OperatorDeviceResponse(device.Id, device.Label, device.KeyThumbprint, device.FirstConfirmedAt,
                    device.LastConfirmedAt, device.LastConfirmedBy, device.LastAddress,
                    own.Select(session => session.LastUsedAt).Where(at => at is not null).DefaultIfEmpty(null).Max(),
                    own.Count(session => !SessionEnded(StateLocked(), session, now)), device.BindingKind);
            }).ToList(), agent.OperatorLifetimeLimitHours);
    }

    public OperatorSessionResponse ToOperatorSessionResponse(string agentId, OperatorAgentSession session)
        => ToOperatorSessionResponse(agentId, session, Now);

    private OperatorSessionResponse ToOperatorSessionResponse(string agentId, OperatorAgentSession session, DateTime now)
    {
        var actor = new AgentStudio.Shared.OperatorActor(agentId, session.Id, session.CreatedBy);
        return new OperatorSessionResponse(session.Id, agentId, session.Name, actor.Actor, actor.DelegatedBy, session.CreatedAt,
            session.CreatedBy, session.ExpiresAt, session.RenewedAt, session.LastUsedAt, session.RevokedAt,
            SessionEnded(StateLocked(), session, now) && session.RevokedAt is null ? OperatorSessionStates.Expired : OperatorSessionState(session, now),
            session.Device is { } device
                ? new OperatorSessionDeviceResponse(device.DeviceId, device.Label, device.KeyThumbprint, device.RequestedAddress,
                    device.ConfirmedAddress, device.SignInId, device.BindingKind, device.DeviceKeyThumbprint)
                : null,
            session.Classes, session.ChosenLifetimeHours, session.Device is null ? session.ExpiresAt : session.ChosenEnd,
            OperatorIdleEnd(StateLocked(), session), session.KeyExpiresAt,
            session.LastAddress, session.NewAddressAt, session.ReviewedAt,
            IsElevatedSession(session) && now >= (session.ReviewedAt ?? session.CreatedAt).AddDays(30),
            session.Elevation?.View(now), session.ElevationRateEndedAt);
    }

    private static bool IsOperatorAgent(ServiceAccount account) => account.Origin == ServiceAccountOrigins.OperatorAgent;
    private static bool IsOperatorPrincipal(ServiceAccount account)
        => IsOperatorAgent(account) || account.Origin == ServiceAccountOrigins.TeamMember;

    private static ServiceAccount DisabledLocked(ServiceAccount account, DateTime now, string? actingUserId) => account with
    {
        DisabledAt = account.DisabledAt ?? now,
        Tokens = account.Tokens.Select(token => token with { RevokedAt = token.RevokedAt ?? now }).ToList(),
        Sessions = account.Sessions?.Select(session => session.RevokedAt is null
            ? session with { RevokedAt = now, RevokedBy = actingUserId, Classes = [], Elevation = null } : session).ToList(),
    };

    private static ServiceAccount ActiveOperatorAgentLocked(SecurityState state, string agentId)
        => state.ServiceAccounts.FirstOrDefault(candidate => candidate.Id == agentId && IsOperatorAgent(candidate)
               && candidate.DisabledAt is null)
           ?? throw new SecurityOperationException(404, "operator-agent-not-found", "Operator agent not found or disabled.");

    private static void RequireActiveOwnerLocked(SecurityState state, string? userId)
    {
        if (userId is null || !ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(userId))
            throw new SecurityOperationException(403, "owner-required", "Only the Owner manages operator agents and their sessions.");
    }

    private static TimeSpan OperatorSessionLifetime(int? hours)
    {
        if (hours is null) return MaxOperatorSessionLifetime;
        if (hours is < 1 or > 8)
            throw new SecurityOperationException(400, "invalid-lifetime", "An operator session lasts 1 to 8 hours.");
        return TimeSpan.FromHours(hours.Value);
    }
}
