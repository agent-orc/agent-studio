using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>Why a skill selection cannot be delivered, and the candidates that cause it.</summary>
public sealed record RunSkillAdmissionFailure(string Code, string Detail, IReadOnlyList<RunSkillCandidate> Skills);

public static class RunSkillPolicy
{
    public const int DefaultBudget = 6000;

    /// <summary>Same-session turns one run may use to read skills its diff calls for.</summary>
    public const int MaxExtensions = 3;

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

    /// <summary>
    /// Marks every skill that an included skill requires, directly or through
    /// another requirement, as <c>required-by</c>. A requirement whose package
    /// has no text keeps its reason, and admission then fails.
    /// </summary>
    public static IReadOnlyList<RunSkillCandidate> ApplyRequirements(RunSkillSelection selection)
    {
        var result = selection.Receipt.Candidates.ToArray();
        var pending = new Queue<string>(result.Where(candidate => candidate.Reason == RunSkillSelection.Included)
            .Select(candidate => candidate.SkillId));
        while (pending.TryDequeue(out var id))
        {
            foreach (var required in Package(selection, id)?.Requires ?? [])
            {
                var index = Array.FindIndex(result, candidate => candidate.SkillId == required);
                if (index < 0 || !IsUndelivered(result[index].Reason)) continue;
                result[index] = result[index] with { Reason = RunSkillSelection.RequiredBy };
                pending.Enqueue(required);
            }
        }
        return result;
    }

    // Reasons whose package text is available but not delivered.
    private static bool IsUndelivered(string reason) =>
        reason is "excluded-trigger" or "excluded-mode" or RunSkillSelection.ExcludedDependency;

    private static RunSkillPackage? Package(RunSkillSelection selection, string id) =>
        selection.Packages.FirstOrDefault(package => package.SkillId == id);

    public static IReadOnlyList<RunSkillCandidate> ApplyBudget(
        RunSkillSelection selection, int remaining = DefaultBudget)
        => ApplyBudget(selection.Receipt.Candidates, OptionalSkillIds(selection), remaining);

    private static IReadOnlyList<RunSkillCandidate> ApplyBudget(
        IEnumerable<RunSkillCandidate> candidates, IReadOnlySet<string> optionalIds, int remaining)
    {
        // A skill required by another skill is required whatever its own kind.
        bool Optional(RunSkillCandidate candidate) =>
            optionalIds.Contains(candidate.SkillId) && candidate.Reason != RunSkillSelection.RequiredBy;
        var result = new List<RunSkillCandidate>();
        foreach (var candidate in candidates
            .OrderBy(Optional)
            .ThenBy(candidate => candidate.TokenCount ?? int.MaxValue)
            .ThenBy(candidate => candidate.SkillId, StringComparer.Ordinal))
        {
            if (!RunSkillSelection.IsDelivered(candidate.Reason) || candidate.TokenCount is not { } tokens)
            {
                result.Add(candidate);
                continue;
            }
            if (Optional(candidate) && tokens > OptionalSkillSizeLimit)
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
        => Admit(selection, candidates)?.Code;

    /// <summary>
    /// Checks <paramref name="candidates"/> applied over the selection's
    /// receipt: a required pinned skill whose kept text is missing fails with
    /// <c>skill-pin-missing</c>, a required budget omission with
    /// <c>skill-context-overflow</c>, a delivered skill whose requirement is
    /// not delivered with <c>skill-dependency-missing</c>, and two delivered
    /// skills that conflict with <c>skill-conflict</c>.
    /// </summary>
    public static RunSkillAdmissionFailure? Admit(RunSkillSelection selection, IEnumerable<RunSkillCandidate> candidates)
    {
        var entries = candidates.ToArray();
        var optionalIds = OptionalSkillIds(selection);
        // A project pin names exact text; a required skill never falls back to the package text.
        var pinMissing = entries.Where(candidate => !optionalIds.Contains(candidate.SkillId)
            && candidate.Reason == RunSkillSelection.SourceMissing
            && selection.PinnedSkillIds.Contains(candidate.SkillId, StringComparer.Ordinal)).ToArray();
        if (pinMissing.Length > 0)
            return new(RunSkillSelection.PinMissing,
                "The version store no longer keeps the text of a required pinned Developer skill.", pinMissing);

        var overflow = entries.Where(candidate => candidate.Reason == RunSkillSelection.OmittedBudget
            && !optionalIds.Contains(candidate.SkillId)).ToArray();
        if (overflow.Length > 0)
            return new(RunSkillSelection.Overflow, "The required Developer skills exceed 6,000 estimated tokens.", overflow);

        var delivered = selection.Receipt.Candidates
            .Where(candidate => entries.All(entry => entry.SkillId != candidate.SkillId))
            .Concat(entries)
            .Where(candidate => RunSkillSelection.IsDelivered(candidate.Reason))
            .OrderBy(candidate => candidate.SkillId, StringComparer.Ordinal)
            .ToDictionary(candidate => candidate.SkillId, StringComparer.Ordinal);
        foreach (var candidate in delivered.Values)
        {
            if ((Package(selection, candidate.SkillId)?.Requires ?? []).FirstOrDefault(id => !delivered.ContainsKey(id))
                is { } missing)
                return new(RunSkillSelection.DependencyMissing,
                    $"Developer skill {candidate.SkillId} requires {missing}, which cannot be delivered.", [candidate]);
        }
        foreach (var candidate in delivered.Values)
        {
            var other = delivered.Values.FirstOrDefault(entry =>
                string.CompareOrdinal(candidate.SkillId, entry.SkillId) < 0
                && ((Package(selection, candidate.SkillId)?.ConflictsWith ?? []).Contains(entry.SkillId)
                    || (Package(selection, entry.SkillId)?.ConflictsWith ?? []).Contains(candidate.SkillId)));
            if (other is not null)
                return new(RunSkillSelection.Conflict,
                    $"Developer skills {candidate.SkillId} and {other.SkillId} conflict and cannot be delivered together.",
                    [candidate, other]);
        }
        return null;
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
        // A replacement takes the class of the declaration it fills.
        foreach (var package in selection.Packages)
        {
            if (package.Replaces is { } replaced && ids.Contains(replaced)) ids.Add(package.SkillId);
        }
        return ids;
    }

    /// <summary>
    /// The number of the next extension, from 1, or null when the run has used all of them.
    /// Revision 1 is the launch selection and each completed extension adds one revision.
    /// </summary>
    public static int? NextExtension(RunSkillSelection selection) =>
        selection.Receipt.Revision <= MaxExtensions ? selection.Receipt.Revision : null;

    /// <summary>
    /// The reason a card shows for a failed delivery check. It names the skills the diff
    /// calls for that the run did not receive; optional omissions are not among them.
    /// </summary>
    public static string DeliveryFailure(string reason, IEnumerable<RunSkillCandidate> entries,
        RunSkillAdmissionFailure? failure = null)
    {
        var missing = entries.Where(entry => entry.Reason == RunSkillSelection.Extension
                || failure?.Skills.Any(skill => skill.SkillId == entry.SkillId) == true)
            .Select(entry => entry.SkillId).Order(StringComparer.Ordinal).ToArray();
        return missing.Length == 0 ? reason : $"{reason} (missing skills: {string.Join(", ", missing)})";
    }

    public static IReadOnlyList<RunSkillCandidate> Delivery(
        RunSkillSelection selection, IReadOnlyList<string> changedPaths)
    {
        var candidates = selection.Receipt.Candidates;
        var missing = candidates.Where(candidate => candidate.Reason == "excluded-trigger"
            && Matches(selection.Packages.Single(package => package.SkillId == candidate.SkillId),
                selection.Receipt.Mode, changedPaths))
            .Select(candidate => candidate with { Reason = RunSkillSelection.Extension }).ToList();
        // An extended skill brings the skills it requires into the same extension.
        var pending = new Queue<string>(missing.Select(candidate => candidate.SkillId));
        while (pending.TryDequeue(out var id))
        {
            foreach (var required in Package(selection, id)?.Requires ?? [])
            {
                if (missing.Any(entry => entry.SkillId == required)
                    || candidates.FirstOrDefault(entry => entry.SkillId == required) is not { } candidate
                    || !IsUndelivered(candidate.Reason)) continue;
                missing.Add(candidate with { Reason = RunSkillSelection.Extension });
                pending.Enqueue(required);
            }
        }
        var used = candidates.Where(candidate => RunSkillSelection.IsDelivered(candidate.Reason))
            .Sum(candidate => candidate.TokenCount ?? 0);
        return ApplyBudget(missing, OptionalSkillIds(selection), DefaultBudget - used);
    }
}
