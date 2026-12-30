using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using TokenEconomy;

namespace AgentStudio.Cli;

/// <summary>The dial publishes both routes for the same short text work.</summary>
internal static class OneShotEffortDial
{
    internal static bool IsOneShot(string consumer) => consumer == "one-shot"
        || consumer.StartsWith(SelectionConsumers.OneShotPrefix, StringComparison.Ordinal);

    internal static bool Applies(SelectionRequest request, ConsumerModelPolicy? setting, ModelSelectionOverride? project) =>
        IsOneShot(request.Consumer)
        && setting is { Route: ModelSelectionPolicy.TokenEconomyRoute, Primary: null }
        && project?.Primary is null && project?.PinMode != "hard"
        && !request.IsExplicitPin && request.Pins.Mode != SelectionPinMode.Hard
        && request.Continuation is null;

    private static readonly string Version = typeof(EffortDial).Assembly.GetName().Version!.ToString(3);

    private static DialPick Pick(DialCli cli) =>
        EffortDial.Default.Pick(EffortDial.Default.DefaultPosition, SelectionWorkClasses.Summary, cli);

    private static SelectionRoute Route(string cli, DialPick pick) =>
        new(cli, pick.Rung.ModelId, pick.Rung.Effort.ToString().ToLowerInvariant());

    private static readonly DialPick Claude = Pick(DialCli.Claude);
    private static readonly DialPick Codex = Pick(DialCli.Codex);
    internal static SelectionRoute Primary { get; } = Route(CliTypes.Claude, Claude);
    internal static SelectionRoute Alternative { get; } = Route(CliTypes.Codex, Codex);

    internal static EffortDialEvidence Evidence(SelectionRoute route)
    {
        var pick = route == Alternative ? Codex : Claude;
        return new(Version, pick.WorkClassId, pick.Position, pick.Rung.Id);
    }
}
