using CarCliTypes = CodingAgentRunner.Model.CliTypes;

namespace AgentStudio.Cli;

/// <summary>
/// Studio's CLI type ids, reached through the project-wide <c>CliTypes</c> alias.
/// CodingAgentRunner 0.9.0 removed <c>gemini</c>, but Studio still stores it as the
/// id of its agy route in settings, cards and routes. This keeps the 0.8.0
/// selection and normalization rules so stored values resolve as before.
/// </summary>
public static class StudioCliTypes
{
    public const string Claude = CarCliTypes.Claude;
    public const string Codex = CarCliTypes.Codex;
    public const string Gemini = "gemini";
    public const string Antigravity = CarCliTypes.Antigravity;
    public const string Agy = CarCliTypes.Agy;
    public const string Human = CarCliTypes.Human;

    /// <summary>All selectable CLI ids.</summary>
    public static readonly string[] All = [Claude, Codex, Gemini];

    /// <summary>True when <paramref name="type"/> is one of the selectable ids.</summary>
    public static bool IsValid(string? type) =>
        !string.IsNullOrWhiteSpace(type) && All.Contains(type, StringComparer.OrdinalIgnoreCase);

    /// <summary>The CodingAgentRunner descriptor id for a Studio CLI id: <c>gemini</c> runs agy print mode.</summary>
    public static string? CarDescriptor(string? type)
        => string.Equals(type, Gemini, StringComparison.OrdinalIgnoreCase) ? Agy : type;

    /// <summary>Canonicalize a CLI id; unknown or empty values fall back to <see cref="Claude"/>.</summary>
    public static string Normalize(string? type) =>
        string.Equals(type, Antigravity, StringComparison.OrdinalIgnoreCase)
            ? Antigravity
            : string.Equals(type, Agy, StringComparison.OrdinalIgnoreCase)
                ? Agy
                : IsValid(type) ? type!.ToLowerInvariant() : Claude;
}

/// <summary>
/// Context modes through the project-wide <c>CliContextModes</c> alias. Studio's
/// <c>gemini</c> id runs the agy descriptor, which keeps a shared context only;
/// CodingAgentRunner 0.9.0 no longer knows <c>gemini</c> and would answer for Claude.
/// </summary>
public static class StudioCliContextModes
{
    public const string Clean = CodingAgentRunner.Model.CliContextModes.Clean;
    public const string Shared = CodingAgentRunner.Model.CliContextModes.Shared;
    public static readonly string[] All = CodingAgentRunner.Model.CliContextModes.All;
    public static readonly string[] UserVisible = CodingAgentRunner.Model.CliContextModes.UserVisible;

    public static bool IsValid(string? mode) => CodingAgentRunner.Model.CliContextModes.IsValid(mode);
    public static string Normalize(string? mode) => CodingAgentRunner.Model.CliContextModes.Normalize(mode);
    public static string DisplayName(string? mode) => CodingAgentRunner.Model.CliContextModes.DisplayName(mode);

    public static bool SupportsClean(string? cliType)
        => CodingAgentRunner.Model.CliContextModes.SupportsClean(StudioCliTypes.CarDescriptor(cliType));
}

/// <summary>
/// Permission flags through the project-wide <c>CliPermissionFlags</c> alias: the
/// flags the CLI is launched with. Studio's <c>gemini</c> id launches the agy descriptor.
/// </summary>
public static class StudioCliPermissionFlags
{
    public static IReadOnlyList<string> For(string? cliType, string? mode)
        => CodingAgentRunner.Model.CliPermissionFlags.For(StudioCliTypes.CarDescriptor(cliType), mode);
}
