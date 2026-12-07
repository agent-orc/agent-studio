using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Owner-only project setting: set both fields, or both empty to clear it.</summary>
public sealed record SetCommitCoAuthorRequest(string? Name, string? Email);

/// <summary>
/// AGT-4784: the person a project names as human co-author of every commit
/// Studio or a runner writes for it. GitHub counts a commit on a profile when
/// the email of a <c>Co-authored-by</c> trailer is linked to the account and
/// the commit is on the default branch. Author and committer stay the agents.
/// </summary>
public sealed partial record CommitCoAuthor(string Name, string Email)
{
    public const string TrailerKey = "Co-authored-by";
    public const int MaxNameLength = 200;
    public const int MaxEmailLength = 254;

    public string Trailer => $"{TrailerKey}: {Name} <{Email}>";

    /// <summary>
    /// Validates operator input. Both fields empty clears the setting (null
    /// result); a half-filled or malformed pair is refused with a reason.
    /// </summary>
    public static bool TryCreate(string? name, string? email, out CommitCoAuthor? coAuthor, out string? error)
    {
        coAuthor = null;
        error = null;
        var trimmedName = name?.Trim() ?? "";
        var trimmedEmail = email?.Trim() ?? "";
        if (trimmedName.Length == 0 && trimmedEmail.Length == 0) return true;
        if (trimmedName.Length == 0 || trimmedEmail.Length == 0)
            error = "Set both name and email, or clear both.";
        else if (trimmedName.Length > MaxNameLength || trimmedName.IndexOfAny(['<', '>', '\r', '\n']) >= 0)
            error = $"Name must be at most {MaxNameLength} characters without angle brackets or line breaks.";
        else if (trimmedEmail.Length > MaxEmailLength || !EmailPattern().IsMatch(trimmedEmail))
            error = "Email must be one address such as 12345+login@users.noreply.github.com.";
        if (error is not null) return false;
        coAuthor = new CommitCoAuthor(trimmedName, trimmedEmail);
        return true;
    }

    /// <summary>A stored or transported value that still passes validation, or null.</summary>
    public static CommitCoAuthor? Normalize(CommitCoAuthor? value)
        => value is not null && TryCreate(value.Name, value.Email, out var normalized, out _) ? normalized : null;

    /// <summary>
    /// The message with exactly one trailer for this person. Unchanged when the
    /// author is this person or the message already names this email in a
    /// <c>Co-authored-by</c> trailer (case-insensitive).
    /// </summary>
    public string AppendTo(string message, string? authorEmail = null)
    {
        if (string.Equals(authorEmail?.Trim(), Email, StringComparison.OrdinalIgnoreCase)) return message;
        var lines = message.Replace("\r\n", "\n").Split('\n');
        if (lines.Any(line => NamesThisPerson(line))) return message;

        var body = message.TrimEnd('\r', '\n', ' ', '\t');
        if (body.Length == 0) return Trailer;
        var lastParagraph = body.Replace("\r\n", "\n").Split("\n\n")[^1].Split('\n');
        var joinsTrailerBlock = body.Contains('\n')
            && lastParagraph.All(line => TrailerLinePattern().IsMatch(line));
        var trailing = message.EndsWith('\n') ? "\n" : "";
        return body + (joinsTrailerBlock ? "\n" : "\n\n") + Trailer + trailing;
    }

    /// <summary>Null-tolerant form of <see cref="AppendTo"/> for call sites with an optional setting.</summary>
    public static string Apply(CommitCoAuthor? coAuthor, string message, string? authorEmail = null)
        => coAuthor is null ? message : coAuthor.AppendTo(message, authorEmail);

    private bool NamesThisPerson(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith(TrailerKey + ":", StringComparison.OrdinalIgnoreCase)
            && trimmed.Contains($"<{Email}>", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^[^\s<>@,;]+@[^\s<>@,;]+\.[^\s<>@,;]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]*: \S")]
    private static partial Regex TrailerLinePattern();
}
