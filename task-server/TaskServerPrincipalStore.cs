using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedScopesByKind =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [TaskServerPrincipalKinds.Studio] = new HashSet<string>(
                [
                    TaskServerScopes.TasksRead,
                    TaskServerScopes.TasksWrite,
                    TaskServerScopes.OperationsIssue,
                    TaskServerScopes.Management,
                    TaskServerScopes.ModelCallsImport,
                    TaskServerScopes.ModelCallsPublish,
                    TaskServerScopes.EventsSubscribe,
                ],
                StringComparer.Ordinal),
            [TaskServerPrincipalKinds.Engine] = new HashSet<string>(
                [
                    TaskServerScopes.TasksRead,
                    TaskServerScopes.OrchestrationClaim,
                    TaskServerScopes.OrchestrationWrite,
                    TaskServerScopes.ModelCallsPublish,
                    TaskServerScopes.OperationsIssue,
                    TaskServerScopes.EventsSubscribe,
                ],
                StringComparer.Ordinal),
            [TaskServerPrincipalKinds.Operations] = new HashSet<string>([TaskServerScopes.OperationsInspect], StringComparer.Ordinal),
            [TaskServerPrincipalKinds.Runner] = new HashSet<string>(
                [
                    TaskServerScopes.TasksRead,
                    TaskServerScopes.RunsClaim,
                    TaskServerScopes.RunsWrite,
                    TaskServerScopes.RepositoriesWrite,
                    TaskServerScopes.ReviewsClaim,
                    TaskServerScopes.ReviewsWrite,
                    TaskServerScopes.EventsWrite,
                ],
                StringComparer.Ordinal),
        };

    public async Task<IssuedPrincipalCredential?> EnsureBootstrapPrincipalAsync(
        string principalId,
        string kind,
        string? credential,
        string? runnerId,
        CancellationToken ct,
        bool repositoryWrite = false,
        string? role = null)
    {
        var scopes = DefaultScopes(kind, repositoryWrite);
        await _writeGate.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadyAsync(ct);
            if (await ScalarAsync(
                    connection,
                    "SELECT 1 FROM principals WHERE principal_id = $id;",
                    ct,
                    ("$id", principalId)) is not null)
                return null;

            var issued = string.IsNullOrWhiteSpace(credential)
                ? GenerateCredential()
                : NormalizeCredential(credential);
            var now = UtcNow;
            await using var transaction =
                (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            // A configured bootstrap secret lives in a host file the operator
            // rotates; it carries no expiry of its own.
            await InsertPrincipalAsync(
                connection,
                transaction,
                principalId,
                kind,
                scopes,
                runnerId,
                issued,
                now,
                ct,
                role: role,
                expiresAt: null);
            await transaction.CommitAsync(ct);
            return string.IsNullOrWhiteSpace(credential)
                ? new IssuedPrincipalCredential(
                    ToDto(principalId, kind, scopes, runnerId, now, null, null, role),
                    issued,
                    now)
                : null;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<TaskServerPrincipal?> AuthenticatePrincipalAsync(
        string credential,
        CancellationToken ct)
    {
        if (!TryCredentialId(credential, out var credentialId))
            return null;

        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT p.principal_id, p.kind, p.scopes_json, p.runner_id,
                   p.revoked_at, c.secret_hash, c.revoked_at, c.expires_at,
                   (SELECT r.operation_id FROM principal_rotations r
                     WHERE r.credential_id = c.credential_id
                       AND r.retired_at IS NULL AND r.recovery_closed_at IS NULL
                       AND r.revoked_at IS NULL LIMIT 1)
              FROM principal_credentials c
              JOIN principals p ON p.principal_id = c.principal_id
             WHERE c.credential_id = $credential_id;
            """, ("$credential_id", credentialId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)
            || !reader.IsDBNull(4)
            || !reader.IsDBNull(6)
            || !reader.IsDBNull(7) && Parse(reader.GetString(7)) <= UtcNow
            || !FixedTimeHashEquals(credential, reader.GetString(5)))
            return null;

        var principal = new TaskServerPrincipal(
            reader.GetString(0),
            reader.GetString(1),
            DeserializeScopes(reader.GetString(2)),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            credentialId,
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(7) ? null : Parse(reader.GetString(7)));
        await reader.DisposeAsync();
        return await RecordPrincipalAuthenticationAsync(connection, principal, HostCertificateProtocol.Bearer, ct)
            ? principal : null;
    }

    private async Task<bool> RecordPrincipalAuthenticationAsync(SqliteConnection connection, TaskServerPrincipal principal,
        string mode, CancellationToken ct)
        => await ExecuteAsync(connection, """
            UPDATE principals SET last_seen_at = $now,
                authentication_mode = CASE WHEN kind = 'runner' THEN $mode ELSE NULL END
            WHERE principal_id = $id AND revoked_at IS NULL;
            """, ct, ("$now", Iso(UtcNow)), ("$mode", mode), ("$id", principal.PrincipalId)) == 1;

    public async Task<IReadOnlyList<PrincipalDto>> ListPrincipalsAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT principal_id, kind, scopes_json, runner_id, created_at, revoked_at, last_seen_at,
                   role, bound_host_id, authentication_mode
              FROM principals
             ORDER BY created_at, principal_id;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<PrincipalDto>();
        while (await reader.ReadAsync(ct))
            result.Add(ReadPrincipal(reader));
        return result;
    }

    public async Task<IssuedPrincipalCredential> CreatePrincipalAsync(
        CreatePrincipalRequest request,
        string actorId,
        CancellationToken ct,
        string? studioSessionToken = null)
    {
        RequireWritable();
        var principalId = RequireIdentifier(request.PrincipalId, "Principal id");
        var kind = NormalizeKind(request.Kind);
        var scopes = ValidateScopes(kind, request.Scopes);
        if (principalId.StartsWith("recovery:", StringComparison.Ordinal)
            && (kind != TaskServerPrincipalKinds.Studio
                || !scopes.SetEquals([TaskServerScopes.Management])))
            throw new ArgumentException("A recovery principal must be a separate Studio identity with only management scope.");
        var runnerId = kind == TaskServerPrincipalKinds.Runner
            ? RequireIdentifier(request.RunnerId, "Runner id")
            : request.RunnerId is null
                ? null
                : throw new ArgumentException("Runner id is valid only for runner principals.");
        var grantsCoding = runnerId is not null
            && (scopes.Contains(TaskServerScopes.RunsClaim) || scopes.Contains(TaskServerScopes.RepositoriesWrite));
        var requestedHost = request.HostId is null ? null : RequireIdentifier(request.HostId, "Host id");
        if (requestedHost is not null && !grantsCoding)
            throw new ArgumentException("Host id is supported for coding runner principals.");
        string? hostId = null;
        var credential = GenerateCredential();
        var now = UtcNow;

        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            if (await ReadPrincipalAsync(connection, transaction, principalId, ct) is not null)
                throw new TaskServerConflictException(
                    "principal-exists",
                    $"Principal '{principalId}' already exists. Rotate it instead.");
            string? installationId = null;
            if (grantsCoding)
            {
                actorId = await AuthorizeCodingRoleAsync(connection, transaction, studioSessionToken, ct);
                if (!await RunnerRoleMatchesAsync(connection, transaction, runnerId!, null, RunnerCredentialRoles.Coding, ct))
                    throw new TaskServerConflictException("runner-role-conflict", "Use a distinct runner identity for the coding role.");
                hostId = await ResolveCodingRoleHostAsync(connection, transaction, runnerId!, requestedHost, ct);
                installationId = await ReadMetaAsync(connection, transaction, InstallationIdKey, ct);
            }
            await InsertPrincipalAsync(
                connection,
                transaction,
                principalId,
                kind,
                scopes,
                runnerId,
                credential,
                now,
                ct,
                expiresAt: RunnerCredentialExpiry(kind, now),
                boundHostId: hostId);
            await AuditAsync(
                connection,
                transaction,
                actorId,
                "principal.created",
                "principal",
                principalId,
                JsonSerializer.Serialize(new { kind, runnerId, scopes, hostId, installationId,
                    role = grantsCoding ? RunnerCredentialRoles.Coding : null, expiresAt = RunnerCredentialExpiry(kind, now) }),
                ct);
        }, ct);
        return new IssuedPrincipalCredential(
            ToDto(principalId, kind, scopes, runnerId, now, null, null, boundHostId: hostId),
            credential,
            now,
            ExpiresAt: RunnerCredentialExpiry(kind, now));
    }

    public async Task<IssuedPrincipalCredential> RotatePrincipalAsync(
        string principalId,
        RotatePrincipalRequest request,
        string actorId,
        CancellationToken ct)
        => await BeginPrincipalRotationAsync(principalId, request, actorId, ct);

    public async Task<PrincipalDto> RevokePrincipalAsync(
        string principalId,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        PrincipalDto? principal = null;
        var now = UtcNow;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            principal = await ReadPrincipalAsync(connection, transaction, principalId, ct)
                        ?? throw new KeyNotFoundException("Principal was not found.");
            await RevokePrincipalInTransactionAsync(connection, transaction, principalId, actorId, now, ct);
        }, ct);
        return principal! with { RevokedAt = principal.RevokedAt ?? now };
    }

    private async Task RevokePrincipalInTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, string principalId, string actorId, DateTime now, CancellationToken ct)
    {
        await ExecuteAsync(connection, """
            UPDATE principal_rotations SET revoked_at = COALESCE(revoked_at, $now)
             WHERE principal_id = $id;
            """, ct, transaction, ("$now", Iso(now)), ("$id", principalId));
        await ExecuteAsync(connection, """
            UPDATE principals SET revoked_at = COALESCE(revoked_at, $now)
             WHERE principal_id = $id;
            UPDATE principal_credentials SET revoked_at = COALESCE(revoked_at, $now)
             WHERE principal_id = $id;
            """, ct, transaction, ("$now", Iso(now)), ("$id", principalId));
        await AuditAsync(
            connection,
            transaction,
            actorId,
            "principal.revoked",
            "principal",
            principalId,
            "{}",
            ct);
    }

    /// <summary>
    /// What a principal holds unless an Owner says otherwise. Pushing through a
    /// repository token is never assumed: enrolment grants it for a coding host's role.
    /// </summary>
    internal static IReadOnlySet<string> DefaultScopes(string kind, bool repositoryWrite = false)
    {
        var scopes = AllowedScopesByKind[NormalizeKind(kind)].ToHashSet(StringComparer.Ordinal);
        // Unattended imports require an explicit grant, including on Studio principals.
        scopes.Remove(TaskServerScopes.ModelCallsImport);
        scopes.Remove(TaskServerScopes.ModelCallsPublish);
        if (!repositoryWrite) scopes.Remove(TaskServerScopes.RepositoriesWrite);
        return scopes;
    }

    private static IReadOnlySet<string> ValidateScopes(
        string kind,
        IReadOnlyList<string>? requested)
    {
        var allowed = AllowedScopesByKind[kind];
        if (requested is null || requested.Count == 0)
            return DefaultScopes(kind);
        var scopes = requested
            .Select(scope => scope.Trim())
            .Where(scope => scope.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var invalid = scopes.Where(scope => !allowed.Contains(scope)).Order().ToArray();
        if (invalid.Length > 0)
            throw new ArgumentException(
                $"Scopes are not allowed for principal kind '{kind}': {string.Join(", ", invalid)}.");
        return scopes;
    }

    private static string NormalizeKind(string kind)
    {
        var normalized = kind.Trim().ToLowerInvariant();
        return AllowedScopesByKind.ContainsKey(normalized)
            ? normalized
            : throw new ArgumentException("Principal kind must be studio, engine, or runner.");
    }

    private static string RequireIdentifier(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 128
            || value.Any(character => !(char.IsAsciiLetterOrDigit(character)
                                         || character is '-' or '_' or '.' or ':')))
            throw new ArgumentException($"{label} is invalid.");
        return value.Trim();
    }

    private static string GenerateCredential()
    {
        var id = RandomNumberGenerator.GetHexString(16).ToLowerInvariant();
        var secret = RandomNumberGenerator.GetHexString(64).ToLowerInvariant();
        return $"ats_{id}.{secret}";
    }

    private static string NormalizeCredential(string credential)
    {
        var trimmed = credential.Trim();
        if (trimmed.Length < 32)
            throw new ArgumentException("Principal credentials must contain at least 256 bits of random material.");
        return trimmed;
    }

    private static bool TryCredentialId(string credential, out string credentialId)
    {
        credentialId = string.Empty;
        var separator = credential.IndexOf('.');
        if (separator > 4 && credential.StartsWith("ats_", StringComparison.Ordinal))
        {
            credentialId = credential[4..separator];
            return credentialId.Length is >= 16 and <= 64
                   && credentialId.All(char.IsAsciiHexDigit);
        }
        if (credential.Length < 32)
            return false;
        credentialId = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(credential)))[..16]
            .ToLowerInvariant();
        return true;
    }

    private static string HashCredential(string credential)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)))
            .ToLowerInvariant();

    private static bool FixedTimeHashEquals(string credential, string expectedHash)
    {
        var actual = Encoding.ASCII.GetBytes(HashCredential(credential));
        var expected = Encoding.ASCII.GetBytes(expectedHash);
        return actual.Length == expected.Length
               && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static IReadOnlySet<string> DeserializeScopes(string json)
        => (JsonSerializer.Deserialize<string[]>(json) ?? [])
            .ToHashSet(StringComparer.Ordinal);

    private static PrincipalDto ReadPrincipal(SqliteDataReader reader)
        => ToDto(
            reader.GetString(0),
            reader.GetString(1),
            DeserializeScopes(reader.GetString(2)),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            Parse(reader.GetString(4)),
            reader.IsDBNull(5) ? null : Parse(reader.GetString(5)),
            reader.IsDBNull(6) ? null : Parse(reader.GetString(6)),
            reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetString(7) : null,
            reader.FieldCount > 8 && !reader.IsDBNull(8) ? reader.GetString(8) : null)
        with { AuthenticationMode = reader.FieldCount > 9 && !reader.IsDBNull(9) ? reader.GetString(9) : null };

    private static PrincipalDto ToDto(
        string principalId,
        string kind,
        IReadOnlySet<string> scopes,
        string? runnerId,
        DateTime createdAt,
        DateTime? revokedAt,
        DateTime? lastSeenAt,
        string? role = null,
        string? boundHostId = null)
        => new(
            principalId,
            kind,
            scopes.Order(StringComparer.Ordinal).ToArray(),
            runnerId,
            createdAt,
            revokedAt,
            lastSeenAt,
            role,
            boundHostId);

    private static async Task InsertPrincipalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string principalId,
        string kind,
        IReadOnlySet<string> scopes,
        string? runnerId,
        string credential,
        DateTime now,
        CancellationToken ct,
        string? role = null,
        DateTime? expiresAt = null,
        string? boundHostId = null)
    {
        await ExecuteAsync(connection, """
            INSERT INTO principals(
                principal_id, kind, scopes_json, runner_id, created_at, revoked_at, last_seen_at, role, bound_host_id)
            VALUES ($id, $kind, $scopes, $runner, $now, NULL, NULL, $role, $host);
            """, ct, transaction,
            ("$id", principalId),
            ("$kind", kind),
            ("$scopes", JsonSerializer.Serialize(scopes.Order(StringComparer.Ordinal))),
            ("$runner", runnerId),
            ("$now", Iso(now)),
            ("$role", role),
            ("$host", boundHostId));
        await InsertCredentialAsync(connection, transaction, principalId, credential, now, ct, expiresAt);
    }

    private static async Task InsertCredentialAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string principalId,
        string credential,
        DateTime now,
        CancellationToken ct,
        DateTime? expiresAt = null)
    {
        if (!TryCredentialId(credential, out var credentialId))
            throw new InvalidOperationException("Generated principal credential is malformed.");
        await ExecuteAsync(connection, """
            INSERT INTO principal_credentials(
                credential_id, principal_id, secret_hash, created_at, expires_at, revoked_at)
            VALUES ($credential_id, $principal_id, $secret_hash, $now, $expires, NULL);
            """, ct, transaction,
            ("$credential_id", credentialId),
            ("$principal_id", principalId),
            ("$secret_hash", HashCredential(credential)),
            ("$now", Iso(now)),
            ("$expires", expiresAt is { } expiry ? Iso(expiry) : null));
    }

    private static async Task<PrincipalDto?> ReadPrincipalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string principalId,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT principal_id, kind, scopes_json, runner_id, created_at, revoked_at, last_seen_at,
                   role, bound_host_id, authentication_mode
              FROM principals WHERE principal_id = $id;
            """, transaction, ("$id", principalId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadPrincipal(reader) : null;
    }
}
