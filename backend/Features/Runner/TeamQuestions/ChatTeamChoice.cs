using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.MorningRound;

namespace AgentStudio.Runner;

internal sealed record ChatTeamCandidate(ChatRecipient Member, string Area);
internal sealed record ChatTeamRoster(ChatRecipient? Chief, IReadOnlyList<ChatTeamCandidate> Candidates);

public sealed partial class ChatRecipientResolver
{
    internal ChatTeamRoster TeamRoster(ChatRecipientContext context)
    {
        var members = Members(context);
        var eligible = Eligible(context, members).Covering;
        var round = RoundTeam.Members(context.Project.Id, members).Where(eligible.Contains).ToArray();
        var chief = round.FirstOrDefault(member => RoundTeam.RoleOf(member) == RoundTeam.ChiefOfStaff);
        var candidates = round.Concat(eligible.Except(round))
            .Where(member => RoundTeam.RoleOf(member) != RoundTeam.ChiefOfStaff)
            .Select(member => new ChatTeamCandidate(ChatRecipient.FromMember(member),
                member.Descriptor.Aspect + ": " + string.Join(", ", member.Scope.Areas)))
            .ToArray();
        return new(chief is null ? null : ChatRecipient.FromMember(chief), candidates);
    }
}

/// <summary>Only a complete choice over the roster supplied to this turn authorises automatic answers.</summary>
internal static partial class ChatTeamChoice
{
    internal static string Instructions(IReadOnlyList<ChatTeamCandidate> candidates) =>
        "Answer in at most five short sentences. Select only colleagues whose area the question touches. " +
        "Before studio-mark add exactly one fenced block opened with ```studio-team. " +
        "Use one JSON array with one object per candidate, each exactly once. " +
        "Use {\"id\":\"the instance id\",\"answer\":true} to ask, or " +
        "{\"id\":\"the instance id\",\"answer\":false,\"reason\":\"one short reason\"} to leave out. " +
        "For example, on a backend-only question leave out the design lead unless the interface is affected. " +
        "Do not offer a handover. Candidates (id, name, role, area):\n" +
        JsonSerializer.Serialize(candidates.Select(c => new { id = c.Member.InstanceId, name = c.Member.Name,
            role = c.Member.Role, area = c.Area })) + "\n";

    internal static (string Text, Dictionary<string, string?>? Choice) Parse(string text, IReadOnlyList<ChatTeamCandidate> candidates)
    {
        var blocks = Block().Matches(text);
        if (blocks.Count == 0) return (Strip(text), null);
        var remaining = Block().Replace(text, "");
        var clean = Unclosed().Replace(remaining, "").Trim();
        if (blocks.Count != 1 || Unclosed().IsMatch(remaining)) return (clean, null);
        var choices = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(blocks[0].Groups["body"].Value);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return (clean, null);
            foreach (var row in document.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object
                    || !UniqueFields(row)
                    || !row.TryGetProperty("id", out var id)
                    || id.ValueKind != JsonValueKind.String || !row.TryGetProperty("answer", out var answer)
                    || answer.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return (clean, null);
                string? reason = null;
                if (!answer.GetBoolean())
                {
                    if (!row.TryGetProperty("reason", out var why) || why.ValueKind != JsonValueKind.String
                        || why.GetString()?.Trim() is not { Length: > 0 and <= 200 } line || line.IndexOfAny(['\r', '\n']) >= 0)
                        return (clean, null);
                    reason = line;
                }
                if (!choices.TryAdd(id.GetString()!, reason)) return (clean, null);
            }
            return (clean, choices.Count == candidates.Count && candidates.All(c => choices.ContainsKey(c.Member.InstanceId))
                ? choices : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Reading a property name or string with an unpaired surrogate throws InvalidOperationException.
            return (clean, null);
        }
    }

    private static bool UniqueFields(JsonElement row)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        return row.EnumerateObject().All(field => fields.Add(field.Name));
    }

    internal static string Strip(string text) => text.Contains("studio-team", StringComparison.Ordinal)
        ? Unclosed().Replace(Block().Replace(text, ""), "").Trim() : text;

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-team[ \t]*\r?\n(?<body>.*?)^[ \t]*```[ \t]*\r?$\n?",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Block();

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-team\b.*\z",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Unclosed();
}
