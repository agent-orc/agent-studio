using System.Text.Json;
using AgentStudio.Deploy;

namespace AgentStudio.Projects;

public partial class ProjectSettingsService
{
    private static DeploySettingsResponse DeploymentValues(SettingValues? own, SettingValues standards)
    {
        var result = new DeploySettingsResponse(DeployClasses.K2, false, QuickChangeModes.Off, BetaReleaseModes.Owner);
        foreach (var setting in SettingCatalogue.Deployment)
        {
            if (own is not null && own.TryGetValue(setting.Id, out var value))
                result = setting.WriteDeploy!(result, value);
            else if (standards.TryGetValue(setting.Id, out value))
                result = setting.WriteDeploy!(result, value);
        }
        return result with { BetaReleaseBy = BetaReleaseModes.Effective(result.BetaReleaseBy, result.DeployClass) };
    }

    internal DeploySettingsResponse Deployment(string project)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(project);
            // An old deploy store can be restored after the first settings read. Import it only
            // until the installation file records this project's deployment or its migration.
            if (_migrationFailure is null && !_installation.DeployAudit.ContainsKey(key) && _config["TaskRepository"] is { } root)
            {
                var file = Path.Combine(root, "deployments", "projects", ProjectEnvironmentService.SafeProjectName(key), "deploy-settings.json");
                if (File.Exists(file)) RestoreDeploymentLocked(key, file);
            }
            return DeploymentValues(_own.GetValueOrDefault(key), _installation.Standards);
        }
    }

    private void RestoreDeploymentLocked(string project, string file)
    {
        var previous = _own.GetValueOrDefault(project);
        var cached = _cache.ContainsKey(project);
        try
        {
            ImportDeployment(project, file);
            PersistStrict();
        }
        catch
        {
            _installation.DeployAudit.Remove(project);
            if (!cached) _cache.Remove(project);
            if (previous is null) _own.Remove(project);
            else _own[project] = previous;
            throw;
        }
    }

    internal IReadOnlyList<DeployAuditEntry> DeploymentAudit(string project)
    {
        EnsureLoaded();
        lock (_lock) return _installation.DeployAudit.GetValueOrDefault(ResolveAliasLocked(project))?.ToArray() ?? [];
    }

    internal DeploySettingsResponse UpdateDeployment(string project, DeploySettingsRequest request, string actor,
        Func<DeploySettingsResponse, DeploySettingsResponse, DeployAuditEntry?>? audit)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(project);
            var prior = DeploymentValues(_own.GetValueOrDefault(key), _installation.Standards);
            var patch = JsonSerializer.SerializeToElement(request, SettingCatalogue.Web).EnumerateObject()
                .Where(field => field.Value.ValueKind != JsonValueKind.Null).ToDictionary(field => field.Name, field => field.Value);
            if (request.DeployClass == DeployClasses.K3)
                patch["betaReleaseBy"] = JsonSerializer.SerializeToElement(BetaReleaseModes.Owner);
            var own = new SettingValues(_own.GetValueOrDefault(key) ?? new());
            foreach (var (id, value) in patch) own[id] = value;
            var saved = DeploymentValues(own, _installation.Standards);
            if (new QuickChangeLimits(saved.QuickChangeGoal, saved.QuickChangeHoldLine).Refusal() is { } refusal)
                throw new ArgumentException(refusal);
            var entry = audit?.Invoke(prior, saved);
            CommitLocked(key, patch, actor, audit: entry);
            return audit is null ? prior : saved;
        }
    }
}
