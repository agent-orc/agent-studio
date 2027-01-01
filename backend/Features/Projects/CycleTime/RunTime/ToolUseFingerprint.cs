using System.Text.RegularExpressions;

namespace AgentStudio.Projects;

/// <summary>
/// Shapes a tool call's text into a fingerprint that never carries a literal
/// value (AGT-5769, Do item 3). Numbers become <c>&lt;n&gt;</c>, quoted
/// strings <c>&lt;str&gt;</c>, environment assignment values <c>&lt;set&gt;</c>,
/// and a path outside the repository (anything starting with <c>/</c>, a
/// drive letter, or <c>~</c>) becomes <c>&lt;path&gt;</c>; a repository-relative
/// path such as <c>scripts/agent-check.sh</c> is kept so the executable and
/// script stay readable. The caller still runs the result through
/// <see cref="AgentStudio.Security.CredentialRedactor"/> and, when resolved
/// secrets exist, <see cref="AgentStudio.Secrets.SecretValueScrubber"/>,
/// because a literal credential can appear anywhere in a command line.
/// </summary>
public static partial class ToolUseFingerprint
{
    /// <summary>The command's check family: the classifier's stable name, which already ignores a leading wrapper and every argument.</summary>
    public static string CheckFamily(string? command) => RunTimeClassifier.Classify(command).Name;

    public static string Shape(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        // A CLI shell wrapper ("bash -lc '<script>'") quotes its whole script, so the generic
        // quoted-string replacement below would otherwise erase the executable and subcommand it
        // carries; unwrap and shape the inner script instead of treating it as an opaque literal.
        var value = ShellWrapperPattern().Replace(text.Trim(), m => m.Groups["prefix"].Value + Shape(m.Groups["inner"].Value));
        value = QuotedStringPattern().Replace(value, "<str>");
        value = EnvAssignmentPattern().Replace(value, "${name}=<set>");
        value = AbsolutePathPattern().Replace(value, "<path>");
        value = NumberPattern().Replace(value, "<n>");
        return CollapseWhitespacePattern().Replace(value, " ");
    }

    /// <summary>
    /// Normalizes a persisted tool path the same way <see cref="Shape"/> treats one inside a
    /// command: a path outside the repository becomes <c>&lt;path&gt;</c>, a repository-relative
    /// path keeps its shape. The caller still runs the result through credential redaction,
    /// because a path can carry a credential-shaped value in a file or directory name.
    /// </summary>
    public static string NormalizePath(string? path)
    {
        var value = path?.Trim() ?? string.Empty;
        // A tool supplies one path, so spaces cannot delimit another argument.
        return AbsolutePathPattern().Match(value) is { Success: true, Index: 0 } ? "<path>" : value;
    }

    /// <summary>Fingerprint of a named tool call: the tool name and its shaped primary argument.</summary>
    public static string OfToolCall(string toolName, string? primaryArgument)
    {
        var shaped = Shape(primaryArgument);
        return shaped.Length == 0 ? toolName : $"{toolName} {shaped}";
    }

    [GeneratedRegex(@"""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedStringPattern();

    // Matches "bash -lc '<script>'" and siblings ("sh -c", "/bin/bash -lc", "zsh -c", ...),
    // capturing the wrapper and flags as the prefix and the quoted script as inner, so the
    // caller can shape the inner script instead of collapsing it to "<str>".
    [GeneratedRegex(@"(?<prefix>\b(?:bash|sh|zsh|dash|ash)\b\s+(?:-\S+\s+)*-\S*c\S*\s+)(?:'(?<inner>(?:[^'\\]|\\.)*)'|""(?<inner>(?:[^""\\]|\\.)*)"")", RegexOptions.CultureInvariant)]
    private static partial Regex ShellWrapperPattern();

    [GeneratedRegex(@"\b(?<name>[A-Z][A-Z0-9_]*)=\S+", RegexOptions.CultureInvariant)]
    private static partial Regex EnvAssignmentPattern();

    // A "/" only starts a path at a token boundary, never mid-token: "scripts/agent-check.sh"
    // keeps its repository-relative shape, and only a leading "/", "~/" or drive letter generalizes.
    [GeneratedRegex(@"(?<=^|[\s;&|()'""=])(?:~?/|[A-Za-z]:\\)(?:\\\s|[^\s'""])*", RegexOptions.CultureInvariant)]
    private static partial Regex AbsolutePathPattern();

    [GeneratedRegex(@"\b\d+\b", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex CollapseWhitespacePattern();
}
