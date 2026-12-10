using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Provider credentials that may cross the daemon-to-CLI process boundary.
/// Values come from the host's launch environment or the scoped sign-in probe.
/// This class never reads credential files or selects auth for an unrelated CLI.
/// </summary>
internal static class ProviderAuthEnvironment
{
    public const string ClaudeCodeOAuthToken = "CLAUDE_CODE_OAUTH_TOKEN";
    private static readonly HashSet<string> OverridingCredentials = new(StringComparer.OrdinalIgnoreCase)
    {
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", ClaudeCodeOAuthToken, "OPENAI_API_KEY",
        "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "OPENAI_ACCESS_TOKEN", "ANTHROPIC_IDENTITY_TOKEN"
    };

    internal static string? FederationProvider(string? cliType) => CliSelection.NormalizeCliType(cliType) switch
    {
        CliSelection.ClaudeCli => ModelProviderAuthentication.Anthropic,
        CliSelection.CodexCli => ModelProviderAuthentication.OpenAI,
        _ => null
    };

    internal static IReadOnlyList<string> RemoveOverrides(IDictionary<string, string?> environment)
    {
        var removed = environment.Keys.Where(OverridingCredentials.Contains).ToArray();
        foreach (var name in removed) environment.Remove(name);
        return removed;
    }

    internal static void ConfigureFederation(IDictionary<string, string?> environment, IList<string> arguments,
        FederatedProviderLaunch launch)
    {
        if (!OperatingSystem.IsLinux() || !ProviderFederationHost.IsAttemptDirectory(launch.Directory)
            || !Directory.Exists(launch.Directory))
            throw new InvalidOperationException("The attempt's provider federation directory is unavailable.");
        RemoveOverrides(environment);
        var home = Path.Combine(launch.Directory, "home");
        Directory.CreateDirectory(home);
        environment["HOME"] = home;
        environment["XDG_CONFIG_HOME"] = Path.Combine(home, "config");
        environment["XDG_DATA_HOME"] = Path.Combine(home, "data");
        environment["XDG_STATE_HOME"] = Path.Combine(home, "state");
        environment["XDG_CACHE_HOME"] = Path.Combine(home, "cache");
        if (launch.Provider == ModelProviderAuthentication.Anthropic)
        {
            environment["CLAUDE_CONFIG_DIR"] = Directory.CreateDirectory(Path.Combine(home, ".claude")).FullName;
            var anthropicConfig = Directory.CreateDirectory(Path.Combine(home, "anthropic")).FullName;
            // Claude Code continues with the in-memory credential when its SDK
            // cannot write the on-disk federation cache.
            Directory.CreateDirectory(Path.Combine(anthropicConfig, "credentials"),
                UnixFileMode.UserRead | UnixFileMode.UserExecute);
            environment["ANTHROPIC_CONFIG_DIR"] = anthropicConfig;
            environment["ANTHROPIC_FEDERATION_RULE_ID"] = launch.Mode.RuleId;
            environment["ANTHROPIC_ORGANIZATION_ID"] = launch.Mode.OrganizationId;
            if (launch.Mode.ServiceAccountId is { } account) environment["ANTHROPIC_SERVICE_ACCOUNT_ID"] = account;
            if (launch.Mode.WorkspaceId is { } workspace) environment["ANTHROPIC_WORKSPACE_ID"] = workspace;
            environment["ANTHROPIC_IDENTITY_TOKEN_FILE"] = ProviderFederationHost.AssertionPath(launch);
            environment["CI"] = "1";
            arguments.Add("--setting-sources");
            arguments.Add("");
        }
        else
        {
            environment["CODEX_HOME"] = Directory.CreateDirectory(Path.Combine(home, ".codex")).FullName;
            ConfigureCodexHelper(arguments, launch);
        }
    }

    private static void ConfigureCodexHelper(IList<string> arguments, FederatedProviderLaunch launch)
    {
        const string provider = "model_providers.studio-federated";
        var binary = RunnerReleaseIdentity.CurrentBinaryPath;
        var helperArgs = new List<string> { "provider-access-token", ProviderFederationHost.SocketPath(launch) };
        if (Path.GetFileNameWithoutExtension(binary) == "dotnet")
            helperArgs.Insert(0, typeof(ProviderAuthEnvironment).Assembly.Location);
        var overrides = new[]
        {
            "model_provider=\"studio-federated\"",
            "cli_auth_credentials_store=\"file\"",
            $"{provider}.name=\"OpenAI API federation\"",
            $"{provider}.base_url={JsonSerializer.Serialize(launch.Mode.ApiBaseUrl)}",
            $"{provider}.wire_api=\"responses\"",
            $"{provider}.auth.command={JsonSerializer.Serialize(binary)}",
            $"{provider}.auth.args={JsonSerializer.Serialize(helperArgs)}",
            $"{provider}.auth.timeout_ms=30000",
            $"{provider}.auth.refresh_interval_ms={launch.Mode.LifetimeSeconds * 500}"
        };
        for (var index = overrides.Length - 1; index >= 0; index--)
        {
            arguments.Insert(0, overrides[index]);
            arguments.Insert(0, "-c");
        }
    }

    // A device sign-in's unverified Claude token, visible only to CLI children started from
    // that sign-in's own async flow (its probe). Every other child keeps the accepted token.
    private static readonly AsyncLocal<string?> CandidateClaudeToken = new();

    /// <summary>
    /// Scopes <paramref name="token"/> to the probe children of the calling async flow. The
    /// daemon's process environment is left untouched until the sign-in is accepted.
    /// </summary>
    public static IDisposable UseCandidateClaudeToken(string token)
    {
        CandidateClaudeToken.Value = token;
        return new CandidateScope();
    }

    /// <summary>A Claude token for a child the daemon starts from this async flow.</summary>
    public static string? ClaudeTokenForChild()
        => CandidateClaudeToken.Value is { Length: > 0 } candidate
            ? candidate
            : Environment.GetEnvironmentVariable(ClaudeCodeOAuthToken);

    public static bool TryGetForCli(string? cliType, out string name, out string value)
    {
        name = ClaudeCodeOAuthToken;
        value = string.Empty;
        if (!string.Equals(
                CliSelection.NormalizeCliType(cliType),
                CliSelection.ClaudeCli,
                StringComparison.Ordinal))
            return false;

        var token = ClaudeTokenForChild();
        if (string.IsNullOrWhiteSpace(token)) return false;
        value = token;
        return true;
    }

    /// <summary>Select auth from the launch environment, with the scoped Claude probe taking priority.</summary>
    internal static KeyValuePair<string, string?>? SelectForWorker(
        IDictionary<string, string?> environment, string? cliType)
    {
        string? Read(string name) => environment
            .FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        switch (CliSelection.NormalizeCliType(cliType))
        {
            case CliSelection.ClaudeCli:
                var token = CandidateClaudeToken.Value;
                if (string.IsNullOrWhiteSpace(token)) token = Read(ClaudeCodeOAuthToken);
                if (!string.IsNullOrWhiteSpace(token)) return new(ClaudeCodeOAuthToken, token);
                var apiKey = Read("ANTHROPIC_API_KEY");
                return string.IsNullOrWhiteSpace(apiKey) ? null : new("ANTHROPIC_API_KEY", apiKey);
            case CliSelection.CodexCli:
                var codexKey = Read("CODEX_API_KEY");
                if (!string.IsNullOrWhiteSpace(codexKey)) return new("CODEX_API_KEY", codexKey);
                var openAiKey = Read("OPENAI_API_KEY");
                return string.IsNullOrWhiteSpace(openAiKey) ? null : new("OPENAI_API_KEY", openAiKey);
            default:
                return null;
        }
    }

    private sealed class CandidateScope : IDisposable
    {
        public void Dispose() => CandidateClaudeToken.Value = null;
    }
}
