using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Deploy;

namespace AgentStudio.Projects;

internal sealed class SettingValues : Dictionary<string, JsonElement>
{
    public SettingValues() { }
    public SettingValues(SettingValues source) : base(source) { }

    internal void Assign(string id, JsonElement? value)
    {
        if (value is null or { ValueKind: JsonValueKind.Null }) Remove(id);
        else this[id] = value.Value;
    }
}

public sealed record SettingEditResponse(string Id, JsonElement? OldValue, JsonElement? NewValue);
public sealed record SettingChangeResponse(Guid Id, DateTime AtUtc, string Actor, string? Project,
    IReadOnlyList<SettingEditResponse> Changes, Guid? Reverts = null);

internal sealed record RegistrationDefaults(string Branch, string? Visibility, bool Hosted, Guid RegistrationId = default);

internal sealed record InstallationSettings(long Version, SettingValues Standards,
    IReadOnlyList<SettingChangeResponse> History, Dictionary<string, List<DeployAuditEntry>> DeployAudit)
{
    public IReadOnlyList<SettingEffect> PendingEffects { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, RegistrationDefaults>? PendingRegistrations { get; init; }
}

public partial class ProjectSettingsService
{
    private const string InstallationKey = "$installation";
    private InstallationSettings _installation = new(0, new(), [], new(StringComparer.OrdinalIgnoreCase));
    private Dictionary<string, SettingValues> _own = new(StringComparer.OrdinalIgnoreCase);
    private Exception? _migrationFailure;
    private readonly HashSet<string> _unreadableDeployments = new(StringComparer.OrdinalIgnoreCase);
    private bool _deployFolderUnreadable;
    private static readonly JsonSerializerOptions Storage = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    private bool IsRegistrationPendingOnDisk(string projectName, Guid registrationId)
    {
        // A callback from an earlier service instance can still see its own cached registration.
        var root = JsonNode.Parse(File.ReadAllText(ResolveStorePath()));
        var pending = root?[InstallationKey]?[nameof(InstallationSettings.PendingRegistrations)]
            ?.Deserialize<Dictionary<string, RegistrationDefaults>>(Storage);
        return pending?.Any(entry => string.Equals(entry.Key, projectName, StringComparison.OrdinalIgnoreCase)
            && entry.Value.RegistrationId == registrationId) == true;
    }

    private void LoadSettings(string path)
    {
        _installation = new(0, new(), [], new(StringComparer.OrdinalIgnoreCase));
        _cache.Clear();
        _own.Clear();
        _migrationFailure = null;
        _unreadableDeployments.Clear();
        _deployFolderUnreadable = false;
        _version = 0;
        var existing = File.Exists(path);
        var original = existing ? File.ReadAllText(path) : null;
        var root = original is null ? new JsonObject() : JsonNode.Parse(original)?.AsObject()
            ?? throw new JsonException("Project settings are empty.");
        var legacy = !root.TryGetPropertyValue(InstallationKey, out var metadata);
        if (!legacy)
        {
            _installation = metadata?.Deserialize<InstallationSettings>(Storage)
                ?? throw new JsonException("Missing installation settings.");
            _installation = _installation with
            {
                DeployAudit = new(_installation.DeployAudit, StringComparer.OrdinalIgnoreCase),
                PendingRegistrations = _installation.PendingRegistrations is { } pending
                    ? new(pending, StringComparer.OrdinalIgnoreCase) : null,
            };
            root.Remove(InstallationKey);
            _version = _installation.Version;
        }

        var defaults = new ProjectSettings();
        foreach (var (project, node) in root)
        {
            var fields = node?.AsObject() ?? throw new JsonException($"Empty settings for {project}.");
            var current = ProjectExecutionPolicy.Migrate(fields.Deserialize<ProjectSettings>(Storage)!);
            var own = new SettingValues();
            var stored = fields.Select(field => field.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var definition in SettingCatalogue.All)
            {
                if (definition.IsDeploy)
                {
                    if (!legacy && fields[definition.Property] is { } deploy)
                        own[definition.Id] = deploy.Deserialize<JsonElement>();
                    continue;
                }
                var value = definition.Read!(current);
                if (value.ValueKind == JsonValueKind.Null) continue;
                // Workspace overrides are intentional even when equal to the platform fallback.
                if (legacy ? definition.Workspace is not null || !SettingCatalogue.Equal(value, DefaultValue(definition))
                    : stored.Contains(definition.Property))
                    own[definition.Id] = value;
                else if (legacy && definition.Read(defaults).ValueKind == JsonValueKind.Null
                    && definition.Property is not (nameof(ProjectSettings.PickupMode) or nameof(ProjectSettings.ExecutionLocation)))
                    current = definition.Write!(current, JsonSerializer.SerializeToElement<object?>(null));
            }
            _cache.Add(project, current);
            _own.Add(project, own);
        }

        try
        {
            if (legacy) ImportDeploySettings(Path.GetDirectoryName(path)!);
            var pipelineChanged = MigrateLegacyPipelineSettings();
            var migrate = legacy && (existing || _cache.Count > 0);
            if (_migrationFailure is not null || (!migrate && !pipelineChanged)) return;

            if (legacy && existing)
            {
                var backup = path + ".before-standards";
                if (!File.Exists(backup) || File.ReadAllText(backup) != original)
                    _fileWriter.Write(backup, original!);
            }
            WriteInstallation(path);
        }
        catch (Exception ex)
        {
            _migrationFailure = ex;
            _logger.LogError(ex, "Project settings migration failed at {Path}. Using the original values until restart.", path);
        }
    }

    private void ImportDeploySettings(string root)
    {
        var directory = Path.Combine(root, "deployments", "projects");
        if (!Directory.Exists(directory)) return;
        string[] folders;
        try { folders = Directory.GetDirectories(directory); }
        catch
        {
            // Nobody knows which projects were held, so all of them are.
            _deployFolderUnreadable = true;
            foreach (var project in _cache.Keys) HoldUnreadableDeployment(project);
            throw;
        }
        foreach (var folder in folders)
        {
            var project = Uri.UnescapeDataString(Path.GetFileName(folder));
            var file = Path.Combine(folder, "deploy-settings.json");
            if (!File.Exists(file)) continue;
            try
            {
                ImportDeployment(project, file);
            }
            catch (Exception ex)
            {
                _migrationFailure = ex;
                HoldUnreadableDeployment(project);
                _logger.LogError(ex, "Failed to migrate deploy settings at {File}. Keeping readable settings until restart.", file);
            }
        }
    }

    private void ImportDeployment(string project, string file)
    {
        var (settings, audit) = DeployStore.ReadLegacySettings(file);
        var own = new SettingValues(_own.GetValueOrDefault(project) ?? new());
        foreach (var definition in SettingCatalogue.Deployment)
        {
            var value = definition.ReadDeploy!(settings);
            if (!SettingCatalogue.Equal(value, definition.BuiltIn)) own[definition.Id] = value;
        }
        _cache.TryAdd(project, new());
        _own[project] = own;
        _installation.DeployAudit[project] = [.. audit];
    }

    private void WriteInstallation(string path, bool advanceVersion = true)
    {
        if (_migrationFailure is not null)
            throw new IOException("Project settings migration needs a restart.", _migrationFailure);
        var next = advanceVersion ? _installation with { Version = _version + 1 } : _installation;
        var root = new JsonObject { [InstallationKey] = JsonSerializer.SerializeToNode(next) };
        foreach (var (key, settings) in _cache)
        {
            // Normalize the old execution mirrors before dropping inherited canonical fields.
            // Otherwise a cleared remote assignment can reappear through ExecutionRunner on reload.
            var fields = JsonSerializer.SerializeToNode(ProjectExecutionPolicy.Migrate(settings))!.AsObject();
            var own = _own.GetValueOrDefault(key);
            foreach (var definition in SettingCatalogue.All)
            {
                if (own is not null && own.TryGetValue(definition.Id, out var value))
                {
                    if (definition.Property is not (nameof(ProjectSettings.BriefCheck) or nameof(ProjectSettings.Testing)))
                        fields[definition.Property] = JsonNode.Parse(value.GetRawText());
                }
                else if (definition.Property == nameof(ProjectSettings.BriefCheck)
                    && settings.BriefCheck is { CliType: not null } or { Model: not null } or { ThinkingLevel: not null })
                    fields[definition.Property]!.AsObject().Remove(nameof(BriefCheckSetting.Enabled));
                else fields.Remove(definition.Property);
            }
            root.Add(key, fields);
        }
        try { _fileWriter.Write(path, root.ToJsonString(Storage)); }
        catch (DirectoryDurabilityException)
        {
            // The rename may already be visible. Force a fresh read before accepting another version.
            _loaded = false;
            throw;
        }
        _installation = next;
        _version = next.Version;
    }

    private void SaveOwnLocked(string key, ProjectSettings updated, params string?[] properties)
    {
        var patch = new Dictionary<string, JsonElement>();
        foreach (var property in properties)
        {
            if (property is null) continue;
            var definition = SettingCatalogue.ByProperty[property];
            patch.Add(definition.Id, definition.Read!(updated));
        }
        var actor = _http?.HttpContext is { } context ? OperatorEndpoints.Actor(context) : "project-settings";
        CommitLocked(key, patch, actor, updated);
    }
}
