using System.Text.Json;

namespace AgentStudio.Prompts;

/// <summary>
/// One-shot prompt enhancer for the "Enhance" button on the Create-task
/// dialog. Hands a free-text task description to Claude Haiku and returns
/// a refined prompt, a one-line intent, and a short list of topical tags.
/// No on-disk side effects: the caller (the dialog) shows the result as a
/// preview the user can apply or discard.
///
/// <para>Same Haiku stdin pattern as <see cref="TitleGenerationService"/>
/// and <see cref="SummaryGenerationService"/> (long inputs would otherwise
/// overrun Windows' CreateProcess command-line cap). The model call is
/// exposed as a virtual hook so tests can stub it without billing tokens.</para>
/// </summary>
public class PromptEnhancementService
{
    public const string TemplateName = "prompt-enhance.md";

    private const int MaxRefinedChars = 4_000;
    private const int MaxIntentChars = 200;
    private const int MaxTagChars = 40;
    private const int MaxTags = 5;
    private readonly TaskTextGeneration _generation;

    public PromptEnhancementService(
        ILogger<PromptEnhancementService> logger,
        IConfiguration configuration,
        RuntimePromptService prompts,
        AdHocUsageRecorder? usage = null,
        CliOneShotRegistry? oneShotRegistry = null)
    {
        _generation = new(logger, configuration, prompts, usage, oneShotRegistry,
            new(TemplateName, AdHocUsageSources.PromptEnhancement, "Prompt enhancer", 45,
                PreferredModelKey: "PromptEnhancement:Model", LogFallback: true));
    }

    public record EnhanceResult(string RefinedPrompt, string Intent, IReadOnlyList<string> Tags);

    /// <summary>
    /// Returns a refined prompt, a one-line intent, and topical tags for
    /// <paramref name="input"/>. Empty / whitespace input short-circuits to
    /// an empty result without spawning Haiku.
    /// </summary>
    public virtual async Task<EnhanceResult> EnhanceAsync(string input, CancellationToken ct = default)
    {
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0)
            return new EnhanceResult("", "", Array.Empty<string>());

        var text = await _generation.GenerateAsync(trimmed, InvokeAsync, ct);
        return Parse(text);
    }

    /// <summary>
    /// Parse Haiku's raw stdout into a sanitised result. Public for tests.
    /// Tolerates ``` fences and surrounding whitespace; rejects anything
    /// that does not contain a JSON object with the three expected fields.
    /// </summary>
    public static EnhanceResult Parse(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0)
            throw new InvalidOperationException("Prompt enhancer returned empty response");

        s = TaskTextGeneration.StripCodeFence(s);

        // Some responses prefix prose before the JSON. Slice from the first
        // '{' to the matching last '}'.
        var firstBrace = s.IndexOf('{');
        var lastBrace = s.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace)
            throw new InvalidOperationException("Prompt enhancer response did not contain a JSON object");
        s = s[firstBrace..(lastBrace + 1)];

        try
        {
            using var doc = JsonDocument.Parse(s);
            var root = doc.RootElement;
            var refined = ReadString(root, "refinedPrompt");
            var intent = ReadString(root, "intent");
            var tags = ReadTags(root);

            refined = ClampString(refined, MaxRefinedChars);
            intent = ClampString(TaskTextGeneration.FirstNonEmptyLine(intent.Trim()), MaxIntentChars).TrimEnd('.').Trim();

            return new EnhanceResult(refined, intent, tags);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Prompt enhancer returned invalid JSON: {ex.Message}");
        }
    }

    private static string ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop)) return "";
        if (prop.ValueKind == JsonValueKind.String) return prop.GetString() ?? "";
        return prop.ToString();
    }

    private static IReadOnlyList<string> ReadTags(JsonElement root)
    {
        if (!root.TryGetProperty("tags", out var prop) || prop.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (result.Count >= MaxTags) break;
            var s = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";
            var slug = NormaliseTag(s);
            if (slug.Length == 0) continue;
            if (slug.Length > MaxTagChars) slug = slug[..MaxTagChars];
            if (seen.Add(slug)) result.Add(slug);
        }
        return result;
    }

    private static string NormaliseTag(string raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return "";

        var sb = new System.Text.StringBuilder(s.Length);
        var lastWasDash = false;
        foreach (var ch in s)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasDash = false;
            }
            else if (ch == '-' || ch == '_' || char.IsWhiteSpace(ch))
            {
                if (sb.Length == 0 || lastWasDash) continue;
                sb.Append('-');
                lastWasDash = true;
            }
            // Drop everything else (commas, slashes, parens, quotes).
        }
        var slug = sb.ToString().Trim('-');
        return slug;
    }

    private static string ClampString(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length > max ? s[..max].TrimEnd() : s;
    }

    /// <summary>
    /// Spawn the Haiku subprocess and return its stdout. Override in tests
    /// to substitute a deterministic response without billing tokens.
    /// </summary>
    protected virtual Task<(bool Ok, string? Raw, string? Error)> InvokeAsync(
        string prompt, CancellationToken ct)
        => _generation.InvokeAsync(prompt, ct);
}
