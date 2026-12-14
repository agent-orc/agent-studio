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
            "previous_evidence_checked", "previous_recheck"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CommaFields = new(
        ["summary", "evidence_checked", "missing", "classification"],
        StringComparer.OrdinalIgnoreCase);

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
        var matches = Marker.Matches(StripCodeFences(output));
        if (matches.Count == 0) return null;

        var body = Regex.Replace(
            matches[^1].Groups["body"].Value,
            @"(?m)^\s*>\s?",
            string.Empty);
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
        };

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
                    detail.Add($"{key}={value}");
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

    private static string StripCodeFences(string raw)
    {
        var value = Regex.Replace(raw, "```[a-zA-Z0-9_-]*\\r?\\n?", string.Empty);
        return Regex.Replace(value, "```", string.Empty);
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
