using System.Text.Json;
using AgentStudio.Deploy;

namespace AgentStudio.Projects;

internal sealed record SettingsMutation(string? Project, Dictionary<string, JsonElement> Changes, Guid? Reverts = null);

internal sealed record SettingPlan(long Version, IReadOnlyList<SettingPreviewResponse> Changes, bool Saved);

public partial class ProjectSettingsService
{
    internal SettingsMutation? Undo(Guid id)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var change = _installation.History.FirstOrDefault(entry => entry.Id == id);
            if (change is null) return null;
            return new(change.Project is null ? null : ResolveAliasLocked(change.Project),
                change.Changes.ToDictionary(edit => edit.Id, edit => edit.OldValue ?? JsonSerializer.SerializeToElement<object?>(null)), id);
        }
    }

    internal SettingPlan? Process(SettingsMutation mutation, long? expected, string actor, string[] known,
        Action<SettingDefinition, JsonElement> validate, Action<string, DeploySettingsResponse, DeploySettingsResponse> checkDeploy,
        Action<SettingPlan> confirm, Action<string> authorize)
    {
        EnsureLoaded();
        var target = mutation.Project;
        var workspaces = known.Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, WorkspaceFor, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            if (expected is not null && expected != _version) return null;
            if (mutation.Reverts is { } id && _installation.History.Any(entry => entry.Reverts == id))
                throw new ArgumentException("This change has already been reverted.");
            var names = target is null ? NamesLocked(known) : [target];
            if (expected is not null)
                foreach (var name in names) authorize(name);
            var standards = _installation.Standards;
            var prior = target is null ? standards : _own.GetValueOrDefault(target);
            var proposed = prior is null ? new() : new SettingValues(prior);
            var impacts = new Dictionary<string, List<SettingImpactResponse>>();
            var patch = new Dictionary<string, JsonElement>();
            foreach (var (key, value) in mutation.Changes)
            {
                if (!SettingCatalogue.ById.TryGetValue(key, out var setting))
                    throw new ArgumentException($"Unknown setting '{key}'.");
                if (value.ValueKind != JsonValueKind.Null)
                {
                    if (!setting.Valid(value)) throw new ArgumentException($"Invalid value for '{key}'.");
                    validate(setting, value);
                }
                // Keep the canonical, typed form in the preview, file and history.
                var normalized = setting.Write is null || value.ValueKind == JsonValueKind.Null
                    ? value.Clone() : setting.Read!(setting.Write(new(), value));
                patch.Add(key, normalized);
                proposed.Assign(key, normalized);
                impacts.Add(key, []);
            }
            if (impacts.Count == 0) throw new ArgumentException("Supply at least one setting.");
            var nextStandards = target is null ? proposed : standards;
            if (target is null) ValidateLimits(DeploymentValues(null, nextStandards));
            if (target is null && patch.TryGetValue("quickScope", out var scope)
                && scope.GetString() == QuickScopes.InterfaceAndServer)
                throw new ArgumentException("Only a Studio source project can select the server scope.");

            foreach (var name in names)
            {
                var raw = _cache.GetValueOrDefault(name) ?? new();
                var own = _own.GetValueOrDefault(name);
                var nextOwn = target is null ? own : proposed;
                var workspace = workspaces.GetValueOrDefault(name);
                var oldSettings = ResolvedValues(raw, own, workspace, standards);
                var nextRaw = target is null ? raw : ApplyPatch(raw, patch);
                var newSettings = ResolvedValues(nextRaw, nextOwn, workspace, nextStandards);
                var oldDeploy = DeploymentValues(own, standards);
                var newDeploy = DeploymentValues(nextOwn, nextStandards);
                ValidateLimits(newDeploy);
                if (patch.TryGetValue("betaReleaseBy", out var by) && by.GetString() == BetaReleaseModes.ReleaseManager
                    && newDeploy.DeployClass == DeployClasses.K3 && (target is not null || own?.ContainsKey("betaReleaseBy") != true))
                    throw new ArgumentException(BetaReleasePolicy.OwnerOnlyClass);
                checkDeploy(name, oldDeploy, newDeploy);
                foreach (var (key, setting) in newSettings)
                {
                    var previous = oldSettings[key].Value;
                    if (SettingCatalogue.Equal(previous, setting.Value)) continue;
                    if (!impacts.TryGetValue(key, out var projects)) impacts.Add(key, projects = []);
                    projects.Add(new(name, previous, setting.Value));
                }
            }

            var response = impacts.Select(pair =>
            {
                var setting = SettingCatalogue.ById[pair.Key];
                var restricted = setting.Property == nameof(ProjectSettings.ExecutionLocation)
                    && pair.Value.Any(item => !ProjectExecutionSecurityPolicy.MaySelectLocation(
                        SecurityProfiles.IsNetworked(_config), null, item.OldValue.GetString()!, item.NewValue.GetString()!));
                return new SettingPreviewResponse(setting.Id, setting.OwnerOnly || restricted, setting.SecondFactor, pair.Value);
            }).ToArray();
            if (expected is not null)
            {
                confirm(new(_version, response, false));
                CommitLocked(target, patch, actor, reverts: mutation.Reverts, impacts: response);
            }
            return new(_version, response, expected is not null);
        }
    }

    private static void ValidateLimits(DeploySettingsResponse deployment)
    {
        if (new QuickChangeLimits(deployment.QuickChangeGoal, deployment.QuickChangeHoldLine).Refusal() is { } error)
            throw new ArgumentException(error);
    }
}
