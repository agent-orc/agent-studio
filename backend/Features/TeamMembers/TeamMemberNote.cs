using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberNote(string Id, string Kind, string Source, DateOnly Created,
    DateOnly? Expires, string[] Areas, string Text)
{
    internal const string OwnerPreference = "owner-preference";
    internal bool IsExpired(DateOnly today) => Expires <= today;

    internal string Revision => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(TeamMemberNotesMarkdown.Render([this]))));
}

public sealed record TeamMemberNoteChange(string? Action = null, string? Id = null, string? Kind = null,
    string? Source = null, DateOnly? Expires = null, string[]? Areas = null, string? Text = null,
    string? Revision = null);

public sealed record TeamMemberNoteView(TeamMemberNote Note, string Revision, int UseCount, DateTime? LastUsedAtUtc);
public sealed record TeamMemberNoteEdit(string Kind, string Source, DateOnly? Expires, string[] Areas,
    string Text, string Revision);

internal sealed class TeamMemberNotesFormatException(string message) : IOException(message);

internal static partial class TeamMemberNotesMarkdown
{
    internal const string Root = ".agent-studio/personas";
    internal const string Charter = "Propose a rule that binds the team as a project rule through a card. Never keep a team rule as a note.";

    internal static string PathFor(string handle)
    {
        if (!Handle().IsMatch(handle)) throw new IOException("The team member handle cannot address a notes file.");
        return $"{Root}/{handle}/notes.md";
    }

    internal static IReadOnlyList<TeamMemberNote> Parse(string? markdown)
    {
        if (markdown is null) return [];
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var headings = Enumerable.Range(0, lines.Length).Where(i => lines[i].StartsWith("## N-", StringComparison.Ordinal))
            .Append(lines.Length).ToArray();
        if (headings.Length == 1 && lines.Any(line => line.Trim() is not ("" or "# Team member notes")))
            throw new TeamMemberNotesFormatException("The team member notes file does not use the documented Markdown format.");
        if (lines.Take(headings[0]).Any(line => line.Trim() is not ("" or "# Team member notes")))
            throw new TeamMemberNotesFormatException("The team member notes file has unexpected content before its first note.");

        var notes = new List<TeamMemberNote>();
        for (var index = 0; index < headings.Length - 1; index++)
        {
            var start = headings[index];
            var end = headings[index + 1];
            var id = lines[start][3..].TrimEnd();
            var fields = lines.Skip(start + 1).TakeWhile(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            if (start + fields.Length >= end || fields.Length is < 4 or > 5)
                throw Invalid(id);
            var kind = Field(fields[0], "kind", id);
            var source = Field(fields[1], "source", id);
            var created = ParseDate(Field(fields[2], "created", id), id);
            var expiry = Field(fields[3], "expires", id);
            var areas = fields.Length == 5
                ? Field(fields[4], "areas", id).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                : [];
            var body = string.Join('\n', lines.Skip(start + fields.Length + 1).Take(end - start - fields.Length - 1)).Trim();
            var note = Normalize(new TeamMemberNote(id, kind, source, created,
                expiry == "never" ? null : ParseDate(expiry, id), areas, body));
            if (note is null || notes.Any(existing => existing.Id == id)) throw Invalid(id);
            notes.Add(note);
        }
        return notes;
    }

    internal static string Render(IEnumerable<TeamMemberNote> notes)
    {
        var markdown = new StringBuilder("# Team member notes\n");
        foreach (var note in notes)
        {
            markdown.Append(CultureInfo.InvariantCulture, $"\n## {note.Id}\nkind: {note.Kind}\nsource: {note.Source}\ncreated: {note.Created:yyyy-MM-dd}\n");
            markdown.Append("expires: ").Append(note.Expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "never").Append('\n');
            if (note.Areas.Length > 0) markdown.Append("areas: ").AppendJoin(", ", note.Areas).Append('\n');
            markdown.Append('\n').Append(note.Text).Append('\n');
        }
        return markdown.ToString();
    }

    internal static TeamMemberNote? Normalize(TeamMemberNote note)
    {
        if (!NoteId().IsMatch(note.Id) || note.Kind is not (TeamMemberNote.OwnerPreference or "observation" or "lesson")
            || string.IsNullOrWhiteSpace(note.Source) || note.Source.Length > 180 || note.Source.Any(char.IsControl)
            || note.Areas is null || note.Areas.Length > 16 || note.Areas.Any(area => area is null || !Area().IsMatch(area))
            || string.IsNullOrWhiteSpace(note.Text) || note.Text.Length > 1600
            || note.Text.ReplaceLineEndings("\n").Split('\n').Any(line => line.StartsWith("## N-", StringComparison.Ordinal)))
            return null;
        return note with
        {
            Source = note.Source.Trim(),
            Areas = note.Areas.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Text = note.Text.ReplaceLineEndings("\n").Trim(),
        };
    }

    private static string Field(string line, string key, string id)
        => line.StartsWith(key + ":", StringComparison.Ordinal) ? line[(key.Length + 1)..].Trim() : throw Invalid(id);

    private static DateOnly ParseDate(string date, string id)
        => DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value : throw Invalid(id);

    private static TeamMemberNotesFormatException Invalid(string id) => new($"Invalid team member note section {id}.");

    [GeneratedRegex("^@[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex Handle();

    [GeneratedRegex("^N-[1-9][0-9]{0,38}$")]
    private static partial Regex NoteId();

    [GeneratedRegex("^[a-z0-9][a-z0-9.:-]{0,99}$")]
    private static partial Regex Area();
}
