using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Deploy;

/// <summary>
/// Files under <c>&lt;TaskRepository&gt;/deployments/projects/&lt;project&gt;/</c>:
/// one write-once file per release (the release and its environment
/// declaration snapshot), the run list, an append-only log per run and an
/// append-only audit trail. Callers serialize access per project; the audit
/// trail is shared by the deployment and runbook services, so the store
/// serializes it itself.
/// </summary>
public sealed class DeployStore
{
    private const int MaxLogLinesRead = 2000;
    private readonly IConfiguration _configuration;
    private readonly object _auditGate = new();
    private readonly object _quickChangeGate = new();
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonSerializerOptions ReleaseChangesJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true,
    };
    private readonly JsonSerializerOptions _line = new(JsonSerializerDefaults.Web);

    internal event Action<string>? QuickChangeSaved;

    public DeployStore(IConfiguration configuration) => _configuration = configuration;

    public IReadOnlyList<Release> ReadReleases(string project)
        => ReadReleaseRecords(project).Select(item => item.Release).ToArray();

    public IReadOnlyList<ReleaseRecord> ReadReleaseRecords(string project)
    {
        var directory = Path.Combine(ProjectRoot(project), "releases");
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(ReadRelease)
            .OrderBy(item => item.Release.CreatedAtUtc).ThenBy(item => item.Release.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Writes a release once: a flushed temporary file moved into place
    /// without overwrite, so a crash leaves either no release or a complete
    /// one. A second write with the same id never replaces the file; it
    /// returns the stored release and <c>false</c>.
    /// </summary>
    public (ReleaseRecord Stored, bool Created) AppendRelease(string project, ReleaseRecord release)
    {
        var directory = Path.Combine(ProjectRoot(project), "releases");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, release.Release.Id + ".json");
        if (File.Exists(path)) return (ReadRelease(path), false);
        var temporary = WriteFlushed(path, release);
        try
        {
            File.Move(temporary, path, overwrite: false);
            return (release, true);
        }
        catch (IOException) when (File.Exists(path))
        {
            return (ReadRelease(path), false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>
    /// The Deploy area's names for each deploy job of a project: environment
    /// name and release version, keyed by job id (also a retried run's earlier
    /// ids). Attention facts title a deploy by these, never by job id (AGT-3987).
    /// Reads only the persisted runs and release snapshots, so no git runs.
    /// </summary>
    public IReadOnlyDictionary<string, DeployJobLabel> JobLabels(string project)
    {
        var releases = ReadReleaseRecords(project).ToDictionary(item => item.Release.Id, StringComparer.Ordinal);
        var labels = new Dictionary<string, DeployJobLabel>(StringComparer.Ordinal);
        foreach (var run in ReadDeployments(project))
        {
            var release = releases.GetValueOrDefault(run.ReleaseId);
            var label = new DeployJobLabel(
                release?.Environments.FirstOrDefault(item => item.Id == run.EnvironmentId)?.Name is { Length: > 0 } name
                    ? name : run.EnvironmentId,
                release?.Release.Version);
            foreach (var jobId in run.PriorJobIds.Append(run.JobId).OfType<string>()) labels[jobId] = label;
        }
        return labels;
    }

    public IReadOnlyList<DeploymentRecord> ReadDeployments(string project)
    {
        var path = Path.Combine(ProjectRoot(project), "deployments.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<DeploymentRecord>>(File.ReadAllText(path), _json) ?? []
            : [];
    }

    public void SaveDeployments(string project, IReadOnlyList<DeploymentRecord> deployments)
    {
        var root = ProjectRoot(project);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "deployments.json");
        File.Move(WriteFlushed(path, deployments), path, true);
    }

    /// <summary>The runtime health ledger: one record per release and environment (F13).</summary>
    public IReadOnlyList<ReleaseRuntimeHealthRecord> ReadRuntimeHealth(string project)
    {
        var path = Path.Combine(ProjectRoot(project), "release-runtime-health.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<ReleaseRuntimeHealthRecord>>(File.ReadAllText(path), _json) ?? []
            : [];
    }

    public void SaveRuntimeHealth(string project, IReadOnlyList<ReleaseRuntimeHealthRecord> records)
    {
        var root = ProjectRoot(project);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "release-runtime-health.json");
        File.Move(WriteFlushed(path, records), path, true);
    }

    /// <summary>Edited release note text per release and card key; a release file itself stays write-once.</summary>
    public IReadOnlyDictionary<string, string> ReadReleaseNoteEdits(string project, string releaseId)
        => ReadAllReleaseNoteEdits(project).GetValueOrDefault(releaseId) ?? [];

    /// <summary>Stores or, for empty text, removes the edited note of one card in one release.</summary>
    public void SaveReleaseNoteEdit(string project, string releaseId, string cardKey, string? text)
    {
        var all = ReadAllReleaseNoteEdits(project);
        var notes = all.GetValueOrDefault(releaseId) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) notes.Remove(cardKey);
        else notes[cardKey] = text.Trim();
        if (notes.Count == 0) all.Remove(releaseId);
        else all[releaseId] = notes;
        var root = ProjectRoot(project);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "release-notes.json");
        File.Move(WriteFlushed(path, all), path, true);
    }

    private Dictionary<string, Dictionary<string, string>> ReadAllReleaseNoteEdits(string project)
    {
        var path = Path.Combine(ProjectRoot(project), "release-notes.json");
        var stored = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(path), _json)
            : null;
        return (stored ?? []).ToDictionary(item => item.Key,
            item => new Dictionary<string, string>(item.Value, StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
    }

    /// <summary>The last refused release attempt of the project, until a release is created (F2).</summary>
    public ReleaseGateRefusal? ReadReleaseRefusal(string project)
    {
        var path = Path.Combine(ProjectRoot(project), "release-refusal.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<ReleaseGateRefusal>(File.ReadAllText(path), _json) : null;
    }

    public void SaveReleaseRefusal(string project, ReleaseGateRefusal? refusal)
    {
        var root = ProjectRoot(project);
        var path = Path.Combine(root, "release-refusal.json");
        if (refusal is null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(root);
        File.Move(WriteFlushed(path, refusal), path, true);
    }

    public IReadOnlyList<RunbookRun> ReadRunbookRuns(string project)
    {
        var path = Path.Combine(ProjectRoot(project), "runbooks.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<RunbookRun>>(File.ReadAllText(path), _json) ?? []
            : [];
    }

    public void SaveRunbookRuns(string project, IReadOnlyList<RunbookRun> runs)
    {
        var root = ProjectRoot(project);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "runbooks.json");
        File.Move(WriteFlushed(path, runs), path, true);
    }

    public void AppendLog(string project, IEnumerable<DeploymentLogEntry> entries)
    {
        foreach (var group in entries.GroupBy(item => item.DeploymentId, StringComparer.Ordinal))
        {
            var directory = Path.Combine(ProjectRoot(project), "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllLines(Path.Combine(directory, SafeId(group.Key) + ".jsonl"),
                group.Select(item => JsonSerializer.Serialize(
                    new DeploymentLogLine(item.Step, item.AtUtc, item.Message), _line)));
        }
    }

    public IReadOnlyList<DeploymentLogLine> ReadLog(string project, string deploymentId)
    {
        var path = Path.Combine(ProjectRoot(project), "logs", SafeId(deploymentId) + ".jsonl");
        if (!File.Exists(path)) return [];
        return File.ReadLines(path).Where(line => line.Length > 0).Take(MaxLogLinesRead)
            .Select(line => JsonSerializer.Deserialize<DeploymentLogLine>(line, _line)!)
            .ToArray();
    }

    public void AppendAudit(string project, IEnumerable<DeployAuditEntry> entries)
    {
        var lines = entries.Select(item => JsonSerializer.Serialize(item, _line)).ToArray();
        if (lines.Length == 0) return;
        var root = ProjectRoot(project);
        lock (_auditGate)
        {
            Directory.CreateDirectory(root);
            File.AppendAllLines(Path.Combine(root, "audit.jsonl"), lines);
        }
    }

    private sealed record StoredDeploySettings(string DeployClass, bool HoldAutomatic, IReadOnlyList<DeployAuditEntry> Changes,
        string? QuickChanges = null, string? BetaReleaseBy = null, int? QuickChangeGoal = null, int? QuickChangeHoldLine = null,
        string? QuickScope = null)
    {
        public QuickChangeLimits Limits() => QuickChangeLimits.Effective(QuickChangeGoal, QuickChangeHoldLine);
    }

    private StoredDeploySettings LoadSettings(string project)
    {
        var path = Path.Combine(ProjectRoot(project), "deploy-settings.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<StoredDeploySettings>(File.ReadAllText(path), _json)
                ?? throw new JsonException("Deploy settings are empty.")
            : new(DeployClasses.K2, false, []);
    }

    internal DeploySettingsResponse ReadSettings(string project)
    {
        var settings = LoadSettings(project);
        var deployClass = DeployClasses.Effective(settings.DeployClass);
        var limits = settings.Limits();
        return new(deployClass, settings.HoldAutomatic, QuickChangeModes.Effective(settings.QuickChanges),
            BetaReleaseModes.Effective(settings.BetaReleaseBy, deployClass), limits.Goal, limits.HoldLine) { QuickScope = settings.QuickScope ?? QuickScopes.Interface };
    }

    /// <summary>
    /// Sets the choices of a project while Studio creates it, without an audit
    /// entry because nobody changed a setting. Returns the choices before, so a
    /// failed creation can put them back.
    /// </summary>
    internal DeployProjectChoices InitializeChoices(string project, DeployProjectChoices choices)
    {
        lock (_auditGate)
        {
            var old = LoadSettings(project);
            WriteSettings(project, old with { QuickChanges = choices.QuickChanges, BetaReleaseBy = choices.BetaReleaseBy });
            return new(QuickChangeModes.Effective(old.QuickChanges),
                BetaReleaseModes.Effective(old.BetaReleaseBy, DeployClasses.Effective(old.DeployClass)));
        }
    }

    /// <summary>
    /// Saves the settings with their audit entry. A class K3 project stores the
    /// Owner as <c>betaReleaseBy</c>, so a later change of the class does not
    /// bring an earlier choice back.
    /// </summary>
    internal DeploySettingsResponse SaveSettings(string project, DeploySettingsRequest request, string actor, DateTime now)
    {
        lock (_auditGate)
        {
            var old = LoadSettings(project);
            var held = request.HoldAutomatic ?? old.HoldAutomatic;
            var oldClass = DeployClasses.Effective(old.DeployClass);
            var deployClass = request.DeployClass ?? oldClass;
            var oldQuick = QuickChangeModes.Effective(old.QuickChanges);
            var quick = request.QuickChanges ?? oldQuick;
            var oldReleaseBy = BetaReleaseModes.Effective(old.BetaReleaseBy, oldClass);
            var releaseBy = BetaReleaseModes.Effective(request.BetaReleaseBy ?? oldReleaseBy, deployClass);
            var oldLimits = old.Limits();
            var limits = new QuickChangeLimits(request.QuickChangeGoal ?? oldLimits.Goal, request.QuickChangeHoldLine ?? oldLimits.HoldLine);
            var oldScope = old.QuickScope ?? QuickScopes.Interface;
            var scope = request.QuickScope ?? oldScope;
            var saved = new DeploySettingsResponse(deployClass, held, quick, releaseBy, limits.Goal, limits.HoldLine) { QuickScope = scope };
            if (oldClass == deployClass && old.HoldAutomatic == held && oldQuick == quick && oldReleaseBy == releaseBy
                && oldScope == scope && oldLimits == limits) return saved;

            var entry = new DeployAuditEntry(now, actor, "deploy-settings-changed", null, null, null,
                $"Deploy class {oldClass} to {deployClass}. Automatic hold {old.HoldAutomatic} to {held}. "
                + $"Quick changes {oldQuick} to {quick}. Quick scope {oldScope} to {scope}. Beta release by {oldReleaseBy} to {releaseBy}. "
                + $"Quick change goal {oldLimits.Goal} to {limits.Goal}. Hold line {oldLimits.HoldLine} to {limits.HoldLine}.");
            WriteSettings(project, new(deployClass, held, [.. old.Changes, entry], quick, releaseBy, limits.Goal, limits.HoldLine, scope));
            return saved;
        }
    }

    private void WriteSettings(string project, StoredDeploySettings settings)
    {
        var root = ProjectRoot(project);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "deploy-settings.json");
        var temporary = WriteFlushed(path, settings);
        try { File.Move(temporary, path, overwrite: true); }
        finally { File.Delete(temporary); }
    }

    /// <summary>Newest first, including settings changes committed with the settings.</summary>
    public IReadOnlyList<DeployAuditEntry> ReadAudit(string project, int limit)
    {
        var path = Path.Combine(ProjectRoot(project), "audit.jsonl");
        lock (_auditGate)
        {
            var settings = LoadSettings(project).Changes.Reverse();
            var runs = File.Exists(path)
                ? File.ReadLines(path).Where(line => line.Length > 0)
                    .Select(line => JsonSerializer.Deserialize<DeployAuditEntry>(line, _line)!).Reverse()
                : Enumerable.Empty<DeployAuditEntry>();
            return runs.Concat(settings).OrderByDescending(entry => entry.AtUtc).Take(limit).ToArray();
        }
    }

    /// <summary>The quick changes of a project in the order they were recorded (AGT-5565).</summary>
    public IReadOnlyList<QuickChangeRecord> ReadQuickChanges(string project)
    {
        var path = Path.Combine(ProjectRoot(project), "quick-changes.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<QuickChangeRecord>>(File.ReadAllText(path), _json) ?? []
            : [];
    }

    /// <summary>Adds the record of a card, or replaces it: a card has one quick change.</summary>
    public void SaveQuickChange(QuickChangeRecord record) => SaveQuickChange(record, _ => true);

    /// <summary>
    /// Saves only while the stored record of the card, or null, still passes
    /// <paramref name="expected"/>. Returns whether it did (AGT-5568).
    /// </summary>
    public bool SaveQuickChange(QuickChangeRecord record, Func<QuickChangeRecord?, bool> expected)
    {
        lock (_quickChangeGate)
        {
            var records = ReadQuickChanges(record.Project).ToList();
            var index = records.FindIndex(item =>
                string.Equals(item.CardKey, record.CardKey, StringComparison.OrdinalIgnoreCase));
            if (!expected(index < 0 ? null : records[index])) return false;
            if (index < 0) records.Add(record);
            else records[index] = record;
            var root = ProjectRoot(record.Project);
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "quick-changes.json");
            DurableFile.Write(path, stream => JsonSerializer.Serialize(stream, records, _json));
        }
        QuickChangeSaved?.Invoke(record.Project);
        return true;
    }

    /// <summary>
    /// The documents, instructions and team members that differ between two release
    /// commits (AGT-4788). Commits are immutable, so a stored set is final.
    /// </summary>
    public ReleaseChangeSet? ReadReleaseChanges(string project, string fromCommit, string toCommit)
    {
        var path = ReleaseChangesPath(project, fromCommit, toCommit);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ReleaseChangeSet>(File.ReadAllText(path), ReleaseChangesJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Written once like a release: a flushed temporary file moved into place without overwrite.</summary>
    public void SaveReleaseChanges(string project, ReleaseChangeSet changes)
    {
        var path = ReleaseChangesPath(project, changes.FromCommit, changes.ToCommit);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) return;
        var temporary = WriteFlushed(path, changes, ReleaseChangesJson);
        try
        {
            File.Move(temporary, path, overwrite: false);
        }
        catch (IOException exception) when (File.Exists(path))
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "A concurrent writer stored the same immutable release changes first");
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private string ReleaseChangesPath(string project, string fromCommit, string toCommit)
    {
        if (!IsCommit(fromCommit) || !IsCommit(toCommit))
            throw new ArgumentException("Invalid release commit.");
        return Path.Combine(ProjectRoot(project), "release-changes",
            fromCommit.ToLowerInvariant() + "-" + toCommit.ToLowerInvariant() + ".json");
    }

    /// <summary>A full or abbreviated commit id, the only names a release change set is stored under.</summary>
    public static bool IsCommit(string value)
        => value.Length is >= 7 and <= 64 && value.All(char.IsAsciiHexDigit);

    private ReleaseRecord ReadRelease(string path)
        => JsonSerializer.Deserialize<ReleaseRecord>(File.ReadAllText(path), _json) is { Release: not null } record
            ? record with { Environments = record.Environments ?? [] }
            : throw new JsonException($"Release file {Path.GetFileName(path)} has no release.");

    private string WriteFlushed<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, options ?? _json);
            stream.Flush(flushToDisk: true);
        }
        return temporary;
    }

    private string ProjectRoot(string project) => Path.Combine(_configuration["TaskRepository"]
            ?? throw new InvalidOperationException("TaskRepository is required."),
        "deployments", "projects", ProjectEnvironmentService.SafeProjectName(project));

    private static string SafeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
            throw new ArgumentException("Invalid deployment id.", nameof(id));
        return id;
    }
}
