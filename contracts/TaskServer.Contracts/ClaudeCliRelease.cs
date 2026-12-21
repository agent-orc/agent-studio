namespace AgentStudio.TaskServer.Contracts;

/// <summary>Studio's CLI floors for the Claude 5.5 and 5.6 models. Account acceptance is checked separately.</summary>
public static class ClaudeCliRelease
{
    public const string Opus56 = "claude-opus-5-6";
    public const string Sonnet56 = "claude-sonnet-5-6";
    public const string Opus55 = "claude-opus-5-5";
    public const string Sonnet55 = "claude-sonnet-5-5";
    public const string Haiku55 = "claude-haiku-5-5";

    /// <summary>First Claude Code release that offers Opus 5.6 and Sonnet 5.6 (changelog 2.1.354, 21 December 2026).</summary>
    public const string Release56MinimumVersion = "2.1.354";

    public static IReadOnlyList<string> VersionGatedModels { get; } = [Opus56, Sonnet56, Opus55, Sonnet55, Haiku55];

    public static bool Offers(string model, string? version)
        => MinimumVersionForModel(model) is not { } minimum || InstalledCliVersionPolicy.IsAtLeast(version, minimum);

    public static string? MinimumVersionForModel(string? model)
        => model is null ? null : ExecutionModelIdentity.Normalize(model) switch
        {
            Opus56 or Sonnet56 => Release56MinimumVersion,
            Opus55 => "2.1.281",
            Sonnet55 => "2.1.284",
            Haiku55 => "2.1.293",
            _ => null,
        };

    /// <summary>
    /// True when <paramref name="sibling"/> is a version-gated Claude model that
    /// an older Claude Code release already offers than <paramref name="model"/>
    /// needs. A host below the newer floor can run the sibling instead.
    /// </summary>
    public static bool IsOlderReleaseSibling(string? model, string? sibling)
        => MinimumVersionForModel(model) is { } floor
            && MinimumVersionForModel(sibling) is { } siblingFloor
            && InstalledCliVersionPolicy.IsBelow(siblingFloor, floor);
}
