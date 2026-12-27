using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Parsed form of the semantic review marker shared by the monolith and the
/// remote review runner. <see cref="Detail"/> retains duplicate field values
/// without allowing them to replace the first canonical value.
/// </summary>
public sealed record AspectVerdictMarker(
    string Status,
    string Summary,
    string? EvidenceChecked,
    string? Missing,
    string? Classification,
    string Detail,
    IReadOnlyList<string> Malformed)
{
    public bool IsMalformed => Malformed.Count > 0;
    public string? PreviousEvidenceChecked { get; init; }
    public string? PreviousRecheck { get; init; }

    /// <summary>Exact texts of the brief that the reviewer did not find in <see cref="ExpectedIn"/>.</summary>
    public IReadOnlyList<string>? Expected { get; init; }
    public string? ExpectedIn { get; init; }
}

/// <summary>
/// One parser contract for <c>[[ASPECT_VERDICT: ...]]</c>. The last marker in
/// a reply wins, wrapped and multiline markers are accepted, and duplicate
/// keys resolve first-value-wins while preserving later values as detail.
/// </summary>
public static class AspectVerdictMarkerParser
{
    public const string DuplicateKey = "duplicate-key";

    private static readonly Regex Marker = new(
        @"\[\[ASPECT_VERDICT:\s*(?<body>.+?)\s*\]\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly HashSet<string> KnownFields = new(
        ["status", "summary", "evidence_checked", "missing", "classification",
            "previous_evidence_checked", "previous_recheck", "expected", "expected_in"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CommaFields = new(
        ["summary", "evidence_checked", "missing", "classification", "expected", "expected_in"],
        StringComparer.OrdinalIgnoreCase);

    // The items are exact text and can contain the marker's own separators, so
    // the JSON array is read as one value before the marker is split.
    private static readonly Regex ExpectedArray = new(
        @"(?<=[;,]\s*expected\s*=\s*)\[",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private const char ItemToken = '\u0001';

    private static readonly Regex CommaFieldSeparator = new(
        @",\s*(?=[a-zA-Z_][a-zA-Z0-9_]*\s*=)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Returns a canonical status, or null for an unrecognized token.</summary>
    public static string? NormalizeStatusToken(string? rawStatus)
    {
        if (string.IsNullOrWhiteSpace(rawStatus)) return null;

        var separator = CommaFieldSeparator.Match(rawStatus);
        var token = (separator.Success ? rawStatus[..separator.Index] : rawStatus).Trim();
        while (token.Length >= 2)
        {
            if (token.Length >= 4 && token.StartsWith("**", StringComparison.Ordinal)
                && token.EndsWith("**", StringComparison.Ordinal))
                token = token[2..^2].Trim();
            else if (token[0] is '\'' or '"' or '`' && token[^1] == token[0])
                token = token[1..^1].Trim();
            else
                break;
        }

        return token.ToLowerInvariant() switch
        {
            "pass" => "pass",
            "concern" or "concerns" => "concerns",
            "block" or "blocked" => "block",
            _ => null,
        };
    }

    public static AspectVerdictMarker? ParseLast(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var arrays = new List<IReadOnlyList<string>>();
        var matches = Marker.Matches(TakeExpectedArrays(
            Regex.Replace(StripCodeFences(output), @"(?m)^\s*>\s?", string.Empty), arrays));
        if (matches.Count == 0) return null;

        var body = matches[^1].Groups["body"].Value;
        var detail = new List<string>();
        var malformed = new HashSet<string>(StringComparer.Ordinal);
        var fields = ReadFields(body.Split(';'), KnownFields);
        if (!fields.TryGetValue("status", out var status)) return null;
        // The text after the status can supply fields missing from the semicolon form.
        foreach (var (key, value) in ReadFields(CommaFieldSeparator.Split(status).Skip(1), CommaFields))
            fields.TryAdd(key, value);

        fields.TryGetValue("summary", out var summary);
        fields.TryGetValue("evidence_checked", out var evidenceChecked);
        fields.TryGetValue("missing", out var missing);
        fields.TryGetValue("classification", out var classification);
        return new AspectVerdictMarker(
            status.Trim(),
            summary?.Trim() ?? string.Empty,
            NullIfBlank(evidenceChecked),
            NullIfBlank(missing),
            NullIfBlank(classification),
            string.Join("; ", detail),
            malformed.Order(StringComparer.Ordinal).ToArray())
        {
            PreviousEvidenceChecked = NullIfBlank(fields.GetValueOrDefault("previous_evidence_checked")),
            PreviousRecheck = NullIfBlank(fields.GetValueOrDefault("previous_recheck")),
            Expected = ExpectedItems(fields.GetValueOrDefault("expected")),
            ExpectedIn = NullIfNone(fields.GetValueOrDefault("expected_in")),
        };

        IReadOnlyList<string>? ExpectedItems(string? value)
        {
            var items = value is { Length: > 1 } && value[0] == ItemToken
                ? arrays[int.Parse(string.Concat(value.Skip(1).TakeWhile(char.IsAsciiDigit)),
                    System.Globalization.CultureInfo.InvariantCulture)]
                : NullIfNone(value) is { } single ? [single] : [];
            return items.Count == 0 ? null : items;
        }

        Dictionary<string, string> ReadFields(IEnumerable<string> parts, HashSet<string> allowedKeys)
        {
            var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts)
            {
                var equals = part.IndexOf('=');
                if (equals <= 0) continue;
                var key = part[..equals].Trim();
                if (!allowedKeys.Contains(key)) continue;
                var value = part[(equals + 1)..].Trim();
                if (!parsed.TryAdd(key, value))
                {
                    malformed.Add(DuplicateKey);
                    detail.Add($"{key}={(key.Equals("expected", StringComparison.OrdinalIgnoreCase)
                        ? string.Join(", ", ExpectedItems(value) ?? []) : value)}");
                }
            }

            return parsed;
        }
    }

    public static string ClassificationWithMalformed(AspectVerdictMarker marker, string fallback)
    {
        var classification = string.IsNullOrWhiteSpace(marker.Classification)
            ? fallback
            : marker.Classification!.Trim();
        return marker.Malformed.Count == 0
            ? classification
            : $"{classification}; malformed: {string.Join(",", marker.Malformed)}";
    }

    /// <summary>Replaces each JSON string array after <c>expected=</c> with a token that holds no separator.</summary>
    private static string TakeExpectedArrays(string text, List<IReadOnlyList<string>> arrays)
    {
        var remaining = new StringBuilder();
        var position = 0;
        foreach (Match match in ExpectedArray.Matches(text))
        {
            if (match.Index < position) continue;
            // A reply can wrap inside an item. A raw line break is not valid in a
            // JSON string, and white space does not take part in the comparison.
            var bytes = Encoding.UTF8.GetBytes(text[match.Index..]
                .Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' '));
            var reader = new Utf8JsonReader(bytes);
            string[] items;
            try
            {
                using var document = JsonDocument.ParseValue(ref reader);
                items = document.RootElement.EnumerateArray()
                    .Select(item => (item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetRawText()).Trim())
                    .Where(item => item.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            }
            catch (JsonException)
            {
                continue;
            }
            remaining.Append(text, position, match.Index - position).Append(ItemToken).Append(arrays.Count);
            arrays.Add(items);
            position = match.Index + Encoding.UTF8.GetCharCount(bytes, 0, (int)reader.BytesConsumed);
        }
        return remaining.Append(text, position, text.Length - position).ToString();
    }

    private static string StripCodeFences(string raw)
    {
        var value = Regex.Replace(raw, "```[a-zA-Z0-9_-]*\\r?\\n?", string.Empty);
        return Regex.Replace(value, "```", string.Empty);
    }

    private static string? NullIfNone(string? value)
        => ReviewVerdictCitationPolicy.Meaningful(value) ? value!.Trim() : null;

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
