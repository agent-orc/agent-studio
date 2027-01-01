namespace AgentRunner;

/// <summary>
/// Resolves the typed provider selection handed to CodingAgentRunner. This type
/// deliberately owns no argv construction or process launch; those are CAR
/// responsibilities.
/// </summary>
public static class CliSelection
{
    public sealed record Selection(
        string FileName,
        string CliType,
        string? Model,
        string? ThinkingLevel,
        bool SpecApplied,
        string Source,
        string? Note = null);

    public const string ClaudeCli = "claude";
    public const string CodexCli = "codex";
    public const string GeminiCli = "gemini";
    internal const string ExecutionUnavailable = "toolchain-unavailable";

    public static Selection Resolve(RunnerOptions options, RunSpecDto? runSpec)
    {
        var selection = Describe(options, runSpec);
        if (selection.CliType != GeminiCli) return selection;
        var installation = RunnerCapabilityProbe.AgyInstallation(options)
            ?? throw new CliExecutionUnavailableException();
        return selection with { FileName = installation.Path };
    }

    // Result replay uses the frozen job selection, independent of the current
    // installation. Only a new launch needs to probe the executable again.
    internal static Selection Describe(RunnerOptions options, RunSpecDto? runSpec)
    {
        var configuredType = NormalizeCliType(options.CliType);
        if (configuredType is not (ClaudeCli or CodexCli))
            throw new ArgumentException($"Unsupported RUNNER_CLI_TYPE '{options.CliType}'.");
        var requestedType = NormalizeCliType(runSpec?.CliType);
        var cliType = requestedType ?? configuredType;
        var fileName = cliType switch
        {
            GeminiCli => options.AgyCliBin,
            CodexCli => options.CodexCliBin,
            _ => options.ClaudeCliBin,
        };
        var model = string.IsNullOrWhiteSpace(runSpec?.Model) ? null : runSpec!.Model!.Trim();
        var thinking = string.IsNullOrWhiteSpace(runSpec?.ThinkingLevel)
            ? null
            : runSpec!.ThinkingLevel!.Trim();
        var specApplied = requestedType is not null || model is not null || thinking is not null;

        return new Selection(
            fileName,
            cliType,
            model,
            thinking,
            specApplied,
            specApplied ? "card" : "runner-options");
    }

    public static string? NormalizeCliType(string? cliType) => cliType?.Trim().ToLowerInvariant() switch
    {
        ClaudeCli => ClaudeCli,
        CodexCli => CodexCli,
        GeminiCli => GeminiCli,
        _ => null,
    };
}

internal sealed class CliExecutionUnavailableException()
    : InvalidOperationException($"{CliSelection.ExecutionUnavailable}: agy execution is unavailable on this host.");
