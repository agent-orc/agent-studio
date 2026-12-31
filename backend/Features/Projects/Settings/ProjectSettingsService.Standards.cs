using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Integration;

namespace AgentStudio.Projects;

public sealed record ProjectSettingResponse(string Project, JsonElement Value);
public sealed record StandardResponse(string Id, string Type, JsonElement Standard, JsonElement BuiltIn,
    int Following, IReadOnlyList<ProjectSettingResponse> Own, bool OwnerOnly, bool SecondFactor);
public sealed record EffectiveSettingResponse(string Id, JsonElement Value, string Source, JsonElement Standard);
public sealed record SettingImpactResponse(string Project, JsonElement OldValue, JsonElement NewValue);
public sealed record SettingPreviewResponse(string Id, bool OwnerOnly, bool SecondFactor, IReadOnlyList<SettingImpactResponse> Projects);
public sealed record SettingsResponse<T>(long Version, IReadOnlyList<T> Settings);

public partial class ProjectSettingsService
{
    private readonly ProjectRegistry? _projects;
    private readonly WorkspaceSettingsService? _workspaces;
    private readonly CliQuotaWaitPolicyService? _quota;
    private readonly IHttpContextAccessor? _http;
    private readonly TimeProvider _clock;

    private string[] ProjectNames() => (_projects?.List().Select(project => project.DisplayName) ?? [])
        .Union(_config.GetSection("WatchPaths").GetChildren().Select(entry => entry["Name"]).OfType<string>(),
            StringComparer.OrdinalIgnoreCase).ToArray();
    private WorkspaceSettings? WorkspaceFor(string name) =>
        _workspaces?.Get(_projects?.FindByIdOrDisplayName(name)?.WorkspaceId);

    private JsonElement DefaultValue(SettingDefinition setting) => setting.Property switch
    {
        nameof(ProjectSettings.MaxAutoReissueAttempts) => JsonSerializer.SerializeToElement(
            _config.GetValue("ReviewDecisionOrchestrator:MaxAutoReissueAttempts", 2)),
        nameof(ProjectSettings.WaitOnQuotaEnabled) when _quota != null => JsonSerializer.SerializeToElement(_quota.GetGlobal().Enabled),
        nameof(ProjectSettings.WaitOnQuotaThresholdMinutes) when _quota != null => JsonSerializer.SerializeToElement(_quota.GetGlobal().ThresholdMinutes),
        _ => setting.BuiltIn,
    };

    private JsonElement Standard(SettingDefinition setting, SettingValues standards)
        => standards.TryGetValue(setting.Id, out var value) ? value : DefaultValue(setting);

    private static JsonElement? WorkspaceValue(SettingDefinition setting, WorkspaceSettings? workspace)
        => workspace is not null && setting.Workspace?.Invoke(workspace) is { } value
            ? JsonSerializer.SerializeToElement(value) : null;

    // Preserve nullable representations when an existing consumer supplies the platform fallback.
    private ProjectSettings EffectiveLocked(string key, WorkspaceSettings? workspace)
        => ApplyValues(_cache.GetValueOrDefault(key) ?? new(), _own.GetValueOrDefault(key), workspace, _installation.Standards);

    private static ProjectSettings ApplyValues(ProjectSettings current, SettingValues? own, WorkspaceSettings? workspace,
        SettingValues standards)
    {
        if (standards.Count == 0 && workspace is null) return ProjectExecutionPolicy.Migrate(current);
        foreach (var setting in SettingCatalogue.All)
        {
            if (setting.IsDeploy || own?.ContainsKey(setting.Id) == true) continue;
            if (WorkspaceValue(setting, workspace) is { } inherited || standards.TryGetValue(setting.Id, out inherited))
                current = setting.Write!(current, inherited);
        }
        if (standards.ContainsKey("pickupMode") && own?.ContainsKey("pickupMode") != true)
        {
            var mode = PickupModes.ToRunnerMode(current.PickupMode);
            current = current with { RunnerMode = mode, DesiredRunnerMode = mode };
        }
        return ProjectExecutionPolicy.Migrate(current);
    }

    private EffectiveSettingResponse Resolve(SettingDefinition setting, SettingValues? own, WorkspaceSettings? workspace,
        SettingValues standards)
    {
        var standard = Standard(setting, standards);
        if (own is not null && own.TryGetValue(setting.Id, out var value))
            return new(setting.Id, value, "project", standard);
        if (WorkspaceValue(setting, workspace) is { } candidate)
            return new(setting.Id, candidate, "workspace", standard);
        return new(setting.Id, standard, "standard", standard);
    }

    private string[] NamesLocked(IEnumerable<string> known) => known.Union(_cache.Keys, StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public SettingsResponse<StandardResponse> Standards()
    {
        EnsureLoaded();
        var known = ProjectNames();
        var workspaces = known.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(
            name => name, WorkspaceFor, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            var names = NamesLocked(known);
            return new(_version, SettingCatalogue.All.Select(setting =>
            {
                var overrides = names.Where(name => _own.GetValueOrDefault(name)?.ContainsKey(setting.Id) == true)
                    .Select(name => new ProjectSettingResponse(name, _own[name][setting.Id])).ToArray();
                return new StandardResponse(setting.Id, setting.Type, Standard(setting, _installation.Standards),
                    DefaultValue(setting), names.Count(name => _own.GetValueOrDefault(name)?.ContainsKey(setting.Id) != true
                        && WorkspaceValue(setting, workspaces.GetValueOrDefault(name)) is null),
                    overrides, setting.OwnerOnly, setting.SecondFactor);
            }).ToArray());
        }
    }

    public SettingsResponse<EffectiveSettingResponse> Effective(string project)
    {
        EnsureLoaded();
        var workspace = WorkspaceFor(project);
        lock (_lock)
        {
            var key = ResolveAliasLocked(project);
            var own = _own.GetValueOrDefault(key);
            var settings = ResolvedValues(_cache.GetValueOrDefault(key) ?? new(), own, workspace, _installation.Standards);
            return new(_version, settings.Values.ToArray());
        }
    }

    private Dictionary<string, EffectiveSettingResponse> ResolvedValues(ProjectSettings raw, SettingValues? own,
        WorkspaceSettings? workspace, SettingValues standards)
    {
        var settings = SettingCatalogue.All.Select(s => Resolve(s, own, workspace, standards)).ToDictionary(s => s.Id);
        var execution = ApplyValues(raw, own, workspace, standards);
        if (execution.IntegrationGateReviewReuse is null)
            settings["integrationGateReviewReuse"] = settings["integrationGateReviewReuse"] with
                { Value = JsonSerializer.SerializeToElement(IntegrationGateReusePolicy.IsEnabled(execution)) };
        var deployment = DeploymentValues(own, standards);
        foreach (var setting in SettingCatalogue.Deployment)
            settings[setting.Id] = settings[setting.Id] with { Value = setting.ReadDeploy!(deployment) };
        return settings;
    }

    public SettingsResponse<SettingChangeResponse> Changes()
    {
        EnsureLoaded();
        lock (_lock) return new(_version, _installation.History.ToArray());
    }

    private static ProjectSettings ApplyPatch(ProjectSettings current, Dictionary<string, JsonElement> patch)
    {
        foreach (var (id, value) in patch)
        {
            var setting = SettingCatalogue.ById[id];
            if (setting.Write is null) continue;
            var reset = value.ValueKind == JsonValueKind.Null;
            current = setting.Write(current, reset ? setting.Read!(ProjectExecutionPolicy.Migrate(new())) : value);
        }
        if (patch.ContainsKey("pickupMode"))
        {
            var mode = PickupModes.ToRunnerMode(current.PickupMode);
            current = current with { RunnerMode = mode, DesiredRunnerMode = mode };
        }
        return current;
    }

    private void CommitLocked(string? project, Dictionary<string, JsonElement> patch, string actor,
        ProjectSettings? updated = null, Guid? reverts = null, DeployAuditEntry? audit = null,
        IReadOnlyList<SettingPreviewResponse>? impacts = null)
    {
        var before = _installation;
        var previous = project is null ? before.Standards : _own.GetValueOrDefault(project);
        var original = project is null ? null : _cache.GetValueOrDefault(project);
        var next = previous is null ? new() : new SettingValues(previous);
        var edits = new List<SettingEditResponse>();
        foreach (var (id, value) in patch)
        {
            JsonElement? old = next.TryGetValue(id, out var prior) ? prior : null;
            next.Assign(id, value);
            JsonElement? replacement = next.TryGetValue(id, out var changed) ? changed : null;
            if (reverts is not null || !SettingCatalogue.Equal(old, replacement))
                edits.Add(new(id, old, replacement));
        }
        if (edits.Count == 0 && (updated is null || updated == original) && audit is null) return;

        if (edits.Count > 0)
        {
            var change = new SettingChangeResponse(Guid.NewGuid(), _clock.GetUtcNow().UtcDateTime, actor, project, edits, reverts);
            _installation = before with { History = [change, .. before.History.Take(199)] };
        }
        if (project is null) _installation = _installation with { Standards = next };
        else
        {
            var current = updated ?? ApplyPatch(original ?? new(), patch);
            _cache[project] = current;
            _own[project] = next;
            if (audit is not null || patch.Keys.Any(id => SettingCatalogue.ById[id].IsDeploy))
            {
                var log = new Dictionary<string, List<DeployAuditEntry>>(before.DeployAudit, StringComparer.OrdinalIgnoreCase);
                log.TryAdd(project, []);
                if (audit is not null) log[project] = [.. log[project], audit];
                _installation = _installation with { DeployAudit = log };
            }
        }
        try
        {
            if (impacts is not null)
                _installation = _installation with { PendingEffects = SettingEffect.Merge(before.PendingEffects, impacts) };
            PersistStrict();
        }
        catch
        {
            _installation = before;
            if (project is not null)
            {
                if (previous is null) _own.Remove(project);
                else _own[project] = previous;
                if (original is null) _cache.Remove(project);
                else _cache[project] = original;
            }
            throw;
        }
    }
}
