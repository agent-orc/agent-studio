using AgentStudio.Prompts;

namespace AgentStudio.Tasks;

/// <summary>
/// Generates a short imperative English title from a free-text task
/// description by handing the input to a one-shot Claude Haiku
/// subprocess. The "Generate" button on the Create-task dialog calls
/// this; nothing in the request touches a job folder, so the call has
/// no on-disk side effects.
///
/// <para>The Haiku invocation reuses the stdin pattern from
/// <see cref="SummaryGenerationService"/> so long inputs do not overrun
/// Windows' CreateProcess command-line cap.</para>
///
/// <para>The model call is exposed as a virtual hook
/// (<see cref="InvokeAsync"/>) so tests can stub it out and exercise
/// the parsing / endpoint contract without billing tokens.</para>
/// </summary>
public class TitleGenerationService
{
    public const string TemplateName = "title-generate.md";

    private const int MaxTitleChars = 80;
    private readonly TaskTextGeneration _generation;

    public TitleGenerationService(
        ILogger<TitleGenerationService> logger,
        IConfiguration configuration,
        RuntimePromptService prompts,
        AdHocUsageRecorder? usage = null,
        CliOneShotRegistry? oneShotRegistry = null)
    {
        _generation = new(logger, configuration, prompts, usage, oneShotRegistry,
            new(TemplateName, AdHocUsageSources.TitleGeneration, "Title generator", 30,
                SelectionConsumer: AgentStudio.TaskServer.Contracts.SelectionConsumers.OneShot("title"),
                LogOneShot: true));
    }

    /// <summary>
    /// Returns a sanitised single-line title for <paramref name="input"/>.
    /// Empty / whitespace input short-circuits to "Untitled task" without
    /// spawning Haiku.
    /// </summary>
    public virtual async Task<string> GenerateAsync(string input, CancellationToken ct = default)
    {
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0) return "Untitled task";

        var text = await _generation.GenerateAsync(trimmed, InvokeAsync, ct);
        return SanitizeTitle(text);
    }

    /// <summary>
    /// Strip wrapping fences / quotes / leading prefixes Haiku occasionally
    /// adds despite the prompt, collapse to a single line, and clamp length.
    /// Public for tests.
    /// </summary>
    public static string SanitizeTitle(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return "Untitled task";

        s = TaskTextGeneration.StripCodeFence(s);
        s = TaskTextGeneration.FirstNonEmptyLine(s);

        // Strip wrapping single or double quotes.
        if (s.Length >= 2)
        {
            char first = s[0], last = s[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\''))
                s = s[1..^1].Trim();
        }

        // Strip common leading prefixes the model occasionally adds.
        foreach (var prefix in new[] { "Title:", "Task:", "TODO:", "TASK:", "TITLE:" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..].TrimStart();
                break;
            }
        }

        // Drop a trailing period (single).
        if (s.EndsWith('.') && !s.EndsWith("..")) s = s[..^1];

        if (s.Length > MaxTitleChars) s = s[..MaxTitleChars].TrimEnd();
        return s.Length == 0 ? "Untitled task" : s;
    }

    /// <summary>
    /// Spawn the Haiku subprocess and return its stdout. Override in tests
    /// to substitute a deterministic response without billing tokens.
    /// </summary>
    protected virtual Task<(bool Ok, string? Raw, string? Error)> InvokeAsync(
        string prompt, CancellationToken ct)
        => _generation.InvokeAsync(prompt, ct);
}
