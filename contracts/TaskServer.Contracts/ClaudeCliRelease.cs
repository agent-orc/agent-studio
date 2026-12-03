namespace AgentStudio.TaskServer.Contracts;

/// <summary>Studio's CLI floors for the Claude 5.5 models. Account acceptance is checked separately.</summary>
public static class ClaudeCliRelease
{
    public const string Opus55 = "claude-opus-5-5";
    public const string Sonnet55 = "claude-sonnet-5-5";
    public const string Haiku55 = "claude-haiku-5-5";

    public static IReadOnlyList<string> VersionGatedModels { get; } = [Opus55, Sonnet55, Haiku55];

    public static bool Offers(string model, string? version)
        => MinimumVersionForModel(model) is not { } minimum || InstalledCliVersionPolicy.IsAtLeast(version, minimum);

    public static string? MinimumVersionForModel(string? model)
        => model is null ? null : ExecutionModelIdentity.Normalize(model) switch
        {
            Opus55 => "2.1.281",
            Sonnet55 => "2.1.284",
            Haiku55 => "2.1.293",
            _ => null,
        };
}
