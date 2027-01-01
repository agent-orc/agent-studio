using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer.AttemptCredentials;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AgentStudio.TaskServer;

public sealed record AttemptCredentialIdentity(string HostId, string Role, string SubjectId,
    string AttemptId, string RunnerId, string InstanceId, string LeaseId, long Fence, long Epoch,
    string StorageMode = "linux-tmpfs", string? RepositorySource = null);
public sealed record AttemptCredentialCapability(string IssuanceId, string Capability, DateTime ExpiresAtUtc);
public sealed record AttemptCredentialMaterial(string IssuanceId, string Token, string RepositoryId,
    DateTime ExpiresAtUtc, string StorageMode);
public sealed record AttemptCredentialReceipt(string IssuanceId, string RevocationStatus,
    string DeletionStatus, DateTime RecordedAtUtc);
public sealed record AttemptCredentialExchangeRequest(AttemptCredentialIdentity Identity, string IssuanceId, string Capability);
public sealed record AttemptCredentialLifecycleRequest(AttemptCredentialIdentity Identity, string IssuanceId);
public sealed record AttemptCredentialDeletionRequest(AttemptCredentialIdentity Identity, string IssuanceId, string DeletionStatus);

public sealed partial class TaskServerStore
{
    private EncryptedAttemptRootSecretStore? _attemptRoots;
    internal EncryptedAttemptRootSecretStore AttemptRoots =>
        LazyInitializer.EnsureInitialized(ref _attemptRoots, () => EncryptedAttemptRootSecretStore.FromOptions(_options));

    private static string HashCapability(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private void RequireCredentialCanary()
    {
        if (!_options.AttemptCredentialCanaryEnabled)
            throw new TaskServerConflictException("credential-canary-off", "Attempt credential exchange is disabled.");
        RequireWritable();
    }

    private async Task<(string RepositoryId, string RepositoryUrl)> ValidateCredentialIdentityAsync(
        SqliteConnection connection, SqliteTransaction transaction, AttemptCredentialIdentity identity,
        CancellationToken ct)
    {
        if (identity.Role != "coding" || identity.Epoch != identity.Fence || identity.Fence <= 0
            || string.IsNullOrWhiteSpace(identity.HostId) || string.IsNullOrWhiteSpace(identity.SubjectId)
            || identity.StorageMode is not ("linux-tmpfs" or "windows-acl-encrypted-volume"))
            throw new ArgumentException("A claimed coding work identity with matching epoch and fence is required.");
        var lease = await ReadLeaseAsync(connection, transaction, identity.AttemptId, ct)
            ?? throw new TaskServerConflictException("stale-fence", "Attempt lease does not exist.");
        ValidateLeaseReference(lease, identity.RunnerId, identity.InstanceId, identity.LeaseId, identity.Fence);
        await EnsureLeaseCurrentAsync(connection, transaction, lease, ct);
        if (lease.TaskId != identity.SubjectId)
            throw new TaskServerConflictException("stale-fence", "Attempt subject does not match the claim.");
        // SM-11: the token is bound to a project this host still holds (SM-9 host project policy).
        var bound = Convert.ToInt64(await ScalarAsync(connection, """
            SELECT CASE
                WHEN NOT EXISTS (SELECT 1 FROM host_project_policies WHERE host_id = $host)
                    THEN CASE WHEN $requirePolicy = 1 THEN 0 ELSE 1 END
                WHEN EXISTS (SELECT 1 FROM host_project_policies WHERE host_id = $host AND allow_all_projects = 1)
                    THEN 1
                WHEN EXISTS (SELECT 1 FROM host_allowed_projects a JOIN tasks t ON t.project_id = a.project_id
                              WHERE a.host_id = $host AND t.id = $task)
                    THEN 1
                ELSE 0 END;
            """, ct, transaction, ("$host", identity.HostId), ("$task", lease.TaskId),
            ("$requirePolicy", RequiresHostProjectPolicy ? 1 : 0)), CultureInfo.InvariantCulture);
        if (bound != 1)
            throw new TaskServerConflictException("project-not-bound", "The host no longer holds this attempt's project.");
        var host = Convert.ToString(await ScalarAsync(connection,
            "SELECT host_id FROM runners WHERE id = $runner AND instance_id = $instance AND status = 'active';",
            ct, transaction, ("$runner", identity.RunnerId), ("$instance", identity.InstanceId)), CultureInfo.InvariantCulture);
        if (host != identity.HostId)
            throw new TaskServerConflictException("stale-fence", "Host does not own this runner claim.");
        await using var command = Command(connection, """
            SELECT p.repository_id, p.repository_url
              FROM tasks t JOIN project_repositories p ON p.project_id = t.project_id
             WHERE t.id = $task;
            """, transaction, ("$task", lease.TaskId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new TaskServerConflictException("repository-unregistered", "Claimed task has no registered repository.");
        var repositoryUrl = reader.GetString(1);
        // Older manual clients omit RepositorySource and still receive only
        // the registered repository's token. Current clients bind the checkout too.
        if (identity.RepositorySource is { } source
            && !(HostedRepositoryCredentials.IsRepositoryUrl(repositoryUrl) && source == repositoryUrl)
            && (GitHubRepositoryName.TryParse(repositoryUrl) is not { } registered
                || !string.Equals(source, registered.CloneUrl, StringComparison.OrdinalIgnoreCase)
                || GitHubRepositoryName.TryParse(source)?.CloneUrl != source))
            throw new TaskServerConflictException("credential-repository-mismatch",
                "The checkout source must match the claimed project's registered repository.");
        return (reader.GetString(0), repositoryUrl);
    }

    public async Task<AttemptCredentialCapability> CreateAttemptCredentialCapabilityAsync(
        AttemptCredentialIdentity identity, CancellationToken ct)
    {
        RequireCredentialCanary();
        var capability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var issuanceId = "aci_" + Guid.NewGuid().ToString("N");
        var expires = UtcNow.AddMinutes(2);
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var (repositoryId, repositoryUrl) = await ValidateCredentialIdentityAsync(connection, transaction, identity, ct);
            if (await ScalarAsync(connection, """
                SELECT 1 FROM attempt_credential_issuances
                 WHERE run_id = $run AND lease_id = $lease AND fence = $fence
                   AND revoked_at IS NULL
                   AND (issued_at IS NOT NULL OR capability_expires_at > $now);
                """, ct, transaction, ("$run", identity.AttemptId),
                ("$lease", identity.LeaseId), ("$fence", identity.Fence), ("$now", Iso(UtcNow))) is not null)
                throw new TaskServerConflictException("credential-already-active", "An attempt credential is already active.");
            await ExecuteAsync(connection, """
                INSERT INTO attempt_credential_issuances(
                    issuance_id, run_id, lease_id, fence, epoch, host_id, role, subject_id,
                    repository_id, capability_hash, capability_expires_at, storage_mode, issuer)
                VALUES ($id, $run, $lease, $fence, $epoch, $host, $role, $subject,
                    $repository, $hash, $expires, $storage, $issuer);
                """, ct, transaction,
                ("$id", issuanceId), ("$run", identity.AttemptId), ("$lease", identity.LeaseId),
                ("$fence", identity.Fence), ("$epoch", identity.Epoch), ("$host", identity.HostId),
                ("$role", identity.Role), ("$subject", identity.SubjectId), ("$repository", repositoryId),
                ("$hash", HashCapability(capability)), ("$expires", Iso(expires)),
                ("$storage", identity.StorageMode),
                ("$issuer", HostedRepositoryCredentials.IsRepositoryUrl(repositoryUrl) ? "studio-hosted" : "github-app"));
        }, ct);
        return new AttemptCredentialCapability(issuanceId, capability, expires);
    }

    public async Task<AttemptCredentialMaterial> ExchangeAttemptCredentialAsync(
        AttemptCredentialIdentity identity, string issuanceId, string capability,
        IRepositoryTokenIssuer issuer, IAttemptRootSecretStore roots, CancellationToken ct)
    {
        RequireCredentialCanary();
        string repositoryId = "", repositoryUrl = "";
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            (repositoryId, repositoryUrl) = await ValidateCredentialIdentityAsync(connection, transaction, identity, ct);
            var changed = await ExecuteAsync(connection, """
                UPDATE attempt_credential_issuances SET exchanged_at = $now
                 WHERE issuance_id = $id AND run_id = $run AND lease_id = $lease
                   AND fence = $fence AND epoch = $epoch AND host_id = $host
                   AND role = $role AND subject_id = $subject AND repository_id = $repository
                   AND capability_hash = $hash AND capability_expires_at > $now
                   AND exchanged_at IS NULL AND revoked_at IS NULL;
                """, ct, transaction,
                ("$now", Iso(UtcNow)), ("$id", issuanceId), ("$run", identity.AttemptId),
                ("$lease", identity.LeaseId), ("$fence", identity.Fence), ("$epoch", identity.Epoch),
                ("$host", identity.HostId), ("$role", identity.Role), ("$subject", identity.SubjectId),
                ("$repository", repositoryId), ("$hash", HashCapability(capability)));
            if (changed != 1)
                throw new TaskServerConflictException("capability-consumed", "Credential capability is invalid, expired, or used.");
        }, ct);
        IssuedRepositoryToken token;
        try { token = await issuer.IssueReadAsync(repositoryId, repositoryUrl, ct); }
        catch
        {
            await InWriteTransactionAsync(async (connection, transaction) =>
                await ExecuteAsync(connection, """
                    UPDATE attempt_credential_issuances
                       SET revoked_at = $now, revocation_status = 'not-issued',
                           deletion_status = 'no-file'
                     WHERE issuance_id = $id AND issued_at IS NULL;
                    """, CancellationToken.None, transaction,
                    ("$now", Iso(UtcNow)), ("$id", issuanceId)), CancellationToken.None);
            throw;
        }
        try
        {
            if (token.ExpiresAtUtc > UtcNow.AddHours(1))
                throw new InvalidDataException("Issuer expiry exceeds the one-hour backstop.");
            await InWriteTransactionAsync(async (connection, transaction) =>
            {
                if (await ValidateCredentialIdentityAsync(connection, transaction, identity, ct) != (repositoryId, repositoryUrl))
                    throw new TaskServerConflictException("credential-repository-mismatch", "The registered repository changed during exchange.");
                var changed = await ExecuteAsync(connection, """
                    UPDATE attempt_credential_issuances
                       SET issued_at = $now, expires_at = $expires,
                           lease_expiry_at = (SELECT expires_at FROM leases WHERE run_id = $run)
                     WHERE issuance_id = $id AND revoked_at IS NULL;
                    """, ct, transaction, ("$now", Iso(UtcNow)),
                    ("$expires", Iso(token.ExpiresAtUtc)), ("$id", issuanceId),
                    ("$run", identity.AttemptId));
                if (changed != 1)
                    throw new TaskServerConflictException("credential-already-closed", "The credential was closed during exchange.");
                await roots.WriteAsync(IssuedRootName(issuanceId, 0), token.Value, ct);
            }, ct);
        }
        catch
        {
            var revoked = false;
            try { revoked = await issuer.RevokeAsync(token.Value, CancellationToken.None); }
            catch (Exception) { revoked = false; }
            var rootDeleted = true;
            try { await roots.DeleteAsync(IssuedRootName(issuanceId, 0), CancellationToken.None); }
            catch (Exception) { rootDeleted = false; }
            await InWriteTransactionAsync(async (connection, transaction) =>
                await ExecuteAsync(connection, """
                    UPDATE attempt_credential_issuances
                       SET revoked_at = $now, revocation_status = $status,
                           deletion_status = $deletion
                     WHERE issuance_id = $id;
                    """, CancellationToken.None, transaction, ("$now", Iso(UtcNow)),
                    ("$status", (revoked ? "revoked" : "expiry-backstop") + (rootDeleted ? "" : RootDeletionPendingSuffix)),
                    ("$deletion", rootDeleted ? "no-host-file" : "root-delete-pending"),
                    ("$id", issuanceId)), CancellationToken.None);
            throw;
        }
        return new AttemptCredentialMaterial(issuanceId, token.Value, repositoryId,
            token.ExpiresAtUtc, identity.StorageMode);
    }

    public async Task<AttemptCredentialReceipt> RevokeAttemptCredentialAsync(
        AttemptCredentialIdentity identity, string issuanceId, IRepositoryTokenIssuer issuer,
        IAttemptRootSecretStore roots, CancellationToken ct)
    {
        RequireWritable();
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var changed = await ExecuteAsync(connection, """
                UPDATE attempt_credential_issuances
                   SET revoked_at = $now, revocation_status = 'explicit-revocation-pending'
                 WHERE issuance_id = $id AND run_id = $run AND lease_id = $lease
                   AND fence = $fence AND epoch = $epoch AND host_id = $host
                   AND role = $role AND subject_id = $subject AND revoked_at IS NULL;
                """, ct, transaction, ("$now", Iso(UtcNow)), ("$id", issuanceId),
                ("$run", identity.AttemptId), ("$lease", identity.LeaseId),
                ("$fence", identity.Fence), ("$epoch", identity.Epoch),
                ("$host", identity.HostId), ("$role", identity.Role),
                ("$subject", identity.SubjectId));
            if (changed != 1)
            {
                // SM-11: the server may have revoked it at completion already.
                var closed = await ScalarAsync(connection, """
                    SELECT 1 FROM attempt_credential_issuances
                     WHERE issuance_id = $id AND run_id = $run AND lease_id = $lease
                       AND fence = $fence AND epoch = $epoch AND host_id = $host
                       AND role = $role AND subject_id = $subject AND revoked_at IS NOT NULL;
                    """, ct, transaction, ("$id", issuanceId),
                    ("$run", identity.AttemptId), ("$lease", identity.LeaseId),
                    ("$fence", identity.Fence), ("$epoch", identity.Epoch),
                    ("$host", identity.HostId), ("$role", identity.Role),
                    ("$subject", identity.SubjectId));
                if (closed is null)
                    throw new TaskServerConflictException("credential-already-closed", "Attempt credential is not active for this identity.");
            }
        }, ct);
        return await ResumeAttemptCredentialCleanupAsync(issuanceId, issuer, roots);
    }

    // Keep issuer outcome durable before deleting the root. Host deletion receipts
    // use deletion_status independently, so they cannot hide unfinished root cleanup.
    private const string RootDeletionPendingSuffix = "-root-delete-pending";

    private static string IssuedRootName(string issuanceId, int slot)
        => slot == 0 ? "issued-" + issuanceId : "issued-" + issuanceId + "-renewal";

    private async Task<AttemptCredentialReceipt> ResumeAttemptCredentialCleanupAsync(
        string issuanceId, IRepositoryTokenIssuer issuer, IAttemptRootSecretStore roots)
    {
        string? status = null, deletion = null;
        var issued = false;
        var rootSlot = 0;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            await using var command = Command(connection, """
                SELECT revocation_status, deletion_status, issued_at, root_slot
                  FROM attempt_credential_issuances WHERE issuance_id = $id AND revoked_at IS NOT NULL;
                """, transaction, ("$id", issuanceId));
            await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
            if (!await reader.ReadAsync(CancellationToken.None))
                throw new TaskServerConflictException("credential-already-closed", "Credential revocation intent is missing.");
            status = reader.IsDBNull(0) ? null : reader.GetString(0);
            deletion = reader.IsDBNull(1) ? null : reader.GetString(1);
            issued = !reader.IsDBNull(2);
            rootSlot = reader.GetInt32(3);
        }, CancellationToken.None);

        // Null is the legacy explicit-revoke intent, written before phase tracking.
        if (status is null or "revocation-pending" or "explicit-revocation-pending")
        {
            var token = await roots.ReadAsync(IssuedRootName(issuanceId, rootSlot), CancellationToken.None);
            var retiredToken = await roots.ReadAsync(IssuedRootName(issuanceId, 1 - rootSlot), CancellationToken.None);
            var revoked = token is not null && await TryRevokeTokenAsync(token, issuer);
            if (retiredToken is not null && retiredToken != token)
                await TryRevokeTokenAsync(retiredToken, issuer);
            var outcome = token is null && !issued ? "not-issued"
                : revoked ? status == "revocation-pending" ? "revoked-at-completion" : "revoked"
                : "expiry-backstop";
            status = outcome + RootDeletionPendingSuffix;
            await InWriteTransactionAsync(async (connection, transaction) =>
                await ExecuteAsync(connection, """
                    UPDATE attempt_credential_issuances SET revocation_status = $status WHERE issuance_id = $id;
                    """, CancellationToken.None, transaction, ("$status", status), ("$id", issuanceId)), CancellationToken.None);
        }

        // Also resume root-delete-pending recorded by the existing exchange failure path.
        if (status!.EndsWith(RootDeletionPendingSuffix, StringComparison.Ordinal) || deletion == "root-delete-pending")
        {
            await roots.DeleteAsync(IssuedRootName(issuanceId, rootSlot), CancellationToken.None);
            await roots.DeleteAsync(IssuedRootName(issuanceId, 1 - rootSlot), CancellationToken.None);
            if (status.EndsWith(RootDeletionPendingSuffix, StringComparison.Ordinal))
                status = status[..^RootDeletionPendingSuffix.Length];
            await InWriteTransactionAsync(async (connection, transaction) =>
                await ExecuteAsync(connection, """
                    UPDATE attempt_credential_issuances
                       SET revocation_status = $status,
                           deletion_status = CASE WHEN deletion_status = 'root-delete-pending' THEN 'no-host-file'
                                                  ELSE COALESCE(deletion_status, 'host-receipt-pending') END
                     WHERE issuance_id = $id;
                    """, CancellationToken.None, transaction, ("$status", status), ("$id", issuanceId)), CancellationToken.None);
            // Read the actual host receipt, which may have arrived during external cleanup.
            await InWriteTransactionAsync(async (connection, transaction) =>
                deletion = Convert.ToString(await ScalarAsync(connection,
                    "SELECT deletion_status FROM attempt_credential_issuances WHERE issuance_id = $id;",
                    CancellationToken.None, transaction, ("$id", issuanceId)), CultureInfo.InvariantCulture), CancellationToken.None);
        }
        return new AttemptCredentialReceipt(issuanceId, status, deletion ?? "host-receipt-pending", UtcNow);
    }

    public async Task<AttemptCredentialReceipt> RecordAttemptCredentialDeletionAsync(
        AttemptCredentialDeletionRequest request, CancellationToken ct)
    {
        RequireWritable();
        if (request.DeletionStatus is not ("container-tmpfs-removed" or "windows-file-deleted"))
            throw new ArgumentException("A verified credential deletion status is required.");
        var identity = request.Identity;
        var changed = 0;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            changed = await ExecuteAsync(connection, """
                UPDATE attempt_credential_issuances SET deletion_status = $status
                 WHERE issuance_id = $id AND run_id = $run AND lease_id = $lease
                   AND fence = $fence AND epoch = $epoch AND host_id = $host
                   AND role = $role AND subject_id = $subject AND revoked_at IS NOT NULL;
                """, ct, transaction, ("$status", request.DeletionStatus),
                ("$id", request.IssuanceId), ("$run", identity.AttemptId),
                ("$lease", identity.LeaseId), ("$fence", identity.Fence),
                ("$epoch", identity.Epoch), ("$host", identity.HostId),
                ("$role", identity.Role), ("$subject", identity.SubjectId));
        }, ct);
        if (changed != 1)
            throw new TaskServerConflictException("deletion-receipt-refused", "Credential was not revoked for this attempt identity.");
        return new AttemptCredentialReceipt(request.IssuanceId, "revocation-recorded", request.DeletionStatus, UtcNow);
    }

    /// <summary>
    /// SM-11: revoke every attempt credential whose attempt has finished, even
    /// when its host never tore down: a released, completed, fenced or revoked
    /// lease (or a lease that no longer exists) ends the token at the issuer
    /// and deletes its root copy. The host's later teardown receives the
    /// recorded receipt. Process-unknown attempts keep their token; they may
    /// still be re-adopted and their token expires within the one-hour backstop.
    /// </summary>
    public async Task<int> RevokeFinishedAttemptCredentialsAsync(
        IRepositoryTokenIssuer issuer, IAttemptRootSecretStore roots, CancellationToken ct)
    {
        RequireWritable();
        var finished = new List<string>();
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            await using (var command = Command(connection, """
                SELECT i.issuance_id
                  FROM attempt_credential_issuances i
                  LEFT JOIN leases l ON l.run_id = i.run_id AND l.lease_id = i.lease_id
                 WHERE (i.revoked_at IS NULL
                        AND (l.run_id IS NULL OR l.status NOT IN ('active', 'process-unknown')))
                    OR (i.revoked_at IS NOT NULL
                        AND (i.revocation_status IS NULL
                             OR i.revocation_status IN ('revocation-pending', 'explicit-revocation-pending')
                             OR i.revocation_status LIKE '%-root-delete-pending'
                             OR i.deletion_status = 'root-delete-pending'))
                 ORDER BY i.rowid;
                """, transaction))
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) finished.Add(reader.GetString(0));
            foreach (var issuance in finished)
                await ExecuteAsync(connection, """
                    UPDATE attempt_credential_issuances
                       SET revoked_at = $now, revocation_status = 'revocation-pending'
                     WHERE issuance_id = $id AND revoked_at IS NULL;
                    """, ct, transaction, ("$now", Iso(UtcNow)), ("$id", issuance));
        }, ct);
        var failures = new List<Exception>();
        foreach (var issuance in finished)
        {
            try { await ResumeAttemptCredentialCleanupAsync(issuance, issuer, roots); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failures.Add(new InvalidOperationException(
                    $"Attempt credential cleanup remains pending for issuance '{issuance}'.", ex));
            }
        }
        if (failures.Count > 0)
            throw new AggregateException("Attempt credential cleanup remains pending; retrying next sweep.", failures);
        return finished.Count;
    }

    public async Task<AttemptCredentialMaterial> RenewAttemptCredentialAsync(
        AttemptCredentialIdentity identity, string issuanceId, IRepositoryTokenIssuer issuer,
        IAttemptRootSecretStore roots, CancellationToken ct)
    {
        RequireCredentialCanary();
        string repositoryId = "", repositoryUrl = "";
        DateTime previousLeaseExpiry = default;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            (repositoryId, repositoryUrl) = await ValidateCredentialIdentityAsync(connection, transaction, identity, ct);
            var old = Convert.ToString(await ScalarAsync(connection, """
                SELECT lease_expiry_at FROM attempt_credential_issuances
                 WHERE issuance_id = $id AND run_id = $run AND lease_id = $lease
                   AND fence = $fence AND epoch = $epoch AND host_id = $host
                   AND role = $role AND subject_id = $subject AND repository_id = $repository
                   AND issued_at IS NOT NULL AND revoked_at IS NULL;
                """, ct, transaction, ("$id", issuanceId), ("$run", identity.AttemptId),
                ("$lease", identity.LeaseId), ("$fence", identity.Fence), ("$epoch", identity.Epoch),
                ("$host", identity.HostId), ("$role", identity.Role),
                ("$subject", identity.SubjectId), ("$repository", repositoryId)), CultureInfo.InvariantCulture);
            if (old is null)
                throw new TaskServerConflictException("credential-not-issued", "Attempt credential is not active.");
            previousLeaseExpiry = Parse(old);
            var lease = await ReadLeaseAsync(connection, transaction, identity.AttemptId, ct);
            if (lease!.ExpiresAt <= previousLeaseExpiry)
                throw new TaskServerConflictException("lease-not-renewed", "Renew the attempt lease before refreshing the credential.");
        }, ct);
        var token = await issuer.IssueReadAsync(repositoryId, repositoryUrl, ct);
        string? oldToken = null, displacedToken = null;
        var nextSlot = 0;
        var leaseExpiry = "";
        try
        {
            if (token.ExpiresAtUtc > UtcNow.AddHours(1))
                throw new InvalidDataException("Issuer expiry exceeds the one-hour backstop.");
            await InWriteTransactionAsync(async (connection, transaction) =>
            {
                if (await ValidateCredentialIdentityAsync(connection, transaction, identity, ct) != (repositoryId, repositoryUrl))
                    throw new TaskServerConflictException("credential-repository-mismatch", "The registered repository changed during renewal.");
                leaseExpiry = Iso((await ReadLeaseAsync(connection, transaction, identity.AttemptId, ct))!.ExpiresAt);
                var selectedSlot = await ScalarAsync(connection, """
                    UPDATE attempt_credential_issuances
                       SET issued_at = $now, expires_at = $expires, lease_expiry_at = $leaseExpiry,
                           root_slot = 1 - root_slot
                     WHERE issuance_id = $id AND revoked_at IS NULL AND lease_expiry_at = $previous
                    RETURNING root_slot;
                    """, ct, transaction, ("$now", Iso(UtcNow)),
                    ("$expires", Iso(token.ExpiresAtUtc)), ("$leaseExpiry", leaseExpiry),
                    ("$id", issuanceId), ("$previous", Iso(previousLeaseExpiry)));
                if (selectedSlot is null)
                    throw new TaskServerConflictException("credential-renewal-race", "Another renewal changed this issuance.");
                nextSlot = Convert.ToInt32(selectedSlot, CultureInfo.InvariantCulture);
                // Stage in the inactive root. SQLite selects it only on commit, so a rollback
                // or restart before commit leaves the previous root available for use and cleanup.
                var nextRoot = IssuedRootName(issuanceId, nextSlot);
                oldToken = await roots.ReadAsync(IssuedRootName(issuanceId, 1 - nextSlot), ct);
                displacedToken = await roots.ReadAsync(nextRoot, ct);
                await roots.WriteAsync(nextRoot, token.Value, ct);
            }, ct);
        }
        catch
        {
            await TryRevokeTokenAsync(token.Value, issuer);
            throw;
        }

        if (displacedToken is not null && displacedToken != oldToken)
            await TryRevokeTokenAsync(displacedToken, issuer);
        if (oldToken is not null && await TryRevokeTokenAsync(oldToken, issuer))
        {
            try
            {
                await InWriteTransactionAsync(async (connection, transaction) =>
                {
                    // The next renewal or teardown may already own this slot.
                    if (await ScalarAsync(connection, """
                        SELECT 1 FROM attempt_credential_issuances
                         WHERE issuance_id = $id AND root_slot = $slot AND lease_expiry_at = $leaseExpiry
                           AND revoked_at IS NULL;
                        """, CancellationToken.None, transaction, ("$id", issuanceId),
                        ("$slot", nextSlot), ("$leaseExpiry", leaseExpiry)) is not null)
                    {
                        var retiredRoot = IssuedRootName(issuanceId, 1 - nextSlot);
                        if (await roots.ReadAsync(retiredRoot, CancellationToken.None) == oldToken)
                            await roots.DeleteAsync(retiredRoot, CancellationToken.None);
                    }
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The committed token can be delivered. Teardown can retry both root deletions.
                _logger?.LogWarning("Retired attempt credential root cleanup pending for {IssuanceId}: {ErrorType}",
                    issuanceId, ex.GetType().Name);
            }
        }
        return new AttemptCredentialMaterial(issuanceId, token.Value, repositoryId, token.ExpiresAtUtc, identity.StorageMode);
    }

    private static async Task<bool> TryRevokeTokenAsync(string token, IRepositoryTokenIssuer issuer)
    {
        try { return await issuer.RevokeAsync(token, CancellationToken.None); }
        catch (Exception) { return false; /* The issuer's one-hour expiry bounds an unavailable revoke. */ }
    }
}
