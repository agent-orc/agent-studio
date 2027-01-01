using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer.Recovery;

/// <summary>Reads canonical refs from a repository origin without cloning it.</summary>
public interface IRecoveryGitProbe
{
    /// <summary>Returns ref name to commit, or null when the origin cannot be reached.</summary>
    Task<IReadOnlyDictionary<string, string>?> ListRemoteAsync(string origin, CancellationToken ct);
}

/// <summary>
/// Process-free ref reader: the Task Server never starts Git. Local bare repositories are read from their
/// ref files, HTTP(S) origins through the smart-HTTP ref advertisement, and any other origin (SSH) from an
/// operator-supplied <c>git ls-remote</c> listing keyed by origin.
/// </summary>
public sealed class OriginRefProbe(HttpClient http, IReadOnlyDictionary<string, string>? listings = null) : IRecoveryGitProbe
{
    public async Task<IReadOnlyDictionary<string, string>?> ListRemoteAsync(string origin, CancellationToken ct)
    {
        if (listings is not null && listings.TryGetValue(origin, out var listing))
            return File.Exists(listing) ? ParseListing(await File.ReadAllTextAsync(listing, ct)) : null;
        if (origin.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return await ReadSmartHttpAsync(origin, ct);
        var local = origin.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(origin).LocalPath : origin;
        return Directory.Exists(local) ? await ReadLocalAsync(local, ct) : null;
    }

    /// <summary>Parses <c>git ls-remote</c> output: one "sha TAB ref" per line.</summary>
    public static IReadOnlyDictionary<string, string> ParseListing(string text)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', 2);
            if (parts.Length == 2) refs[parts[1].Trim()] = parts[0].Trim();
        }
        return refs;
    }

    private static async Task<IReadOnlyDictionary<string, string>?> ReadLocalAsync(string repository, CancellationToken ct)
    {
        var gitDirectory = Directory.Exists(Path.Combine(repository, ".git")) ? Path.Combine(repository, ".git") : repository;
        if (!File.Exists(Path.Combine(gitDirectory, "HEAD"))) return null;
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        var packed = Path.Combine(gitDirectory, "packed-refs");
        if (File.Exists(packed))
            foreach (var line in await File.ReadAllLinesAsync(packed, ct))
            {
                if (line.StartsWith('#') || line.StartsWith('^')) continue;
                var parts = line.Split(' ', 2);
                if (parts.Length == 2) refs[parts[1].Trim()] = parts[0].Trim();
            }
        var refsRoot = Path.Combine(gitDirectory, "refs");
        if (Directory.Exists(refsRoot))
            foreach (var file in Directory.EnumerateFiles(refsRoot, "*", SearchOption.AllDirectories))
            {
                var value = (await File.ReadAllTextAsync(file, ct)).Trim();
                if (value.Length == 40 || value.Length == 64)
                    refs["refs/" + Path.GetRelativePath(refsRoot, file).Replace('\\', '/')] = value;
            }
        return refs;
    }

    private async Task<IReadOnlyDictionary<string, string>?> ReadSmartHttpAsync(string origin, CancellationToken ct)
    {
        try
        {
            var body = await http.GetStringAsync(origin.TrimEnd('/') + "/info/refs?service=git-upload-pack", ct);
            var refs = new Dictionary<string, string>(StringComparer.Ordinal);
            var index = 0;
            while (index + 4 <= body.Length)
            {
                var length = Convert.ToInt32(body.Substring(index, 4), 16);
                if (length == 0) { index += 4; continue; }
                var line = body.Substring(index + 4, length - 4).TrimEnd('\n');
                index += length;
                if (line.StartsWith('#')) continue;
                var payload = line.Split('\0', 2)[0];
                var parts = payload.Split(' ', 2);
                if (parts.Length == 2 && parts[0].Length is 40 or 64) refs[parts[1]] = parts[0];
            }
            return refs;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

public sealed record RecoveryCopyReceipt(
    string Schema,
    string BackupId,
    string ManifestId,
    string SetSha256,
    string ManifestSha256,
    DateTime CopiedAt,
    string Destination,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<string> Warnings);

public sealed record RecoveryIdentityComparison(string Subject, string Expected, string Actual, bool Matches);

public sealed record RecoveryRestoreReceipt(
    string Schema,
    string ManifestId,
    string BackupId,
    string SetSha256,
    string SourceRelease,
    string TargetRelease,
    DateTime CapturedAt,
    DateTime? LossAt,
    DateTime RestoreStartedAt,
    DateTime RestoreCompletedAt,
    double RestoreSeconds,
    double? MeasuredRecoveryPointSeconds,
    IReadOnlyList<RecoveryIdentityComparison> Comparisons,
    IReadOnlyList<RecoveryFinding> Findings,
    string CopyDirectory,
    DateTime? HostsFencedAt = null,
    int? FencedCredentials = null,
    DateTime? ResumedAt = null,
    double? MeasuredRecoveryTimeSeconds = null,
    string? ManifestSha256 = null)
{
    public const string FileName = "recovery-restore-receipt.json";
    public const string CurrentSchema = "agent-studio.recovery-restore-receipt/v1";
}

/// <param name="ManifestSha256">Digest of the exact manifest bytes that were parsed and checked.</param>
public sealed record RecoveryVerifyResult(RecoveryManifest? Manifest, RecoveryCheckReport Report, string? ManifestSha256 = null);

public sealed record RecoveryRestoreResult(bool Restored, RecoveryRestoreReceipt? Receipt, RecoveryCheckReport Report, string Message);

/// <summary>
/// Application coordination for the installation recovery set: capture, off-host copy, verify,
/// restore to an empty target and the gated resume. Store mutations go through Task Server services.
/// </summary>
public sealed class RecoveryWorkflow(TaskServerStore store, TaskServerOptions options, IRecoveryGitProbe git, TimeProvider clock)
{
    public const string ManifestFile = "recovery-manifest.json";
    public const string CopyReceiptFile = "copy-receipt.json";
    public const string SetDirectory = "set";
    private const string CustodyFile = "custody.json";

    private static readonly RecoveryRebuildableCache[] RebuildableCaches =
    [
        new("runner worktrees and caches", "runner host work directories", "next claim recreates the worktree from the origin"),
        new("host preflight cache", "studio_host_preflight_cache", "next host preflight"),
        new("token summary cache", "studio_token_summary_cache", "next Studio summary read"),
        new("workspace metrics cache", "studio_workspace_metrics_cache", "next Studio metrics read"),
        new("container images", "Docker image store", "pull or build the release recorded in store.release"),
    ];

    private DateTime UtcNow => clock.GetUtcNow().UtcDateTime;

    public string ManifestPath(string backupId) => Path.Combine(store.BackupDirectory, "recovery", backupId + "." + ManifestFile);

    /// <summary>Creates a verified full set through the existing backup service, then writes its manifest beside it.</summary>
    public async Task<RecoveryManifest> CaptureAsync(RecoveryCustodyDeclaration custody, string actorId, CancellationToken ct)
    {
        // Declared canonical refs are resolved before the set exists, so an unreachable origin leaves no orphan set.
        var declaredRepositories = (custody.Repositories ?? []).ToDictionary(item => item.RepositoryId, StringComparer.Ordinal);
        var declaredRefs = new List<(string RepositoryId, List<RecoveryRef> Refs)>();
        foreach (var declared in declaredRepositories.Values.Where(item => item.Refs is { Count: > 0 }))
        {
            var remote = await git.ListRemoteAsync(declared.Origin, ct)
                         ?? throw new InvalidOperationException(
                             $"Origin of repository '{declared.RepositoryId}' is unreachable at capture; declared refs cannot be recorded.");
            declaredRefs.Add((declared.RepositoryId, declared.Refs!.Select(name => new RecoveryRef(
                name,
                remote.TryGetValue(name, out var sha) ? sha : throw new InvalidOperationException($"Origin has no ref '{name}'."),
                "declared")).ToList()));
        }

        var backup = await new FullBackupManagementService(store).CreateAsync(actorId, ct);
        var setRoot = store.FullBackupSetPath(backup.Id);
        var facts = await TaskServerStore.ReadRecoverySnapshotFactsAsync(setRoot, ct);
        var inventory = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(setRoot, "inventory.json"), ct)).RootElement;

        var repositories = facts.RecordedRepositories
            .Select(item => item with
            {
                Origin = declaredRepositories.TryGetValue(item.RepositoryId, out var declared) ? declared.Origin : item.Origin,
            })
            .ToList();
        foreach (var (repositoryId, refs) in declaredRefs)
        {
            var index = repositories.FindIndex(item => item.RepositoryId == repositoryId);
            if (index < 0) repositories.Add(new RecoveryRepository(repositoryId, declaredRepositories[repositoryId].Origin, refs));
            else repositories[index] = repositories[index] with { SampledRefs = [.. refs, .. repositories[index].SampledRefs] };
        }

        var clientCustody = (custody.Clients ?? []).ToDictionary(item => item.PrincipalId, item => item.Custody, StringComparer.Ordinal);
        var clients = facts.ActivePrincipals
            .Select(item => item with
            {
                Custody = clientCustody.TryGetValue(item.PrincipalId, out var declared) ? declared : RecoveryCredentialCustody.Undeclared,
            })
            .ToList();

        var bundle = custody.SecretBundle;
        var manifest = new RecoveryManifest(
            RecoveryManifest.CurrentSchema,
            $"rcv_{backup.Id}",
            UtcNow,
            custody.InstallationId,
            new RecoveryStore(RecoveryStoreTypes.TaskServerSqlite, TaskServerBuildIdentity.Current.Release,
                TaskServerBuildIdentity.Current.GitSha, facts.SchemaVersion),
            new RecoveryIdentities(facts.ServerId, facts.Workspaces, facts.Projects, facts.TaskCount, facts.TaskIdentitySha256),
            new RecoveryDataSet("database-snapshot", backup.Id, backup.SetSha256, "complete.json", "inventory.json",
                inventory.GetProperty("files").GetArrayLength(), backup.TotalBytes),
            new RecoveryColdEvidence(facts.ColdPayloads.Count, facts.ColdPayloads),
            facts.ExternalArtifacts,
            repositories,
            (custody.Configuration ?? []).Select(item => item with { Sha256 = item.Sha256 ?? HashIfPresent(item.Location) }).ToList(),
            new RecoverySecretCustody(bundle?.Location, bundle is null ? null : HashIfPresent(bundle.Location),
                bundle?.Encryption, bundle?.RecoveryCredentialHolder, clients),
            facts.Obligations,
            RebuildableCaches);

        var path = ManifestPath(backup.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(manifest, RecoveryJson.Options) + Environment.NewLine, ct);
        await File.WriteAllTextAsync(Path.ChangeExtension(path, null) + "." + CustodyFile,
            JsonSerializer.Serialize(custody, RecoveryJson.Options) + Environment.NewLine, ct);
        await store.AuditRecoveryAsync(actorId, "recovery.captured", manifest.ManifestId,
            new { backup.Id, backup.SetSha256, obligations = facts.Obligations.Count }, ct);
        return manifest;
    }

    /// <summary>Copies set, manifest and custody declaration to a destination and verifies the copy before writing its receipt.</summary>
    public async Task<RecoveryCopyReceipt> CopyAsync(string backupId, string destinationRoot, CancellationToken ct)
    {
        var setRoot = store.FullBackupSetPath(backupId);
        var manifestPath = ManifestPath(backupId);
        if (!File.Exists(manifestPath))
            throw new InvalidDataException($"Full backup '{backupId}' has no recovery manifest; capture it with `task-server recovery capture`.");
        var destination = Path.GetFullPath(Path.Combine(destinationRoot, backupId));
        RejectCopyIntoSource(setRoot, destination);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new IOException($"Copy destination '{destination}' is not empty.");

        var warnings = new List<string>();
        var dataRoot = Path.GetFullPath(store.DataDirectory) + Path.DirectorySeparatorChar;
        var backupRoot = Path.GetFullPath(store.BackupDirectory) + Path.DirectorySeparatorChar;
        if (destination.StartsWith(dataRoot, StringComparison.Ordinal) || destination.StartsWith(backupRoot, StringComparison.Ordinal))
            warnings.Add("Destination is inside the authority's own data or backup directory; this is not an off-host copy.");

        try
        {
            CopyTree(setRoot, Path.Combine(destination, SetDirectory));
            File.Copy(manifestPath, Path.Combine(destination, ManifestFile));
            var custodyPath = Path.ChangeExtension(manifestPath, null) + "." + CustodyFile;
            if (File.Exists(custodyPath)) File.Copy(custodyPath, Path.Combine(destination, CustodyFile));

            var verified = await VerifyCopyAsync(destination, secretBundleOverride: null, probeGit: false, ct,
                requireCopyReceipt: false);
            var blocking = verified.Report.Findings.Where(item => item.Severity == RecoveryFindingSeverity.BlocksRestore).ToList();
            if (blocking.Count > 0)
                throw new InvalidDataException("Copied set failed verification: " + string.Join("; ", blocking.Select(item => item.Code)));

            var manifest = verified.Manifest!;
            var receipt = new RecoveryCopyReceipt(
                "agent-studio.recovery-copy-receipt/v1", backupId, manifest.ManifestId, manifest.DataSet.SetSha256,
                verified.ManifestSha256!, UtcNow, destination,
                manifest.DataSet.FileCount, manifest.DataSet.TotalBytes, warnings);
            await File.WriteAllTextAsync(Path.Combine(destination, CopyReceiptFile),
                JsonSerializer.Serialize(receipt, RecoveryJson.Options) + Environment.NewLine, ct);
            return receipt;
        }
        catch
        {
            // The destination was empty before this attempt. Never leave an incomplete set that
            // could be mistaken for an off-host copy; the authoritative source is untouched.
            if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            throw;
        }
    }

    /// <summary>Verifies a copied recovery set without opening any authority store.</summary>
    public async Task<RecoveryVerifyResult> VerifyCopyAsync(
        string copyRoot, string? secretBundleOverride, bool probeGit, CancellationToken ct,
        bool requireCopyReceipt = true)
    {
        var setRoot = Path.Combine(copyRoot, SetDirectory);
        var manifestPath = Path.Combine(copyRoot, ManifestFile);
        RecoveryManifest? manifest = null;
        string? manifestSchema = null;
        string? manifestSha = null;
        var manifestReadable = true;
        if (File.Exists(manifestPath))
        {
            // Hash and parse the same bytes, so the digest bound to a receipt is the manifest that was checked.
            var bytes = await File.ReadAllBytesAsync(manifestPath, ct);
            manifestSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            try
            {
                var root = JsonDocument.Parse(bytes).RootElement;
                manifestSchema = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("schema", out var schema)
                                 && schema.ValueKind == JsonValueKind.String
                    ? schema.GetString()
                    : null;
                if (manifestSchema == RecoveryManifest.CurrentSchema)
                {
                    manifest = JsonSerializer.Deserialize<RecoveryManifest>(bytes, RecoveryJson.Options);
                    if (!IsStructurallyComplete(manifest)) (manifest, manifestReadable) = (null, false);
                }
            }
            catch (JsonException)
            {
                manifestReadable = false;
            }
        }

        var receiptPath = Path.Combine(copyRoot, CopyReceiptFile);
        var receiptPresent = File.Exists(receiptPath);
        var receiptValid = !receiptPresent;
        var manifestDigestMatches = !receiptPresent;
        if (receiptPresent)
        {
            try
            {
                var receipt = JsonSerializer.Deserialize<RecoveryCopyReceipt>(
                    await File.ReadAllTextAsync(receiptPath, ct), RecoveryJson.Options);
                receiptValid = receipt is not null && manifest is not null
                    && receipt.Schema == "agent-studio.recovery-copy-receipt/v1"
                    && receipt.BackupId == manifest.DataSet.BackupId
                    && receipt.ManifestId == manifest.ManifestId
                    && string.Equals(receipt.SetSha256, manifest.DataSet.SetSha256, StringComparison.OrdinalIgnoreCase)
                    && receipt.FileCount == manifest.DataSet.FileCount
                    && receipt.TotalBytes == manifest.DataSet.TotalBytes;
                manifestDigestMatches = receipt is not null && manifestSha is not null
                    && string.Equals(receipt.ManifestSha256, manifestSha, StringComparison.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                receiptValid = false;
                manifestDigestMatches = false;
            }
        }

        var completePath = Path.Combine(setRoot, "complete.json");
        var inventoryPath = Path.Combine(setRoot, "inventory.json");
        string? completeSha = null, inventorySha = null, actualSha = null;
        var changed = new List<string>();
        var missingCold = new List<string>();
        if (File.Exists(completePath) && File.Exists(inventoryPath))
        {
            List<(string Path, long Size, string Sha)> recorded;
            try
            {
                completeSha = JsonDocument.Parse(await File.ReadAllTextAsync(completePath, ct)).RootElement.GetProperty("setSha256").GetString();
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                completeSha = null;
                changed.Add("complete.json");
            }
            try
            {
                var inventory = JsonDocument.Parse(await File.ReadAllTextAsync(inventoryPath, ct)).RootElement;
                inventorySha = inventory.GetProperty("setSha256").GetString();
                recorded = inventory.GetProperty("files").EnumerateArray()
                    .Select(item => (Path: item.GetProperty("relativePath").GetString()!, Size: item.GetProperty("size").GetInt64(),
                        Sha: item.GetProperty("sha256").GetString()!))
                    .ToList();
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // An unreadable inventory is a corrupted set member, not a crash of the verifier.
                inventorySha = null;
                recorded = [];
                changed.Add("inventory.json");
            }
            var actual = await InventoryAsync(setRoot, ct);
            actualSha = SetHash(actual);
            var actualByPath = actual.ToDictionary(item => item.Path, StringComparer.Ordinal);
            foreach (var entry in recorded)
                if (!actualByPath.TryGetValue(entry.Path, out var found) || found.Sha != entry.Sha || found.Size != entry.Size)
                    changed.Add(entry.Path);
            if (inventorySha is not null)
                changed.AddRange(actual.Select(item => item.Path).Except(recorded.Select(item => item.Path), StringComparer.Ordinal));
            foreach (var cold in manifest?.ColdEvidence.Payloads ?? [])
                if (!actualByPath.TryGetValue(cold.RelativePath, out var found) || found.Sha != cold.Sha256)
                    missingCold.Add(cold.RelativePath);
            if (manifest is not null && inventorySha is not null
                && !string.Equals(manifest.DataSet.SetSha256, inventorySha, StringComparison.OrdinalIgnoreCase))
                changed.Add(ManifestFile);
        }

        var probes = new List<RecoveryGitProbe>();
        if (probeGit && manifest is not null)
            foreach (var repository in manifest.Repositories)
            {
                var sampled = repository.SampledRefs.Where(item => item.Sha.Length > 0).ToList();
                if (sampled.Count == 0) continue;
                if (string.IsNullOrWhiteSpace(repository.Origin))
                {
                    probes.AddRange(sampled.Select(item => new RecoveryGitProbe(repository.RepositoryId, null, item.Name, item.Sha,
                        RecoveryGitProbeOutcome.OriginNotDeclared, null)));
                    continue;
                }
                var refs = await git.ListRemoteAsync(repository.Origin, ct);
                foreach (var item in sampled)
                {
                    if (refs is null)
                    {
                        probes.Add(new(repository.RepositoryId, repository.Origin, item.Name, item.Sha,
                            RecoveryGitProbeOutcome.OriginUnavailable, null));
                        continue;
                    }
                    if (!refs.TryGetValue(item.Name, out var sha))
                    {
                        probes.Add(new(repository.RepositoryId, repository.Origin, item.Name, item.Sha,
                            RecoveryGitProbeOutcome.RefMissing, null));
                        continue;
                    }
                    if (string.Equals(sha, item.Sha, StringComparison.OrdinalIgnoreCase))
                    {
                        probes.Add(new(repository.RepositoryId, repository.Origin, item.Name, item.Sha,
                            RecoveryGitProbeOutcome.RefPresent, null));
                        continue;
                    }

                    var proofRef = refs.Where(candidate =>
                            string.Equals(candidate.Value, item.Sha, StringComparison.OrdinalIgnoreCase) &&
                            candidate.Key.StartsWith("refs/heads/agent-studio/results/", StringComparison.Ordinal) &&
                            candidate.Key.EndsWith("/" + item.Sha, StringComparison.OrdinalIgnoreCase))
                        .Select(candidate => candidate.Key).FirstOrDefault();
                    probes.Add(new(repository.RepositoryId, repository.Origin, item.Name, item.Sha,
                        proofRef is null ? RecoveryGitProbeOutcome.RefMoved : RecoveryGitProbeOutcome.RefMovedWithImmutableProof,
                        proofRef is null ? sha : $"{sha}; proof {proofRef}"));
                }
            }

        var bundleLocation = secretBundleOverride ?? manifest?.SecretCustody.BundleLocation;
        var bundlePresent = bundleLocation is not null && File.Exists(bundleLocation);
        var bundleMatches = bundlePresent && manifest?.SecretCustody.BundleSha256 is { } expected
                            && string.Equals(await HashFileAsync(bundleLocation!, ct), expected, StringComparison.OrdinalIgnoreCase);

        var facts = new RecoveryCheckFacts(
            manifestSchema,
            File.Exists(manifestPath),
            File.Exists(completePath),
            File.Exists(inventoryPath),
            completeSha,
            inventorySha,
            actualSha,
            changed,
            missingCold,
            manifest?.Store.SchemaVersion ?? 0,
            TaskServerStore.CurrentSchemaVersion,
            manifest?.Store.Release ?? "unknown",
            TaskServerBuildIdentity.Current.Release,
            probes,
            manifest?.SecretCustody.BundleLocation is not null,
            bundlePresent,
            bundleMatches,
            manifest?.SecretCustody.Clients ?? [],
            manifest?.PendingHostObligations ?? [],
            receiptPresent,
            requireCopyReceipt,
            receiptValid,
            manifestDigestMatches,
            manifestReadable);
        return new RecoveryVerifyResult(manifest, RecoveryCheckPolicy.Evaluate(facts), manifestSha);
    }

    /// <summary>
    /// Restores a verified copy onto an empty target through the full backup restore service, then compares
    /// identities with the manifest. The target remains in Maintenance; <see cref="ResumeAsync"/> releases it.
    /// </summary>
    public async Task<RecoveryRestoreResult> RestoreToEmptyAsync(
        string copyRoot, string? secretBundleOverride, DateTime? lossAt, string actorId, CancellationToken ct)
    {
        var started = UtcNow;
        var stopwatch = Stopwatch.StartNew();
        RequireEmptyTarget(store.DataDirectory, "data directory");
        RequireEmptyTarget(options.ResolveBackupDirectory(), "backup directory");
        RequireEmptyTarget(options.ResolveRetentionArchivePath(), "archive directory");

        var verified = await VerifyCopyAsync(copyRoot, secretBundleOverride, probeGit: true, ct);
        if (!verified.Report.RestoreAllowed || verified.Manifest is null)
            return new RecoveryRestoreResult(false, null, verified.Report, "Recovery set failed verification; the target was not changed.");
        var manifest = verified.Manifest;

        // The copy is read twice: once to verify, once to place it. Bind the placed set to the manifest before
        // the store opens, so a copy that changed in between never reaches the target.
        var placedSet = Path.Combine(options.ResolveFullBackupDirectory(), manifest.DataSet.BackupId);
        RejectCopyIntoSource(Path.Combine(copyRoot, SetDirectory), placedSet);
        string placedSha;
        try
        {
            CopyTree(Path.Combine(copyRoot, SetDirectory), placedSet);
            placedSha = SetHash(await InventoryAsync(placedSet, ct));
        }
        catch
        {
            // The authority has not been opened yet. Remove only the incomplete placed set;
            // the verified off-host copy remains available for another empty-target attempt.
            if (Directory.Exists(placedSet)) Directory.Delete(placedSet, recursive: true);
            throw;
        }
        if (!string.Equals(placedSha, manifest.DataSet.SetSha256, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Delete(placedSet, recursive: true);
            var report = new RecoveryCheckReport([.. verified.Report.Findings, new RecoveryFinding(
                "set-changed-during-restore", RecoveryFindingSeverity.BlocksRestore, $"placed set digest {placedSha}",
                "The copied set changed after it was verified, so the placed set no longer matches the manifest. The target was left empty. Protect the off-host copy from writers, verify it again and restore.")]);
            return new RecoveryRestoreResult(false, null, report, "Recovery set changed after verification; the target was left empty.");
        }

        await store.InitializeForBackupAsync(ct);
        await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Maintenance, "recovery restore to empty target"), actorId, ct);
        var restored = await new FullBackupManagementService(store).RestoreAsync(manifest.DataSet.BackupId, actorId, ct);
        if (!restored.Restored)
            return new RecoveryRestoreResult(false, null, verified.Report, restored.Message);

        var comparisons = await CompareWithLiveAsync(manifest, ct);

        stopwatch.Stop();
        var completed = UtcNow;
        var receipt = new RecoveryRestoreReceipt(
            RecoveryRestoreReceipt.CurrentSchema,
            manifest.ManifestId,
            manifest.DataSet.BackupId,
            manifest.DataSet.SetSha256,
            manifest.Store.Release,
            TaskServerBuildIdentity.Current.Release,
            manifest.CapturedAt,
            lossAt,
            started,
            completed,
            Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
            lossAt is null ? null : Math.Round((lossAt.Value - manifest.CapturedAt).TotalSeconds, 3),
            comparisons,
            verified.Report.Findings,
            Path.GetFullPath(copyRoot),
            ManifestSha256: verified.ManifestSha256);
        await WriteReceiptAsync(receipt, ct);
        await store.AuditRecoveryAsync(actorId, "recovery.restored", manifest.ManifestId,
            new { manifest.DataSet.BackupId, mismatches = comparisons.Count(item => !item.Matches) }, ct);
        var identical = comparisons.All(item => item.Matches);
        return new RecoveryRestoreResult(identical, receipt, verified.Report,
            identical
                ? "Restored in Maintenance; identities, task set and cold evidence match the manifest."
                : "Restored in Maintenance, but identities differ from the manifest; do not resume.");
    }

    public async Task<RecoveryRestoreReceipt?> ReadReceiptAsync(CancellationToken ct)
    {
        var path = Path.Combine(store.DataDirectory, RecoveryRestoreReceipt.FileName);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<RecoveryRestoreReceipt>(await File.ReadAllTextAsync(path, ct), RecoveryJson.Options)
            : null;
    }

    /// <summary>Revokes every runner credential the old authority issued; required before resume.</summary>
    public async Task<int> FenceHostsAsync(string actorId, CancellationToken ct)
    {
        var receipt = await ReadReceiptAsync(ct)
                      ?? throw new InvalidOperationException("No recovery restore receipt; fence hosts only on a restored target.");
        var fencedAt = UtcNow;
        var revoked = await store.FenceRecoveredRunnerCredentialsAsync(fencedAt, actorId, ct);
        await WriteReceiptAsync(receipt with { HostsFencedAt = fencedAt, FencedCredentials = revoked }, ct);
        return revoked;
    }

    public async Task<IssuedPrincipalCredential> ReenrolClientAsync(string principalId, string actorId, CancellationToken ct)
    {
        if (await ReadReceiptAsync(ct) is null)
            throw new InvalidOperationException("No recovery restore receipt; re-enrol clients only on a restored target.");
        return await store.ReissueRecoveredClientCredentialAsync(principalId, actorId, null, ct);
    }

    /// <summary>Test seam: runs inside the rotation transaction after the credential file is in place.</summary>
    internal Func<CancellationToken, Task>? AfterCredentialPlaced { get; init; }

    /// <summary>Test seam for a placement that fails after changing the destination.</summary>
    internal Action<string, string, string>? PlaceCredentialFile { get; init; }

    /// <summary>Test seam for failures at the credential file I/O boundaries.</summary>
    internal Action<string>? CredentialFileStep { get; init; }

    /// <summary>Test seam for a copy interrupted after it has created destination files.</summary>
    internal Action<string>? AfterCopiedFile { get; init; }

    /// <summary>Test seam: runs after the receipt replacement is staged and flushed, before it is committed.</summary>
    internal Action? AfterReceiptStaged { get; init; }

    /// <summary>
    /// Re-enrols a client and delivers the new credential to <paramref name="credentialPath"/>. The credential
    /// copies a prior file to an owner-only backup first, then writes and flushes the new credential to an
    /// owner-only staging file before placing it at the requested path, all before the rotation commits.
    /// The prior file is kept as a backup until the commit;
    /// if placement or the commit fails, the rotation rolls back and the prior file is put back, so the old
    /// credential stays both valid and delivered.
    /// </summary>
    public async Task<IssuedPrincipalCredential> ReenrolClientToFileAsync(
        string principalId, string credentialPath, string actorId, CancellationToken ct)
    {
        if (await ReadReceiptAsync(ct) is null)
            throw new InvalidOperationException("No recovery restore receipt; re-enrol clients only on a restored target.");
        var target = Path.GetFullPath(credentialPath);
        var prefix = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}");
        var staging = prefix + ".tmp";
        var backup = prefix + ".previous";
        var hadPrior = false;
        var backupReady = false;
        var stagingCreated = false;
        var stagingWritten = false;
        var placementAttempted = false;
        var targetReplaced = false;
        var targetCreated = false;
        byte[]? stagedCredential = null;
        IssuedPrincipalCredential issued;
        try
        {
            issued = await store.ReissueRecoveredClientCredentialAsync(principalId, actorId, async (credential, token) =>
            {
                var credentialBytes = Encoding.UTF8.GetBytes(credential);
                stagedCredential = credentialBytes;
                // Preserve the old delivery first. Each later step either leaves it untouched or has
                // this complete backup available for rollback before the transaction can commit.
                hadPrior = File.Exists(target);
                if (hadPrior)
                {
                    CredentialFileStep?.Invoke("before-backup-copy");
                    var backupOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                    if (!OperatingSystem.IsWindows()) backupOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    await using (var source = File.OpenRead(target))
                    await using (var copy = new FileStream(backup, backupOptions))
                    {
                        CredentialFileStep?.Invoke("during-backup-copy");
                        await source.CopyToAsync(copy, token);
                        copy.Flush(flushToDisk: true);
                    }
                    backupReady = true;
                }
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var stream = new FileStream(staging, options))
                {
                    stagingCreated = true;
                    CredentialFileStep?.Invoke("before-staging-write");
                    await stream.WriteAsync(credentialBytes, token);
                    CredentialFileStep?.Invoke("after-staging-write");
                    stream.Flush(flushToDisk: true);
                    stagingWritten = true;
                }
                CredentialFileStep?.Invoke("before-placement");
                placementAttempted = true;
                if (PlaceCredentialFile is not null) PlaceCredentialFile(staging, target, backup);
                else if (hadPrior) File.Move(staging, target, overwrite: true);
                else File.Move(staging, target);
                if (hadPrior) targetReplaced = true;
                else targetCreated = true;
                CredentialFileStep?.Invoke("after-placement");
                if (AfterCredentialPlaced is not null) await AfterCredentialPlaced(token);
            }, ct);
        }
        catch (Exception failure)
        {
            // The transaction did not commit (SQLite commit failures leave nothing applied), so the old
            // credential is still the valid one: put its file back.
            try
            {
                try
                {
                    if (hadPrior && backupReady && File.Exists(backup))
                    {
                        // Placement can fail after moving the old target but before returning.
                        // A missing target always needs the old file restored. If placement was
                        // attempted, a changed target may hold the new, rolled-back credential.
                        if (!File.Exists(target) || (placementAttempted &&
                            !File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(backup))))
                            File.Move(backup, target, overwrite: true);
                        else File.Delete(backup);
                    }
                    else if (hadPrior && backupReady && (placementAttempted || targetReplaced))
                        throw new IOException($"The prior credential backup '{backup}' is missing.");
                    else if (hadPrior) File.Delete(backup); // A failed copy may have left a partial backup.
                    else if (targetCreated || (stagingWritten && placementAttempted &&
                             stagedCredential is not null && File.Exists(target) &&
                             File.ReadAllBytes(target).SequenceEqual(stagedCredential)))
                        File.Delete(target); // Only a target placed by this run is removed.
                }
                finally { if (stagingCreated || File.Exists(staging)) File.Delete(staging); }
            }
            catch (Exception cleanup)
            {
                throw new IOException(
                    $"Re-enrolment rolled back and the old credential is still valid, but '{target}' could not be restored"
                    + (hadPrior ? $" from '{backup}'" : string.Empty) + $": {cleanup.Message}",
                    failure);
            }
            throw;
        }
        // Committed: the backup holds the now revoked credential.
        File.Delete(backup);
        return issued;
    }

    /// <summary>Evaluates the resume gate and, when it passes and not only checking, releases Maintenance.</summary>
    public async Task<(RecoveryResumeDecision Decision, RecoveryRestoreReceipt? Receipt)> ResumeAsync(
        bool oldWriterClosed, bool obligationsRetained, bool checkOnly, string? secretBundleOverride, string actorId, CancellationToken ct)
    {
        var receipt = await ReadReceiptAsync(ct);
        IReadOnlyList<RecoveryFinding> findings = [];
        IReadOnlyList<RecoveryIdentityComparison> fresh = [];
        if (receipt is not null)
        {
            // Every piece of evidence the gate relies on is re-read now: the copy, its binding to this
            // restore, its Git refs and custody, and the target's identities against that manifest.
            if (!Directory.Exists(receipt.CopyDirectory))
                findings = [new RecoveryFinding("recovery-copy-unavailable", RecoveryFindingSeverity.BlocksResume,
                    receipt.CopyDirectory,
                    "The copied recovery set is unavailable. Restore access to the verified off-host copy and run the resume check again so its inventory and Git refs can be verified afresh.")];
            else
            {
                var verified = await VerifyCopyAsync(receipt.CopyDirectory, secretBundleOverride, probeGit: true, ct);
                var binding = RecoveryCheckPolicy.BindToRestore(receipt.ManifestId, receipt.BackupId, receipt.SetSha256,
                    receipt.ManifestSha256, verified.Manifest, verified.ManifestSha256, receipt.CopyDirectory);
                findings = binding is null ? verified.Report.Findings : [.. verified.Report.Findings, binding];
                if (binding is null) fresh = await CompareWithLiveAsync(verified.Manifest!, ct);
            }
        }
        var facts = await store.ReadRecoveryResumeFactsAsync(
            receipt?.HostsFencedAt ?? receipt?.RestoreCompletedAt ?? DateTime.MaxValue,
            receipt?.RestoreCompletedAt ?? DateTime.MaxValue,
            receipt is not null, oldWriterClosed, obligationsRetained, findings, ct);
        var failed = (receipt?.Comparisons ?? []).Concat(fresh)
            .Where(item => !item.Matches || !string.Equals(item.Expected, item.Actual, StringComparison.Ordinal))
            .Select(item => item.Subject)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        facts = facts with
        {
            // Both the restore-time comparisons and a fresh recheck must exist and match.
            IdentityComparisonsPassed = receipt?.Comparisons is { Count: > 0 } && fresh.Count > 0 && failed.Count == 0,
            FailedIdentitySubjects = failed,
        };
        var decision = RecoveryResumePolicy.Decide(facts);
        if (!decision.Allowed || checkOnly || receipt is null) return (decision, receipt);

        // Record the resume before leaving Maintenance: a receipt that cannot be written keeps the target
        // fenced instead of releasing it unrecorded, and a refused mode change puts the prior receipt back.
        var gated = receipt;
        var resumed = UtcNow;
        receipt = receipt with
        {
            ResumedAt = resumed,
            MeasuredRecoveryTimeSeconds = receipt.LossAt is null ? null : Math.Round((resumed - receipt.LossAt.Value).TotalSeconds, 3),
        };
        await WriteReceiptAsync(receipt, ct);
        try
        {
            await store.ChangeModeAsync(new ChangeModeRequest(TaskServerMode.Normal, "recovery resume gate passed"), actorId, ct);
        }
        catch
        {
            await WriteReceiptAsync(gated, CancellationToken.None);
            throw;
        }
        await store.AuditRecoveryAsync(actorId, "recovery.resumed", receipt.ManifestId, new { receipt.MeasuredRecoveryTimeSeconds }, ct);
        return (decision, receipt);
    }

    /// <summary>Compares the live target with a manifest: identities, task set and restored cold evidence.</summary>
    private async Task<List<RecoveryIdentityComparison>> CompareWithLiveAsync(RecoveryManifest manifest, CancellationToken ct)
    {
        var live = await store.ReadLiveRecoveryFactsAsync(ct);
        var comparisons = new List<RecoveryIdentityComparison>
        {
            Compare("server id", manifest.Identities.ServerId, live.ServerId),
            Compare("schema version", manifest.Store.SchemaVersion.ToString(), live.SchemaVersion.ToString()),
            Compare("task count", manifest.Identities.TaskCount.ToString(), live.TaskCount.ToString()),
            Compare("task identity digest", manifest.Identities.TaskIdentitySha256, live.TaskIdentitySha256),
            Compare("workspaces", Join(manifest.Identities.Workspaces.Select(item => item.WorkspaceId)), Join(live.Workspaces.Select(item => item.WorkspaceId))),
            Compare("projects", Join(manifest.Identities.Projects.Select(item => $"{item.ProjectId}:{item.TaskKeyPrefix}:{item.TaskCount}")),
                Join(live.Projects.Select(item => $"{item.ProjectId}:{item.TaskKeyPrefix}:{item.TaskCount}"))),
        };
        var archiveRoot = options.ResolveRetentionArchivePath();
        foreach (var cold in manifest.ColdEvidence.Payloads)
        {
            var path = Path.Combine(archiveRoot, cold.RelativePath["cold/".Length..].Replace('/', Path.DirectorySeparatorChar));
            comparisons.Add(Compare($"cold {cold.RelativePath}", cold.Sha256, File.Exists(path) ? await HashFileAsync(path, ct) : "missing"));
        }
        return comparisons;
    }

    private static bool IsStructurallyComplete(RecoveryManifest? manifest)
        => manifest is { ManifestId: not null, Store: not null, Identities.Workspaces: not null, Identities.Projects: not null,
               DataSet.BackupId: not null, DataSet.SetSha256: not null, ColdEvidence.Payloads: not null,
               Repositories: not null, SecretCustody.Clients: not null, PendingHostObligations: not null }
           && manifest.Repositories.All(item => item is { RepositoryId: not null, SampledRefs: not null })
           && manifest.ColdEvidence.Payloads.All(item => item is { RelativePath: not null, Sha256: not null }
                                                          && item.RelativePath.StartsWith("cold/", StringComparison.Ordinal));

    // Written through a temp file, flushed, and committed with an atomic rename so a crash between
    // staging and commit can never leave a truncated receipt on disk: ReadReceiptAsync would otherwise
    // throw on every call afterward, permanently blocking fence/resume/re-enrol until an operator
    // repairs the file by hand.
    private async Task WriteReceiptAsync(RecoveryRestoreReceipt receipt, CancellationToken ct)
    {
        var path = Path.Combine(store.DataDirectory, RecoveryRestoreReceipt.FileName);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(receipt, RecoveryJson.Options) + Environment.NewLine);
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, ct);
                stream.Flush(flushToDisk: true);
            }
            AfterReceiptStaged?.Invoke();
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    private static RecoveryIdentityComparison Compare(string subject, string expected, string actual)
        => new(subject, expected, actual, string.Equals(expected, actual, StringComparison.Ordinal));

    private static string Join(IEnumerable<string> values) => string.Join(",", values.Order(StringComparer.Ordinal));

    private static void RequireEmptyTarget(string path, string label)
    {
        // A skeleton of empty directories (for example one left by a refused restore) still counts as empty.
        if (Directory.Exists(path) && Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any())
            throw new IOException($"Restore target {label} '{path}' is not empty. Recovery restores only onto an empty target.");
    }

    private static string? HashIfPresent(string path)
        => File.Exists(path) ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) : null;

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    private static async Task<List<(string Path, long Size, string Sha)>> InventoryAsync(string root, CancellationToken ct)
    {
        var result = new List<(string, long, string)>();
        if (!Directory.Exists(root)) return result;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .Where(path => Path.GetFileName(path) is not "inventory.json" and not "complete.json")
                     .Order(StringComparer.Ordinal))
            result.Add((Path.GetRelativePath(root, path).Replace('\\', '/'), new FileInfo(path).Length, await HashFileAsync(path, ct)));
        return result;
    }

    /// <summary>Same digest rule as the full backup inventory: ordered "path:size:sha" lines.</summary>
    private static string SetHash(IEnumerable<(string Path, long Size, string Sha)> files)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Concat(files.Select(file => $"{file.Path}:{file.Size}:{file.Sha}\n")))));

    private void CopyTree(string source, string target)
    {
        RejectCopyIntoSource(source, target);
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList();
        Directory.CreateDirectory(target);
        foreach (var file in files)
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: false);
            AfterCopiedFile?.Invoke(destination);
        }
    }

    private static void RejectCopyIntoSource(string source, string target)
    {
        var resolvedSource = ResolveExistingLinks(source);
        var resolvedTarget = ResolveExistingLinks(target);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(resolvedSource, resolvedTarget, comparison) ||
            resolvedTarget.StartsWith(resolvedSource + Path.DirectorySeparatorChar, comparison))
            throw new ArgumentException($"Copy destination '{target}' is equal to or inside source set '{source}'.");
    }

    private static string ResolveExistingLinks(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (Directory.Exists(current) && new DirectoryInfo(current).ResolveLinkTarget(true) is { } link)
                current = Path.GetFullPath(link.FullName);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }
}
