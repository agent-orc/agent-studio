using System.Text.RegularExpressions;

namespace AgentStudio.Security;

/// <summary>
/// The one definition of the credential shapes that Studio omits from stored
/// evidence and from model input. A caller that hides more or fewer shapes
/// composes its own expression from these parts instead of copying them.
/// <c>CredentialPatternGuardTests</c> fails on a copy of the key part that
/// matches inside a word.
/// </summary>
public static class CredentialPattern
{
    /// <summary>
    /// A provider key that starts with <c>sk-</c>. It begins only where no
    /// letter, digit, underscore or hyphen stands directly before it, so
    /// <c>task-class-routing</c> is no key. The end of an escape sequence is no
    /// such character: serialized or colored text writes the line break, quote
    /// or color before a key as <c>\n</c>, <c>\u0022</c>, <c>%22</c> or an ANSI code.
    /// </summary>
    public const string ProviderKey =
        @"(?i:(?:(?<![a-z0-9_-])|(?<=\\[nrt]|\\u[0-9a-f]{4}|%[0-9a-f]{2}|\x1b\[[0-9;]*m))sk-[a-z0-9_-]{12,})";

    public const string GitHubToken = @"(?i:gh[opusr]_[a-z0-9_]{12,})";

    /// <summary>A named secret with its value, such as <c>api_key=...</c>.</summary>
    public const string NamedSecret =
        @"(?i:(?:api[_-]?key|access[_-]?token|authorization|password|secret)\s*[:=]\s*\S+)";

    /// <summary>Every shape above.</summary>
    public static readonly Regex Credential = new(
        $"{ProviderKey}|{GitHubToken}|{NamedSecret}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
}
