using System.Text.RegularExpressions;

namespace AgentStudio.OrchestrationDecisions;

public sealed record ProviderFitTable(int SchemaVersion, string Revision, IReadOnlyList<ProviderFitRule> Rules);

public sealed record ProviderFitRule(string Id, ProviderFitMatch Match, string Fit);

public sealed record ProviderFitMatch(
    IReadOnlyList<string>? ModulePrefixes = null,
    IReadOnlyList<string>? ScopeGlobs = null,
    IReadOnlyList<string>? TaskTypes = null,
    IReadOnlyList<string>? TitleWords = null);

public sealed record ProviderFitEvidence(string RuleId, string Field, string Value);

public sealed record ProviderFitResult(string CardKey, string Fit, IReadOnlyList<string> RuleIds,
    string TableRevision, IReadOnlyList<ProviderFitEvidence> Evidence);

/// <summary>QD-D5 B: classify waiting cards from a versioned table and collected facts.</summary>
public static class ProviderFitPolicy
{
    private static ProviderFitTable Fallback { get; } = new(1, "unavailable", []);

    public static string? Validate(ProviderFitTable? table)
    {
        if (table is null || table.SchemaVersion != 1 || string.IsNullOrWhiteSpace(table.Revision) || table.Rules is null)
            return "Missing or unsupported provider fit table.";

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in table.Rules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Id) || !ids.Add(rule.Id))
                return "Missing or duplicate provider fit rule id.";
            if (rule.Fit is not ("claude" or "codex" or "either"))
                return $"Unknown fit in rule '{rule.Id}'.";
            if (rule.Match is null || Terms(rule.Match).Any(string.IsNullOrWhiteSpace) || !Terms(rule.Match).Any())
                return $"Missing or empty match in rule '{rule.Id}'.";
        }
        return null;
    }

    public static ProviderFitTable AcceptTable(ProviderFitTable? table, out string? error)
    {
        error = Validate(table);
        return error is null ? table! : Fallback;
    }

    public static ProviderFitResult Classify(ProviderFitTable? table, string cardKey,
        IReadOnlyList<string> declaredScope, DispatchForecast forecast, string taskType, string title)
    {
        table = AcceptTable(table, out _);
        var evidence = new List<ProviderFitEvidence>();
        var matches = new List<ProviderFitRule>();
        var paths = declaredScope.Select(RunSkillPolicy.NormalizePath).OfType<string>().ToArray();
        var words = Regex.Matches(title, @"[\p{L}\p{N}]+").Select(match => match.Value).ToArray();
        foreach (var rule in table.Rules)
        {
            var match = rule.Match;
            var found = new List<ProviderFitEvidence>();
            foreach (var module in forecast.Modules)
                if ((match.ModulePrefixes ?? []).Any(prefix => module.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || module.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)))
                    found.Add(new(rule.Id, "module", module));
            var globs = (match.ScopeGlobs ?? []).Select(glob => RunSkillPolicy.CompileGlob(glob.ToLowerInvariant())).ToArray();
            foreach (var path in paths)
                if (globs.Any(glob => glob.IsMatch(path.ToLowerInvariant())))
                    found.Add(new(rule.Id, "scope", path));
            if ((match.TaskTypes ?? []).Contains(taskType, StringComparer.OrdinalIgnoreCase))
                found.Add(new(rule.Id, "taskType", taskType));
            foreach (var word in words.Distinct(StringComparer.OrdinalIgnoreCase))
                if ((match.TitleWords ?? []).Contains(word, StringComparer.OrdinalIgnoreCase))
                    found.Add(new(rule.Id, "titleWord", word));
            if (found.Count == 0) continue;
            matches.Add(rule);
            evidence.AddRange(found);
        }

        var fits = matches.Select(rule => rule.Fit).Distinct().ToArray();
        var fit = fits.Length == 1 ? fits[0] : "either";
        return new(cardKey, fit, matches.Select(rule => rule.Id).ToArray(), table.Revision, evidence);
    }

    private static IEnumerable<string> Terms(ProviderFitMatch match) =>
        (match.ModulePrefixes ?? []).Concat(match.ScopeGlobs ?? []).Concat(match.TaskTypes ?? []).Concat(match.TitleWords ?? []);
}
