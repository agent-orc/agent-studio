using System.Text.RegularExpressions;

namespace AgentStudio.Security;

/// <summary>
/// Masks credentials in text before Studio writes it to a log, a review
/// report, or a workspace commit. Every pattern uses the non-backtracking
/// engine, so the cost stays linear in the input length; registered literals
/// add at most one ordinal scan each.
/// </summary>
public static class CredentialRedactor
{
    private const string Masked = "[REDACTED_CREDENTIAL]";
    private const RegexOptions Linear = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static readonly Regex PrivateKeyBlock = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY[A-Z ]*-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY[A-Z ]*-----|\z)",
        Linear);

    // Studio-issued tokens: <prefix>.<id>.<secret>. The newer prefixes also
    // name ordinary words (an "api." host name), so they require the issued
    // id and secret lengths.
    private static readonly Regex ProductSecret = new(
        @"\b(?:(?:rnr|enr|ssn|otl|otc)\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|(?:inv|sat|api|oas|osp|usr)\.[0-9a-f]{32}\.[A-Za-z0-9_-]{20,})\b",
        Linear);

    // GitHub personal, OAuth, user-to-server, installation and refresh tokens,
    // fine-grained personal tokens, Anthropic keys and OAuth tokens, OpenAI keys.
    private static readonly Regex ProviderToken = new(
        @"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-ant-[A-Za-z0-9_-]{20,}|sk_live_[A-Za-z0-9_-]{20,}|sk-(?:proj-|svcacct-|admin-)?[A-Za-z0-9_-]{32,})",
        Linear);

    private static readonly Regex UrlCredentials = new(
        @"(?i)\b([a-z][a-z0-9+.-]*://)[^\s/:@'""]*:[^\s/@'""]+@",
        Linear);

    private static readonly Regex AccessTokenUserInfo = new(
        @"(?i)\b(x-access-token:)[^\s/@'""]+@",
        Linear);

    private static readonly Regex SecretHeader = new(
        @"(?im)(\b(?:authorization|proxy-authorization|cookie|set-cookie)\s*:\s*)[^\r\n]+",
        Linear);

    private static readonly Regex NamedSecret = new(
        """(?ix)(^|[^a-z0-9_-])(["']?(?:authorization|proxy-authorization|cookie|set-cookie|x-csrf-token|csrftoken|enrollmentcode|handoff|claude_code_oauth_token|(?:[a-z0-9]+_?)?(?:api_?key|secret|token|password))["']?\s*[:=]\s*)("[^"]*"|'[^']*'|(?:bearer\s+)?[^\s,;}&]+)""",
        Linear);

    /// <summary>Shortest literal worth registering; shorter text would mask ordinary words.</summary>
    public const int MinimumLiteralLength = 16;
    public const int MaximumLiterals = 64;
    private static readonly object LiteralGate = new();
    private static readonly List<string> Registered = [];
    private static readonly List<string> Pinned = [];
    private static string[] _literals = [];

    /// <summary>
    /// Registers an exact credential the process itself holds, such as the
    /// secrets key-encryption key, so every later <see cref="Redact"/> masks
    /// it even where no pattern matches. At most <see cref="MaximumLiterals"/>
    /// unpinned literals are kept, oldest evicted first. A
    /// <paramref name="pinned"/> literal (the key-encryption key) is never
    /// evicted and does not count toward that bound.
    /// </summary>
    public static void RegisterLiteral(string? literal, bool pinned = false)
    {
        if (string.IsNullOrWhiteSpace(literal) || literal.Length < MinimumLiteralLength) return;
        lock (LiteralGate)
        {
            if (Pinned.Contains(literal, StringComparer.Ordinal)) return;
            if (pinned)
            {
                Registered.Remove(literal);
                Pinned.Add(literal);
            }
            else
            {
                if (Registered.Contains(literal, StringComparer.Ordinal)) return;
                Registered.Add(literal);
                if (Registered.Count > MaximumLiterals) Registered.RemoveAt(0);
            }
            _literals = Pinned.Concat(Registered).OrderByDescending(item => item.Length).ToArray();
        }
    }

    /// <summary>
    /// True when the text holds a credential value itself: a registered
    /// literal, a private key block, a Studio-issued token, or a provider
    /// token. Unlike <see cref="Redact"/> it ignores <c>password: ...</c>
    /// style prose, so a store can refuse a value instead of masking text.
    /// </summary>
    public static bool ContainsToken(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var literal in Volatile.Read(ref _literals))
            if (value.Contains(literal, StringComparison.Ordinal)) return true;
        return PrivateKeyBlock.IsMatch(value) || ProductSecret.IsMatch(value) || ProviderToken.IsMatch(value);
    }

    public static string Redact(string? value) => Redact(value, null);

    internal static string Redact(string? value, List<int>? sourceLineEnds)
    {
        if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
        var redacted = value;
        var lineMap = sourceLineEnds is null ? null : new SourceLineMap(sourceLineEnds);
        foreach (var literal in Volatile.Read(ref _literals))
        {
            if (!redacted.Contains(literal, StringComparison.Ordinal)) continue;
            if (lineMap is not null && literal.Contains('\n'))
            {
                var offset = 0;
                while (redacted.IndexOf(literal, offset, StringComparison.Ordinal) is var match && match >= 0)
                {
                    lineMap.Track(redacted, match, literal.Length, Masked);
                    offset = match + literal.Length;
                }
                lineMap.FinishPass();
            }
            redacted = redacted.Replace(literal, Masked, StringComparison.Ordinal);
        }
        redacted = ReplaceMultiline(PrivateKeyBlock, _ => Masked);
        redacted = ProductSecret.Replace(redacted, Masked);
        redacted = ProviderToken.Replace(redacted, Masked);
        redacted = UrlCredentials.Replace(redacted, "$1[REDACTED]@");
        redacted = AccessTokenUserInfo.Replace(redacted, "$1[REDACTED]@");
        redacted = SecretHeader.Replace(redacted, "$1[REDACTED]");
        // A value an earlier pattern already masked keeps its marker, so
        // "token: rnr.x.y" reads "token: [REDACTED_CREDENTIAL]" either way.
        return ReplaceMultiline(NamedSecret, match => IsMasked(match.Groups[3].Value)
            ? match.Value
            : match.Groups[1].Value + match.Groups[2].Value + "[REDACTED]");

        string ReplaceMultiline(Regex pattern, MatchEvaluator replace)
        {
            if (lineMap is null) return pattern.Replace(redacted, replace);
            var result = pattern.Replace(redacted, match =>
            {
                var replacement = replace(match);
                lineMap.Track(redacted, match.Index, match.Length, replacement);
                return replacement;
            });
            lineMap.FinishPass();
            return result;
        }
    }

    // Replacements can preserve leading newlines from their match and remove the rest.
    // Keep each surviving newline's original byte offset across replacement passes.
    private sealed class SourceLineMap(List<int> ends)
    {
        private int _scanned;
        private int _read;
        private int _written;

        public void Track(string text, int index, int length, string replacement)
        {
            var preserved = replacement.AsSpan().Count('\n');
            var removed = text.AsSpan(index, length).Count('\n') - preserved;
            if (removed == 0) return;
            CopyEnds(text.AsSpan(_scanned, index - _scanned).Count('\n') + preserved);
            _read += removed;
            _scanned = index + length;
        }

        public void FinishPass()
        {
            if (_scanned == 0) return;
            CopyEnds(ends.Count - _read);
            ends.RemoveRange(_written, ends.Count - _written);
            _scanned = _read = _written = 0;
        }

        private void CopyEnds(int count)
        {
            for (var i = 0; i < count; i++)
                ends[_written++] = ends[_read++];
        }
    }

    private static bool IsMasked(string value)
    {
        var bare = value.Trim('"', '\'');
        if (bare.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase)) bare = bare[7..].TrimStart();
        return bare == Masked;
    }
}
