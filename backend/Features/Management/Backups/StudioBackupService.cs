using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using AgentStudio.Registry;
using AgentStudio.Operations.Contracts;
using AgentStudio.Secrets;
using AgentStudio.Security;

namespace AgentStudio.Management;

public sealed record BackupWarning(string Code, string Severity, string Message);

public sealed record BackupRetentionResult(int Matched, int Removed, int Keep, int Retained, string? VerifiedFallbackId)
{
    public string RetentionSummary
        => $"Retention keeps {Retained} local {(Retained == 1 ? "archive" : "archives")}"
           + (VerifiedFallbackId is null
               ? $" within the requested count of {Keep}."
               : $", including restore-verified fallback {VerifiedFallbackId} outside the requested count of {Keep}.");
}

public sealed record BackupOverviewItem(
    string Id, string CreatedAt, long SizeBytes, string Sha256, int FileCount,
    string Verification, string OffHost, int UnsettledFiles);

/// <summary>
/// The last restore verification. <c>Proved</c> and <c>NotProved</c> state the
/// scope of a verified run (AGT-3734): it restores with the key on this host
/// and does not clone from the origins or check the escrowed key copies.
/// </summary>
public sealed record BackupVerificationOverview(
    string At, string? BackupId, string Outcome, string? Detail,
    IReadOnlyList<string>? Proved = null, IReadOnlyList<string>? NotProved = null);

public sealed record BackupOffHostOverview(
    string Kind, string? Target, string State, string? LastUploadedId, string? LastUploadedAt, string? LastError,
    BackupOffHostListing? Listing = null);

/// <summary>An archive at the off-host target that the local catalog does not know.</summary>
public sealed record BackupOffHostArchive(string Id, string FileName, long SizeBytes, string ModifiedAt);

/// <summary>
/// What the off-host target holds (AGT-3734). <c>State</c> is <c>listed</c>,
/// <c>not-listable</c> (the host may only write there), <c>unreachable</c> or
/// <c>not-configured</c>. <c>NotInCatalog</c> are archives this host's catalog
/// does not know, for example those of a lost host before a restore.
/// </summary>
public sealed record BackupOffHostListing(
    string State, string? Detail, int ArchiveCount, IReadOnlyList<BackupOffHostArchive> NotInCatalog);

/// <summary>
/// Backup state for the Operations page and operator agents
/// (<c>GET /api/v1/management/backups</c>). <c>State</c> is <c>ok</c>,
/// <c>warning</c>, <c>failing</c>, <c>not-configured</c> or <c>disabled</c>.
/// </summary>
public sealed record BackupOverview(
    string State,
    bool Configured,
    bool Running,
    string? KeyId,
    string? SecretKeyId,
    double IntervalHours,
    double VerifyIntervalHours,
    double StaleAfterHours,
    int RetentionCount,
    string? NextBackupAt,
    BackupOverviewItem? LastGood,
    double? LastGoodAgeHours,
    bool Stale,
    BackupRunRecord? LastRun,
    BackupVerificationOverview? LastVerification,
    BackupOffHostOverview OffHost,
    IReadOnlyList<BackupWarning> Warnings,
    IReadOnlyList<BackupOverviewItem> Backups,
    string GeneratedAt,
    BackupRestoreReceipt? LastRestore = null,
    OperationsRecoveryDocument? OperationsRecovery = null);

/// <summary>
/// Installation backups (AGT-3574): creates consistent encrypted archives,
/// applies retention, verifies the newest archive by restoring it into an
/// isolated staging host, and copies every archive to the off-host target.
/// Local archive mutations run one at a time; off-host transfers use a separate gate. The management commands
/// <c>backup-create</c>, <c>restore-verify</c>, <c>backup-retention</c> and
/// <c>backup-upload</c> and the <see cref="BackupHostedService"/> schedule all
/// go through here. Each create, upload, verification and retention writes a
/// <see cref="BackupAudit"/> record to the control plane audit chain with the
/// actor of its trigger and the outcome (AGT-3737).
/// </summary>
public sealed class StudioBackupService
{
    /// <summary>How long the overview waits for an off-host target listing.</summary>
    public static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(5);

    private readonly IConfiguration _configuration;
    private readonly BackupWritePause _pause;
    private readonly IKeyEncryptionKeySource? _secretKey;
    private readonly ProjectRegistry? _projects;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioBackupService>? _logger;
    private readonly Func<BackupOptions, IBackupTarget?> _targets;
    private readonly ControlPlaneAuditLog? _audit;
    private readonly SemaphoreSlim _run = new(1, 1);
    private readonly SemaphoreSlim _upload = new(1, 1);
    private readonly object _readAuditLock = new();
    private readonly Dictionary<(string Actor, string Operation, string? Target, string Outcome), DateTimeOffset> _recentReads = new();
    public static readonly TimeSpan ReadAuditWindow = TimeSpan.FromMinutes(1);

    public StudioBackupService(
        IConfiguration configuration,
        BackupWritePause pause,
        TimeProvider clock,
        IKeyEncryptionKeySource? secretKey = null,
        ProjectRegistry? projects = null,
        ILogger<StudioBackupService>? logger = null,
        IHttpClientFactory? http = null,
        Func<BackupOptions, IBackupTarget?>? targets = null,
        ControlPlaneAuditLog? audit = null)
    {
        _audit = audit;
        _configuration = configuration;
        _pause = pause;
        _clock = clock;
        _secretKey = secretKey;
        _projects = projects;
        _logger = logger;
        var processes = new BackupProcessRunner();
        _targets = targets ?? (options => BackupTargets.Create(options.Target,
            () => http?.CreateClient("studio-backup-target") ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            processes, clock));
    }

    /// <summary>Test hook: runs after each captured file, inside the write hold.</summary>
    internal Action<string>? AfterCapture { get; set; }

    /// <summary>Test hook: registered task storage paths without a project registry.</summary>
    internal Func<IReadOnlyList<string>>? StorageLocations { get; set; }

    public BackupOptions Options => BackupOptions.From(_configuration);

    public bool IsRunning => _run.CurrentCount == 0 || _upload.CurrentCount == 0;

    /// <summary>How long a held mutation waits for a backup's read phase; read per request, so kept cheap.</summary>
    public TimeSpan MaxRequestHold
        => TimeSpan.FromSeconds(Math.Clamp(_configuration.GetValue("Backup:MaxRequestHoldSeconds", 60), 0, 600));

    public IReadOnlyList<BackupRecord> List() => new BackupCatalog(Options.Directory).List();

    /// <summary>Reads the authenticated content list of one local archive for the management UI.</summary>
    public BackupContents? ReadContents(string id)
    {
        var options = Options;
        var catalog = new BackupCatalog(options.Directory);
        if (catalog.Find(id) is null) return null;
        if (options.KeyFile is null)
            throw new BackupException("backup-key-missing", "The backup key is not configured.");
        using var stream = File.OpenRead(catalog.ArchivePath(id));
        return BackupArchive.Read(stream, BackupKey.Load(options.KeyFile), null, null, null).Contents;
    }

    public async Task<BackupRecord> CreateAsync(string trigger, CancellationToken cancellationToken)
    {
        await _run.WaitAsync(cancellationToken).ConfigureAwait(false);
        BackupRecord record;
        try { record = await CreateLockedAsync(trigger, cancellationToken).ConfigureAwait(false); }
        finally { _run.Release(); }
        if (record.Upload?.State != "pending") return record;
        await _upload.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var options = Options;
            var target = _targets(options);
            if (target is null) return record;
            var catalog = new BackupCatalog(options.Directory);
            var current = catalog.Find(record.Id);
            if (current is null || UploadForTarget(current, target.Kind, target.Description)?.State == "uploaded")
                return current ?? record;
            return await UploadOneLockedAsync(catalog, current, target, trigger, cancellationToken).ConfigureAwait(false);
        }
        finally { _upload.Release(); }
    }

    public async Task<BackupVerificationRecord> VerifyAsync(string? backupId, string trigger, CancellationToken cancellationToken)
    {
        await _run.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => VerifyLocked(backupId, trigger), cancellationToken).ConfigureAwait(false); }
        finally { _run.Release(); }
    }

    public async Task<int> UploadPendingAsync(bool force, string trigger, CancellationToken cancellationToken)
    {
        await _upload.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await UploadLockedAsync(force, trigger, cancellationToken).ConfigureAwait(false); }
        finally { _upload.Release(); }
    }

    internal int CountPendingUploads(BackupOffHostOverview target)
        => List().Count(record => UploadForTarget(record, target.Kind, target.Target)?.State != "uploaded");

    /// <summary>Keeps the newest local archives and, if needed, one extra restore-verified archive.</summary>
    public BackupRetentionResult ApplyRetention(int? keep, bool dryRun, string trigger)
    {
        var options = Options;
        var count = Math.Clamp(keep ?? options.RetentionCount, 1, 500);
        var catalog = new BackupCatalog(options.Directory);
        if (dryRun) return RetainLocalArchives(catalog, count, options.RetentionCount, trigger, dryRun: true);
        _run.Wait();
        try { return RetainLocalArchives(catalog, count, options.RetentionCount, trigger); }
        finally { _run.Release(); }
    }

    private BackupRetentionResult RetainLocalArchives(BackupCatalog catalog, int keep, int configured, string trigger,
        bool dryRun = false, bool afterCapture = false)
    {
        var records = catalog.List();
        var newestVerified = records.FirstOrDefault(record => record.Verification?.Outcome == "verified");
        var fallbackId = newestVerified is not null && !records.Take(keep).Any(record => record.Id == newestVerified.Id)
            ? newestVerified.Id
            : null;
        var surplus = records.Skip(keep).Where(record => record.Id != fallbackId).ToArray();
        var result = new BackupRetentionResult(surplus.Length, 0, keep, records.Count - surplus.Length, fallbackId);
        if (dryRun || (afterCapture && surplus.Length == 0)) return result;

        try
        {
            foreach (var record in surplus) catalog.Delete(record.Id);
            if (records.Count > 0)
                catalog.WriteState(catalog.ReadState() with { LastRetentionAt = _clock.GetUtcNow().ToString("O") });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Audit(BackupAudit.Record(trigger, BackupAudit.Retention, BackupAudit.Failed, null, ex.Message,
                new { keep, configured }));
            throw;
        }

        Audit(BackupAudit.Record(trigger, BackupAudit.Retention, BackupAudit.Succeeded, null,
            $"Removed {surplus.Length} local {(surplus.Length == 1 ? "archive" : "archives")}. {result.RetentionSummary}",
            new { keep, configured, removed = surplus.Select(record => record.Id).ToArray(), verifiedFallbackId = fallbackId }));
        return result with { Removed = surplus.Length };
    }

    /// <summary>One scheduler tick: back up when due, retry pending uploads, verify when due.</summary>
    public async Task RunDueAsync(CancellationToken cancellationToken)
    {
        var options = Options;
        // A configured but missing key is reported by the overview; retrying every tick adds nothing.
        if (!options.Configured || !File.Exists(options.KeyFile)) return;
        var catalog = new BackupCatalog(options.Directory);
        if (BackupSchedulePolicy.BackupDue(_clock.GetUtcNow(), options, catalog.ReadState(), catalog.List().FirstOrDefault()))
        {
            try { await CreateAsync(BackupAudit.Schedule, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogError("backup-scheduled-run-failed {Reason}", ex.Message);
            }
        }
        try { await UploadPendingAsync(force: false, BackupAudit.Schedule, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogError("backup-upload-failed {Reason}", ex.Message);
        }
        if (BackupSchedulePolicy.VerifyDue(_clock.GetUtcNow(), options, catalog.ReadState(), NewestGood(catalog.List())))
        {
            try { await VerifyAsync(null, BackupAudit.Schedule, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogError("backup-scheduled-verification-failed {Reason}", ex.Message);
            }
        }
    }

    internal (BackupAssuranceEvidence Assurance, DateTime? LastUploadUtc, DateTime? LastLocalVerificationUtc,
        double StaleAfterHours) ReadAssurance()
    {
        var options = Options;
        var records = new BackupCatalog(options.Directory).List();
        return (BackupAssurance.Read(_configuration["Backup:AssuranceReceipts"]),
            records.Where(row => row.Upload?.State == "uploaded")
                .Select(row => AssuranceTimestamp(row.Upload!.UploadedAt)).Max(),
            records.Where(row => row.Verification?.Outcome == "verified")
                .Select(row => AssuranceTimestamp(row.Verification!.At)).Max(),
            options.StaleAfter.TotalHours);
    }

    private static DateTime? AssuranceTimestamp(string? value)
        => DateTimeOffset.TryParse(value, out var at) ? at.UtcDateTime : null;

    public BackupOverview Overview()
    {
        var options = Options;
        var now = _clock.GetUtcNow();
        var catalog = new BackupCatalog(options.Directory);
        var records = catalog.List();
        var state = catalog.ReadState();
        IBackupTarget? target = null;
        string? targetProblem = null;
        try { target = _targets(options); }
        catch (BackupException ex) { targetProblem = ex.Message; }

        var newestGood = NewestGood(records);
        var targetKind = target?.Kind ?? options.Target.Kind;
        var targetDescription = target?.Description;
        var lastGood = newestGood is null ? null : Item(newestGood, targetKind, targetDescription);
        double? ageHours = newestGood is null ? null
            : Math.Round((now - BackupSchedulePolicy.Parse(newestGood.CreatedAt)).TotalHours, 2);
        var stale = options.Configured && (newestGood is null
            ? state.LastRun is not null
            : now - BackupSchedulePolicy.Parse(newestGood.CreatedAt) > options.StaleAfter);
        var lastUploaded = records.FirstOrDefault(record => UploadForTarget(record, targetKind, targetDescription)?.State == "uploaded");
        var newestUpload = UploadForTarget(newestGood, targetKind, targetDescription);
        var offHostState = target is null ? targetProblem is null ? "not-configured" : "invalid"
            : newestGood is null ? "idle"
            : newestUpload?.State switch
            {
                "uploaded" => "current",
                "failed" => "failed",
                _ => "pending",
            };
        var offHost = new BackupOffHostOverview(
            targetKind, targetDescription, offHostState,
            lastUploaded?.Id, lastUploaded?.Upload?.UploadedAt,
            targetProblem ?? newestUpload?.Error,
            Listing(target, targetProblem, records));
        var lastRestore = options.Sources.FirstOrDefault(source => source.Name == "workspace") is { } workspace
            ? BackupRestoreReceipts.Latest(workspace.Path)
            : null;
        OperationsRecoveryDocument? operationsRecovery = null;
        var operationsSource = options.Sources.FirstOrDefault(source => source.Name == "operations");
        if (operationsSource is not null)
        {
            var path = Path.Combine(operationsSource.Path, "data", "recovery.json");
            if (File.Exists(path))
            {
                try { operationsRecovery = System.Text.Json.JsonSerializer.Deserialize<OperationsRecoveryDocument>(
                    File.ReadAllText(path), OperationsProtocol.Json); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                { _logger?.LogError(ex, "Operations recovery state could not be read"); }
            }
        }

        var warnings = new List<BackupWarning>();
        if (operationsRecovery?.Items.Count(item => !item.Complete) is > 0)
            warnings.Add(new("operations-recovery-pending", "danger",
                "Operations recovery checks remain. Commands are blocked until re-enrolment and revocation checks finish."));
        if (HostCertificateAuthority.FingerprintWarning(_configuration) is { } caWarning)
            warnings.Add(new("host-ca-mismatch", "danger", caWarning));
        if (!options.Enabled)
            warnings.Add(new("backup-disabled", "warning", "Scheduled backups are switched off (Backup:Enabled is false)."));
        else if (!options.Configured)
            warnings.Add(new("backup-not-configured", "warning",
                "Backups are off: no backup key is configured (Backup:KeyFile). See the backup runbook."));
        if (options.Configured && !File.Exists(options.KeyFile))
            warnings.Add(new("backup-key-missing", "danger",
                "The backup key file is missing, so no backup can be made. Create it as the backup runbook describes."));
        if (options.Configured)
        {
            if (newestGood is null)
                warnings.Add(new("backup-missing", state.LastRun is null ? "warning" : "danger",
                    lastRestore is null
                        ? "No good backup exists yet."
                        : $"No good backup exists on this host since the restore of {lastRestore.BackupId}."));
            else if (stale)
                warnings.Add(new("backup-stale", "danger",
                    $"The newest good backup is {ageHours:0.#} hours old; the threshold is {options.StaleAfter.TotalHours:0.#} hours."));
            if (newestGood?.Consistency.Unreadable is { Count: > 0 } unreadable)
                warnings.Add(new("backup-files-unreadable", "warning", UnreadableWarning(unreadable)));
            if (state.LastRun is { Outcome: "failed" } failed)
                warnings.Add(new("backup-failed", "danger", $"The last backup run failed: {failed.Error}"));
            if (state.LastVerification is { Outcome: "failed" } failedVerification)
                warnings.Add(new("verification-failed", "danger", $"The last restore verification failed: {failedVerification.Error}"));
            else if (newestGood is not null
                     && now - BackupSchedulePolicy.Parse(newestGood.CreatedAt) > TimeSpan.FromHours(1)
                     && (state.LastVerification is null
                         || now - BackupSchedulePolicy.Parse(state.LastVerification.At) > options.VerifyInterval * 2))
                warnings.Add(new("verification-overdue", "warning", "No restore verification ran within two verification intervals."));
            switch (offHostState)
            {
                case "not-configured":
                    warnings.Add(new("offhost-not-configured", "warning",
                        "No off-host target is configured: backups stay on this host only."));
                    break;
                case "invalid":
                    warnings.Add(new("offhost-invalid", "danger", $"The off-host target is misconfigured: {targetProblem}"));
                    break;
                case "failed":
                    warnings.Add(new("offhost-failed", "danger", $"The off-host copy failed: {newestUpload?.Error}"));
                    break;
                case "pending" when newestGood is not null
                                    && now - BackupSchedulePolicy.Parse(newestGood.CreatedAt) > TimeSpan.FromHours(1):
                    warnings.Add(new("offhost-pending", "warning", "The newest backup has not reached the off-host target yet."));
                    break;
            }
        }
        var overall = !options.Enabled ? "disabled"
            : !options.Configured ? "not-configured"
            : warnings.Any(warning => warning.Severity == "danger") ? "failing"
            : warnings.Count > 0 ? "warning"
            : "ok";
        BackupVerificationOverview? verification = state.LastVerification is { } last
            ? last.Outcome == "verified"
                ? new(last.At, last.BackupId, last.Outcome, last.Error,
                    VerificationProved(last.BackupId, records.FirstOrDefault(record => record.Id == last.BackupId)?.KeyId),
                    VerificationNotProved)
                : new(last.At, last.BackupId, last.Outcome, last.Error)
            : null;
        return new BackupOverview(
            overall, options.Configured, IsRunning, SafeKeyId(options), SecretKeyId(),
            options.Interval.TotalHours, options.VerifyInterval.TotalHours, options.StaleAfter.TotalHours,
            options.RetentionCount,
            BackupSchedulePolicy.NextBackupAt(options, state, records.FirstOrDefault()) is { } next
                ? (next < now ? now : next).ToString("O") : null,
            lastGood, ageHours, stale, state.LastRun, verification, offHost, warnings,
            records.Take(20).Select(record => Item(record, targetKind, targetDescription)).ToArray(),
            now.ToString("O"), lastRestore, operationsRecovery);
    }

    /// <summary>What a verified restore verification does not show; the runbook's periodic owner check covers the keys.</summary>
    public static readonly IReadOnlyList<string> VerificationNotProved =
    [
        "Project checkouts were not cloned from their origins; a real restore needs read access to every remote.",
        "The owner's escrowed copies of the backup key and the secret store key were not checked; "
        + "compare their fingerprints with backup-key.sh id and secret-key.sh id.",
    ];

    public static IReadOnlyList<string> VerificationProved(string? backupId, string? keyId) =>
    [
        $"The archive {backupId ?? "(unknown)"} matches the checksum recorded when it was made.",
        keyId is null
            ? "The backup key on this host opens and authenticates it."
            : $"The backup key on this host (fingerprint {keyId}) opens and authenticates it.",
        "Every restored file matches its recorded SHA-256 hash in an empty staging folder.",
        "Every restored Git repository passes git fsck --connectivity-only.",
    ];

    private static BackupOffHostListing Listing(IBackupTarget? target, string? targetProblem, IReadOnlyList<BackupRecord> records)
    {
        if (target is null)
            return new("not-configured", targetProblem ?? "No off-host target is configured.", 0, []);
        IReadOnlyList<BackupTargetFile>? files;
        try
        {
            // A hung network mount must not hang the Operations page.
            var listing = Task.Run(target.ListArchives);
            if (!listing.Wait(ListTimeout))
                return new("unreachable", $"The off-host target did not answer within {ListTimeout.TotalSeconds:0} seconds.", 0, []);
            files = listing.Result;
        }
        catch (AggregateException ex) when (ex.InnerException is BackupException or IOException or UnauthorizedAccessException)
        {
            return new("unreachable", ex.InnerException!.Message, 0, []);
        }
        if (files is null)
            return new("not-listable",
                $"This host may only write to the {target.Kind} target, so it cannot list the archives there. "
                + "List them at the target with an account that may read it.", 0, []);
        var known = records.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        var unknown = files
            .Select(file => new BackupOffHostArchive(file.Name[..^BackupCatalog.ArchiveSuffix.Length], file.Name, file.SizeBytes, file.ModifiedAt))
            .Where(archive => !known.Contains(archive.Id))
            .ToArray();
        return new("listed", null, files.Count, unknown);
    }

    private async Task<BackupRecord> CreateLockedAsync(string trigger, CancellationToken cancellationToken)
    {
        var options = Options;
        var catalog = new BackupCatalog(options.Directory);
        var started = _clock.GetUtcNow();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var id = BackupCatalog.IdPrefix + started.UtcDateTime.ToString(BackupCatalog.IdDateFormat, CultureInfo.InvariantCulture)
                 + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(BackupCatalog.IdNonceBytes));
        try
        {
            if (!options.Enabled) throw new BackupException("backup-disabled", "Backups are switched off (Backup:Enabled is false).");
            if (!options.Configured)
                throw new BackupException("backup-not-configured", "No backup key is configured (Backup:KeyFile).");
            Validate(options);
            var key = BackupKey.Load(options.KeyFile!);
            var secretKeyId = SecretKeyId();
            var fingerprints = new List<Func<byte[], bool>> { material => BackupKey.Fingerprint(material) == key.Id };
            if (secretKeyId is not null)
                fingerprints.Add(material => new KeyEncryptionKey(material, "backup-probe").Id == secretKeyId);
            var storage = StorageLocations?.Invoke() ?? _projects?.List().Select(project => project.StorageLocation)
                .OfType<string>().Where(path => path.Length > 0).ToArray() ?? [];
            var securityRoot = Path.Combine(options.Sources.Single(source => source.Name == BackupOptions.WorkspaceSource).Path, ".security");
            var backupEscrow = ReadEscrow("backup-key-metadata.json", key.Id);
            var secretEscrow = secretKeyId is null ? null : ReadEscrow("secret-key-metadata.json", secretKeyId);
            var request = new BackupCollectRequest(id, started, options, key, secretKeyId, fingerprints, storage,
                StudioVersion(), backupEscrow, secretEscrow);

            DateTimeOffset? ReadEscrow(string file, string fingerprint)
            {
                var metadata = new AgentStudio.TaskServer.RootKeys.RootKeyMetadata(Path.Combine(securityRoot, file));
                try { return metadata.Confirmation(fingerprint, metadata.GenerationAt(fingerprint)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    _logger?.LogWarning("backup-escrow-metadata-unavailable {FailureType}", ex.GetType().Name);
                    return null;
                }
            }
            var collector = new BackupCollector(catalog, _pause) { AfterCapture = AfterCapture };
            var record = await Task.Run(() => collector.CreateAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
            IBackupTarget? target = null;
            try { target = _targets(options); }
            catch (BackupException ex)
            {
                _logger?.LogError("backup-target-invalid {Reason}", ex.Message);
                record = record with { Upload = new BackupUploadRecord(options.Target.Kind, "failed", null,
                    _clock.GetUtcNow().ToString("O"), ex.Message, 0) };
                catalog.Save(record);
            }
            if (target is not null)
            {
                record = record with { Upload = new BackupUploadRecord(target.Description, "pending", null, null, null, 0) };
                catalog.Save(record);
            }
            catalog.WriteState(catalog.ReadState() with
            {
                LastRun = new BackupRunRecord(started.ToString("O"), trigger, "succeeded", id, null, watch.ElapsedMilliseconds),
            });
            _logger?.LogInformation("backup-created {BackupId} {SizeBytes} {Files}", record.Id, record.SizeBytes, record.FileCount);
            if (record.Consistency.Unreadable is { Count: > 0 } unreadable)
                _logger?.LogWarning("backup-files-unreadable {BackupId} {Count} {Paths}", record.Id, unreadable.Count,
                    string.Join(", ", unreadable.Select(entry => entry.Path)));
            Audit(BackupAudit.Record(trigger, BackupAudit.Create, BackupAudit.Succeeded, record.Id,
                $"Created encrypted backup {record.Id} ({record.FileCount} files, {record.SizeBytes} bytes).",
                new { record.FileCount, record.SizeBytes, record.Sha256, durationMilliseconds = watch.ElapsedMilliseconds }));
            RetainLocalArchives(catalog, options.RetentionCount, options.RetentionCount, trigger, afterCapture: true);
            return record;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A file system failure (staging or backup directory not writable, disk full) fails the
            // run as a BackupException naming the path, so callers report it instead of an HTTP 500.
            var failure = ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                ? new BackupException("backup-io-failed", $"The backup could not read or write a file: {ex.Message}")
                : ex;
            try
            {
                catalog.WriteState(catalog.ReadState() with
                {
                    LastRun = new BackupRunRecord(started.ToString("O"), trigger, "failed", null, failure.Message, watch.ElapsedMilliseconds),
                });
            }
            catch (Exception stateFailure) when (stateFailure is IOException or UnauthorizedAccessException)
            {
                _logger?.LogError("backup-state-write-failed {Reason}", stateFailure.Message);
            }
            Audit(BackupAudit.Record(trigger, BackupAudit.Create, BackupAudit.Failed, id, failure.Message,
                new { code = (failure as BackupException)?.Code, durationMilliseconds = watch.ElapsedMilliseconds }));
            if (!ReferenceEquals(failure, ex)) throw failure;
            throw;
        }
    }

    private BackupVerificationRecord VerifyLocked(string? backupId, string trigger)
    {
        var options = Options;
        var catalog = new BackupCatalog(options.Directory);
        var records = catalog.List();
        var record = backupId is { Length: > 0 }
            ? records.FirstOrDefault(item => item.Id == backupId)
            : NewestGood(records);
        if (record is null)
        {
            var missing = new BackupException("backup-not-found",
                backupId is { Length: > 0 } ? $"Backup {backupId} does not exist." : "No backup exists to verify.");
            Audit(BackupAudit.Record(trigger, BackupAudit.Verify, BackupAudit.Failed, backupId, missing.Message,
                new { code = missing.Code }));
            throw missing;
        }
        var started = _clock.GetUtcNow();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var staging = Path.Combine(catalog.StagingDirectory, "restore-" + record.Id);
        BackupVerificationRecord verification;
        try
        {
            if (!options.Configured) throw new BackupException("backup-not-configured", "No backup key is configured (Backup:KeyFile).");
            var key = BackupKey.Load(options.KeyFile!);
            var archive = catalog.ArchivePath(record.Id);
            string actual;
            using (var stream = File.OpenRead(archive)) actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (!string.Equals(actual, record.Sha256, StringComparison.Ordinal))
                throw new BackupException("backup-checksum-mismatch", "The archive no longer matches the checksum recorded at creation.");
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            OwnerOnlyAccess.CreateDirectory(catalog.StagingDirectory);
            var result = BackupRestore.Restore(archive, key,
                new BackupRestorePlan(new Dictionary<string, string>(), CloneCheckouts: false, EverySourceUnder: staging));
            foreach (var required in options.Sources.Where(source => !source.Optional))
                if (!result.Manifest.Sources.Any(source => source.Name == required.Name && source.Present))
                    throw new BackupException("backup-restore-incomplete",
                        $"Required source {required.Name} is absent from the archive manifest.");
            foreach (var source in result.Manifest.Sources.Where(source => source.Present))
            {
                var root = Path.Combine(staging, source.Name);
                if (!Directory.Exists(root))
                    throw new BackupException("backup-restore-incomplete",
                        $"Declared source {source.Name} was not restored from the archive.");
                if (source.Name != "operations") continue;
                foreach (var relative in BackupCollector.OperationsRequired)
                    if (!File.Exists(Path.Combine(root, relative)))
                        throw new BackupException("backup-restore-incomplete",
                            $"Required Operations member operations/{relative} was not restored from the archive.");
            }
            var expected = result.Contents.Files.Count(file => !file.Path.StartsWith(BackupArchive.BundlePrefix, StringComparison.Ordinal));
            if (result.FilesRestored != expected)
                throw new BackupException("backup-restore-incomplete", $"Restored {result.FilesRestored} of {expected} files.");
            foreach (var head in result.Contents.Files.Where(file => file.Path.EndsWith("/.git/HEAD", StringComparison.Ordinal)))
            {
                var repository = Path.Combine(staging, head.Path[..^"/.git/HEAD".Length].Replace('/', Path.DirectorySeparatorChar));
                var checkedRepository = BackupCheckouts.Git(repository, ["fsck", "--connectivity-only", "--no-reflogs"]);
                if (!checkedRepository.Success)
                    throw new BackupException("backup-git-invalid",
                        $"Restored repository {head.Path} failed git fsck: {checkedRepository.StandardError.Trim()}");
            }
            verification = new BackupVerificationRecord(started.ToString("O"), "verified",
                $"Restored {result.FilesRestored} files and {result.Manifest.Checkouts.Count} checkout records into an empty staging host "
                + $"with the backup key on this host ({key.Id}); every hash matched and Git connectivity passed. Checkouts were not cloned from their origins "
                + "and the escrowed key copies were not checked.",
                result.FilesRestored);
        }
        catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException
                                       or InvalidDataException or System.Text.Json.JsonException or FormatException)
        {
            verification = new BackupVerificationRecord(started.ToString("O"), "failed", ex.Message, 0);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        catalog.Save(record with { Verification = verification });
        catalog.WriteState(catalog.ReadState() with
        {
            LastVerification = new BackupRunRecord(verification.At, trigger, verification.Outcome, record.Id,
                verification.Outcome == "verified" ? null : verification.Detail, watch.ElapsedMilliseconds),
        });
        _logger?.LogInformation("backup-verified {BackupId} {Outcome}", record.Id, verification.Outcome);
        Audit(BackupAudit.Record(trigger, BackupAudit.Verify,
            verification.Outcome == "verified" ? BackupAudit.Succeeded : BackupAudit.Failed, record.Id,
            verification.Outcome == "verified"
                ? $"Restore verification of {record.Id}: {verification.Detail}"
                : $"Restore verification of {record.Id} failed: {verification.Detail}",
            new { verification.RestoredFiles, durationMilliseconds = watch.ElapsedMilliseconds }));
        return verification;
    }

    private async Task<int> UploadLockedAsync(bool force, string trigger, CancellationToken cancellationToken)
    {
        var options = Options;
        if (!options.Configured) return 0;
        var target = _targets(options);
        if (target is null) return 0;
        var catalog = new BackupCatalog(options.Directory);
        var uploaded = 0;
        foreach (var record in catalog.List())
        {
            var upload = UploadForTarget(record, target.Kind, target.Description);
            if (upload?.State == "uploaded") continue;
            if (!force && !BackupSchedulePolicy.UploadDue(_clock.GetUtcNow(), upload)) continue;
            var result = await UploadOneLockedAsync(catalog, record, target, trigger, cancellationToken).ConfigureAwait(false);
            if (result.Upload?.State == "uploaded") uploaded++;
        }
        return uploaded;
    }

    private static BackupUploadRecord? UploadForTarget(BackupRecord? record, string kind, string? description)
        => kind == "rclone" && record?.Upload?.Target != description ? null : record?.Upload;

    private async Task SaveUploadAsync(BackupCatalog catalog, string id, BackupUploadRecord upload,
        CancellationToken cancellationToken)
    {
        await _run.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (catalog.Find(id) is { } current) catalog.Save(current with { Upload = upload });
        }
        finally { _run.Release(); }
    }

    private async Task<BackupRecord> UploadOneLockedAsync(BackupCatalog catalog, BackupRecord record,
        IBackupTarget target, string trigger, CancellationToken cancellationToken)
    {
        var attempt = _clock.GetUtcNow().ToString("O");
        var attempts = (UploadForTarget(record, target.Kind, target.Description)?.Attempts ?? 0) + 1;
        try
        {
            await target.UploadArchiveAsync(catalog.ArchivePath(record.Id), catalog.ChecksumPath(record.Id),
                record.FileName, cancellationToken)
                .ConfigureAwait(false);
            var upload = new BackupUploadRecord(target.Description, "uploaded", _clock.GetUtcNow().ToString("O"), attempt, null, attempts);
            await SaveUploadAsync(catalog, record.Id, upload, cancellationToken).ConfigureAwait(false);
            record = record with { Upload = upload };
            _logger?.LogInformation("backup-uploaded {BackupId} {Target}", record.Id, target.Kind);
            Audit(BackupAudit.Record(trigger, BackupAudit.Upload, BackupAudit.Succeeded, record.Id,
                $"Copied {record.Id} to the {target.Kind} target {target.Description}.",
                new { target = target.Kind, attempts }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var upload = new BackupUploadRecord(target.Description, "failed", null, attempt, ex.Message, attempts);
            await SaveUploadAsync(catalog, record.Id, upload, cancellationToken).ConfigureAwait(false);
            record = record with { Upload = upload };
            _logger?.LogError("backup-upload-failed {BackupId} {Reason}", record.Id, ex.Message);
            Audit(BackupAudit.Record(trigger, BackupAudit.Upload, BackupAudit.Failed, record.Id,
                $"Copy of {record.Id} to the {target.Kind} target failed: {ex.Message}",
                new { target = target.Kind, attempts }));
        }
        return record;
    }

    /// <summary>
    /// Appends a backup record to the control plane audit chain. A write
    /// failure is logged and does not undo the backup operation it describes.
    /// </summary>
    public void Audit(ControlPlaneAuditRecord record)
    {
        if (_audit is null) return;
        try { _audit.Append(record); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogError("backup-audit-write-failed {Operation} {Reason}", record.Operation, ex.Message);
        }
    }

    /// <summary>Records the first read for each actor, operation, archive and outcome in a rolling minute.</summary>
    public void AuditRead(string actor, string operation, string? target, string outcome, string summary)
    {
        if (_audit is null) return;
        var key = (actor, operation, target, outcome);
        lock (_readAuditLock)
        {
            var now = _clock.GetUtcNow();
            if (_recentReads.TryGetValue(key, out var previous) && now - previous < ReadAuditWindow) return;
            foreach (var stale in _recentReads.Where(pair => now - pair.Value >= ReadAuditWindow)
                         .Select(pair => pair.Key).ToArray())
                _recentReads.Remove(stale);
            try
            {
                _audit.Append(BackupAudit.Record(BackupAudit.ManualPrefix + actor, operation, outcome, target, summary));
                _recentReads[key] = now;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogError("backup-audit-write-failed {Operation} {Reason}", operation, ex.Message);
            }
        }
    }

    /// <summary>The newest archive whose verification did not fail.</summary>
    public static BackupRecord? NewestGood(IReadOnlyList<BackupRecord> records)
        => records.FirstOrDefault(record => record.Verification?.Outcome != "failed");

    private static void Validate(BackupOptions options)
    {
        foreach (var source in options.Sources)
        {
            if (BackupCollector.Inside(options.Directory, source.Path))
                throw new BackupException("backup-directory-inside-source",
                    $"The backup directory must lie outside the backed-up source {source.Name}.");
            if (BackupCollector.Inside(options.KeyFile!, source.Path))
                throw new BackupException("backup-key-inside-source",
                    $"The backup key must not lie inside the backed-up source {source.Name}.");
        }
        if (BackupCollector.Inside(options.KeyFile!, options.Directory))
            throw new BackupException("backup-key-inside-backup-directory", "The backup key must not lie next to the backups.");
        if (options.SecretKeyFile is not null
            && string.Equals(Path.GetFullPath(options.SecretKeyFile), options.KeyFile, StringComparison.Ordinal))
            throw new BackupException("backup-key-is-secret-key", "The backup key must not be the secret store key.");
        if (options.Target.Kind == "directory" && options.Target.Directory is { } target
            && (BackupCollector.Inside(target, options.Directory) || options.Sources.Any(source => BackupCollector.Inside(target, source.Path))))
            throw new BackupException("backup-target-not-off-host", "The directory target must not lie in the backup directory or a source.");
    }

    private string? SecretKeyId()
    {
        if (_secretKey is null) return null;
        try { return _secretKey.Load(createIfMissing: false).Id; }
        catch (Exception ex) when (ex is SecretKeyUnavailableException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SafeKeyId(BackupOptions options)
    {
        if (!options.Configured) return null;
        try { return BackupKey.Load(options.KeyFile!).Id; }
        catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or SecretKeyUnavailableException)
        {
            return null;
        }
    }

    private static string UnreadableWarning(IReadOnlyList<BackupUnreadableEntry> unreadable)
    {
        const int Shown = 3;
        var names = string.Join(", ", unreadable.Take(Shown).Select(entry => entry.Path));
        var more = unreadable.Count > Shown ? $" and {unreadable.Count - Shown} more" : "";
        return unreadable.Count == 1
            ? $"The newest backup left out 1 file it could not read: {names}."
            : $"The newest backup left out {unreadable.Count} files it could not read: {names}{more}.";
    }

    private static BackupOverviewItem Item(BackupRecord record, string kind, string? description) => new(
        record.Id, record.CreatedAt, record.SizeBytes, record.Sha256, record.FileCount,
        record.Verification?.Outcome ?? "unverified",
        UploadForTarget(record, kind, description)?.State ?? (kind == "rclone" && description is not null ? "pending" : "not-configured"),
        record.Consistency.Unsettled.Count);

    private static string StudioVersion()
    {
        var assembly = typeof(StudioBackupService).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? assembly.GetName().Version?.ToString() ?? "unknown";
    }
}
