using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public static class RunSkillPolicy
{
    public const int DefaultBudget = 6000;
    private const int OptionalSkillSizeLimit = 5000;

    public static bool Matches(RunSkillPackage package, string mode, IEnumerable<string> paths)
    {
        if (!package.Modes.Contains(mode, StringComparer.Ordinal)) return false;
        var matchers = package.Paths.Select(CompileGlob).ToArray();
        return paths.Select(NormalizePath).OfType<string>()
            .Any(path => matchers.Any(matcher => matcher.IsMatch(path)));
    }

    public static string? NormalizePath(string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (path.EndsWith("/**", StringComparison.Ordinal)) path = path[..^3];
        path = path.TrimEnd('/');
        return path.IndexOfAny([':', '*', '?', '\0']) < 0
            && path.Split('/').All(segment => segment is not ("" or "." or "..")) ? path : null;
    }

    internal static Regex CompileGlob(string glob)
    {
        var segments = glob.Split('/');
        segments = segments.Where((segment, index) => segment != "**" || index == 0 || segments[index - 1] != "**")
            .ToArray();
        var pattern = "\\A";
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment == "**")
            {
                pattern += (index, index == segments.Length - 1) switch
                {
                    (0, true) => ".*",
                    (_, true) => "(?:/[^/]+)*",
                    (0, false) => "(?:[^/]+/)*",
                    _ => "(?:/[^/]+)*/",
                };
                continue;
            }

            if (index > 0 && segments[index - 1] != "**") pattern += "/";
            pattern += Regex.Escape(segment).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        }

        return new Regex(pattern + "\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    public static IReadOnlyList<RunSkillCandidate> ApplyBudget(
        RunSkillSelection selection, int remaining = DefaultBudget)
        => ApplyBudget(selection.Receipt.Candidates, OptionalSkillIds(selection), remaining);

    private static IReadOnlyList<RunSkillCandidate> ApplyBudget(
        IEnumerable<RunSkillCandidate> candidates, IReadOnlySet<string> optionalIds, int remaining)
    {
        var result = new List<RunSkillCandidate>();
        foreach (var candidate in candidates
            .OrderBy(candidate => optionalIds.Contains(candidate.SkillId))
            .ThenBy(candidate => candidate.TokenCount ?? int.MaxValue)
            .ThenBy(candidate => candidate.SkillId, StringComparer.Ordinal))
        {
            if (candidate.Reason is not (RunSkillSelection.Included or RunSkillSelection.Extension)
                || candidate.TokenCount is not { } tokens)
            {
                result.Add(candidate);
                continue;
            }
            if (optionalIds.Contains(candidate.SkillId) && tokens > OptionalSkillSizeLimit)
            {
                result.Add(candidate with { Reason = RunSkillSelection.OmittedSize });
                continue;
            }
            if (tokens > remaining)
            {
                result.Add(candidate with { Reason = RunSkillSelection.OmittedBudget });
                continue;
            }
            remaining -= tokens;
            result.Add(candidate);
        }
        return result;
    }

    public static string? AdmissionFailure(RunSkillSelection selection, IEnumerable<RunSkillCandidate> candidates)
    {
        var optionalIds = OptionalSkillIds(selection);
        var required = candidates.Where(candidate => !optionalIds.Contains(candidate.SkillId)).ToArray();
        // A project pin names exact text; a required skill never falls back to the package text.
        if (required.Any(candidate => candidate.Reason == RunSkillSelection.SourceMissing
                && selection.PinnedSkillIds.Contains(candidate.SkillId, StringComparer.Ordinal)))
            return RunSkillSelection.PinMissing;
        return required.Any(candidate => candidate.Reason == RunSkillSelection.OmittedBudget)
            ? RunSkillSelection.Overflow : null;
    }

    // Selection validates the sidecar kind against the role declaration before
    // including a skill. The frozen role content preserves that kind for retries
    // and remote delivery without adding a field to the receipt.
    private static IReadOnlySet<string> OptionalSkillIds(RunSkillSelection selection)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (selection.RoleContent is null) return ids;
        using var role = JsonDocument.Parse(selection.RoleContent);
        if (!role.RootElement.TryGetProperty("skills", out var skills) || skills.ValueKind != JsonValueKind.Array)
            return ids;
        foreach (var skill in skills.EnumerateArray())
        {
            if (skill.GetProperty("kind").GetString() is "task-procedure" or "project-knowledge")
                ids.Add(skill.GetProperty("id").GetString()!);
        }
        return ids;
    }

    public static IReadOnlyList<RunSkillCandidate> Delivery(
        RunSkillSelection selection, IReadOnlyList<string> changedPaths)
    {
        var candidates = selection.Receipt.Candidates;
        var missing = candidates.Where(candidate => candidate.Reason == "excluded-trigger"
            && Matches(selection.Packages.Single(package => package.SkillId == candidate.SkillId),
                selection.Receipt.Mode, changedPaths))
            .Select(candidate => candidate with { Reason = RunSkillSelection.Extension });
        var used = candidates.Where(candidate => candidate.Reason is RunSkillSelection.Included or RunSkillSelection.Extension)
            .Sum(candidate => candidate.TokenCount ?? 0);
        return ApplyBudget(missing, OptionalSkillIds(selection), DefaultBudget - used);
    }
}
