namespace TaskServer.Tests;

internal static class RunnerProcessFixture
{
    public static Dictionary<string, string?> EnvironmentFor(string root)
    {
        var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(name => name.StartsWith("RUNNER_", StringComparison.Ordinal)
                || name.StartsWith("CODEX_", StringComparison.Ordinal)
                || name.StartsWith("CLAUDE_", StringComparison.Ordinal)
                || name.StartsWith("OPENAI_", StringComparison.Ordinal)
                || name.StartsWith("ANTHROPIC_", StringComparison.Ordinal)
                || name.StartsWith("GITHUB_", StringComparison.Ordinal))
            .ToDictionary(name => name, string? (_) => null, StringComparer.Ordinal);
        environment["HOME"] = root;
        environment["XDG_CONFIG_HOME"] = Path.Combine(root, "config");
        environment["XDG_DATA_HOME"] = Path.Combine(root, "data");
        environment["XDG_CACHE_HOME"] = Path.Combine(root, "cache");
        environment["CODEX_HOME"] = Path.Combine(root, "codex");
        environment["CLAUDE_CONFIG_DIR"] = Path.Combine(root, "claude");
        environment["JOB_RESULTS_DIR"] = null;
        // Coding uses the fixture's configured Claude executable. Keep Codex discovery local.
        environment["RUNNER_CODEX_CLI_BIN"] = "/bin/false";
        environment["RUNNER_CLAIM_MAX_LOAD_PER_CORE"] = "1000";
        return environment;
    }
}
