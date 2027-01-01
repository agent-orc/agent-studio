using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.Secrets;

namespace AgentStudio.Security;

/// <summary>
/// Small-organization security store. The state file contains password, session,
/// API token and Runner credential hashes, plus KEK-sealed TOTP seeds. Plaintext
/// credentials are returned once by the operation that creates them and are never persisted.
/// Role bindings, groups, and service accounts live in the same state file;
/// see <c>Iam/AccessSecurityStore.Iam.cs</c>.
/// </summary>
public sealed partial class AccessSecurityStore : IUserDisplayNames
{
    public const string SessionCookieName = "__Host-agentstudio-session";
    // Browsers reject __Host- cookies over local HTTP. Only the local profile
    // uses this fallback name; the networked profile accepts __Host- only.
    public const string InsecureSessionCookieName = "agentstudio-session";
    private static readonly JsonSerializerOptions Json = new()
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IConfiguration _configuration;
    private readonly ILogger<AccessSecurityStore> _logger;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, LoginAttempt> _clientLoginAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginAttempt> _networkLoginAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginAttempt> _passwordChangeAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginAttempt> _usernameLoginAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _recentSuccessfulLogins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _usernameClientDelays = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Secret, string? ConfirmedDigest)> _pendingTotpSecrets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PasskeyChallenge> _passkeyChallenges = new(StringComparer.Ordinal);
    private readonly LoginOverflowBudget _overflowClientAttempts = new();
    private readonly LoginOverflowBudget _overflowUsernameAttempts = new();
    private readonly LoginOverflowBudget _overflowDelays = new();
    private readonly HashSet<string> _clientsHashing = new(StringComparer.Ordinal);
    private DateTime _nextLoginPruneAt = DateTime.MinValue;
    private readonly SemaphoreSlim _passwordHashSlots;
    private readonly SemaphoreSlim _returningClientHashSlot = new(1, 1);
    private readonly Func<string, string, bool> _verifyPassword;
    private readonly Func<string, string> _hashPassword;
    private static readonly string DummyPasswordHash = PasswordSecretHasher.HashPassword(PasswordSecretHasher.RandomToken());
    private SecurityState? _state;
    private readonly IKeyEncryptionKeySource _totpKeys;
    private readonly SecretProjectKeys _secretProjectKeys;
    private bool _lastSeenDirty;

    public AccessSecurityStore(IConfiguration configuration, ILogger<AccessSecurityStore> logger, TimeProvider? clock = null,
        IKeyEncryptionKeySource? keys = null, SecretProjectKeys? projectKeys = null)
        : this(configuration, logger, clock, PasswordSecretHasher.VerifyPassword, keys: keys, projectKeys: projectKeys)
    {
    }

    internal AccessSecurityStore(IConfiguration configuration, ILogger<AccessSecurityStore> logger,
        TimeProvider? clock, Func<string, string, bool> verifyPassword, Func<string, string>? hashPassword = null,
        IKeyEncryptionKeySource? keys = null, SecretProjectKeys? projectKeys = null)
    {
        _secretProjectKeys = projectKeys ?? SecretProjectKeys.Identity;
        _configuration = configuration;
        _totpKeys = keys ?? new ConfiguredKeyEncryptionKeySource(configuration);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _verifyPassword = verifyPassword;
        _hashPassword = hashPassword ?? PasswordSecretHasher.HashPassword;
        ControlPlaneAudit = new ControlPlaneAuditLog(SecurityFolder, _clock, logger);
        _passwordHashSlots = new SemaphoreSlim(Math.Clamp(
            configuration.GetValue("Security:LoginThrottle:MaxConcurrentHashes", Math.Max(2, Environment.ProcessorCount)),
            1, Math.Max(2, Environment.ProcessorCount)));
    }

    /// <summary>The control plane audit chain in <see cref="SecurityFolder"/> (security model SM-1).</summary>
    public ControlPlaneAuditLog ControlPlaneAudit { get; }

    public string SecurityFolder => SecretStorePaths.SecurityRoot(_configuration);
    private string StatePath => Path.Combine(SecurityFolder, "access-state.json");
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    private int MaxTrackedClients => Math.Clamp(_configuration.GetValue("Security:LoginThrottle:MaxTrackedClients", 8192), 1, 65536);
    private int MaxTrackedUsernames => Math.Clamp(_configuration.GetValue("Security:LoginThrottle:MaxTrackedUsernames", 8192), 1, 65536);
    private int MaxRecentSuccesses => Math.Clamp(_configuration.GetValue("Security:LoginThrottle:MaxRecentSuccesses", 8192), 1, 65536);
    private int MaxDelayEntries => Math.Clamp(_configuration.GetValue("Security:LoginThrottle:MaxDelayEntries", 8192), 1, 65536);
    private TimeSpan RecentSuccessWindow => TimeSpan.FromMinutes(_configuration.GetValue("Security:LoginThrottle:RecentSuccessMinutes", 1440));

    internal (int Clients, int Usernames, int RecentSuccesses, int Delays) LoginStateCounts
    {
        get { lock (_gate) return (_clientLoginAttempts.Count, _usernameLoginAttempts.Count,
            _recentSuccessfulLogins.Count, _usernameClientDelays.Count); }
    }

    /// <summary>
    /// Test seam (AGT-3861): deletes the state file and forgets every user,
    /// session, login attempt and pending enrollment, so the store answers as
    /// one started on an empty security folder. A test host shared by the
    /// tests of a class calls it between tests. The audit logs stay.
    /// </summary>
    internal void ResetForTests()
    {
        lock (_gate)
        {
            File.Delete(StatePath);
            File.Delete(Path.Combine(SecurityFolder, RecoveryNoticeFileName));
            foreach (var copy in StateCopies(SecurityFolder)) File.Delete(copy.Path);
            _state = null;
            _lastSeenDirty = false;
            _clientLoginAttempts.Clear();
            _networkLoginAttempts.Clear();
            _passwordChangeAttempts.Clear();
            _usernameLoginAttempts.Clear();
            _recentSuccessfulLogins.Clear();
            _usernameClientDelays.Clear();
            _waitingConfirmations.Clear();
            _pendingTotpSecrets.Clear();
            _passkeyChallenges.Clear();
            ResetOperatorSignInLimitsLocked();
            _nextLoginPruneAt = DateTime.MinValue;
        }
    }

    public bool BootstrapRequired
    {
        get { lock (_gate) return StateLocked().Users.Count == 0; }
    }

    public (StudioUser User, string SessionToken, string CsrfToken) Bootstrap(BootstrapRequest request, bool publicEntry = false,
        string? device = null, string? address = null)
    {
        ValidateUsername(request.Username);
        ValidatePassword(request.Password, request.Username);
        lock (_gate)
        {
            var state = StateLocked();
            if (state.Users.Count != 0) throw new SecurityOperationException(409, "bootstrap-complete", "The first owner already exists.");
            var now = Now;
            var user = new StudioUser
            {
                Id = "usr_" + Guid.NewGuid().ToString("N"),
                Username = NormalizeUsername(request.Username),
                DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? (request.Username ?? string.Empty).Trim() : request.DisplayName.Trim(),
                Role = StudioRoles.Owner,
                PasswordHash = _hashPassword(request.Password ?? string.Empty),
                CreatedAt = now,
                PasswordChangedAt = now
            };
            state.Users.Add(user);
            var binding = NewBinding(IamPrincipalKind.User, user.Id,
                new IamGrantRequest(IamRoles.Owner, IamScope.Workspace), IamBindingSources.Bootstrap, user.Id);
            state.RoleBindings.Add(binding);
            state.IamVersion = CurrentIamVersion;
            var created = CreateSessionLocked(state, user, device, address, enrollmentOnly: publicEntry);
            SaveLocked(state);
            AuditBindings(user.Id, "binding.add", [binding]);
            return (user, created.Token, created.Csrf);
        }
    }

    public (StudioUser User, string SessionToken, string CsrfToken) Login(string username, string password, string clientKey,
        string? secondFactorCode = null, bool requireSecondFactor = false, string? device = null, string? address = null,
        PasskeyAssertionProof? passkey = null, string? origin = null, string? rpId = null)
    {
        // Reject oversized input before normalization can retain a user-controlled key.
        var normalized = (username?.Length ?? 0) > 64 ? null : NormalizeUsername(username);
        clientKey = string.IsNullOrWhiteSpace(clientKey) ? "unknown" : clientKey.Trim().ToLowerInvariant();
        if (clientKey.Length > 64)
            throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again later.");
        var loginKey = normalized is null ? null : normalized + "|" + clientKey;
        var networkKey = SecurityProfiles.IsNetworked(_configuration) ? NetworkThrottleKey(clientKey) : null;
        var overflowDelay = TimeSpan.FromSeconds(_configuration.GetValue("Security:LoginThrottle:UsernameDelaySeconds", 2));
        bool recentSuccess;
        StudioUser? candidate;
        lock (_gate)
        {
            var now = Now;
            PruneLoginStateLocked(now);
            recentSuccess = loginKey is not null && _recentSuccessfulLogins.TryGetValue(loginKey, out var lastSuccess)
                && now - lastSuccess <= RecentSuccessWindow;
            if (networkKey is not null && !recentSuccess
                && _networkLoginAttempts.TryGetValue(networkKey, out var networkAttempt)
                && networkAttempt.LockedUntil > now)
                throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again later.");
            if (_clientLoginAttempts.TryGetValue(clientKey, out var attempt) && attempt.LockedUntil > now)
                throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again later.");
            if (normalized is null || !IsValidUsername(normalized))
            {
                var recorded = RegisterLoginFailureLocked(_clientLoginAttempts, clientKey, now,
                    _configuration.GetValue("Security:LoginThrottle:ClientMaxFailures", 10),
                    TimeSpan.FromMinutes(_configuration.GetValue("Security:LoginThrottle:ClientLockoutMinutes", 15)), MaxTrackedClients);
                RecordNetworkFailureLocked(networkKey, now);
                throw recorded
                    ? new SecurityOperationException(401, "invalid-credentials", "Username or password is incorrect.")
                    : new SecurityOperationException(429, "login-throttled", "Login is busy. Try again shortly.");
            }
            candidate = StateLocked().Users.FirstOrDefault(x => x.Username == normalized);
            // Unknown and known usernames share every check below, so a failed login
            // cannot reveal whether the account exists. At capacity both spend hashes
            // only within the fixed-size overflow budgets.
            if (!_clientLoginAttempts.ContainsKey(clientKey)
                && (_clientLoginAttempts.Count >= MaxTrackedClients
                    || _overflowClientAttempts.HasActiveFailures(clientKey, now, LoginWindow))
                && !_overflowClientAttempts.CanHash(clientKey, clientKey, now, LoginWindow,
                    _configuration.GetValue("Security:LoginThrottle:ClientMaxFailures", 10), overflowDelay, ClientLockout))
                throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again shortly.");
            if (!_usernameLoginAttempts.ContainsKey(normalized)
                && (_usernameLoginAttempts.Count >= MaxTrackedUsernames
                    || _overflowUsernameAttempts.HasActiveFailures(normalized, now, LoginWindow))
                && (!_recentSuccessfulLogins.TryGetValue(loginKey!, out var overflowSuccessAt)
                    || now - overflowSuccessAt > RecentSuccessWindow)
                && !_overflowUsernameAttempts.CanHash(normalized, loginKey!, now, LoginWindow,
                    _configuration.GetValue("Security:LoginThrottle:UsernameMaxFailures", 20), overflowDelay))
                throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again shortly.");
            var usernameBudget = _configuration.GetValue("Security:LoginThrottle:UsernameMaxFailures", 20);
            if (_usernameLoginAttempts.TryGetValue(normalized, out var usernameAttempt)
                && usernameAttempt.Failures >= usernameBudget
                && now - usernameAttempt.WindowStartedAt <= LoginWindow
                && (!_recentSuccessfulLogins.TryGetValue(loginKey!, out var successAt)
                    || now - successAt > RecentSuccessWindow))
            {
                var delay = TimeSpan.FromSeconds(_configuration.GetValue("Security:LoginThrottle:UsernameDelaySeconds", 2));
                if (!_usernameClientDelays.TryGetValue(loginKey!, out var retryAt))
                {
                    if (!EnsureLoginCapacityLocked(_usernameClientDelays, loginKey!, MaxDelayEntries))
                    {
                        if (!_overflowDelays.PassedDelay(loginKey!, now, delay))
                            throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again shortly.");
                    }
                    else
                    {
                        _usernameClientDelays[loginKey!] = now + delay;
                        throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again shortly.");
                    }
                }
                if (retryAt > now)
                    throw new SecurityOperationException(429, "login-throttled", "Too many failed attempts. Try again shortly.");
                _usernameClientDelays.Remove(loginKey!);
            }
            if (!_clientsHashing.Add(clientKey))
                throw new SecurityOperationException(429, "login-throttled", "Another login from this client is in progress.");
        }

        try
        {
            // Returning clients have one independent slot even when unknown clients
            // saturate the general pool. Neither wait holds the state lock.
            var reserved = false;
            if (!_passwordHashSlots.Wait(0))
            {
                if (!recentSuccess || !_returningClientHashSlot.Wait(TimeSpan.FromSeconds(2)))
                    throw new SecurityOperationException(429, "login-throttled", "Login is busy. Try again shortly.");
                reserved = true;
            }
            bool passwordMatches;
            try
            {
                var passwordCandidate = password ?? string.Empty;
                passwordMatches = passwordCandidate.Length <= 128 && _verifyPassword(
                    passwordCandidate, candidate?.PasswordHash ?? DummyPasswordHash);
            }
            finally { if (reserved) _returningClientHashSlot.Release(); else _passwordHashSlots.Release(); }

            lock (_gate)
            {
                var state = StateLocked();
                var current = state.Users.FirstOrDefault(x => x.Username == normalized);
                var now = Now;
                if (current is null || current.Disabled || !ReferenceEquals(current, candidate) || !passwordMatches)
                {
                    var clientRecorded = !_clientLoginAttempts.ContainsKey(clientKey)
                        && _overflowClientAttempts.HasActiveFailures(clientKey, now, LoginWindow)
                        ? false : RegisterLoginFailureLocked(_clientLoginAttempts, clientKey, now,
                            _configuration.GetValue("Security:LoginThrottle:ClientMaxFailures", 10),
                            TimeSpan.FromMinutes(_configuration.GetValue("Security:LoginThrottle:ClientLockoutMinutes", 15)), MaxTrackedClients);
                    var usernameRecorded = !_usernameLoginAttempts.ContainsKey(normalized)
                        && _overflowUsernameAttempts.HasActiveFailures(normalized, now, LoginWindow)
                        ? false : RegisterLoginFailureLocked(_usernameLoginAttempts, normalized, now,
                            _configuration.GetValue("Security:LoginThrottle:UsernameMaxFailures", 20), null, MaxTrackedUsernames);
                    if (!clientRecorded)
                        _overflowClientAttempts.RecordFailure(clientKey, clientKey, now, LoginWindow,
                            _configuration.GetValue("Security:LoginThrottle:ClientMaxFailures", 10), overflowDelay, ClientLockout);
                    RecordNetworkFailureLocked(networkKey, now);
                    if (!usernameRecorded)
                        _overflowUsernameAttempts.RecordFailure(normalized, loginKey!, now, LoginWindow,
                            _configuration.GetValue("Security:LoginThrottle:UsernameMaxFailures", 20), overflowDelay);
                    if (usernameRecorded && _usernameLoginAttempts[normalized].Failures >= _configuration.GetValue("Security:LoginThrottle:UsernameMaxFailures", 20)
                        && EnsureLoginCapacityLocked(_usernameClientDelays, loginKey!, MaxDelayEntries))
                        _usernameClientDelays[loginKey!] = now + TimeSpan.FromSeconds(_configuration.GetValue("Security:LoginThrottle:UsernameDelaySeconds", 2));
                    throw current?.Disabled == true && ReferenceEquals(current, candidate) && passwordMatches
                        ? new SecurityOperationException(403, "account-disabled", "This account is disabled. Ask the owner.")
                        : new SecurityOperationException(401, "invalid-credentials", "Username or password is incorrect.");
                }

                int? recoveryRemaining = null;
                var hasFactor = !string.IsNullOrEmpty(current.TotpSecret) || current.Passkeys.Count > 0;
                var needsEnrollment = requireSecondFactor && RequiresSecondFactor(state, current.Id) && !hasFactor;
                if (hasFactor)
                {
                    try
                    {
                        if (passkey is not null)
                            VerifyPasskeyLocked(state, current, passkey, normalized + "|" + clientKey, origin, rpId);
                        else recoveryRemaining = VerifySecondFactorLocked(state, current, secondFactorCode);
                    }
                    catch (SecurityOperationException ex) when (ex.Code is "invalid-second-factor" or "invalid-passkey")
                    {
                        RegisterLoginFailureLocked(_clientLoginAttempts, clientKey, now,
                            _configuration.GetValue("Security:LoginThrottle:ClientMaxFailures", 10), ClientLockout, MaxTrackedClients);
                        RegisterLoginFailureLocked(_usernameLoginAttempts, normalized, now,
                            _configuration.GetValue("Security:LoginThrottle:UsernameMaxFailures", 20), null, MaxTrackedUsernames);
                        RecordNetworkFailureLocked(networkKey, now);
                        throw;
                    }
                }

                _clientLoginAttempts.Remove(clientKey);
                if (!EnsureLoginCapacityLocked(_recentSuccessfulLogins, loginKey!, MaxRecentSuccesses))
                    _recentSuccessfulLogins.Remove(_recentSuccessfulLogins.MinBy(x => x.Value).Key);
                _recentSuccessfulLogins[loginKey!] = now;
                _usernameClientDelays.Remove(loginKey!);
                var created = CreateSessionLocked(state, current, device, address, needsEnrollment);
                if (recoveryRemaining is { } remaining)
                {
                    state.Sessions[state.Sessions.IndexOf(created.Session)] = created.Session with
                    {
                        RecoveryCodeUsedAt = now, RecoveryCodesRemaining = remaining,
                        RecoveryEnrollmentAllowed = true
                    };
                    AppendIamAudit(current.Id, "recovery-code.used", "user", current.Id,
                        new { sessionId = created.Session.Id, remaining }, created.Session.Id);
                }
                SaveLocked(state);
                return (current, created.Token, created.Csrf);
            }
        }
        finally { lock (_gate) _clientsHashing.Remove(clientKey); }
    }

    public HumanPrincipal? AuthenticateSession(string? token, bool touch = true)
    {
        if (!TryTokenParts(token, "ssn", out var id)) return null;
        string tokenHash;
        lock (_gate)
        {
            var state = StateLocked();
            var session = state.Sessions.FirstOrDefault(x => x.Id == id);
            if (session is null) return null;
            if (session.ExpiresAt <= Now || session.AbsoluteExpiresAt <= Now)
            {
                state.Sessions.Remove(session);
                _lastSeenDirty = true;
                return null;
            }
            tokenHash = session.TokenHash;
        }
        // Secret verification is CPU intensive and must not hold the global gate.
        if (!PasswordSecretHasher.VerifySecret(token!, tokenHash)) return null;
        lock (_gate)
        {
            var state = StateLocked();
            var now = Now;
            var session = state.Sessions.FirstOrDefault(x => x.Id == id);
            if (session is null || session.TokenHash != tokenHash
                || session.ExpiresAt <= now || session.AbsoluteExpiresAt <= now) return null;
            var user = state.Users.FirstOrDefault(x => x.Id == session.UserId && !x.Disabled);
            if (user is null) return null;
            if (touch && now - session.LastSeenAt >= TimeSpan.FromMinutes(1))
            {
                var sliding = TimeSpan.FromMinutes(_configuration.GetValue("Security:Session:IdleMinutes", 480));
                var updated = session with { LastSeenAt = now, ExpiresAt = Min(now + sliding, session.AbsoluteExpiresAt) };
                state.Sessions[state.Sessions.IndexOf(session)] = updated;
                session = updated;
                _lastSeenDirty = true;
            }
            return new HumanPrincipal(user, session);
        }
    }

    /// <summary>
    /// The person of a session that may still act: null after sign-out, revocation, expiry or when
    /// the person is disabled. It proves no credential and does not extend the session.
    /// </summary>
    internal HumanPrincipal? FindActiveSession(string userId, string sessionId)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var session = state.Sessions.FirstOrDefault(x => x.Id == sessionId && x.UserId == userId
                && x.ExpiresAt > Now && x.AbsoluteExpiresAt > Now);
            var user = session is null ? null : state.Users.FirstOrDefault(x => x.Id == userId && !x.Disabled);
            return user is null ? null : new HumanPrincipal(user, session!);
        }
    }

    public bool ValidateCsrf(StudioSession session, string? csrfToken)
        => !string.IsNullOrWhiteSpace(csrfToken) && PasswordSecretHasher.VerifySecret(csrfToken, session.CsrfHash);

    public void Logout(StudioSession session)
    {
        lock (_gate)
        {
            var state = StateLocked();
            state.Sessions.RemoveAll(x => x.Id == session.Id);
            SaveLocked(state);
        }
    }

    public string BeginTotpEnrollment(HumanPrincipal principal)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var user = state.Users.FirstOrDefault(x => x.Id == principal.User.Id && !x.Disabled);
            if (user is null)
                throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
            RequireEnrollmentStepUpLocked(state, principal, user, StepUpActions.AuthenticatorAdd, principal.RequestDigest);
            var secret = SecondFactorCodes.NewTotpSecret();
            _pendingTotpSecrets[principal.Session.Id] = (secret, principal.RequestDigest);
            return secret;
        }
    }

    public IReadOnlyList<string> ConfirmTotpEnrollment(HumanPrincipal principal, string code)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var user = state.Users.FirstOrDefault(x => x.Id == principal.User.Id && !x.Disabled)
                ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
            // The setup the confirmation admitted continues here: its start holds the confirmed digest.
            var started = _pendingTotpSecrets.TryGetValue(principal.Session.Id, out var pending);
            RequireEnrollmentStepUpLocked(state, principal, user, StepUpActions.AuthenticatorAdd, pending.ConfirmedDigest, completing: true);
            if (!started || SecondFactorCodes.MatchTotpStep(pending.Secret, code, Now) is not { } acceptedStep)
                throw new SecurityOperationException(400, "invalid-second-factor", "The authenticator code is invalid.");
            var recovery = SecondFactorCodes.NewRecoveryCodes();
            var replacing = user.TotpSecret is not null;
            state.Users[state.Users.IndexOf(user)] = user with
            {
                TotpSecret = pending.Secret,
                FactorChangedAt = Now,
                LastAcceptedTotpStep = acceptedStep,
                RecoveryCodeHashes = recovery.Select(SecondFactorCodes.HashRecoveryCode).ToList()
            };
            _pendingTotpSecrets.Remove(principal.Session.Id);
            var session = state.Sessions.FirstOrDefault(x => x.Id == principal.Session.Id);
            if (session is not null)
                state.Sessions[state.Sessions.IndexOf(session)] = session with
                { SecondFactorEnrollmentOnly = false, StepUpVerifiedAt = null, StepUpPurpose = null, RecoveryEnrollmentAllowed = false,
                    RecoveryCodesRemaining = null };
            SaveLocked(state);
            AppendIamAudit(user.Id, replacing ? "factor.replaced" : "factor.bound", "user", user.Id,
                new { sessionId = principal.Session.Id, factor = "totp" }, principal.Session.Id);
            AppendIamAudit(user.Id, "recovery-codes.regenerated", "user", user.Id,
                new { sessionId = principal.Session.Id, remaining = recovery.Count }, principal.Session.Id);
            return recovery;
        }
    }

    /// <summary>Confirms one action with a code; the confirmation admits only <paramref name="purpose"/>, once, for five minutes.</summary>
    public void VerifyStepUp(HumanPrincipal principal, string? code, StepUpPurpose purpose)
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var user = state.Users.FirstOrDefault(x => x.Id == principal.User.Id && !x.Disabled)
                ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
            var recovery = VerifySecondFactorLocked(state, user, code, principal.Session.Id);
            MarkStepUpLocked(state, principal, purpose, recovery: recovery.HasValue);
            SaveLocked(state);
        }
    }

    public string BeginPasskeyRegistration(HumanPrincipal principal)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var user = state.Users.FirstOrDefault(x => x.Id == principal.User.Id && !x.Disabled)
                ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
            RequireEnrollmentStepUpLocked(state, principal, user, StepUpActions.PasskeyAdd, principal.RequestDigest);
            var challenge = WebAuthnProofs.NewChallenge();
            StorePasskeyChallengeLocked("register:" + principal.Session.Id, challenge, confirmedDigest: principal.RequestDigest);
            return challenge;
        }
    }

    public IReadOnlyList<string> RegisterPasskey(HumanPrincipal principal, PasskeyRegistrationProof proof,
        string origin, string rpId)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var user = state.Users.FirstOrDefault(x => x.Id == principal.User.Id && !x.Disabled)
                ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
            var key = "register:" + principal.Session.Id;
            // The registration the confirmation admitted continues here: its challenge holds the confirmed digest.
            RequireEnrollmentStepUpLocked(state, principal, user, StepUpActions.PasskeyAdd,
                _passkeyChallenges.GetValueOrDefault(key)?.ConfirmedDigest, completing: true);
            if (!_passkeyChallenges.Remove(key, out var pending) || pending.ExpiresAt <= Now)
                throw new SecurityOperationException(400, "passkey-challenge-expired", "Start passkey setup again.");
            string publicKey;
            try
            {
                WebAuthnProofs.VerifyClientData(proof.ClientDataJson, "webauthn.create", pending.Challenge, origin);
                publicKey = WebAuthnProofs.RegistrationPublicKey(proof.AuthenticatorData, proof.CredentialId, rpId);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
                throw new SecurityOperationException(400, "invalid-passkey", "Passkey registration could not be verified.");
            }
            if (state.Users.Any(x => x.Passkeys.Any(p => p.Id == proof.CredentialId)))
                throw new SecurityOperationException(409, "passkey-exists", "This passkey is already registered.");
            var recovery = user.RecoveryCodeHashes.Count == 0 ? SecondFactorCodes.NewRecoveryCodes() : [];
            var name = proof.Name ?? "Passkey";
            state.Users[state.Users.IndexOf(user)] = user with
            {
                Passkeys = [.. user.Passkeys, new StudioPasskey(proof.CredentialId,
                    name.Length > 80 ? name[..80] : name, publicKey, 0, Now) { DeviceBound = DeviceBound(proof.AuthenticatorData) }],
                FactorChangedAt = Now,
                RecoveryCodeHashes = recovery.Count == 0 ? user.RecoveryCodeHashes : recovery.Select(SecondFactorCodes.HashRecoveryCode).ToList()
            };
            var session = state.Sessions.FirstOrDefault(x => x.Id == principal.Session.Id);
            if (session is not null)
                state.Sessions[state.Sessions.IndexOf(session)] = session with
                { SecondFactorEnrollmentOnly = false, StepUpVerifiedAt = null, StepUpPurpose = null, RecoveryEnrollmentAllowed = false,
                    RecoveryCodesRemaining = null };
            SaveLocked(state);
            AppendIamAudit(user.Id, "factor.bound", "user", user.Id,
                new { sessionId = principal.Session.Id, factor = "passkey" }, principal.Session.Id);
            if (recovery.Count > 0)
                AppendIamAudit(user.Id, "recovery-codes.regenerated", "user", user.Id,
                    new { sessionId = principal.Session.Id, remaining = recovery.Count }, principal.Session.Id);
            return recovery;
        }
    }

    public string BeginPasskeyAssertion(string username, string clientKey)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Length > 64 || clientKey.Length > 64)
            throw new SecurityOperationException(400, "invalid-request", "Username is invalid.");
        lock (_gate)
        {
            var challenge = WebAuthnProofs.NewChallenge();
            StorePasskeyChallengeLocked(NormalizeUsername(username) + "|" + clientKey.Trim().ToLowerInvariant(), challenge);
            return challenge;
        }
    }

    /// <summary>Starts a passkey confirmation of one action; the challenge keeps its purpose until the passkey answers.</summary>
    public string BeginPasskeyStepUp(HumanPrincipal principal, StepUpPurpose purpose)
    {
        lock (_gate)
        {
            var challenge = WebAuthnProofs.NewChallenge();
            StorePasskeyChallengeLocked("step-up:" + principal.Session.Id, challenge, purpose);
            return challenge;
        }
    }

    public void VerifyPasskeyStepUp(HumanPrincipal principal, PasskeyAssertionProof proof, string origin, string rpId)
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var user = state.Users.FirstOrDefault(x => x.Id == principal.User.Id && !x.Disabled)
                ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
            var answered = VerifyPasskeyLocked(state, user, proof, "step-up:" + principal.Session.Id, origin, rpId);
            MarkStepUpLocked(state, principal, answered.Purpose!, answered.SecurityKeyId);
            SaveLocked(state);
        }
    }

    private PasskeyChallenge VerifyPasskeyLocked(SecurityState state, StudioUser user, PasskeyAssertionProof proof,
        string challengeKey, string? origin, string? rpId)
    {
        if (!_passkeyChallenges.Remove(challengeKey, out var pending) || pending.ExpiresAt <= Now)
            throw new SecurityOperationException(401, "passkey-challenge-expired", "Start passkey verification again.");
        var passkey = user.Passkeys.FirstOrDefault(x => x.Id == proof.CredentialId)
            ?? throw new SecurityOperationException(401, "invalid-passkey", "Passkey is not registered.");
        try
        {
            var count = WebAuthnProofs.VerifyAssertion(proof.ClientDataJson, proof.AuthenticatorData,
                proof.Signature, passkey.PublicKey, pending.Challenge, origin ?? string.Empty,
                rpId ?? string.Empty, passkey.SignCount);
            state.Users[state.Users.IndexOf(user)] = user with
            {
                Passkeys = user.Passkeys.Select(x => x.Id == passkey.Id ? x with { SignCount = count } : x).ToList()
            };
            return pending with { SecurityKeyId = passkey.DeviceBound && DeviceBound(proof.AuthenticatorData) ? passkey.Id : null };
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            throw new SecurityOperationException(401, "invalid-passkey", "Passkey verification failed.");
        }
    }

    /// <summary>
    /// A pending passkey challenge. A step-up challenge carries the purpose it
    /// confirms; a registration challenge the digest that was confirmed for it.
    /// </summary>
    private sealed record PasskeyChallenge(string Challenge, DateTime ExpiresAt, StepUpPurpose? Purpose, string? ConfirmedDigest, string? SecurityKeyId = null);

    private void StorePasskeyChallengeLocked(string key, string challenge, StepUpPurpose? purpose = null, string? confirmedDigest = null)
    {
        foreach (var expired in _passkeyChallenges.Where(x => x.Value.ExpiresAt <= Now).Select(x => x.Key).ToArray())
            _passkeyChallenges.Remove(expired);
        if (_passkeyChallenges.Count >= 8192 && !_passkeyChallenges.ContainsKey(key))
            throw new SecurityOperationException(429, "passkey-busy", "Passkey verification is busy. Try again later.");
        _passkeyChallenges[key] = new(challenge, Now.AddMinutes(5), purpose, confirmedDigest);
    }

    public IReadOnlyList<SessionResponse> ListSessions(HumanPrincipal principal, string? userId = null)
    {
        lock (_gate)
        {
            var target = userId ?? principal.User.Id;
            if (target != principal.User.Id && principal.User.Role != StudioRoles.Owner)
                throw new SecurityOperationException(403, "owner-required", "Owner role is required.");
            return StateLocked().Sessions.Where(x => x.UserId == target && x.ExpiresAt > Now && x.AbsoluteExpiresAt > Now)
                .OrderByDescending(x => x.LastSeenAt)
                .Select(x => new SessionResponse(x.Id, x.Device, x.Address, x.CreatedAt, x.LastSeenAt,
                    x.Id == principal.Session.Id)).ToArray();
        }
    }

    public void RevokeSession(HumanPrincipal principal, string sessionId, string? userId = null)
    {
        lock (_gate)
        {
            var target = userId ?? principal.User.Id;
            if (target != principal.User.Id && principal.User.Role != StudioRoles.Owner)
                throw new SecurityOperationException(403, "owner-required", "Owner role is required.");
            var state = StateLocked();
            if (!state.Sessions.Any(x => x.UserId == target && x.Id == sessionId))
                throw new SecurityOperationException(404, "session-not-found", "Session not found.");
            if (userId is not null) ConsumeStepUpLocked(state, principal, StepUpActions.SessionRevoke, "Verify a second factor before managing sessions.");
            state.Sessions.RemoveAll(x => x.UserId == target && x.Id == sessionId);
            // ES-3: revoking a browser session ends the terminal sessions it confirmed.
            var ended = EndSessionsConfirmedByBrowserLocked(state, [sessionId], principal.User.Id);
            SaveLocked(state);
            AuditEndedSignInSessions(principal.User.Id, ended, "confirming browser session revoked");
        }
    }

    public void RevokeOtherSessions(HumanPrincipal principal, string? userId = null)
    {
        lock (_gate)
        {
            var target = userId ?? principal.User.Id;
            if (target != principal.User.Id && principal.User.Role != StudioRoles.Owner)
                throw new SecurityOperationException(403, "owner-required", "Owner role is required.");
            var state = StateLocked();
            if (userId is not null) ConsumeStepUpLocked(state, principal, StepUpActions.SessionRevoke, "Verify a second factor before managing sessions.");
            var revoked = state.Sessions.Where(x => x.UserId == target && x.Id != principal.Session.Id).Select(x => x.Id).ToList();
            state.Sessions.RemoveAll(x => x.UserId == target && x.Id != principal.Session.Id);
            var ended = EndSessionsConfirmedByBrowserLocked(state, revoked, principal.User.Id);
            SaveLocked(state);
            AuditEndedSignInSessions(principal.User.Id, ended, "confirming browser session revoked");
        }
    }

    private void MarkStepUpLocked(SecurityState state, HumanPrincipal principal, StepUpPurpose purpose,
        string? keyId = null, bool recovery = false)
    {
        var session = state.Sessions.FirstOrDefault(x => x.Id == principal.Session.Id && x.UserId == principal.User.Id)
            ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
        if (session.SecondFactorEnrollmentOnly || session.ExpiresAt <= Now || session.AbsoluteExpiresAt <= Now)
            throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
        state.Sessions[state.Sessions.IndexOf(session)] = session with
        {
            StepUpVerifiedAt = Now, StepUpPurpose = purpose,
            VerifiedDeviceId = CurrentDevice(state, principal)?.Id, VerifiedKeyId = keyId,
            VerifiedRecoveryCode = recovery, ConfirmationRequestId = purpose.ConfirmationId, ConfirmedEnrollmentStarted = false
        };
    }

    /// <summary>
    /// Spends the session's confirmation on <paramref name="action"/>, if it
    /// was given for this action with the content of the running request.
    /// Otherwise it refuses and leaves the confirmation for its own action.
    /// </summary>
    private void ConsumeStepUpLocked(SecurityState state, HumanPrincipal principal, string action, string message,
        bool protectedOperation = false, string? candidateHash = null, string? operation = null)
    {
        var session = state.Sessions.FirstOrDefault(x => x.Id == principal.Session.Id && x.UserId == principal.User.Id);
        if (session is null || session.SecondFactorEnrollmentOnly || session.ExpiresAt <= Now || session.AbsoluteExpiresAt <= Now)
            throw new SecurityOperationException(403, "step-up-required", message);
        RequireStepUp(session, action, principal.RequestDigest, message);
        state.ConfirmationToSpend = RequireConfirmingDeviceLocked(principal, session, action, protectedOperation, candidateHash, operation);
        state.Sessions[state.Sessions.IndexOf(session)] = session with { StepUpVerifiedAt = null, StepUpPurpose = null, ConfirmationRequestId = null };
    }

    /// <summary>
    /// Requires a confirmation for adding a factor without spending it: setup
    /// takes two requests, and the finished setup clears it.
    /// </summary>
    private void RequireEnrollmentStepUpLocked(SecurityState state, HumanPrincipal principal, StudioUser user,
        string action, string? confirmedDigest, bool completing = false)
    {
        if (user.TotpSecret is null && user.Passkeys.Count == 0 && !ProtectionEnabled(state, user)) return;
        const string message = "Verify your current factor before adding an authenticator or passkey.";
        var session = state.Sessions.FirstOrDefault(x => x.Id == principal.Session.Id && x.UserId == user.Id);
        if (session is null || session.ExpiresAt <= Now || session.AbsoluteExpiresAt <= Now)
            throw new SecurityOperationException(403, "step-up-required", message);
        if (!IsRecoveryEnrollmentAllowed(session) || ProtectionEnabled(state, user))
        {
            RequireStepUp(session, action, confirmedDigest, message);
            if (session.ConfirmedEnrollmentStarted && !completing || completing && session.ConfirmationRequestId is not null)
                throw new SecurityOperationException(409, "confirmation-ended", "Verify again to start another setup.");
            if (RequireConfirmingDeviceLocked(principal, session, action) is { } id)
            {
                // Both setup requests share the digest. Only the start spends the waiting request.
                var next = Copy(state);
                next.ConfirmationToSpend = id;
                next.Sessions[state.Sessions.IndexOf(session)] = session with { ConfirmationRequestId = null, ConfirmedEnrollmentStarted = true };
                SaveLocked(next);
            }
        }
    }

    /// <summary>True when the session of this token holds a confirmation it has not spent; the token itself is not verified here.</summary>
    internal bool HoldsStepUp(string? token)
    {
        if (!TryTokenParts(token, "ssn", out var id)) return false;
        lock (_gate)
            return StateLocked().Sessions.FirstOrDefault(x => x.Id == id) is { } session
                && StepUpPolicy.IsHeld(session.StepUpVerifiedAt, session.StepUpPurpose, Now);
    }

    private void RequireStepUp(StudioSession session, string action, string? digest, string message)
    {
        switch (StepUpPolicy.Decide(session.StepUpVerifiedAt, session.StepUpPurpose, action, digest, Now))
        {
            case StepUpAdmission.Admitted:
                return;
            case StepUpAdmission.OtherAction:
                throw new SecurityOperationException(403, "step-up-other-action",
                    "Your confirmation was given for another action. Verify a second factor for this action.");
            default:
                throw new SecurityOperationException(403, "step-up-required", message);
        }
    }

    public bool IsRecoveryEnrollmentAllowed(StudioSession? session)
        => session is { RecoveryEnrollmentAllowed: true, RecoveryCodeUsedAt: { } usedAt }
           && usedAt <= Now && Now - usedAt <= TimeSpan.FromMinutes(5);

    private int? VerifySecondFactorLocked(SecurityState state, StudioUser user, string? code, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(user.TotpSecret) && user.Passkeys.Count == 0)
            throw new SecurityOperationException(403, "second-factor-required", "Register a second factor before signing in.");
        if (string.IsNullOrWhiteSpace(code))
            throw new SecurityOperationException(401, "second-factor-required", "A second factor is required.");
        var matchedStep = OpenTotp(user) is { } seed ? SecondFactorCodes.MatchTotpStep(seed, code, Now) : null;
        if (matchedStep is { } acceptedStep
            && (user.LastAcceptedTotpStep is null || acceptedStep > user.LastAcceptedTotpStep))
        {
            state.Users[state.Users.IndexOf(user)] = user with { LastAcceptedTotpStep = acceptedStep };
            return null;
        }
        var recoveryHash = user.RecoveryCodeHashes.FirstOrDefault(hash => SecondFactorCodes.VerifyRecoveryCode(code, hash));
        if (recoveryHash is not null)
        {
            var remaining = user.RecoveryCodeHashes.Count - 1;
            state.Users[state.Users.IndexOf(user)] = user with
            {
                RecoveryCodeHashes = user.RecoveryCodeHashes.Where(hash => hash != recoveryHash).ToList()
            };
            SaveLocked(state);
            if (sessionId is not null)
            {
                AppendIamAudit(user.Id, "recovery-code.used", "user", user.Id,
                    new { sessionId, remaining }, sessionId);
            }
            return remaining;
        }
        if (sessionId is not null && matchedStep is not null)
            throw new SecurityOperationException(401, "totp-already-used", "This authenticator code has already been used. Wait for the next code.");
        throw new SecurityOperationException(401, "invalid-second-factor", "The second factor is invalid.");
    }

    public StudioUser ChangePassword(HumanPrincipal principal, ChangePasswordRequest request)
    {
        ValidatePassword(request.NewPassword, principal.User.Username);
        StudioUser user;
        var userId = principal.User.Id;
        lock (_gate)
        {
            user = FindActiveSession(userId, principal.Session.Id)?.User
                ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
            if (_passwordChangeAttempts.TryGetValue(userId, out var attempt) && attempt.LockedUntil > Now)
                throw new SecurityOperationException(429, "password-change-throttled", "Too many failed attempts. Try again later.");
            if (!_clientsHashing.Add("password-change:" + userId))
                throw new SecurityOperationException(429, "password-change-throttled", "Password change is busy.");
        }
        try
        {
            var matches = (request.CurrentPassword?.Length ?? 0) <= 128
                && _verifyPassword(request.CurrentPassword ?? string.Empty, user.PasswordHash);
            var newHash = matches ? _hashPassword(request.NewPassword ?? string.Empty) : null;
            lock (_gate)
            {
                var active = FindActiveSession(userId, principal.Session.Id)
                    ?? throw new SecurityOperationException(401, "authentication-required", "Sign in again.");
                if (!ReferenceEquals(active.User, user))
                    throw new SecurityOperationException(409, "password-changed", "Password changed. Sign in again.");
                if (!matches)
                {
                    RegisterLoginFailureLocked(_passwordChangeAttempts, userId, Now,
                        _configuration.GetValue("Security:PasswordChange:MaxFailures", 5),
                        TimeSpan.FromMinutes(_configuration.GetValue("Security:PasswordChange:LockoutMinutes", 15)), MaxTrackedUsernames);
                    throw new SecurityOperationException(400, "current-password-invalid", "Current password is incorrect.");
                }
                _passwordChangeAttempts.Remove(userId);
                var state = StateLocked();
                var updated = user with
                {
                    PasswordHash = newHash!,
                    PasswordChangedAt = Now,
                    MustChangePassword = false
                };
                state.Users[state.Users.IndexOf(user)] = updated;
                state.Sessions.RemoveAll(x => x.UserId == user.Id && x.Id != principal.Session.Id);
                // ES-3: a new password ends every terminal session this person confirmed.
                var ended = EndSessionsConfirmedByUserLocked(state, user.Id, user.Id, "confirming person changed the password");
                SaveLocked(state);
                AuditEndedSignInSessions(user.Id, ended, "confirming person changed the password");
                return updated;
            }
        }
        finally { lock (_gate) _clientsHashing.Remove("password-change:" + userId); }
    }

    public IReadOnlyList<StudioUser> ListUsers()
    {
        lock (_gate) return StateLocked().Users.OrderBy(x => x.Username).ToList();
    }

    public string? DisplayNameOf(string userId)
    {
        lock (_gate)
        {
            var name = StateLocked().Users.FirstOrDefault(x => x.Id == userId)?.DisplayName;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
    }

    public (StudioUser User, string TemporaryPassword) CreateUser(CreateUserRequest request, HumanPrincipal owner)
    {
        var actingUserId = owner.User.Id;
        ValidateUsername(request.Username);
        var grants = InitialGrants(request.Role, request.Projects, request.Bindings);
        var temporary = string.IsNullOrWhiteSpace(request.TemporaryPassword) ? GenerateTemporaryPassword() : request.TemporaryPassword;
        ValidatePassword(temporary, request.Username);
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var username = NormalizeUsername(request.Username);
            if (state.Users.Any(x => x.Username == username)) throw new SecurityOperationException(409, "username-exists", "Username already exists.");
            var now = Now;
            var user = new StudioUser
            {
                Id = "usr_" + Guid.NewGuid().ToString("N"), Username = username,
                DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? (request.Username ?? string.Empty).Trim() : request.DisplayName.Trim(), Role = request.Role,
                Projects = NormalizeProjects(request.Projects), PasswordHash = _hashPassword(temporary),
                MustChangePassword = true, CreatedAt = now, PasswordChangedAt = now
            };
            ConsumeStepUpLocked(state, owner, StepUpActions.UserCreate, "Verify a second factor before creating a user.");
            state.Users.Add(user);
            (user, var bindings) = AddUserGrantsLocked(state, user, grants, actingUserId);
            SaveLocked(state);
            AuditBindings(actingUserId, "binding.add", bindings);
            return (user, temporary);
        }
    }

    public (StudioUser User, string Token, DateTime ExpiresAt) InviteUser(InviteUserRequest request, HumanPrincipal owner)
    {
        var actingUserId = owner.User.Id;
        ValidateUsername(request.Username);
        var grants = InitialGrants(request.Role, request.Projects, request.Bindings);
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var username = NormalizeUsername(request.Username);
            if (state.Users.Any(x => x.Username == username))
                throw new SecurityOperationException(409, "username-exists", "Username already exists.");
            var now = Now;
            var user = new StudioUser
            {
                Id = "usr_" + Guid.NewGuid().ToString("N"), Username = username,
                DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? username : request.DisplayName.Trim(),
                Role = request.Role, Projects = NormalizeProjects(request.Projects),
                PasswordHash = _hashPassword(PasswordSecretHasher.RandomToken()),
                MustChangePassword = true, CreatedAt = now, PasswordChangedAt = now
            };
            var id = Guid.NewGuid().ToString("N");
            var token = Issued($"inv.{id}.{PasswordSecretHasher.RandomToken()}");
            var expiresAt = now.AddHours(24);
            ConsumeStepUpLocked(state, owner, StepUpActions.UserInvite, "Verify a second factor before inviting a person.");
            state.Users.Add(user);
            (user, var bindings) = AddUserGrantsLocked(state, user, grants, actingUserId);
            state.Invitations.Add(new StudioInvitation
            {
                Id = id, UserId = user.Id, TokenHash = PasswordSecretHasher.HashSecret(token), ExpiresAt = expiresAt,
                InvitedBy = actingUserId
            });
            SaveLocked(state);
            AuditBindings(actingUserId, "binding.add", bindings);
            return (user, token, expiresAt);
        }
    }

    public (StudioUser User, string SessionToken, string CsrfToken) AcceptInvitation(AcceptInvitationRequest request, bool publicEntry = false,
        string? device = null, string? address = null)
    {
        if (!TryTokenParts(request.Token, "inv", out var id))
            throw new SecurityOperationException(401, "invalid-invitation", "Invitation is invalid or expired.");
        lock (_gate)
        {
            var state = StateLocked();
            var invitation = state.Invitations.FirstOrDefault(x => x.Id == id);
            if (invitation is null || invitation.UsedAt is not null || invitation.ExpiresAt <= Now
                || !PasswordSecretHasher.VerifySecret(request.Token, invitation.TokenHash))
                throw new SecurityOperationException(401, "invalid-invitation", "Invitation is invalid or expired.");
            var user = state.Users.FirstOrDefault(x => x.Id == invitation.UserId && !x.Disabled)
                ?? throw new SecurityOperationException(401, "invalid-invitation", "Invitation is invalid or expired.");
            ValidatePassword(request.NewPassword, user.Username);
            var updated = user with
            {
                PasswordHash = _hashPassword(request.NewPassword),
                MustChangePassword = false, PasswordChangedAt = Now
            };
            state.Users[state.Users.IndexOf(user)] = updated;
            state.Invitations[state.Invitations.IndexOf(invitation)] = invitation with { UsedAt = Now };
            var session = CreateSessionLocked(state, updated, device, address,
                enrollmentOnly: publicEntry && RequiresSecondFactor(state, updated.Id));
            SaveLocked(state);
            return (updated, session.Token, session.Csrf);
        }
    }

    public object PreviewInvitation(string token, AgentStudio.Registry.ProjectRegistry registry)
    {
        if (!TryTokenParts(token, "inv", out var id))
            throw new SecurityOperationException(401, "invalid-invitation", "Invitation is invalid or expired.");
        lock (_gate)
        {
            var state = StateLocked();
            var invitation = state.Invitations.FirstOrDefault(x => x.Id == id);
            if (invitation is null || invitation.UsedAt is not null || invitation.ExpiresAt <= Now
                || !PasswordSecretHasher.VerifySecret(token, invitation.TokenHash))
                throw new SecurityOperationException(401, "invalid-invitation", "Invitation is invalid or expired.");
            var user = state.Users.FirstOrDefault(x => x.Id == invitation.UserId && !x.Disabled)
                ?? throw new SecurityOperationException(401, "invalid-invitation", "Invitation is invalid or expired.");
            var bindings = state.RoleBindings.Where(x => x.PrincipalKind == IamPrincipalKind.User && x.PrincipalId == user.Id).ToList();
            var inviter = state.Users.FirstOrDefault(x => x.Id == invitation.InvitedBy)?.DisplayName ?? "Installation owner";
            return new { user.Username, user.DisplayName, Inviter = inviter,
                Role = string.Join(", ", bindings.Select(x => IamRoles.All.FirstOrDefault(role => role.Id == x.Role)?.DisplayName ?? x.Role).Distinct()),
                Projects = bindings.Select(x => x.Scope.Kind == IamScopeKind.Workspace ? "Workspace"
                        : registry.FindById(x.Scope.Project!)?.DisplayName ?? x.Scope.Project ?? "Workspace")
                    .Distinct().ToArray(),
                invitation.ExpiresAt, SecondFactorRequired = user.Role is StudioRoles.Owner or StudioRoles.Operator };
        }
    }

    /// <summary>
    /// Renames, disables, or assigns a legacy role. Validation runs on a copy
    /// and the change commits once: any refusal, last-owner protection
    /// included, leaves the state untouched. Bindings change only when the
    /// legacy role, projects, or approvals differ from the current summary.
    /// </summary>
    public StudioUser UpdateUser(string id, UpdateUserRequest request, HumanPrincipal owner)
    {
        var actingUserId = owner.User.Id;
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var user = next.Users.FirstOrDefault(x => x.Id == id)
                ?? throw new SecurityOperationException(404, "user-not-found", "User not found.");
            var disabled = request.Disabled ?? user.Disabled;
            if (id == actingUserId && disabled)
                throw new SecurityOperationException(409, "last-owner-protection", "An owner cannot disable or demote their current account.");
            var renamed = user with
            {
                DisplayName = request.DisplayName is null ? user.DisplayName : request.DisplayName.Trim(),
                Disabled = disabled,
            };
            var bindings = LegacyRoleBindings(next, user, request,
                grant => NewBinding(IamPrincipalKind.User, id, grant, IamBindingSources.RoleAssignment, actingUserId));
            var widens = AccessWideningPolicy.User(UserSubjectLocked(next, id), user.Disabled, disabled, next.RoleBindings.ToList(), bindings);
            var users = next.Users.Select(candidate => candidate.Id == id ? renamed : candidate).ToList();
            var previous = next.RoleBindings.Where(binding => binding.PrincipalKind == IamPrincipalKind.User && binding.PrincipalId == id).ToList();
            CommitIamLocked(next, users, bindings ?? next.RoleBindings.ToList(), next.Groups.ToList(), actingUserId);
            if (widens || (bindings is not null && OwnerProtectionLocked(owner)
                && previous.Any(binding => !bindings.Contains(binding))))
                ConsumeStepUpLocked(next, owner, StepUpActions.UserAccessWiden, "Verify a second factor before giving a user more access.");
            if (disabled) next.Sessions.RemoveAll(x => x.UserId == id);
            var ended = disabled && !user.Disabled
                ? EndSessionsConfirmedByUserLocked(next, id, actingUserId, "confirming person disabled")
                : ([], []);
            SaveLocked(next);
            AuditEndedSignInSessions(actingUserId, ended, "confirming person disabled");
            if (request.Role is not null || request.Projects is not null || request.ProductionApprovalProjects is not null)
                AppendIamAudit(actingUserId, "user.legacy-role", "user", id, new
                {
                    request.Role, request.Projects, request.ProductionApprovalProjects,
                    bindings = bindings is null ? "unchanged" : "replaced",
                });
            if (bindings is not null)
            {
                AuditBindings(actingUserId, "binding.remove", previous);
                AuditBindings(actingUserId, "binding.add",
                    next.RoleBindings.Where(binding => binding.PrincipalKind == IamPrincipalKind.User && binding.PrincipalId == id));
            }
            if (disabled != user.Disabled)
                AppendIamAudit(actingUserId, disabled ? "user.disable" : "user.enable", "user", id, null);
            return next.Users.First(candidate => candidate.Id == id);
        }
    }

    public (StudioUser User, string TemporaryPassword) ResetPassword(string id, PasswordResetRequest request, HumanPrincipal owner)
    {
        var actingUserId = owner.User.Id;
        var temporary = string.IsNullOrWhiteSpace(request.TemporaryPassword) ? GenerateTemporaryPassword() : request.TemporaryPassword;
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var user = state.Users.FirstOrDefault(x => x.Id == id)
                ?? throw new SecurityOperationException(404, "user-not-found", "User not found.");
            ValidatePassword(temporary, user.Username);
            ConsumeStepUpLocked(state, owner, StepUpActions.UserPasswordReset, "Verify a second factor before resetting a password.");
            var updated = user with { PasswordHash = _hashPassword(temporary), PasswordChangedAt = Now, MustChangePassword = true };
            state.Users[state.Users.IndexOf(user)] = updated;
            state.Sessions.RemoveAll(x => x.UserId == id);
            var ended = EndSessionsConfirmedByUserLocked(state, id, actingUserId, "confirming person's password reset");
            SaveLocked(state);
            AuditEndedSignInSessions(actingUserId, ended, "confirming person's password reset");
            return (updated, temporary);
        }
    }

    public (RunnerEnrollment Enrollment, string Code) CreateEnrollment(RunnerEnrollmentRequest request, HumanPrincipal owner)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new SecurityOperationException(400, "name-required", "Runner name is required.");
        var scopes = ValidateScopes(request.Scopes);
        var now = Now;
        var expires = request.ExpiresAt ?? now.AddMinutes(15);
        if (expires <= now || expires > now.AddHours(24)) throw new SecurityOperationException(400, "invalid-expiry", "Enrollment expiry must be within the next 24 hours.");
        var id = Guid.NewGuid().ToString("N");
        var code = Issued($"enr.{id}.{PasswordSecretHasher.RandomToken()}");
        var enrollment = new RunnerEnrollment
        {
            Id = id, Name = request.Name.Trim(), CodeHash = PasswordSecretHasher.HashSecret(code), Scopes = scopes,
            CreatedAt = now, ExpiresAt = expires, CredentialExpiresAt = request.CredentialExpiresAt,
            // SM-9: an explicit project set; none named means none granted.
            Projects = NormalizeProjects(request.Projects)
        };
        lock (_gate)
        {
            var state = Copy(StateLocked());
            ConsumeStepUpLocked(state, owner, StepUpActions.RunnerEnrollmentCreate, "Verify a second factor before creating an enrollment code.");
            state.Enrollments.Add(enrollment);
            SaveLocked(state);
        }
        return (enrollment, code);
    }

    public IReadOnlyList<RunnerEnrollment> ListEnrollments()
    {
        lock (_gate) return StateLocked().Enrollments.OrderByDescending(x => x.CreatedAt).ToList();
    }

    public void RevokeEnrollment(string id)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var enrollment = state.Enrollments.FirstOrDefault(x => x.Id == id)
                ?? throw new SecurityOperationException(404, "enrollment-not-found", "Enrollment not found.");
            state.Enrollments[state.Enrollments.IndexOf(enrollment)] = enrollment with { ExpiresAt = Now };
            SaveLocked(state);
        }
    }

    public (RunnerServiceIdentity Runner, RunnerCredential Credential, string Secret) EnrollRunner(string code)
    {
        if (!TryTokenParts(code, "enr", out var id)) throw new SecurityOperationException(401, "invalid-enrollment", "Enrollment code is invalid.");
        lock (_gate)
        {
            var state = StateLocked();
            var enrollment = state.Enrollments.FirstOrDefault(x => x.Id == id);
            if (enrollment is null || enrollment.UsedAt is not null || enrollment.ExpiresAt <= Now
                || !PasswordSecretHasher.VerifySecret(code, enrollment.CodeHash))
                throw new SecurityOperationException(401, "invalid-enrollment", "Enrollment code is invalid, expired, or already used.");
            var next = Copy(state);
            var runnerId = (enrollment.Scopes.Contains(RunnerScopes.Orchestration, StringComparer.Ordinal) ? "engine_" : "runner_")
                + Guid.NewGuid().ToString("N");
            var made = AddEnrolledRunner(next, runnerId, enrollment.Name, enrollment.Scopes, enrollment.Projects,
                enrollment.CredentialExpiresAt);
            next.Enrollments[state.Enrollments.IndexOf(enrollment)] = enrollment with { UsedAt = Now };
            SaveLocked(next);
            return made;
        }
    }

    private (RunnerServiceIdentity Runner, RunnerCredential Credential, string Secret) AddEnrolledRunner(
        SecurityState state, string runnerId, string name, List<string> scopes, List<string>? projects, DateTime? credentialExpiresAt = null)
    {
        var made = NewRunnerCredential(runnerId, scopes, credentialExpiresAt ?? DefaultRunnerCredentialExpiry());
        var runner = new RunnerServiceIdentity
        {
            Id = runnerId, Name = name, CreatedAt = Now, Credentials = [made.Credential], Projects = projects
        };
        state.Runners.Add(runner);
        return (runner, made.Credential, made.Secret);
    }

    /// <summary>
    /// The enrolled runner a deploy host name addresses (F6): a live runner id,
    /// else the one live runner enrolled under that owner-chosen name. Null when
    /// no live runner, or more than one, carries the name.
    /// </summary>
    public string? DeployHostRunnerId(string? hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return null;
        lock (_gate)
        {
            var live = StateLocked().Runners.Where(r => r.RevokedAt is null && r.RetiredAt is null).ToList();
            if (live.Any(r => r.Id == hostId)) return hostId;
            var named = live.Where(r => string.Equals(r.Name?.Trim(), hostId, StringComparison.Ordinal)).Take(2).ToList();
            return named.Count == 1 ? named[0].Id : null;
        }
    }

    public RunnerPrincipal? AuthenticateRunner(string? bearer, bool renewalRequest = false)
    {
        if (!TryTokenParts(bearer, "rnr", out var credentialId)) return null;
        string secretHash;
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.FirstOrDefault(r => r.Credentials.Any(c => c.Id == credentialId));
            var credential = runner?.Credentials.FirstOrDefault(c => c.Id == credentialId);
            if (runner is null || credential is null
                || (!IsRunnerCredentialLive(runner, credential, Now)
                    && !(renewalRequest && credential is { SupersededAt: not null, RenewalReplayAt: null }))) return null;
            secretHash = credential.SecretHash;
        }
        // PBKDF2 is deliberately outside the store gate: concurrent requests
        // must not queue behind a credential hash or a filesystem save.
        if (!PasswordSecretHasher.VerifySecret(bearer!, secretHash)) return null;
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.FirstOrDefault(r => r.Credentials.Any(c => c.Id == credentialId));
            var credential = runner?.Credentials.FirstOrDefault(c => c.Id == credentialId);
            var now = Now;
            if (runner is null || credential is null || credential.SecretHash != secretHash) return null;
            if (renewalRequest && credential.SupersededAt is not null)
                RecordRunnerRenewalReplayLocked(state, runner, credential, now);
            if (!IsRunnerCredentialLive(runner, credential, now)) return null;
            if (IsPending(credential))
            {
                credential = credential with
                {
                    CreatedAt = now, ExpiresAt = now + RunnerCredentialLifetime, RenewalProvenAt = now, LastUsedAt = now,
                };
                runner = ProveRunnerSuccessorLocked(state, runner, credential, now);
            }
            else if (credential.LastUsedAt is null || now - credential.LastUsedAt >= TimeSpan.FromMinutes(1))
            {
                var updatedCredential = credential with { LastUsedAt = now };
                state.Runners[state.Runners.IndexOf(runner)] = runner with
                {
                    Credentials = runner.Credentials.Select(c => c.Id == credentialId ? updatedCredential : c).ToList()
                };
                _lastSeenDirty = true;
            }
            ObserveRunnerAuthenticationModeLocked(state, runner.Id, HostCertificateProtocol.Bearer);
            return new RunnerPrincipal(runner.Id, runner.Name, credential.Id,
                new HashSet<string>(credential.Scopes, StringComparer.Ordinal))
            {
                Projects = runner.Projects ?? [RunnerProjectBinding.AllProjects],
                CredentialExpiresAt = credential.ExpiresAt,
                CredentialRenewalState = RunnerRenewalState(runner, credential, now),
            };
        }
    }

    /// <summary>Persist authentication timestamps on the background flush tick.</summary>
    public void FlushLastSeen()
    {
        lock (_gate)
        {
            if (!_lastSeenDirty) return;
            try { SaveLocked(StateLocked()); _lastSeenDirty = false; }
            catch (Exception ex) { _logger.LogError(ex, "Failed to persist access last-seen timestamps"); }
        }
    }

    public IReadOnlyList<RunnerServiceIdentity> ListRunners()
    {
        lock (_gate) return StateLocked().Runners.OrderBy(x => x.Name).ToList();
    }

    public RunnerServiceIdentity? RecordRunnerActivity(
        string runnerId, int? activeSlots, int availableSlots, bool claimed)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.FirstOrDefault(x => x.Id == runnerId);
            if (runner is null) return null;
            var now = Now;
            var reportedActive = activeSlots is null ? runner.ActiveSlots : Math.Max(0, activeSlots.Value);
            var retiredAt = runner.RetiredAt;
            if (runner.RetireRequestedAt is not null && reportedActive == 0)
                retiredAt ??= now;
            var updated = runner with
            {
                LastSeenAt = now,
                LastClaimAt = claimed ? now : runner.LastClaimAt,
                ActiveSlots = reportedActive,
                AvailableSlots = Math.Max(0, availableSlots),
                RetiredAt = retiredAt,
            };
            state.Runners[state.Runners.IndexOf(runner)] = updated;
            // AGT-5348: an unclaimed poll arrives every two seconds per host and only moves
            // the last-seen time and slot counts, so it is persisted on the background
            // last-seen flush. A claim and a completed retirement are saved at once.
            if (claimed || retiredAt != runner.RetiredAt) SaveLocked(state);
            else _lastSeenDirty = true;
            return updated;
        }
    }

    /// <summary>
    /// A run host (runner.deploy) sends no claim heartbeat: its deploy claims,
    /// reports and run-target polls are its contact. A poll stamps
    /// <see cref="RunnerServiceIdentity.LastSeenAt"/> on the background flush
    /// tick; a claimed job or a report is saved at once.
    /// </summary>
    public RunnerServiceIdentity? RecordDeployHostContact(string runnerId, DeployHostContact contact)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.FirstOrDefault(x => x.Id == runnerId);
            if (runner is null) return null;
            var now = Now;
            var updated = runner with
            {
                LastSeenAt = now,
                LastClaimAt = contact == DeployHostContact.Claim ? now : runner.LastClaimAt,
                LastReportAt = contact == DeployHostContact.Report ? now : runner.LastReportAt,
            };
            state.Runners[state.Runners.IndexOf(runner)] = updated;
            if (contact == DeployHostContact.Poll) _lastSeenDirty = true;
            else SaveLocked(state);
            return updated;
        }
    }

    public RunnerServiceIdentity RequestRunnerDrain(string runnerId, bool retireAfterDrain)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.FirstOrDefault(x => x.Id == runnerId && x.RevokedAt is null && x.RetiredAt is null)
                ?? throw new SecurityOperationException(404, "runner-not-found", "Runner not found or no longer active.");
            var now = Now;
            var updated = runner with
            {
                DrainRequestedAt = runner.DrainRequestedAt ?? now,
                RetireRequestedAt = retireAfterDrain ? runner.RetireRequestedAt ?? now : runner.RetireRequestedAt,
                RetiredAt = retireAfterDrain && runner.ActiveSlots == 0 ? runner.RetiredAt ?? now : runner.RetiredAt,
            };
            state.Runners[state.Runners.IndexOf(runner)] = updated;
            SaveLocked(state);
            return updated;
        }
    }

    public bool RunnerAcceptsClaims(string runnerId)
    {
        lock (_gate)
        {
            var runner = StateLocked().Runners.FirstOrDefault(x => x.Id == runnerId);
            return runner is { RevokedAt: null, RetiredAt: null, DrainRequestedAt: null };
        }
    }

    public (RunnerServiceIdentity Runner, RunnerCredential Credential, string Secret) RotateRunner(string runnerId, RunnerRotateRequest request, HumanPrincipal owner)
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var runner = state.Runners.FirstOrDefault(x => x.Id == runnerId && x.RevokedAt is null)
                ?? throw new SecurityOperationException(404, "runner-not-found", "Runner not found.");
            var scopes = ValidateScopes(request.Scopes ?? runner.Credentials.LastOrDefault(x => x.RevokedAt is null)?.Scopes);
            var engineIdentity = runnerId.StartsWith("engine_", StringComparison.Ordinal);
            if (engineIdentity != scopes.Contains(RunnerScopes.Orchestration, StringComparer.Ordinal))
                throw new SecurityOperationException(400, "invalid-scope",
                    "Credential rotation cannot change a service principal's kind.");
            ConsumeStepUpLocked(state, owner, StepUpActions.RunnerCredentialIssue, "Verify a second factor before issuing a runner credential.");
            // Rotation keeps the previous credential until the Owner revokes it (overlap);
            // the new one starts the default lifetime unless the request names one.
            var made = NewRunnerCredential(runnerId, scopes, request.ExpiresAt ?? DefaultRunnerCredentialExpiry());
            var updated = runner with { Credentials = [.. runner.Credentials, made.Credential] };
            state.Runners[state.Runners.IndexOf(runner)] = updated;
            SaveLocked(state);
            return (updated, made.Credential, made.Secret);
        }
    }

    /// <summary>Replaces the projects a runner is bound to; this also ends a pre-binding notice.</summary>
    public RunnerServiceIdentity UpdateRunnerProjects(string runnerId, IReadOnlyList<string>? projects, HumanPrincipal owner)
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var runner = state.Runners.FirstOrDefault(x => x.Id == runnerId && x.RevokedAt is null)
                ?? throw new SecurityOperationException(404, "runner-not-found", "Runner not found.");
            var updated = runner with { Projects = NormalizeProjects(projects) };
            if (AccessWideningPolicy.RunnerProjects(runner.Projects, updated.Projects))
                ConsumeStepUpLocked(state, owner, StepUpActions.RunnerProjectsAdd, "Verify a second factor before giving a runner more projects.");
            state.Runners[state.Runners.IndexOf(runner)] = updated;
            SaveLocked(state);
            return updated;
        }
    }

    /// <summary>SM-9, D7 A: a new runner credential lives 30 days unless configured otherwise.</summary>
    public TimeSpan RunnerCredentialLifetime
        => _configuration.GetValue<int?>("Security:RunnerCredentialLifetimeMinutes") is { } minutes
            ? TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 365 * 24 * 60))
            : TimeSpan.FromDays(Math.Clamp(_configuration.GetValue("Security:RunnerCredentialLifetimeDays", 30), 1, 365));

    private DateTime DefaultRunnerCredentialExpiry() => Now + RunnerCredentialLifetime;

    public void RevokeCredential(string runnerId, string credentialId)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.FirstOrDefault(x => x.Id == runnerId)
                ?? throw new SecurityOperationException(404, "runner-not-found", "Runner not found.");
            var credential = runner.Credentials.Find(item => item.Id == credentialId)
                ?? throw new SecurityOperationException(404, "credential-not-found", "Credential not found.");
            var rootId = RunnerChainRoot(runner, credential);
            var now = Now;
            SaveRunnerLocked(state, runner with
            {
                Credentials = runner.Credentials.Select(item => item.RevokedAt is null && RunnerChainRoot(runner, item) == rootId
                    ? item with { RevokedAt = now } : item).ToList(),
            });
        }
    }

    public void RevokeRunner(string runnerId)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.FirstOrDefault(x => x.Id == runnerId)
                ?? throw new SecurityOperationException(404, "runner-not-found", "Runner not found.");
            SaveRunnerLocked(state, runner with { RevokedAt = runner.RevokedAt ?? Now });
        }
    }

    public void AppendRunAudit(RunSecurityAuditEvent evt)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(SecurityFolder);
            RestrictDirectoryPermissions(SecurityFolder);
            var sanitized = evt with
            {
                Action = CredentialRedactor.Redact(evt.Action),
                TaskKey = CredentialRedactor.Redact(evt.TaskKey),
                Project = CredentialRedactor.Redact(evt.Project),
                InitiatingPrincipal = CredentialRedactor.Redact(evt.InitiatingPrincipal),
                ExecutingRunnerPrincipal = CredentialRedactor.Redact(evt.ExecutingRunnerPrincipal),
                Outcome = CredentialRedactor.Redact(evt.Outcome)
            };
            File.AppendAllText(Path.Combine(SecurityFolder, "run-audit.jsonl"), JsonSerializer.Serialize(sanitized) + Environment.NewLine);
            RestrictPermissions(Path.Combine(SecurityFolder, "run-audit.jsonl"));
            ControlPlaneAudit.Append(new ControlPlaneAuditRecord(
                ControlPlaneAuditStreams.Run, sanitized.InitiatingPrincipal, sanitized.Action, sanitized.Outcome ?? "recorded",
                Target: string.IsNullOrWhiteSpace(sanitized.Project) ? $"task:{sanitized.TaskKey}" : $"project:{sanitized.Project}/task:{sanitized.TaskKey}",
                Details: sanitized, At: sanitized.Timestamp));
        }
    }

    private (RunnerCredential Credential, string Secret) NewRunnerCredential(string runnerId, IReadOnlyList<string> scopes, DateTime? expiresAt)
    {
        if (expiresAt <= Now) throw new SecurityOperationException(400, "invalid-expiry", "Credential expiry must be in the future.");
        var id = Guid.NewGuid().ToString("N");
        var secret = Issued($"rnr.{id}.{PasswordSecretHasher.RandomToken()}");
        return (new RunnerCredential { Id = id, SecretHash = PasswordSecretHasher.HashSecret(secret), Scopes = scopes.ToList(), CreatedAt = Now, ExpiresAt = expiresAt }, secret);
    }

    private (StudioSession Session, string Token, string Csrf) CreateSessionLocked(SecurityState state, StudioUser user,
        string? device = null, string? address = null, bool enrollmentOnly = false)
    {
        var now = Now;
        var id = Guid.NewGuid().ToString("N");
        var token = Issued($"ssn.{id}.{PasswordSecretHasher.RandomToken()}");
        var csrf = Issued(PasswordSecretHasher.RandomToken());
        var absolute = now.AddMinutes(_configuration.GetValue("Security:Session:AbsoluteMinutes", 10080));
        var session = new StudioSession
        {
            Id = id, UserId = user.Id, TokenHash = PasswordSecretHasher.HashSecret(token), CsrfHash = PasswordSecretHasher.HashSecret(csrf),
            CreatedAt = now, LastSeenAt = now,
            Device = string.IsNullOrWhiteSpace(device) ? "Browser" : device,
            Address = string.IsNullOrWhiteSpace(address) ? "Local connection" : address,
            SecondFactorEnrollmentOnly = enrollmentOnly,
            ExpiresAt = Min(now.AddMinutes(_configuration.GetValue("Security:Session:IdleMinutes", 480)), absolute), AbsoluteExpiresAt = absolute
        };
        state.Sessions.Add(session);
        return (session, token, csrf);
    }

    private TimeSpan LoginWindow => TimeSpan.FromMinutes(_configuration.GetValue("Security:LoginThrottle:WindowMinutes", 15));
    private TimeSpan ClientLockout => TimeSpan.FromMinutes(_configuration.GetValue("Security:LoginThrottle:ClientLockoutMinutes", 15));

    internal static string? NetworkThrottleKey(string clientKey)
    {
        var addressPart = clientKey.EndsWith("/64", StringComparison.Ordinal) ? clientKey[..^3] : clientKey;
        if (!IPAddress.TryParse(addressPart, out var address)) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4) return $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24";
        Array.Clear(bytes, 6, 10);
        return new IPAddress(bytes) + "/48";
    }

    private void RecordNetworkFailureLocked(string? key, DateTime now)
    {
        if (key is null) return;
        RegisterLoginFailureLocked(_networkLoginAttempts, key, now,
            _configuration.GetValue("Security:LoginThrottle:NetworkMaxFailures", 40), ClientLockout, MaxTrackedClients);
    }

    private bool RegisterLoginFailureLocked(Dictionary<string, LoginAttempt> attempts, string key, DateTime now,
        int maxFailures, TimeSpan? lockout, int capacity)
    {
        if (!EnsureLoginCapacityLocked(attempts, key, capacity)) return false;
        var prior = attempts.GetValueOrDefault(key);
        var newWindow = prior is null || now - prior.WindowStartedAt > LoginWindow;
        var failures = newWindow ? 1 : prior!.Failures + 1;
        attempts[key] = new LoginAttempt(failures, newWindow ? now : prior!.WindowStartedAt,
            failures >= maxFailures && lockout is { } duration ? now + duration : null);
        return true;
    }

    private static bool EnsureLoginCapacityLocked<T>(Dictionary<string, T> entries, string key, int capacity)
        => entries.ContainsKey(key) || entries.Count < capacity;

    private void PruneLoginStateLocked(DateTime now)
    {
        if (now < _nextLoginPruneAt) return;
        _nextLoginPruneAt = now.AddMinutes(1);
        foreach (var key in _clientLoginAttempts.Where(x => now - x.Value.WindowStartedAt > LoginWindow
            && (x.Value.LockedUntil is not { } until || until <= now)).Select(x => x.Key).ToArray())
            _clientLoginAttempts.Remove(key);
        foreach (var key in _usernameLoginAttempts.Where(x => now - x.Value.WindowStartedAt > LoginWindow)
            .Select(x => x.Key).ToArray())
            _usernameLoginAttempts.Remove(key);
        foreach (var key in _networkLoginAttempts.Where(x => now - x.Value.WindowStartedAt > LoginWindow
            && (x.Value.LockedUntil is not { } until || until <= now)).Select(x => x.Key).ToArray())
            _networkLoginAttempts.Remove(key);
        foreach (var key in _passwordChangeAttempts.Where(x => now - x.Value.WindowStartedAt > LoginWindow
            && (x.Value.LockedUntil is not { } until || until <= now)).Select(x => x.Key).ToArray())
            _passwordChangeAttempts.Remove(key);
        foreach (var key in _recentSuccessfulLogins.Where(x => now - x.Value > RecentSuccessWindow)
            .Select(x => x.Key).ToArray())
            _recentSuccessfulLogins.Remove(key);
        // Keep an elapsed delay long enough for a client to return and use it.
        foreach (var key in _usernameClientDelays.Where(x => now - x.Value > LoginWindow)
            .Select(x => x.Key).ToArray())
            _usernameClientDelays.Remove(key);
    }

    private SecurityState StateLocked()
    {
        FlushOperatorElevationAuditsLocked(_state ?? LoadStateLocked());
        return _state!;
    }

    private SecurityState LoadStateLocked()
    {
        Directory.CreateDirectory(SecurityFolder);
        RestrictDirectoryPermissions(SecurityFolder);
        var persisted = File.Exists(StatePath);
        PendingStateRecovery? recovery = null;
        // AGT-5348: an empty or unreadable file starts from the newest good copy; without one the load fails
        // and nothing is written, so a damaged file never becomes an empty state.
        var loaded = persisted ? ReadStateOrCopyLocked(out recovery) : new();
        if (recovery is not null)
            CompleteStateRecoveryLocked(loaded, recovery);
        var legacyTotp = loaded.Users.Any(user => user.TotpSecret is { Length: > 0 } value && !value.StartsWith(TotpPrefix, StringComparison.Ordinal));
        // Sealed seeds stay sealed in memory and open only where a code is verified, so commands that
        // never check a code, such as the out-of-band kill switch, work without the secret store key.
        if (legacyTotp && persisted)
            SaveLocked(loaded);
        SealLegacyTotpSnapshots();
        foreach (var temporary in Directory.EnumerateFiles(SecurityFolder, "access-state*.tmp"))
            File.Delete(temporary);
        if (!NeedsIamMigration(loaded))
        {
            _state = loaded;
            return _state;
        }

        // Migrate a copy. The live state is assigned only once the backup and
        // the save succeeded, so a crash in between retries from the
        // unchanged file on the next load.
        var fromVersion = loaded.IamVersion;
        var migrated = Copy(loaded);
        var tokenMigrations = MigrateToRoleBindings(migrated);
        if (!persisted)
        {
            _state = migrated;
            return _state;
        }
        var backup = WriteMigrationBackup(fromVersion);
        SaveLocked(migrated);
        AppendIamAudit(null, "migration", "state", $"v{fromVersion}-v{CurrentIamVersion}", new
        {
            users = migrated.Users.Count, bindings = migrated.RoleBindings.Count,
            serviceAccounts = migrated.ServiceAccounts.Count, backup = Path.GetFileName(backup),
        });
        AuditApiTokenRoleMigrations(tokenMigrations);
        _logger.LogInformation(
            "Migrated access state from IAM version {From} to {To}: {Users} users, {Bindings} bindings, {Accounts} service accounts; legacy copy at {Backup}",
            fromVersion, CurrentIamVersion, migrated.Users.Count, migrated.RoleBindings.Count, migrated.ServiceAccounts.Count, backup);
        return _state!;
    }

    private void SaveLocked(SecurityState state)
    {
        using var change = BeginAuthorityChange();
        var factorEnded = EndConfirmedOperatorSessionsLocked(state, (_, session) => !ConfirmingPersonHasFactor(state, session), Now, null);
        var factorCancelled = CancelEndedSessionApprovalsLocked(state, factorEnded, Now, "confirming person has no second factor");
        Directory.CreateDirectory(SecurityFolder);
        RestrictDirectoryPermissions(SecurityFolder);
        var persisted = Copy(state);
        persisted = persisted with { Users = state.Users.Select(user => user with { TotpSecret = SealTotp(user) }).ToList() };
        // AGT-5348: flushed to the disk before the rename, so a power loss leaves the old or the new file.
        var content = JsonSerializer.SerializeToUtf8Bytes(persisted, Json);
        WriteStateFile(StatePath, content);
        _state = state;
        if (state.ConfirmationToSpend is { } id)
        {
            _waitingConfirmations.Remove(id);
            state.ConfirmationToSpend = null;
        }
        KeepLastGoodCopyLocked(content);
        AuditEndedSignInSessions(null, factorEnded, "confirming person has no second factor", factorCancelled);
    }

    private const string TotpPrefix = "sealed:v1:";

    private string? SealTotp(StudioUser user)
    {
        if (string.IsNullOrEmpty(user.TotpSecret) || user.TotpSecret.StartsWith(TotpPrefix, StringComparison.Ordinal))
            return user.TotpSecret;
        return SealTotpValue(user.TotpSecret, user.Id, _totpKeys.Load(createIfMissing: CanCreateTotpKey()));
    }

    private static string SealTotpValue(string value, string userId, KeyEncryptionKey key)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return EncodeTotp(SecretEnvelope.Seal(key, TotpIdentity(userId), 1, bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string EncodeTotp(SealedSecretVersion envelope) =>
        TotpPrefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(envelope));

    private static SealedSecretVersion DecodeTotp(string value) =>
        JsonSerializer.Deserialize<SealedSecretVersion>(Convert.FromBase64String(value[TotpPrefix.Length..]))
        ?? throw new SecretIntegrityException("The stored authenticator seed is empty.");

    internal static IEnumerable<string> TotpRotationFiles(string securityRoot)
    {
        var active = Path.Combine(securityRoot, "access-state.json");
        if (File.Exists(active)) yield return active;
        foreach (var path in Directory.EnumerateFiles(securityRoot, "access-state.v*.json").Order(StringComparer.Ordinal))
            yield return path;
        // The last good copies hold sealed seeds too; a copy left on the old key could not be used for a restore.
        foreach (var copy in StateCopies(securityRoot).Select(copy => copy.Path).Order(StringComparer.Ordinal))
            yield return copy;
    }

    internal static byte[] RewrapTotpFile(string path, KeyEncryptionKey current, KeyEncryptionKey replacement)
    {
        var snapshot = DecodeTotpState(File.ReadAllBytes(path));
        var users = snapshot.Users.Select(user => user.TotpSecret is not { Length: > 0 } value ? user : user with
        {
            TotpSecret = value.StartsWith(TotpPrefix, StringComparison.Ordinal)
                ? EncodeTotp(SecretEnvelope.Rewrap(current, replacement, DecodeTotp(value), TotpIdentity(user.Id), 1))
                : SealTotpValue(value, user.Id, replacement),
        }).ToList();
        return JsonSerializer.SerializeToUtf8Bytes(snapshot with { Users = users }, Json);
    }

    internal static void VerifyTotpFile(byte[] bytes, KeyEncryptionKey key)
    {
        foreach (var user in DecodeTotpState(bytes).Users)
        {
            if (user.TotpSecret is not { Length: > 0 } value) continue;
            if (!value.StartsWith(TotpPrefix, StringComparison.Ordinal))
                throw new SecretIntegrityException("An authenticator seed was not sealed during rotation.");
            SecretEnvelope.Verify(key, DecodeTotp(value), TotpIdentity(user.Id), 1);
        }
    }

    private static SecurityState DecodeTotpState(byte[] bytes) =>
        JsonSerializer.Deserialize<SecurityState>(bytes, Json)
        ?? throw new SecretIntegrityException("The access state is empty.");

    private string? OpenTotp(StudioUser user)
    {
        if (user.TotpSecret is not { Length: > 0 } value) return user.TotpSecret;
        if (!value.StartsWith(TotpPrefix, StringComparison.Ordinal)) return value;
        try
        {
            var plaintext = SecretEnvelope.Open(_totpKeys.Load(createIfMissing: false),
                DecodeTotp(value), TotpIdentity(user.Id), 1);
            try { return Encoding.UTF8.GetString(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or SecretIntegrityException or SecretKeyUnavailableException)
        {
            throw new InvalidOperationException("The stored authenticator seed cannot be opened with the configured secret store key.", ex);
        }
    }

    private static string TotpIdentity(string userId) => "studio-user-totp:" + userId;

    private bool CanCreateTotpKey()
    {
        var items = Path.Combine(SecretStorePaths.DataRoot(_configuration), "items");
        return !Directory.Exists(items) || !Directory.EnumerateDirectories(items).Any();
    }

    private void SealLegacyTotpSnapshots()
    {
        foreach (var path in Directory.EnumerateFiles(SecurityFolder, "access-state.v*.json"))
        {
            SecurityState snapshot;
            try { snapshot = JsonSerializer.Deserialize<SecurityState>(File.ReadAllText(path), Json)
                ?? throw new InvalidOperationException("The access-state migration snapshot is empty."); }
            catch (JsonException ex) { throw new InvalidOperationException("An access-state migration snapshot cannot be read safely.", ex); }
            if (!snapshot.Users.Any(user => user.TotpSecret is { Length: > 0 } value
                && !value.StartsWith(TotpPrefix, StringComparison.Ordinal))) continue;
            var sealedSnapshot = snapshot with { Users = snapshot.Users.Select(user => user with
            {
                TotpSecret = user.TotpSecret is { Length: > 0 } value && !value.StartsWith(TotpPrefix, StringComparison.Ordinal)
                    ? SealTotp(user) : user.TotpSecret
            }).ToList() };
            WriteOwnerOnly(path, JsonSerializer.SerializeToUtf8Bytes(sealedSnapshot, Json));
        }
    }

    private void RestrictPermissions(string path)
    {
        try { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not restrict security file permissions for {Path}", path); }
    }

    private void RestrictDirectoryPermissions(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not restrict security directory permissions for {Path}", path); }
    }

    private static bool TryTokenParts(string? token, string prefix, out string id)
    {
        id = string.Empty;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var parts = token.Split('.', 3);
        if (parts.Length != 3 || parts[0] != prefix || parts[1].Length == 0 || parts[2].Length < 20) return false;
        id = parts[1];
        return true;
    }

    private static List<string> ValidateScopes(IReadOnlyList<string>? scopes)
    {
        var normalized = (scopes is null || scopes.Count == 0 ? RunnerScopes.Minimum : scopes)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        var unknown = normalized.Where(x => !RunnerScopes.All.Contains(x)).ToList();
        if (unknown.Count > 0) throw new SecurityOperationException(400, "invalid-scope", $"Unknown Runner scope: {string.Join(", ", unknown)}.");
        // The replay scope is structurally exclusive so a public-demo credential
        // cannot be widened into an execution credential by configuration.
        if (normalized.Count > 1 && normalized.Any(RunnerScopes.IsExclusive))
            throw new SecurityOperationException(400, "invalid-scope", "Service-only scopes cannot be combined with other Runner scopes.");
        return normalized;
    }

    private static List<string> NormalizeProjects(IReadOnlyList<string>? projects)
        => projects?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
    private static string NormalizeUsername(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();
    private static void ValidateUsername(string value)
    {
        var normalized = NormalizeUsername(value ?? string.Empty);
        if (!IsValidUsername(normalized))
            throw new SecurityOperationException(400, "invalid-username", "Username must be 3 to 64 letters, digits, dots, underscores, or hyphens.");
    }
    private static bool IsValidUsername(string normalized)
        => normalized.Length is >= 3 and <= 64
            && normalized.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-');
    public static Dictionary<string, string[]> BootstrapFieldErrors(BootstrapRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        var username = NormalizeUsername(request.Username);
        if (!IsValidUsername(username))
            errors["username"] = ["Username must be 3 to 64 letters, digits, dots, underscores, or hyphens."];
        var passwordErrors = new List<string>();
        var password = request.Password ?? string.Empty;
        if (password.Length is < 12 or > 128)
            passwordErrors.Add("Password must be 12 to 128 characters.");
        if (username.Length > 0 && password.Contains(username, StringComparison.OrdinalIgnoreCase))
            passwordErrors.Add("Password must not contain the username.");
        if (passwordErrors.Count > 0) errors["password"] = [.. passwordErrors];
        return errors;
    }
    private static void ValidatePassword(string? password, string username)
    {
        password ??= string.Empty;
        if (password.Length is < 12 or > 128) throw new SecurityOperationException(400, "password-policy", "Password must be 12 to 128 characters.");
        if (password.Contains(username, StringComparison.OrdinalIgnoreCase)) throw new SecurityOperationException(400, "password-policy", "Password must not contain the username.");
    }
    private static string GenerateTemporaryPassword() => Issued("Tmp!" + PasswordSecretHasher.RandomToken(18));

    /// <summary>
    /// Registers a credential this store hands out with the redactor, so logs
    /// and reports mask the exact value even where no pattern matches.
    /// </summary>
    private static string Issued(string secret)
    {
        CredentialRedactor.RegisterLiteral(secret);
        return secret;
    }
    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
}

public sealed class SecurityOperationException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
