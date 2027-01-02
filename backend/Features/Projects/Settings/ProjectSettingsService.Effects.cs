using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Runner;

namespace AgentStudio.Projects;

internal sealed record SettingEffect(string Project, string Property, JsonElement OldValue, JsonElement NewValue)
{
    internal const string Replan = "Replan";

    // A newer impact supersedes an unfinished action for the same project and setting.
    internal static IReadOnlyList<SettingEffect> Merge(IReadOnlyList<SettingEffect> pending,
        IReadOnlyList<SettingPreviewResponse> changes)
    {
        var effects = pending.ToDictionary(effect => (effect.Project.ToUpperInvariant(), effect.Property));
        foreach (var change in changes)
        {
            var property = SettingCatalogue.ById[change.Id].Property;
            foreach (var impact in change.Projects)
            {
                var project = impact.Project.ToUpperInvariant();
                var effect = new SettingEffect(impact.Project, property, impact.OldValue, impact.NewValue);
                if (property is nameof(ProjectSettings.Testing) or nameof(ProjectSettings.BatchGate))
                    effects[(project, Replan)] = effect with { Property = Replan };
                var required = property switch
                {
                    nameof(ProjectSettings.Testing) or nameof(ProjectSettings.PickupMode) => true,
                    nameof(ProjectSettings.CauseBreakerEnabled) => !impact.NewValue.GetBoolean(),
                    nameof(DeploySettingsResponse.HoldAutomatic) => impact.NewValue.GetBoolean(),
                    _ => false,
                };
                if (required) effects[(project, property)] = effect;
                else effects.Remove((project, property));
            }
        }
        return effects.Values.OrderBy(effect => effect.Property == Replan).ToArray();
    }
}

public partial class ProjectSettingsService
{
    private readonly SemaphoreSlim _effectLock = new(1, 1);

    internal async Task<T> WithEffectLockAsync<T>(IServiceProvider services, bool testing, Func<T> apply, CancellationToken ct)
    {
        await _effectLock.WaitAsync(ct);
        try
        {
            if (!testing && !PendingEffects().Any(effect => effect.Property == nameof(ProjectSettings.Testing)))
                return apply();
            return await services.GetRequiredService<BatchGatePilotService>().WithStrategyLockAsync(apply, ct);
        }
        finally { _effectLock.Release(); }
    }

    internal IReadOnlyList<SettingEffect> PendingEffects()
    {
        EnsureLoaded();
        lock (_lock) return _installation.PendingEffects;
    }

    // The settings replacement includes the pending actions. Acknowledge only successful
    // callbacks, without changing the version the caller just received.
    internal void ApplyPendingEffects(IServiceProvider services)
    {
        var pending = PendingEffects();
        if (pending.Count == 0) return;
        var failed = new List<SettingEffect>();
        foreach (var effect in pending)
        {
            try
            {
                if (StillRequired(effect)) ApplyEffect(effect, services);
            }
            catch (Exception ex)
            {
                failed.Add(effect);
                _logger.LogError(ex, "Will retry settings action {Property} for {Project}.", effect.Property, effect.Project);
            }
        }
        if (failed.Count == pending.Count) return;
        lock (_lock)
        {
            var before = _installation;
            _installation = before with { PendingEffects = failed };
            try { WriteInstallation(ResolveStorePath(), advanceVersion: false); }
            catch (Exception ex)
            {
                _installation = before;
                _logger.LogError(ex, "Could not acknowledge settings actions. They will be retried.");
            }
        }
    }

    // A single-setting endpoint can supersede an action between attempts.
    private bool StillRequired(SettingEffect effect)
    {
        if (effect.Property == SettingEffect.Replan) return true;
        var definition = SettingCatalogue.ByProperty[effect.Property];
        lock (_lock)
        {
            var key = ResolveAliasLocked(effect.Project);
            var own = _own.GetValueOrDefault(key);
            var current = definition.IsDeploy
                ? definition.ReadDeploy!(DeploymentValues(own, _installation.Standards))
                : Resolve(definition, own, null, _installation.Standards).Value;
            return SettingCatalogue.Equal(current, effect.NewValue);
        }
    }

    private void ApplyEffect(SettingEffect effect, IServiceProvider services)
    {
        var name = effect.Project;
        switch (effect.Property)
        {
            case nameof(ProjectSettings.Testing):
                services.GetRequiredService<BatchGatePilotService>().ApplyStrategyChange(name,
                    effect.OldValue.GetString()!, effect.NewValue.GetString()!);
                break;
            case nameof(ProjectSettings.PickupMode):
                services.GetRequiredService<TaskRunnerService>().RequestModeChange(name,
                    PickupModes.ToRunnerMode(effect.NewValue.GetString()), "settings");
                break;
            case nameof(ProjectSettings.CauseBreakerEnabled):
                services.GetRequiredService<CauseBreakerService>().CloseForDisabledProject(name);
                break;
            case nameof(DeploySettingsResponse.HoldAutomatic):
                services.GetRequiredService<DeployService>().StopHeldBetaRelease(name);
                break;
            case SettingEffect.Replan:
                ProjectSettingsEndpoints.ReplanQueuedReviewAttempts(name, this, services.GetRequiredService<ProjectRegistry>(),
                    services.GetRequiredService<GitService>(), services.GetRequiredService<RemoteReviewPlanBuilder>(),
                    services.GetRequiredService<ReviewAttemptTaskLifecycleService>());
                break;
            default:
                throw new InvalidOperationException($"Unknown settings action '{effect.Property}'.");
        }
    }
}

internal sealed class SettingEffectRetry(ProjectSettingsService settings, IServiceScopeFactory scopes,
    ILogger<SettingEffectRetry> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (settings.PendingEffects().Count == 0) continue;
                using var scope = scopes.CreateScope();
                await settings.WithEffectLockAsync(scope.ServiceProvider, false, () =>
                {
                    settings.ApplyPendingEffects(scope.ServiceProvider);
                    return true;
                }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not retry pending settings actions.");
            }
        }
    }
}
