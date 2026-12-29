using AgentStudio.Integration;

namespace AgentStudio.Deploy;

/// <summary>What the figures of a project are made of, as <c>GET …/deploy/quick-changes/figure</c> returns it.</summary>
/// <param name="Rate">Null until the changes are counted for the first time after a start of Studio.</param>
/// <param name="LastFullCheckAtUtc">When the last full check gave a result; null when none did.</param>
/// <param name="Targets">Empty while quick changes are off and none is open.</param>
public sealed record QuickChangeFigureView(int Goal, int HoldLine, QuickChangeRateView? Rate,
    DateTimeOffset? LastFullCheckAtUtc, IReadOnlyList<QuickChangeTargetFigure> Targets);

/// <param name="Percent">The rate in percent, rounded to one decimal place.</param>
/// <param name="CoveredDays">The days the kept test runs cover when that is less than 60; otherwise null.</param>
public sealed record QuickChangeRateView(decimal Percent, int Changes, int Faults, bool Estimate, int? CoveredDays);

/// <param name="Percent">How sure the live version is; null while <see cref="QuickChangeFigureView.Rate"/> is null.</param>
public sealed record QuickChangeTargetFigure(string Target, string Name, int? Percent, int Open, int Waiting);

/// <summary>
/// AGT-5585: how sure it is that the live version of a target has no fault the
/// full check would find. It never starts Git, so read requests can ask it.
/// </summary>
public sealed class QuickChangeFigures(DeployService deploy, DeployStore store, ProjectFaultRates rates) : IFullCheckPriority
{
    /// <summary>The figures of a project; null for an unknown project.</summary>
    public QuickChangeFigureView? Read(string project)
    {
        if (deploy.ResolveDeploySettingsProject(project) is not { } name) return null;
        // The figures need the limits even when the instance state for the deployment note is unreadable.
        var settings = store.ReadSettings(name);
        var rate = rates.Published(name);
        var records = store.ReadQuickChanges(name);
        var targets = new[] { QuickMarkTargets.Beta, QuickMarkTargets.Master }
            .Select(target => new QuickChangeTargetFigure(target, QuickReleasePolicy.NameOf(target), null,
                QuickChangePlaces.Open(records, target),
                records.Count(record => record.Target == target && record.State == QuickChangeStates.Waiting)))
            .Where(row => row.Open + row.Waiting > 0 || Takes(name, settings.QuickChanges, row.Target))
            .Select(row => rate is null ? row : row with { Percent = QuickChangePlaces.Percent(rate.Share, row.Open) })
            .ToArray();
        return new(settings.QuickChangeGoal, settings.QuickChangeHoldLine,
            rate is null ? null : new(Math.Round(rate.Share * 100, 1), rate.Changes, rate.Faults, rate.Estimate, rates.CoveredDays(name)),
            rates.LastFullCheck(name), targets);
    }

    private bool Takes(string project, string mode, string target)
        => target == QuickMarkTargets.Master ? mode == QuickChangeModes.BetaAndMaster
            : mode != QuickChangeModes.Off && deploy.DeclaresBeta(project);

    /// <summary>The figure of a target is below the goal. Only open changes lower it, so without one nothing is read further.</summary>
    public bool ComesFirst(string project)
    {
        if (deploy.ResolveDeploySettingsProject(project) is not { } name) return false;
        var open = store.ReadQuickChanges(name).Where(QuickChangePlaces.IsOpen).CountBy(record => record.Target)
            .Select(target => target.Value).DefaultIfEmpty().Max();
        return open > 0 && deploy.DeploySettings(name) is { } settings && rates.Published(name) is { } rate
            && QuickChangePlaces.Percent(rate.Share, open) < settings.QuickChangeGoal;
    }
}
