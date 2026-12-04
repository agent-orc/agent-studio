using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

/// <summary>
/// I05 human identity and project bootstrap (docs/operations/deployment-story/index.html,
/// D5 option A): installation identity, installer-armed owner bootstrap,
/// owner recovery custody, ordinary operator accounts, one-time enrolment of
/// separately revocable service principals, and API registration of each
/// project's single canonical repository. Decisions live in
/// <c>IdentityBootstrapPolicy.cs</c>; this file reads state and performs the
/// bounded writes. One-time secrets are stored only as SHA-256 hashes.
/// </summary>
public sealed partial class TaskServerStore
{
    private const string InstallationIdKey = "installation_id";
    private const string InstallationCreatedAtKey = "installation_created_at";
    private const string OwnerBootstrapCodeHashKey = "owner_bootstrap_code_hash";
    public const int DefaultEnrolmentTimeToLiveSeconds = 900;
    public const int MaximumEnrolmentTimeToLiveSeconds = 86_400;

    private async Task ApplyIdentityBootstrapMigrationAsync(SqliteConnection connection, CancellationToken ct)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS studio_recovery_codes(
                user_id TEXT PRIMARY KEY REFERENCES studio_users(id),
                code_hash TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS studio_invitations(
                id TEXT PRIMARY KEY,
                user_id TEXT NOT NULL REFERENCES studio_users(id),
                token_hash TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                consumed_at TEXT,
                invited_by TEXT
            );
            CREATE TABLE IF NOT EXISTS studio_production_approvals(
                user_id TEXT NOT NULL REFERENCES studio_users(id),
                project_id TEXT NOT NULL REFERENCES projects(id),
                PRIMARY KEY(user_id, project_id)
            );
            CREATE TABLE IF NOT EXISTS service_enrolments(
                enrolment_id TEXT PRIMARY KEY,
                code_hash TEXT NOT NULL UNIQUE,
                principal_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                runner_id TEXT,
                created_by TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                consumed_at TEXT,
                revoked_at TEXT
            );
            CREATE TABLE IF NOT EXISTS project_repositories(
                project_id TEXT PRIMARY KEY REFERENCES projects(id),
                repository_id TEXT NOT NULL UNIQUE,
                repository_url TEXT NOT NULL UNIQUE,
                integration_ref TEXT NOT NULL,
                release_ref TEXT,
                delivery_policy TEXT NOT NULL,
                registered_at TEXT NOT NULL,
                registered_by TEXT NOT NULL,
                repository_visibility TEXT
            );
            CREATE TABLE IF NOT EXISTS project_repository_probes(
                project_id TEXT NOT NULL REFERENCES projects(id),
                runner_id TEXT NOT NULL,
                admitted INTEGER NOT NULL,
                verdict TEXT NOT NULL,
                detail TEXT,
                observed_at TEXT NOT NULL,
                instance_id TEXT,
                PRIMARY KEY(project_id, runner_id)
            );
            """, ct);
        await AddColumnIfMissingAsync(connection, "studio_invitations", "invited_by", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "project_repositories", "repository_visibility", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "project_repository_probes", "instance_id", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "service_enrolments", "repository_write", "INTEGER NOT NULL DEFAULT 0", ct);
        await AddColumnIfMissingAsync(connection, "service_enrolments", "coding_attachment_json", "TEXT", ct);
        if (await ReadMetaAsync(connection, null, InstallationIdKey, ct) is null)
        {
            await SetMetaAsync(connection, null, InstallationIdKey,
                $"ins_{RandomNumberGenerator.GetHexString(32).ToLowerInvariant()}", ct);
            await SetMetaAsync(connection, null, InstallationCreatedAtKey, Iso(UtcNow), ct);
        }
    }

    public async Task<InstallationIdentityDto> GetInstallationIdentityAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var id = await ReadMetaAsync(connection, null, InstallationIdKey, ct)
                 ?? throw new InvalidOperationException("Installation identity is not initialized.");
        var created = await ReadMetaAsync(connection, null, InstallationCreatedAtKey, ct);
        var owners = Convert.ToInt64(await ScalarAsync(connection,
            "SELECT count(*) FROM studio_users WHERE role = $role;", ct, ("$role", StudioUserRoles.Owner)));
        var armed = await ReadMetaAsync(connection, null, OwnerBootstrapCodeHashKey, ct) is not null;
        return new InstallationIdentityDto(id, created is null ? DateTime.UnixEpoch : Parse(created), owners > 0, armed);
    }

    /// <summary>
    /// Adopts the installer's one-time owner code from its restricted host
    /// file. Never re-arms after an owner exists and never replaces an armed
    /// code with a different file value.
    /// </summary>
    public async Task<OwnerBootstrapPolicy.ArmDecision> ArmOwnerBootstrapCodeAsync(string? code, CancellationToken ct)
    {
        var fileHash = string.IsNullOrWhiteSpace(code) ? null : HashOneTimeSecret(RequireOneTimeSecret(code));
        var decision = OwnerBootstrapPolicy.ArmDecision.NoCode;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var owners = Convert.ToInt64(await ScalarAsync(
                connection, "SELECT count(*) FROM studio_users;", ct, transaction));
            var armed = await ReadMetaAsync(connection, transaction, OwnerBootstrapCodeHashKey, ct);
            decision = OwnerBootstrapPolicy.DecideArm(owners > 0, armed, fileHash);
            if (decision == OwnerBootstrapPolicy.ArmDecision.Arm)
            {
                await SetMetaAsync(connection, transaction, OwnerBootstrapCodeHashKey, fileHash!, ct);
                await AuditAsync(connection, transaction, "installer", "installation.owner-bootstrap-armed",
                    "installation", "owner-bootstrap", "{}", ct);
            }
        }, ct, requireReady: false);
        return decision;
    }

    public async Task<StudioRecoverResult> RecoverStudioUserAsync(StudioRecoverRequest request, CancellationToken ct)
    {
        var username = RequireStudioUsername(request.Username);
        var newPassword = RequireStudioPassword(request.NewPassword);
        StudioRecoverResult? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var user = await ReadStudioUserByUsernameAsync(connection, transaction, username, ct);
            var storedHash = user is null
                ? null
                : Convert.ToString(await ScalarAsync(connection,
                    "SELECT code_hash FROM studio_recovery_codes WHERE user_id = $id;", ct, transaction,
                    ("$id", user.Id)));
            if (user is null || user.Disabled || string.IsNullOrEmpty(storedHash)
                || string.IsNullOrWhiteSpace(request.RecoveryCode)
                || !FixedTimeEqualsHex(HashOneTimeSecret(request.RecoveryCode.Trim()), storedHash))
                throw new StudioAuthenticationException(
                    "invalid-recovery", "The username or recovery code is incorrect.");

            var now = Iso(UtcNow);
            await ExecuteAsync(connection, """
                UPDATE studio_users SET password_hash = $hash, must_change_password = 0, updated_at = $now WHERE id = $id;
                UPDATE studio_sessions SET revoked_at = COALESCE(revoked_at, $now) WHERE user_id = $id;
                """, ct, transaction, ("$hash", HashStudioPassword(newPassword)), ("$now", now), ("$id", user.Id));
            var replacement = await ReplaceRecoveryCodeAsync(connection, transaction, user.Id, ct);
            await AuditAsync(connection, transaction, user.Id, "studio-user.recovered", "studio-user", user.Id, "{}", ct);
            result = new StudioRecoverResult(
                ToStudioAuthUserDto(user with { MustChangePassword = false, UpdatedAt = Parse(now) }), replacement);
        }, ct);
        return result!;
    }

    /// <summary>Explicit, password-confirmed recovery code rotation; nothing rotates it implicitly.</summary>
    public async Task<string> ReissueStudioRecoveryCodeAsync(
        string? sessionToken, StudioReissueRecoveryCodeRequest request, CancellationToken ct)
    {
        string? code = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var session = await ResolveStudioSessionAsync(connection, transaction, sessionToken, ct)
                          ?? throw new StudioAuthenticationException("authentication-required", "A studio session is required.");
            if (!VerifyStudioPassword(request.CurrentPassword ?? string.Empty, session.User.PasswordHash))
                throw new StudioAuthenticationException("invalid-credentials", "The current password is incorrect.");
            code = await ReplaceRecoveryCodeAsync(connection, transaction, session.User.Id, ct);
            await AuditAsync(connection, transaction, session.User.Id, "studio-user.recovery-reissued",
                "studio-user", session.User.Id, "{}", ct);
        }, ct);
        return code!;
    }

    /// <summary>Resolves the human session and requires the owner role.</summary>
    public async Task<StudioAuthUserDto> RequireStudioOwnerAsync(string? sessionToken, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var session = await ResolveStudioSessionAsync(connection, null, sessionToken, ct)
                      ?? throw new StudioAuthenticationException("authentication-required", "A studio session is required.");
        if (session.User.Disabled || !StudioRolePolicy.MayAdministerIdentity(session.User.Role))
            throw new StudioAuthorizationException(
                "owner-role-required", "Only an installation owner may administer identity and projects.");
        return ToStudioAuthUserDto(session.User);
    }

    public async Task<StudioAuthUserDto> CreateStudioUserAsync(
        StudioCreateUserRequest request, string ownerId, CancellationToken ct)
    {
        var username = RequireStudioUsername(request.Username);
        var password = RequireStudioPassword(request.Password);
        var role = (request.Role ?? string.Empty).Trim().ToLowerInvariant();
        if (!StudioRolePolicy.IsAssignableRole(role))
            throw new ArgumentException("Role must be operator, contributor, or viewer; the owner is created only by bootstrap.");
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? username : request.DisplayName.Trim();
        var userId = StableOrGeneratedId(null, "usr");
        var now = UtcNow;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            if (await ReadStudioUserByUsernameAsync(connection, transaction, username, ct) is not null)
                throw new TaskServerConflictException("studio-user-exists", $"User '{username}' already exists.");
            await ExecuteAsync(connection, """
                INSERT INTO studio_users(
                    id, username, display_name, role, password_hash, project_ids_json,
                    disabled, must_change_password, created_at, updated_at)
                VALUES ($id, $username, $display, $role, $hash, '[]', 0, 1, $now, $now);
                """, ct, transaction,
                ("$id", userId), ("$username", username), ("$display", displayName),
                ("$role", role), ("$hash", HashStudioPassword(password)), ("$now", Iso(now)));
            await AuditAsync(connection, transaction, ownerId, "studio-user.created", "studio-user", userId,
                JsonSerializer.Serialize(new { username, role }), ct);
        }, ct);
        return new StudioAuthUserDto(userId, username, displayName, role, [], false, true);
    }

    public async Task<StudioInviteResult> InviteStudioUserAsync(StudioInviteUserRequest request, string ownerId, CancellationToken ct)
    {
        var username = RequireStudioUsername(request.Username);
        var role = (request.Role ?? string.Empty).Trim().ToLowerInvariant();
        if (!StudioRolePolicy.IsAssignableRole(role))
            throw new ArgumentException("Role must be operator, contributor, or viewer.");
        var projects = request.ProjectIds?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        if (projects.Length == 0 || projects.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("At least one project is required.");
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? username : request.DisplayName.Trim();
        var userId = StableOrGeneratedId(null, "usr");
        var invitationId = StableOrGeneratedId(null, "inv");
        var secret = RandomNumberGenerator.GetHexString(64).ToLowerInvariant();
        var token = $"sti_{invitationId}.{secret}";
        var now = UtcNow;
        var expires = now.AddHours(24);
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            if (await ReadStudioUserByUsernameAsync(connection, transaction, username, ct) is not null)
                throw new TaskServerConflictException("studio-user-exists", $"User '{username}' already exists.");
            foreach (var project in projects)
            {
                if (Convert.ToInt64(await ScalarAsync(connection,
                    "SELECT count(*) FROM projects WHERE id = $project;", ct, transaction, ("$project", project))) != 1)
                    throw new ArgumentException($"Unknown project '{project}'.");
            }
            await ExecuteAsync(connection, """
                INSERT INTO studio_users(id, username, display_name, role, password_hash, project_ids_json,
                    disabled, must_change_password, created_at, updated_at)
                VALUES ($id, $username, $display, $role, $hash, $projects, 0, 1, $now, $now);
                INSERT INTO studio_invitations(id, user_id, token_hash, created_at, expires_at, invited_by)
                VALUES ($invite, $id, $token_hash, $now, $expires, $owner);
                """, ct, transaction,
                ("$id", userId), ("$username", username), ("$display", displayName), ("$role", role),
                ("$hash", HashStudioPassword(RandomNumberGenerator.GetHexString(32))),
                ("$projects", JsonSerializer.Serialize(projects)), ("$now", Iso(now)),
                ("$invite", invitationId), ("$token_hash", HashOneTimeSecret(token)), ("$expires", Iso(expires)), ("$owner", ownerId));
            await AuditAsync(connection, transaction, ownerId, "studio-user.invited", "studio-user", userId,
                JsonSerializer.Serialize(new { username, role, projects }), ct);
        }, ct);
        return new StudioInviteResult(new StudioAuthUserDto(userId, username, displayName, role, projects, false, true),
            "/?invite=" + Uri.EscapeDataString(token), expires);
    }

    public async Task<StudioInvitationPreview> PreviewStudioInvitationAsync(string token, CancellationToken ct)
    {
        var parts = token.Split('.', 2);
        if (parts.Length != 2 || !parts[0].StartsWith("sti_inv_", StringComparison.Ordinal)
            || parts[1].Length != 64)
            throw new StudioAuthenticationException("invalid-invitation", "Invitation is invalid or expired.");
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT i.token_hash, i.expires_at, i.consumed_at, u.username, u.display_name, u.role,
                   u.project_ids_json, u.disabled, COALESCE(owner.display_name, 'Installation owner')
              FROM studio_invitations i
              JOIN studio_users u ON u.id = i.user_id
              LEFT JOIN studio_users owner ON owner.id = i.invited_by
             WHERE i.id = $id;
            """, null, ("$id", parts[0]["sti_".Length..]));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !FixedTimeEqualsHex(HashOneTimeSecret(token), reader.GetString(0))
            || Parse(reader.GetString(1)) <= UtcNow || !reader.IsDBNull(2) || reader.GetBoolean(7))
            throw new StudioAuthenticationException("invalid-invitation", "Invitation is invalid or expired.");
        var projectIds = JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? [];
        var username = reader.GetString(3);
        var displayName = reader.GetString(4);
        var inviter = reader.GetString(8);
        var role = reader.GetString(5);
        var expiry = Parse(reader.GetString(1));
        await reader.DisposeAsync();
        var projects = new List<string>();
        foreach (var projectId in projectIds)
            projects.Add((string?)await ScalarAsync(connection, "SELECT name FROM projects WHERE id = $id;", ct,
                null, ("$id", projectId)) ?? projectId);
        return new StudioInvitationPreview(username, displayName, inviter,
            role switch { StudioUserRoles.Operator => "Admin", StudioUserRoles.Contributor => "Product", StudioUserRoles.Viewer => "Viewer", _ => role },
            projects, expiry, role is StudioUserRoles.Owner or StudioUserRoles.Operator);
    }

    public async Task<StudioAuthSessionDto> AcceptStudioInvitationAsync(StudioAcceptInvitationRequest request, CancellationToken ct)
    {
        var password = RequireStudioPassword(request.NewPassword);
        StudioAuthSessionDto? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var token = request.Token ?? string.Empty;
            var parts = token.Split('.', 2);
            if (parts.Length != 2 || !parts[0].StartsWith("sti_inv_", StringComparison.Ordinal)
                || parts[1].Length != 64)
                throw new StudioAuthenticationException("invalid-invitation", "Invitation is invalid or expired.");
            var id = parts[0]["sti_".Length..];
            await using var command = Command(connection, """
                SELECT i.user_id, i.token_hash, i.expires_at, i.consumed_at,
                       u.id, u.username, u.display_name, u.role, u.password_hash,
                       u.project_ids_json, u.disabled, u.must_change_password, u.created_at, u.updated_at
                  FROM studio_invitations i JOIN studio_users u ON u.id = i.user_id
                 WHERE i.id = $id;
                """, transaction, ("$id", id));
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new StudioAuthenticationException("invalid-invitation", "Invitation is invalid or expired.");
            var userId = reader.GetString(0);
            var hash = reader.GetString(1);
            var expires = Parse(reader.GetString(2));
            var used = !reader.IsDBNull(3);
            var user = ReadStudioUser(reader, offset: 4);
            await reader.DisposeAsync();
            if (used || expires <= UtcNow || user.Disabled
                || !FixedTimeEqualsHex(HashOneTimeSecret(token), hash))
                throw new StudioAuthenticationException("invalid-invitation", "Invitation is invalid or expired.");
            var now = Iso(UtcNow);
            await ExecuteAsync(connection, """
                UPDATE studio_users SET password_hash = $hash, must_change_password = 0, updated_at = $now WHERE id = $id;
                UPDATE studio_invitations SET consumed_at = $now WHERE id = $invite AND consumed_at IS NULL;
                """, ct, transaction, ("$hash", HashStudioPassword(password)), ("$now", now),
                ("$id", userId), ("$invite", id));
            var enrollFactor = user.Role is StudioUserRoles.Owner or StudioUserRoles.Operator;
            var (sessionToken, csrf) = await CreateStudioSessionAsync(connection, transaction, userId, ct,
                enrollmentOnly: enrollFactor);
            await AuditAsync(connection, transaction, userId, "studio-user.invitation-accepted", "studio-user", userId, "{}", ct);
            result = new StudioAuthSessionDto(sessionToken, csrf,
                new StudioAuthStatusDto(false, true, ToStudioAuthUserDto(user with { MustChangePassword = false }),
                    SecondFactorEnrollmentRequired: enrollFactor));
        }, ct);
        return result!;
    }

    public async Task SetStudioProductionApprovalAsync(string userId, string projectId, bool approved, string ownerId, CancellationToken ct)
    {
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            await using var command = Command(connection,
                "SELECT role, project_ids_json FROM studio_users WHERE id = $user;", transaction, ("$user", userId));
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException("Studio user was not found.");
            var role = reader.GetString(0);
            var projects = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
            await reader.DisposeAsync();
            if (role != StudioUserRoles.Contributor || !projects.Contains(projectId, StringComparer.Ordinal))
                throw new ArgumentException("Production approval requires a contributor assigned to the project.");
            if (approved)
                await ExecuteAsync(connection, """
                    INSERT OR IGNORE INTO studio_production_approvals(user_id, project_id) VALUES ($user, $project);
                    """, ct, transaction, ("$user", userId), ("$project", projectId));
            else
                await ExecuteAsync(connection, """
                    DELETE FROM studio_production_approvals WHERE user_id = $user AND project_id = $project;
                    """, ct, transaction, ("$user", userId), ("$project", projectId));
            await AuditAsync(connection, transaction, ownerId, "studio-user.production-approval-set", "studio-user", userId,
                JsonSerializer.Serialize(new { projectId, approved }), ct);
        }, ct);
    }

    public async Task<bool> HasStudioProductionApprovalAsync(string userId, string projectId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        return Convert.ToInt64(await ScalarAsync(connection, """
            SELECT count(*) FROM studio_production_approvals WHERE user_id = $user AND project_id = $project;
            """, ct, null, ("$user", userId), ("$project", projectId))) != 0;
    }

    public async Task<IReadOnlyList<StudioAuthUserDto>> ListStudioUsersAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT id, username, display_name, role, password_hash,
                   project_ids_json, disabled, must_change_password, created_at, updated_at
              FROM studio_users ORDER BY created_at, username;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<StudioAuthUserDto>();
        while (await reader.ReadAsync(ct))
            result.Add(ToStudioAuthUserDto(ReadStudioUser(reader, offset: 0)));
        return result;
    }

    public async Task<IssuedEnrolment> CreateEnrolmentAsync(
        CreateEnrolmentRequest request, string actorId, CancellationToken ct, string? studioSessionToken = null)
    {
        RequireWritable();
        var principalId = RequireIdentifier(request.PrincipalId, "Principal id");
        var kind = NormalizeKind(request.Kind);
        var runnerId = kind == TaskServerPrincipalKinds.Runner
            ? RequireIdentifier(request.RunnerId, "Runner id")
            : request.RunnerId is null
                ? null
                : throw new ArgumentException("Runner id is valid only for runner principals.");
        var role = string.IsNullOrWhiteSpace(request.Role) ? null : request.Role.Trim().ToLowerInvariant();
        if (role is not null && (kind != TaskServerPrincipalKinds.Runner || !RunnerCredentialRoles.IsValid(role)))
            throw new ArgumentException("Role is valid only for runner principals and must be coding, review or gate.");
        if (request.RepositoryWrite && role is RunnerCredentialRoles.Review or RunnerCredentialRoles.Gate)
            throw new ArgumentException("Repository write scope requires a coding runner.");
        // Legacy role-less runner enrolments also grant runs:claim.
        var grantsCoding = runnerId is not null && role is null or RunnerCredentialRoles.Coding;
        var requestedHost = request.HostId is null ? null : RequireIdentifier(request.HostId, "Host id");
        if (requestedHost is not null && !grantsCoding)
            throw new ArgumentException("Host id is supported for coding runner enrolments.");
        var attachment = request.Attachment;
        if (attachment is not null && (role != RunnerCredentialRoles.Coding || requestedHost is null
            || runnerId != $"{requestedHost}-coding" || principalId != $"runner:{runnerId}"
            || request.RepositoryWrite || !IsAttachmentDigest(attachment.MachineFingerprint)
            || RequireIdentifier(attachment.ObservedRunnerId, "Observed runner id") == runnerId))
            throw new ArgumentException("Coding attachment requires a distinct coding identity and a verified machine fingerprint.");
        var ttl = request.TimeToLiveSeconds ?? DefaultEnrolmentTimeToLiveSeconds;
        if (ttl < 30 || ttl > MaximumEnrolmentTimeToLiveSeconds)
            throw new ArgumentException($"TimeToLiveSeconds must be between 30 and {MaximumEnrolmentTimeToLiveSeconds}.");
        var enrolmentId = $"enl_{RandomNumberGenerator.GetHexString(16).ToLowerInvariant()}";
        var code = $"enr_{RandomNumberGenerator.GetHexString(64).ToLowerInvariant()}";
        var now = UtcNow;
        var expires = now.AddSeconds(ttl);
        string installationId = string.Empty;
        string? hostId = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            installationId = await ReadMetaAsync(connection, transaction, InstallationIdKey, ct)
                             ?? throw new InvalidOperationException("Installation identity is not initialized.");
            if (grantsCoding)
            {
                actorId = await AuthorizeCodingRoleAsync(connection, transaction, studioSessionToken, ct);
                hostId = await ResolveCodingRoleHostAsync(connection, transaction, runnerId!, requestedHost, ct);
            }
            var existing = await ReadPrincipalAsync(connection, transaction, principalId, ct);
            if (attachment is not null)
            {
                if (!await IsCodingAttachmentHostAsync(connection, transaction, hostId!, runnerId!, attachment, ct))
                    throw new TaskServerConflictException("coding-attachment-host-mismatch",
                        "Select an observed review or gate runner in the approved physical CPU and memory allocation.");
                if (existing is not null || await ScalarAsync(connection, """
                    SELECT 1 FROM runners WHERE id = $runner
                    UNION ALL
                    SELECT 1 FROM service_enrolments WHERE runner_id = $runner AND coding_attachment_json IS NOT NULL
                       AND (consumed_at IS NOT NULL OR (revoked_at IS NULL AND expires_at > $now))
                    LIMIT 1;
                    """, ct, transaction, ("$runner", runnerId), ("$now", Iso(now))) is not null)
                    throw new TaskServerConflictException("coding-attachment-exists",
                        "Resume the original coding enrolment operation.");
            }
            if (existing is not null && (kind != TaskServerPrincipalKinds.Runner
                                         || existing.Kind != kind || existing.RunnerId != runnerId
                                         || existing.RevokedAt is not null))
                throw new TaskServerConflictException(
                    "principal-exists", $"Principal '{principalId}' already exists with a different identity or is revoked.");
            if (runnerId is not null && !await RunnerRoleMatchesAsync(
                    connection, transaction, runnerId, existing?.Role, grantsCoding ? RunnerCredentialRoles.Coding : role!, ct))
                throw new TaskServerConflictException("runner-role-conflict", "Use a distinct runner identity for a different role.");
            if (runnerId is not null && existing is null && await ScalarAsync(connection,
                    "SELECT 1 FROM principals WHERE runner_id = $runner;", ct, transaction, ("$runner", runnerId)) is not null)
                throw new TaskServerConflictException(
                    "runner-identity-exists", $"Runner '{runnerId}' already has a principal.");
            // A pending, unexpired enrolment for the same principal is withdrawn so only one code can ever succeed.
            await ExecuteAsync(connection, """
                UPDATE service_enrolments SET revoked_at = $now
                 WHERE principal_id = $principal AND consumed_at IS NULL AND revoked_at IS NULL;
                INSERT INTO service_enrolments(
                    enrolment_id, code_hash, principal_id, kind, runner_id, created_by, created_at, expires_at,
                    repository_write, role, bound_host_id, coding_attachment_json)
                VALUES ($id, $hash, $principal, $kind, $runner, $actor, $now, $expires, $repositoryWrite, $role, $host, $attachment);
                """, ct, transaction, ("$role", role), ("$host", hostId),
                ("$attachment", attachment is null ? null : JsonSerializer.Serialize(attachment)),
                ("$id", enrolmentId), ("$hash", HashOneTimeSecret(code)), ("$principal", principalId),
                ("$kind", kind), ("$runner", runnerId), ("$actor", actorId), ("$now", Iso(now)),
                ("$expires", Iso(expires)), ("$repositoryWrite", request.RepositoryWrite && kind == TaskServerPrincipalKinds.Runner ? 1 : 0));
            await AuditAsync(connection, transaction, actorId, "enrolment.created", "principal", principalId,
                JsonSerializer.Serialize(new { enrolmentId, installationId, kind, runnerId, hostId, ttl,
                    role = grantsCoding ? RunnerCredentialRoles.Coding : role, observedRunnerId = attachment?.ObservedRunnerId }), ct);
        }, ct);
        return new IssuedEnrolment(enrolmentId, principalId, kind, runnerId, installationId, code, expires, hostId, attachment);
    }

    public async Task<IReadOnlyList<EnrolmentDto>> ListEnrolmentsAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT enrolment_id, principal_id, kind, runner_id, created_by, created_at, expires_at, consumed_at, revoked_at
              FROM service_enrolments ORDER BY created_at, enrolment_id;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<EnrolmentDto>();
        while (await reader.ReadAsync(ct))
            result.Add(new EnrolmentDto(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4),
                Parse(reader.GetString(5)), Parse(reader.GetString(6)),
                reader.IsDBNull(7) ? null : Parse(reader.GetString(7)),
                reader.IsDBNull(8) ? null : Parse(reader.GetString(8))));
        return result;
    }

    public async Task RevokeEnrolmentAsync(string enrolmentId, string actorId, CancellationToken ct)
    {
        RequireWritable();
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var changed = await ExecuteAsync(connection, """
                UPDATE service_enrolments SET revoked_at = COALESCE(revoked_at, $now)
                 WHERE enrolment_id = $id AND consumed_at IS NULL;
                """, ct, transaction, ("$now", Iso(UtcNow)), ("$id", enrolmentId));
            if (changed == 0)
                throw new KeyNotFoundException("Pending enrolment was not found.");
            await AuditAsync(connection, transaction, actorId, "enrolment.revoked", "enrolment", enrolmentId, "{}", ct);
        }, ct);
    }

    /// <summary>
    /// Host-side, unauthenticated exchange of a one-time enrolment code for a
    /// new principal credential. Every refusal is one generic 401 to the
    /// caller; the precise reason goes to the audit log.
    /// </summary>
    public async Task<ExchangedEnrolment> ExchangeEnrolmentAsync(ExchangeEnrolmentRequest request, CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(request.EnrolmentCode)
            || !request.EnrolmentCode.Trim().StartsWith("enr_", StringComparison.Ordinal))
            throw new StudioAuthenticationException("enrolment-denied", "The enrolment code was not accepted.");
        var codeHash = HashOneTimeSecret(request.EnrolmentCode.Trim());
        var now = UtcNow;
        ExchangedEnrolment? result = null;
        EnrolmentExchangePolicy.Decision decision = EnrolmentExchangePolicy.Decision.Unknown;
        string? deniedEnrolmentId = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var installationId = await ReadMetaAsync(connection, transaction, InstallationIdKey, ct) ?? string.Empty;
            await using var command = Command(connection, """
                SELECT enrolment_id, principal_id, kind, runner_id, expires_at, consumed_at, revoked_at, repository_write,
                       role, bound_host_id, coding_attachment_json
                  FROM service_enrolments WHERE code_hash = $hash;
                """, transaction, ("$hash", codeHash));
            await using var reader = await command.ExecuteReaderAsync(ct);
            var found = await reader.ReadAsync(ct);
            var enrolmentId = found ? reader.GetString(0) : null;
            var principalId = found ? reader.GetString(1) : string.Empty;
            var kind = found ? reader.GetString(2) : string.Empty;
            var runnerId = found && !reader.IsDBNull(3) ? reader.GetString(3) : null;
            var expiresAt = found ? Parse(reader.GetString(4)) : DateTime.MinValue;
            var consumed = found && !reader.IsDBNull(5);
            var revoked = found && !reader.IsDBNull(6);
            var repositoryWrite = found && reader.GetInt64(7) != 0;
            var role = found && !reader.IsDBNull(8) ? reader.GetString(8) : null;
            var hostId = found && !reader.IsDBNull(9) ? reader.GetString(9) : null;
            var attachment = found && !reader.IsDBNull(10)
                ? JsonSerializer.Deserialize<CodingRoleAttachmentTarget>(reader.GetString(10)) : null;
            await reader.DisposeAsync();
            var existing = found ? await ReadPrincipalAsync(connection, transaction, principalId, ct) : null;
            var installationMatches = string.Equals(installationId, request.ExpectedInstallationId?.Trim(), StringComparison.Ordinal);
            var hostMatches = hostId is null || runnerId is not null &&
                (await AssignedRunnerHostAsync(connection, transaction, runnerId, ct) is not { } assigned || assigned == hostId);
            string credential;
            if (attachment is not null)
            {
                var proof = request.Attachment;
                hostMatches = hostMatches && proof is not null && proof.EnrolmentId == enrolmentId
                    && proof.MachineFingerprint == attachment.MachineFingerprint && IsAttachmentDigest(proof.ResumeKey)
                    && await IsCodingAttachmentHostAsync(connection, transaction, hostId!, runnerId!, attachment, ct);
                credential = hostMatches
                    ? AttachmentCredential(enrolmentId!, request.EnrolmentCode, proof!.ResumeKey)
                    : string.Empty;
                if (consumed && !revoked && hostMatches && installationMatches
                    && existing?.BoundHostId == hostId
                    && await ResumeCodingAttachmentAsync(connection, transaction, existing, credential, now, ct) is { } resumed)
                {
                    result = new ExchangedEnrolment(installationId, resumed);
                    return;
                }
            }
            else
            {
                // A legacy token must never be treated as an attachment.
                hostMatches &= request.Attachment is null;
                credential = GenerateCredential();
            }
            var replaceRunner = attachment is null && existing is not null && kind == TaskServerPrincipalKinds.Runner
                                && existing.Kind == kind && existing.RunnerId == runnerId
                                && existing.RevokedAt is null;
            var principalExists = found && !replaceRunner
                && (existing is not null || runnerId is not null && await ScalarAsync(connection,
                    "SELECT 1 FROM principals WHERE runner_id = $runner;", ct, transaction, ("$runner", runnerId)) is not null);
            if (runnerId is not null && (hostId is not null || role is not null))
                principalExists |= !await RunnerRoleMatchesAsync(connection, transaction,
                    runnerId, existing?.Role, hostId is not null ? RunnerCredentialRoles.Coding : role!, ct);
            decision = EnrolmentExchangePolicy.Decide(
                found, consumed, revoked, expiresAt, now,
                installationMatches,
                principalExists, hostMatches);
            if (decision != EnrolmentExchangePolicy.Decision.Issue)
            {
                deniedEnrolmentId = enrolmentId;
                return;
            }

            var scopes = DefaultScopes(kind, repositoryWrite);
            var credentialExpiresAt = RunnerCredentialExpiry(kind, now);
            if (replaceRunner)
            {
                await ExecuteAsync(connection,
                    "UPDATE principal_credentials SET revoked_at = $now WHERE principal_id = $id AND revoked_at IS NULL;",
                    ct, transaction, ("$now", Iso(now)), ("$id", principalId));
                await InsertCredentialAsync(connection, transaction, principalId, credential, now, ct, credentialExpiresAt);
                // Enrolling a host again states its role anew; its other scopes stay as they are,
                // except that an owner-authorized coding role always carries the coding claim scope.
                var updated = existing!.Scopes.Where(scope => scope != TaskServerScopes.RepositoriesWrite).ToList();
                if (repositoryWrite) updated.Add(TaskServerScopes.RepositoriesWrite);
                if ((hostId is not null || role == RunnerCredentialRoles.Coding)
                    && !updated.Contains(TaskServerScopes.RunsClaim))
                    updated.Add(TaskServerScopes.RunsClaim);
                await ExecuteAsync(connection,
                    """
                    UPDATE principals SET scopes_json = $scopes, role = COALESCE($role, role),
                           bound_host_id = COALESCE($host, bound_host_id) WHERE principal_id = $id;
                    """,
                    ct, transaction, ("$scopes", JsonSerializer.Serialize(updated.Order(StringComparer.Ordinal))),
                    ("$role", role), ("$host", hostId), ("$id", principalId));
                scopes = updated.ToHashSet(StringComparer.Ordinal);
            }
            else
                await InsertPrincipalAsync(connection, transaction, principalId, kind, scopes, runnerId, credential, now, ct,
                    role, credentialExpiresAt, hostId);
            if (attachment is not null)
                await AddCodingAttachmentToHostEnrolmentAsync(connection, transaction, hostId!, runnerId!, now, ct);
            await ExecuteAsync(connection,
                "UPDATE service_enrolments SET consumed_at = $now WHERE enrolment_id = $id;",
                ct, transaction, ("$now", Iso(now)), ("$id", enrolmentId));
            await AuditAsync(connection, transaction, principalId, "enrolment.exchanged", "principal", principalId,
                JsonSerializer.Serialize(new { enrolmentId, installationId, kind, runnerId, hostId,
                    replaced = replaceRunner, role, expiresAt = credentialExpiresAt }), ct);
            result = new ExchangedEnrolment(
                installationId,
                new IssuedPrincipalCredential(ToDto(principalId, kind, scopes, runnerId,
                    existing?.CreatedAt ?? now, null, existing?.LastSeenAt, role ?? existing?.Role,
                    hostId ?? existing?.BoundHostId), credential, now, ExpiresAt: credentialExpiresAt));
        }, ct);
        if (result is not null) return result;

        await InWriteTransactionAsync(async (connection, transaction) =>
            await AuditAsync(connection, transaction, "anonymous-enrolment", "enrolment.denied", "enrolment",
                deniedEnrolmentId ?? "unknown", JsonSerializer.Serialize(new { reason = decision.ToString() }), ct), ct);
        throw new StudioAuthenticationException("enrolment-denied", "The enrolment code was not accepted.");
    }

    /// <summary>
    /// Registers a project through the API with a stable id and its one
    /// canonical, credential-free repository. Repeating an identical
    /// registration is idempotent; any differing value is a conflict, never
    /// an implicit change.
    /// </summary>
    public async Task<(ProjectRepositoryDto Registration, bool Created)> RegisterProjectRepositoryAsync(
        RegisterProjectRepositoryRequest request, string actorId, CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(request.ProjectId))
            throw new ArgumentException("A stable project id is required.");
        var projectId = StableOrGeneratedId(request.ProjectId, "prj");
        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.TaskKeyPrefix)
            || string.IsNullOrWhiteSpace(request.WorkspaceId))
            throw new ArgumentException("Workspace id, project name and task key prefix are required.");
        var pin = request.PinnedRunnerId is null ? null : RequireIdentifier(request.PinnedRunnerId, "Pinned runner id");
        var url = ProjectRepositoryPolicy.Canonicalize(request.RepositoryUrl);
        var repositoryId = RepositoryIdentityContract.FromUrl(url)!;
        var integrationRef = ProjectRepositoryPolicy.RequireRef(request.IntegrationRef, "Integration ref");
        var releaseRef = string.IsNullOrWhiteSpace(request.ReleaseRef)
            ? null
            : ProjectRepositoryPolicy.RequireRef(request.ReleaseRef, "Release ref");
        var policy = (request.DeliveryPolicy ?? string.Empty).Trim();
        if (!ProjectDeliveryPolicies.All.Contains(policy))
            throw new ArgumentException("Delivery policy must be reviewed-publication or manual-publication.");
        var visibility = ReviewRepositoryAccessPolicy.NormalizeVisibility(request.RepositoryVisibility);
        if (request.RepositoryVisibility is not null && visibility is null)
            throw new ArgumentException("Repository visibility must be public or private.");

        var now = UtcNow;
        ProjectRepositoryDto? existing = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            // The repeat check must share the write transaction with the insert.
            // Otherwise concurrent identical requests can both see no row and
            // the second request reports a false ownership conflict.
            existing = await ReadProjectRepositoryAsync(connection, transaction, projectId, ct);
            bool projectExists;
            bool projectMatches;
            await using (var projectCommand = Command(connection, """
                SELECT workspace_id, name, task_key_prefix FROM projects WHERE id = $project;
                """, transaction, ("$project", projectId)))
            {
                await using var projectReader = await projectCommand.ExecuteReaderAsync(ct);
                projectExists = await projectReader.ReadAsync(ct);
                projectMatches = projectExists
                    && projectReader.GetString(0) == request.WorkspaceId
                    && projectReader.GetString(1) == request.Name.Trim()
                    && projectReader.GetString(2) == request.TaskKeyPrefix.Trim().ToUpperInvariant();
            }
            if (projectExists && !projectMatches)
                throw new TaskServerConflictException(
                    "project-repository-registered",
                    $"Project '{projectId}' already has different project metadata.");
            if (existing is not null)
            {
                if (projectMatches && existing.RepositoryUrl == url && existing.IntegrationRef == integrationRef
                    && existing.ReleaseRef == releaseRef && existing.DeliveryPolicy == policy
                    && existing.RepositoryVisibility == visibility
                    && (pin is null || (await ReadProjectPlacementAsync(connection, transaction, projectId, ct))?.PinnedRunnerId == pin))
                    return;
                throw new TaskServerConflictException(
                    "project-repository-registered",
                    $"Project '{projectId}' already has a different repository registration.");
            }
            var owner = Convert.ToString(await ScalarAsync(connection,
                "SELECT project_id FROM project_repositories WHERE repository_url = $url;", ct, transaction, ("$url", url)));
            if (!string.IsNullOrEmpty(owner))
                throw new TaskServerConflictException(
                    "repository-owned-by-other-project",
                    $"Repository is already registered to project '{owner}'.");
            if (!projectExists)
            {
                if (await ScalarAsync(connection, "SELECT 1 FROM workspaces WHERE id = $workspace;",
                    ct, transaction, ("$workspace", request.WorkspaceId)) is null)
                    throw new ArgumentException("The selected workspace no longer exists.");
                if (await ScalarAsync(connection, "SELECT 1 FROM projects WHERE task_key_prefix = $prefix OR name = $name;",
                    ct, transaction, ("$prefix", request.TaskKeyPrefix.Trim().ToUpperInvariant()), ("$name", request.Name.Trim())) is not null)
                    throw new TaskServerConflictException("project-identity-in-use", "Project name or short code is already in use.");
                await CreateProjectInTransactionAsync(connection, transaction,
                    new CreateProjectRequest(request.WorkspaceId, request.Name, request.TaskKeyPrefix, projectId),
                    projectId, actorId, Iso(now), ct);
            }
            if (pin is not null)
                await SetProjectPlacementAsync(connection, transaction, projectId,
                    new UpdateProjectPlacementRequest([], pin, 1, 0), actorId, ct);
            await ExecuteAsync(connection, """
                INSERT INTO project_repositories(
                    project_id, repository_id, repository_url, integration_ref, release_ref,
                    delivery_policy, registered_at, registered_by, repository_visibility)
                VALUES ($project, $repository, $url, $integration, $release, $policy, $now, $actor, $visibility);
                """, ct, transaction,
                ("$project", projectId), ("$repository", repositoryId), ("$url", url),
                ("$integration", integrationRef), ("$release", releaseRef), ("$policy", policy),
                ("$now", Iso(now)), ("$actor", actorId), ("$visibility", visibility));
            if (_options.UseDefaultReviewedPublication && policy == ProjectDeliveryPolicies.ReviewedPublication)
                await InitializeReviewedPublicationAsync(connection, transaction, projectId, integrationRef, actorId, now, ct);
            await AuditAsync(connection, transaction, actorId, "project.repository-registered", "project", projectId,
                JsonSerializer.Serialize(new { repositoryId, url, integrationRef, releaseRef, policy, visibility }), ct);
        }, ct);
        if (existing is not null) return (existing, false);
        return (new ProjectRepositoryDto(projectId, repositoryId, url, integrationRef, releaseRef, policy, now, actorId,
            visibility), true);
    }

    public async Task<ProjectRepositoryDto?> GetProjectRepositoryAsync(string projectId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        return await ReadProjectRepositoryAsync(connection, null, projectId, ct);
    }

    public async Task<bool> SetProjectRepositoryVisibilityAsync(
        SetProjectRepositoryVisibilityRequest request, string actorId, CancellationToken ct)
    {
        RequireWritable();
        var url = ProjectRepositoryPolicy.Canonicalize(request.RepositoryUrl);
        var visibility = ReviewRepositoryAccessPolicy.NormalizeVisibility(request.Visibility);
        if (request.Visibility is not null && visibility is null)
            throw new ArgumentException("Repository visibility must be public or private.");
        var found = false;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var projectId = Convert.ToString(await ScalarAsync(connection,
                "SELECT project_id FROM project_repositories WHERE repository_url = $url;",
                ct, transaction, ("$url", url)));
            if (string.IsNullOrEmpty(projectId)) return;
            found = true;
            var changed = await ExecuteAsync(connection, """
                UPDATE project_repositories SET repository_visibility = $visibility
                 WHERE project_id = $project AND repository_visibility IS NOT $visibility;
                """, ct, transaction, ("$visibility", visibility), ("$project", projectId));
            if (changed > 0)
                await AuditAsync(connection, transaction, actorId, "project.repository-visibility-set", "project",
                    projectId, JsonSerializer.Serialize(new { visibility }), ct);
        }, ct);
        return found;
    }

    private static async Task<ProjectRepositoryDto?> ReadProjectRepositoryAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string projectId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT project_id, repository_id, repository_url, integration_ref, release_ref,
                   delivery_policy, registered_at, registered_by, repository_visibility
              FROM project_repositories WHERE project_id = $project;
            """, transaction, ("$project", projectId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new ProjectRepositoryDto(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5),
                Parse(reader.GetString(6)), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8))
            : null;
    }

    /// <summary>
    /// Records what one runner host proved against the registered origin. A
    /// probe that succeeded only through a fallback remote is stored as not
    /// admitted; the fallback never stands in for the project's repository.
    /// </summary>
    public async Task<ProjectRepositoryProbeDto> RecordProjectRepositoryProbeAsync(
        string projectId, string runnerId, ProjectRepositoryProbeRequest probe, CancellationToken ct, bool readOnly = false)
    {
        RequireWritable();
        var runner = RequireIdentifier(runnerId, "Runner id");
        var detail = string.IsNullOrWhiteSpace(probe.Detail) ? null : RedactCredentials(probe.Detail.Trim());
        if (detail is { Length: > 500 }) detail = detail[..500];
        var now = UtcNow;
        var verdict = string.Empty;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            if (probe.InstanceId is not null)
                await ValidateRunnerAsync(connection, transaction, runner, probe.InstanceId, ct);
            // Judge the receipt against the registration read in the same write
            // transaction, so a concurrently deleted project cannot leave a receipt behind.
            var registration = await ReadProjectRepositoryAsync(connection, transaction, projectId, ct)
                               ?? throw new KeyNotFoundException("Project has no registered repository.");
            verdict = ProjectRepositoryPolicy.DecideProbe(registration.RepositoryUrl, probe, readOnly);
            await ExecuteAsync(connection, """
                INSERT INTO project_repository_probes(project_id, runner_id, admitted, verdict, detail, observed_at, instance_id)
                VALUES ($project, $runner, $admitted, $verdict, $detail, $now, $instance)
                ON CONFLICT(project_id, runner_id) DO UPDATE SET
                    admitted = excluded.admitted, verdict = excluded.verdict,
                    detail = excluded.detail, observed_at = excluded.observed_at, instance_id = excluded.instance_id;
                """, ct, transaction,
                ("$project", projectId), ("$runner", runner),
                ("$admitted", ProjectRepositoryProbeVerdicts.IsAdmitted(verdict) ? 1 : 0),
                ("$verdict", verdict), ("$detail", detail), ("$now", Iso(now)), ("$instance", probe.InstanceId));
            await AuditAsync(connection, transaction, $"runner:{runner}", "project.repository-probed", "project", projectId,
                JsonSerializer.Serialize(new { runner, verdict }), ct);
        }, ct);
        return new ProjectRepositoryProbeDto(
            projectId, runner, ProjectRepositoryProbeVerdicts.IsAdmitted(verdict), verdict, detail, now, probe.InstanceId);
    }

    public async Task<IReadOnlyList<ProjectRepositoryProbeDto>> ListProjectRepositoryProbesAsync(
        string projectId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT project_id, runner_id, admitted, verdict, detail, observed_at, instance_id
              FROM project_repository_probes WHERE project_id = $project ORDER BY runner_id;
            """, ("$project", projectId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<ProjectRepositoryProbeDto>();
        while (await reader.ReadAsync(ct))
            result.Add(new ProjectRepositoryProbeDto(
                reader.GetString(0), reader.GetString(1), reader.GetInt64(2) != 0, reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), Parse(reader.GetString(5)),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        return result;
    }

    private async Task<string> ReplaceRecoveryCodeAsync(
        SqliteConnection connection, SqliteTransaction transaction, string userId, CancellationToken ct)
    {
        var code = $"rcv_{RandomNumberGenerator.GetHexString(40).ToLowerInvariant()}";
        await ExecuteAsync(connection, """
            INSERT INTO studio_recovery_codes(user_id, code_hash, created_at) VALUES ($user, $hash, $now)
            ON CONFLICT(user_id) DO UPDATE SET code_hash = excluded.code_hash, created_at = excluded.created_at;
            """, ct, transaction, ("$user", userId), ("$hash", HashOneTimeSecret(code)), ("$now", Iso(UtcNow)));
        return code;
    }

    private static async Task<string?> ReadMetaAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string key, CancellationToken ct)
        => Convert.ToString(await ScalarAsync(connection, "SELECT value FROM meta WHERE key = $key;", ct, transaction,
            ("$key", key))) is { Length: > 0 } value ? value : null;

    private static string RequireOneTimeSecret(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length < 32)
            throw new ArgumentException("One-time codes must contain at least 128 bits of random material.");
        return trimmed;
    }

    private static string HashOneTimeSecret(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool FixedTimeEqualsHex(string actualHash, string expectedHash)
    {
        var actual = Encoding.ASCII.GetBytes(actualHash);
        var expected = Encoding.ASCII.GetBytes(expectedHash);
        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string RedactCredentials(string value)
        => System.Text.RegularExpressions.Regex.Replace(value, @"://[^/@\s]+@", "://***@");
}

public sealed class StudioAuthorizationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
