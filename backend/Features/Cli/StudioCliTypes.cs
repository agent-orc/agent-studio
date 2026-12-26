namespace AgentStudio.Cli;

/// <summary>
/// Studio's persisted CLI type vocabulary. The project files alias it as
/// <c>CliTypes</c>. CodingAgentRunner 0.9.0 removed <c>gemini</c> from its own
/// <c>CliTypes</c> and normalizes it to <c>claude</c>, but Studio keeps
/// <c>gemini</c> as Antigravity's persisted identity in settings, cards and
/// routes. The values and rules here are the ones of CodingAgentRunner 0.8.0;
/// <see cref="GenericCliExecutionService.CarCliTypeFor"/> maps them to CAR descriptors;
/// pass that descriptor id, not the Studio id, to CAR's per-CLI helpers.
/// </summary>
public static class StudioCliTypes
{
    public const string Claude = CodingAgentRunner.Model.CliTypes.Claude;
    public const string Codex = CodingAgentRunner.Model.CliTypes.Codex;

    /// <summary>Antigravity under its persisted Studio identity; launched through CAR's <c>agy</c> descriptor.</summary>
    public const string Gemini = "gemini";

    public const string Antigravity = CodingAgentRunner.Model.CliTypes.Antigravity;
    public const string Agy = CodingAgentRunner.Model.CliTypes.Agy;
    public const string Human = CodingAgentRunner.Model.CliTypes.Human;

    /// <summary>The selectable Studio CLI types.</summary>
    public static readonly string[] All = [Claude, Codex, Gemini];

    /// <summary>True for a selectable Studio CLI type, ignoring case.</summary>
    public static bool IsValid(string? cliType)
        => cliType is not null && All.Contains(cliType, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Lower-cased Studio CLI type; the Antigravity driver names stay as they are,
    /// and anything else falls back to <see cref="Claude"/>.
    /// </summary>
    public static string Normalize(string? cliType)
    {
        if (string.IsNullOrWhiteSpace(cliType)) return Claude;
        var lower = cliType.ToLowerInvariant();
        return IsValid(lower) || lower is Antigravity or Agy ? lower : Claude;
    }
}
