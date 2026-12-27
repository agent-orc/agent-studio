using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Security;

/// <summary>
/// An approval in plain words (AGT-5467): what the request does, what is
/// different afterwards, and whether it can be undone. Every name in it comes
/// from the method, path, query and body the approval binds. The agent's
/// reason and other free text of the agent never enter it.
/// </summary>
/// <param name="Undo">Complete text, for example <c>Can be undone: yes, by moving the card back.</c></param>
/// <param name="ContentNotice">What the Owner cannot see of the request, or <c>null</c> when all of it is shown.</param>
public sealed record OperatorApprovalExplanation(string Sentence, string Effect, string Undo, string? ContentNotice);

/// <summary>
/// The texts of one operation, or of one route of it. A text holds
/// placeholders: <c>{card}</c> is a segment <see cref="Route"/> names,
/// <c>{?project}</c> a query value, <c>{@input.service}</c> a body field and
/// <c>{target}</c> the project or card Studio resolved. <c>{@name|words}</c>
/// gives the words that stand in when the value cannot be shown;
/// <c>{lane:@targetState}</c> writes a lane id as its name.
/// </summary>
/// <param name="Route">A path such as <c>/api/tasks/{card}/move</c>; a last <c>{rest**}</c> takes any rest. <c>null</c> fits every route.</param>
/// <param name="Undo"><c>yes, by ...</c>, <c>yes, because ...</c> or <c>no</c> with an optional remark.</param>
internal sealed record OperatorApprovalText(string? Method, string? Route, string Sentence, string Effect, string Undo)
{
    /// <summary>
    /// A value the request must carry for this text, such as <c>@dryRun=true</c>.
    /// When the body value cannot be read, <see cref="OperatorApprovalTexts.Unreadable"/> stands instead (AGT-5508).
    /// </summary>
    public string? When { get; init; }
}

/// <summary>Fills the texts of <see cref="OperatorApprovalTexts"/> from the request an approval binds.</summary>
internal static partial class OperatorApprovalExplainer
{
    internal const string UnknownSentence = "Allow one request that Studio cannot describe";
    private const string NotShown = "a name that is not shown";
    private const int NamesInList = 3;

    /// <summary>A value that can stand in a sentence: a name or an id, never markup, quotes or a second sentence.</summary>
    [GeneratedRegex(@"^[\p{L}\p{N}](?:[\p{L}\p{N} _:@/+#~-]|\.(?! )){0,119}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    [GeneratedRegex(@"^[A-Za-z0-9._:@/+#~|-]{1,120}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();

    [GeneratedRegex(@"\{(?<lane>lane:)?(?<source>[^{}|]+)(?:\|(?<fallback>[^{}]*))?\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^\d+[a-z]*-(?<name>[a-z-]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex LaneId();

    public static OperatorApprovalExplanation Explain(OperatorApproval approval)
    {
        using var body = Body(approval.Parameters);
        var (text, values) = Find(approval, body?.RootElement);
        var missing = false;
        string Fill(string template) => Placeholder().Replace(template, match =>
        {
            var value = values(match.Groups["source"].Value);
            if (match.Groups["lane"].Success) value = value is null ? null : LaneName(value);
            if (value is not null) return value;
            missing = true;
            return match.Groups["fallback"] is { Success: true } fallback ? fallback.Value : NotShown;
        });
        if (text is null)
            return new(UnknownSentence, "Read the request before you decide.", "Can be undone: not known.", Notice(approval, false));
        var sentence = Fill(text.Sentence);
        var effect = Fill(text.Effect);
        return new(sentence, effect, $"Can be undone: {Fill(text.Undo)}.", Notice(approval, missing));
    }

    private static (OperatorApprovalText? Text, Func<string, string?> Values) Find(OperatorApproval approval, JsonElement? body)
    {
        var operation = OperatorOperationCatalog.Find(approval.OperationId)?.Id;
        foreach (var text in OperatorApprovalTexts.For(operation))
        {
            if (text.Method is not null && !string.Equals(text.Method, approval.Method, StringComparison.OrdinalIgnoreCase)) continue;
            if (Segments(text.Route, approval.Path) is not { } segments) continue;
            string? Value(string source) => source[0] switch
            {
                '@' => TryBodyValue(body, source[1..], out var value) ? value : null,
                '?' => Shown(Query(approval.Query, source[1..])),
                _ when source == "target" => Target(approval.Target),
                _ => Shown(segments.GetValueOrDefault(source)),
            };
            if (text.When?.Split('=', 2) is [var source, var expected])
            {
                // The next text would describe the other case, which can be the opposite of the request.
                if (source[0] == '@' && !TryBodyValue(body, source[1..], out _)) return (OperatorApprovalTexts.Unreadable, Value);
                if (!string.Equals(Value(source), expected, StringComparison.OrdinalIgnoreCase)) continue;
            }
            return (text, Value);
        }
        return (null, _ => null);
    }

    /// <summary>What the Owner cannot see: a cut or hidden body, a cut reason, a name the sentence had to leave out.</summary>
    private static string? Notice(OperatorApproval approval, bool nameMissing)
    {
        var notices = new List<string>();
        if (OperatorApprovalParameters.IsNotShown(approval.Parameters))
            notices.Add("The content of this request is too large to show.");
        if (OperatorApprovalParameters.IsCut(approval.Parameters))
            notices.Add("This request is cut because it is too long to show.");
        if (OperatorApprovalParameters.HasHiddenValues(approval.Parameters) || OperatorApprovalParameters.HasHiddenValues(approval.Reason))
            notices.Add("Values that look like secrets are hidden.");
        if (OperatorApprovalParameters.IsReasonCut(approval.Reason))
            notices.Add("The reason of the agent is cut.");
        if (nameMissing)
            notices.Add("The description leaves out a name that the request does not show clearly.");
        return notices.Count == 0 ? null : string.Join(' ', notices);
    }

    private static JsonDocument? Body(string? parameters)
    {
        // A cut body may hide a second field of the same name, so none of its values is used.
        if (parameters is null || OperatorApprovalParameters.IsCut(parameters) || OperatorApprovalParameters.IsNotShown(parameters)) return null;
        try { return JsonDocument.Parse(parameters); }
        catch (JsonException exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "OperatorApprovalExplainer: the body is not JSON, the text names no body value");
            return null;
        }
    }

    /// <summary>The named segments of <paramref name="path"/>, or <c>null</c> when it is another route.</summary>
    internal static IReadOnlyDictionary<string, string>? Segments(string? route, string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (route is null) return values;
        var expected = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var actual = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < expected.Length; index++)
        {
            var name = expected[index][0] == '{' ? expected[index][1..^1] : null;
            if (name?.EndsWith("**", StringComparison.Ordinal) == true)
            {
                if (index < actual.Length) values[name[..^2]] = string.Join('/', actual[index..]);
                return values;
            }
            if (index >= actual.Length) return null;
            if (name is not null) values[name] = actual[index];
            else if (!string.Equals(expected[index], actual[index], StringComparison.OrdinalIgnoreCase)) return null;
        }
        return expected.Length == actual.Length ? values : null;
    }

    /// <summary>
    /// False when the body field cannot be read: no readable body, a name that stands twice, a hidden value, or
    /// text that is not valid Unicode (one stored request must not stop the Owner's list). True with a <c>null</c>
    /// <paramref name="value"/> when the body has no such field, or one that is no clear name.
    /// </summary>
    private static bool TryBodyValue(JsonElement? body, string path, out string? value)
    {
        value = null;
        try { return body is { } root && TryField(root, path, out value); }
        catch (InvalidOperationException exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "OperatorApprovalExplainer: body text is not valid Unicode, the text names no body value");
            return false;
        }
    }

    /// <summary>A body field by its path, as a sentence shows it; every entry's field when the body is a list.</summary>
    private static bool TryField(JsonElement current, string path, out string? value)
    {
        value = null;
        if (current.ValueKind == JsonValueKind.Array)
        {
            var entries = new List<string?>();
            foreach (var entry in current.EnumerateArray())
            {
                if (!TryField(entry, path, out var field)) return false;
                entries.Add(field);
            }
            value = Names(entries);
            return true;
        }
        foreach (var name in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object) return true;
            // The handler reads names without regard to case; two spellings of one name are ambiguous.
            var matches = current.EnumerateObject().Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) return true;
            if (matches is not [var match]) return false;
            current = match.Value;
        }
        if (current.ValueKind == JsonValueKind.String && OperatorApprovalParameters.HasHiddenValues(current.GetString())) return false;
        value = current.ValueKind switch
        {
            JsonValueKind.String => Shown(current.GetString()),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.Array => Names(current.EnumerateArray()
                .Select(entry => entry.ValueKind == JsonValueKind.String ? entry.GetString() : null).ToList()),
            _ => null,
        };
        return true;
    }

    /// <summary>"A, B, C and 4 more"; <c>null</c> when one entry has no name to show.</summary>
    private static string? Names(IReadOnlyList<string?> entries)
    {
        var names = entries.Select(entry => entry is not null && PlainName().IsMatch(entry) ? entry : null).ToList();
        if (names.Count == 0 || names.Contains(null)) return null;
        var more = names.Count - NamesInList;
        return more > 0 ? $"{string.Join(", ", names.Take(NamesInList))} and {more} more" : string.Join(", ", names);
    }

    private static string? Query(string query, string name)
        => Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query).TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

    /// <summary>The value as the sentence shows it, in quotes when it is more than a plain id.</summary>
    private static string? Shown(string? value)
    {
        if (value is null || OperatorApprovalParameters.HasHiddenValues(value)) return null;
        return PlainName().IsMatch(value) ? value : Name().IsMatch(value) ? $"“{value}”" : null;
    }

    /// <summary><c>project:PROJ-001/task:AGT-12</c>, as the access step resolved it, in words.</summary>
    private static string? Target(string? target)
    {
        if (target is null or "workspace") return "this workspace";
        var card = target.LastIndexOf("task:", StringComparison.Ordinal);
        if (card >= 0) return Shown(target[(card + "task:".Length)..]) is { } key ? $"card {key}" : null;
        return target.StartsWith("project:", StringComparison.Ordinal) && Shown(target["project:".Length..]) is { } project
            ? $"project {project}" : null;
    }

    private static string? LaneName(string value)
        => LaneId().Match(value) is { Success: true } lane
            ? string.Join(' ', lane.Groups["name"].Value.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(word => char.ToUpperInvariant(word[0]) + word[1..]))
            : null;
}
