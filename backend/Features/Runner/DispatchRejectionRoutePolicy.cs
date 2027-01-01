using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// AGT-5515: whether a route change of a Ready card makes its stored refusal
/// obsolete. A refusal that names a model or a provider goes when the new route
/// no longer uses that model or provider; a quota wait of the old provider goes
/// with every change of provider or model. Every other refusal (disk pressure, a
/// pending completion, a project gate) holds for any route and stays.
/// </summary>
public static class DispatchRejectionRoutePolicy
{
    public static bool IsObsolete(RemoteDispatchRejection? rejection,
        string? fromCli, string? fromModel, string? toCli, string? toModel)
    {
        if (rejection is null) return false;
        var from = Route(fromCli, fromModel);
        var to = Route(toCli, toModel);
        if (from == to) return false;

        return rejection.Code switch
        {
            // This refusal always judges the model of the card and stores no capability.
            ModelPinAdmissionPolicy.RejectionCode => true,
            // capability-mismatch is the code a claim stores for a missing provider sign-in.
            "host-model-unavailable" or RemoteClaimDurableRefusal.HostCapabilityMissing or "capability-mismatch"
                => CapabilityLeavesRoute(rejection.Capability, to),
            RemoteDispatchRejection.QuotaAdmissionCode or RemoteDispatchRejection.QuotaEvidenceMissingCode
                => QuotaLeavesRoute(Provider(rejection.QuotaCliType ?? from.Cli), from.Cli, to.Cli),
            ClaudeParallelCap.Code => to.Cli != CliTypes.Claude,
            RemoteDispatchRejection.CodexResultsWriteUnavailableCode
                or RemoteDispatchRejection.CodexSignInBusyCode or RemoteDispatchRejection.CodexSignInRequiredCode
                => to.Cli != CliTypes.Codex,
            _ => false,
        };
    }

    /// <summary>
    /// A hard pin whose model the host does not accept is stored as a quota wait
    /// of its provider, so another model of the same provider ends the wait too.
    /// Only a refusal that already named the new provider stays.
    /// </summary>
    private static bool QuotaLeavesRoute(string quotaCli, string fromCli, string toCli)
        => quotaCli == fromCli || quotaCli != toCli;

    private static bool CapabilityLeavesRoute(string? capability, (string Cli, string Model) to)
        => capability?.Split(':', 3) switch
        {
            ["model-acceptance", var provider, var model] => (Provider(provider), Model(model)) != to,
            ["provider-auth" or "cli-execution", var provider] => Provider(provider) != to.Cli,
            _ => false,
        };

    private static (string Cli, string Model) Route(string? cli, string? model)
    {
        var provider = Provider(cli);
        return (provider, Model(ModelMetadataRegistry.NormalizeForCli(provider, model)));
    }

    private static string Provider(string? cli)
        => string.IsNullOrWhiteSpace(cli) ? CliTypes.Claude : cli.Trim().ToLowerInvariant();

    private static string Model(string? model) => ModelMetadataRegistry.NormalizeId(model).ToLowerInvariant();
}
