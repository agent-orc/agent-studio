using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>
/// Pure pre-spawn guard for pinned models and version-gated Claude routes.
/// Version-gated Claude routes require a verified CLI floor and provider listing.
/// </summary>
public static class ModelPinAdmissionPolicy
{
    public const string RejectionCode = "model-unsupported";

    public static ModelPinAdmissionDecision Evaluate(
        string? cliType,
        string? model,
        bool explicitlyPinned,
        string? installedCliVersion,
        IReadOnlyCollection<string>? supportedModels = null,
        bool probeRequiresAttempt = false)
    {
        if (string.IsNullOrWhiteSpace(model))
            return ModelPinAdmissionDecision.Allowed;

        var cli = CliTypes.Normalize(cliType);
        var requested = model.Trim();
        var metadata = ModelMetadataRegistry.Find(requested);
        var installedVersion = ExtractSemanticVersion(installedCliVersion);
        var claudeFloor = cli == CliTypes.Claude
            ? ClaudeCliRelease.MinimumVersionForModel(requested)
            : null;
        if (!explicitlyPinned && claudeFloor is null)
            return ModelPinAdmissionDecision.Allowed;

        if (string.Equals(cli, CliTypes.Claude, StringComparison.OrdinalIgnoreCase))
        {
            if (metadata is null || !string.Equals(metadata.Vendor, "anthropic", StringComparison.OrdinalIgnoreCase))
            {
                return ModelPinAdmissionDecision.Reject(
                    $"model '{requested}' is not registered for the Claude CLI");
            }

            if (claudeFloor is not null && !InstalledCliVersionPolicy.IsAtLeast(installedVersion, claudeFloor))
            {
                return ModelPinAdmissionDecision.Reject(
                    $"model unsupported by installed CLI {installedVersion ?? "unknown"} " +
                    $"(minimum {claudeFloor})");
            }

            if (claudeFloor is not null && !probeRequiresAttempt
                && (supportedModels is null || !ContainsModel(supportedModels, requested, metadata.Id)))
                return ModelPinAdmissionDecision.Reject(
                    $"model '{requested}' is not offered by this Claude Code provider");

            return ModelPinAdmissionDecision.Allowed;
        }

        var codexFloor = CodexCliRelease.MinimumVersionForModel(requested)
            ?? (metadata is { Vendor: "openai" } ? metadata.MinimumCliVersion : null);
        if (string.Equals(cli, CliTypes.Codex, StringComparison.OrdinalIgnoreCase)
            && codexFloor is { } floor
            && SemanticCliVersion.TryCompare(installedVersion, floor, out var codexComparison)
            && codexComparison < 0)
        {
            return ModelPinAdmissionDecision.Reject(
                $"model '{requested}' is not offered by codex-cli {installedVersion} " +
                $"(requires {floor} or newer)");
        }

        if (string.Equals(cli, CliTypes.Codex, StringComparison.OrdinalIgnoreCase)
            && supportedModels is not null
            && !ContainsModel(supportedModels, requested, metadata?.Id))
        {
            var version = string.IsNullOrWhiteSpace(installedVersion)
                ? "unknown version"
                : installedVersion;
            return ModelPinAdmissionDecision.Reject(
                $"model '{requested}' unsupported by installed codex-cli {version} " +
                "(not offered by live catalogue)");
        }

        return ModelPinAdmissionDecision.Allowed;
    }

    private static string? ExtractSemanticVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(
            value,
            @"(?<![0-9A-Za-z])v?\d+(?:\.\d+){1,2}(?:-[0-9A-Za-z.-]+)?",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Value.TrimStart('v', 'V') : value.Trim();
    }

    private static bool ContainsModel(
        IEnumerable<string> supportedModels,
        string requested,
        string? canonicalRequested)
    {
        foreach (var candidate in supportedModels)
        {
            if (string.Equals(candidate?.Trim(), requested, StringComparison.OrdinalIgnoreCase)) return true;
            var canonicalCandidate = ModelMetadataRegistry.Find(candidate)?.Id ?? candidate?.Trim();
            if (!string.IsNullOrWhiteSpace(canonicalRequested)
                && string.Equals(canonicalCandidate, canonicalRequested, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

public sealed record ModelPinAdmissionDecision(bool IsAllowed, string? Code, string? Reason)
{
    public static ModelPinAdmissionDecision Allowed { get; } = new(true, null, null);

    public static ModelPinAdmissionDecision Reject(string reason)
        => new(false, ModelPinAdmissionPolicy.RejectionCode, reason);
}
