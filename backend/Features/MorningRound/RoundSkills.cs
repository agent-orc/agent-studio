using System.Text.RegularExpressions;
using AgentStudio.Instructions;
using AgentStudio.Prompts;

namespace AgentStudio.MorningRound;

/// <summary>
/// One skill of the round as <c>GET /api/projects/{p}/morning-round/skills</c> shows it. Its role is null for the
/// shared one. The change is null when Studio has no Git history of the file.
/// </summary>
public sealed record RoundSkill(string Name, string? RoleId, string Version, DateTime? ChangedAtUtc, string? ChangedBy,
    string Sentence, IReadOnlyList<string> Rules, string Path);

/// <summary>What a skill file says: its version, one sentence and its numbered rules.</summary>
internal sealed record RoundSkillText(string? Version, string Sentence, IReadOnlyList<string> Rules);

/// <summary>
/// The skills of the round (AGT-5544): the shared one and one per role. The file of the project is used when it
/// has rules, else the one that comes with Studio.
/// </summary>
internal sealed partial class RoundSkills(RuntimePromptService prompts, InstructionHistoryService history,
    IConfiguration configuration, ILogger<RoundSkills> logger)
{
    internal const string Shared = "morning-round";
    internal const int MaxChars = 6_000;
    private const string ShippedFolder = "morning-round";

    private static readonly IReadOnlyList<(string Name, string? RoleId)> All =
    [
        (Shared, null), ("decision-briefing", RoundTeam.ChiefOfStaff), ("release-report", RoundTeam.ReleaseManager),
        ("host-report", RoundTeam.DeploymentHosting), ("quality-report", RoundTeam.QualityLead),
        ("review-queue-report", RoundTeam.ReviewLead), ("quota-report", RoundTeam.CostController),
    ];

    internal IReadOnlyList<RoundSkill> List(ProjectRecord project) => All.Select(skill => Read(project, skill.Name, skill.RoleId)).ToArray();

    /// <summary>The shared skill and the one of the role, in the order the session reads them.</summary>
    internal IReadOnlyList<RoundSkill> For(ProjectRecord project, string roleId)
        => All.Where(skill => skill.RoleId is null || skill.RoleId == roleId).Select(skill => Read(project, skill.Name, skill.RoleId)).ToArray();

    private RoundSkill Read(ProjectRecord project, string name, string? roleId)
    {
        var path = $".agents/skills/{name}/SKILL.md";
        var own = ReadOwn(project, path);
        if (own is null) path = $"prompts/runtime/{ShippedFolder}/{name}.md";
        var text = own ?? Parse(prompts.TryReadDefault($"{ShippedFolder}/{name}.md"))
            ?? throw new InvalidDataException($"The skill {name} of the morning round is missing or has no rules.");
        // The history covers the product repository, so it says nothing about the file of another repository.
        var change = own is null || IsProductRepository(project) ? history.Read().Snapshot?.For(path).FirstOrDefault() : null;
        return new(name, roleId, text.Version ?? "unversioned", change?.CommittedAt.UtcDateTime, change?.Author,
            text.Sentence, text.Rules, path);
    }

    private bool IsProductRepository(ProjectRecord project) => project.RepositoryPath is { Length: > 0 } repository
        && Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository))
            == Path.TrimEndingDirectorySeparator(InstructionRepository.Root(configuration));

    private RoundSkillText? ReadOwn(ProjectRecord project, string path)
    {
        if (string.IsNullOrWhiteSpace(project.RepositoryPath)) return null;
        var file = new FileInfo(Path.Combine(project.RepositoryPath, path));
        try
        {
            if (!file.Exists) return null;
            // A link could show a file from outside the repository to a model.
            var regular = (file.Attributes & FileAttributes.ReparsePoint) == 0
                && (File.GetAttributes(file.DirectoryName!) & FileAttributes.ReparsePoint) == 0;
            if (regular && file.Length <= MaxChars && Parse(File.ReadAllText(file.FullName)) is { } text) return text;
            logger.LogWarning("morning-round-skill-unusable project={Project} path={Path}: it is a link, too long or without numbered rules",
                project.Id, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "morning-round-skill-unreadable project={Project} path={Path}", project.Id, path);
        }
        return null;
    }

    /// <summary>Reads the head, the first sentence and the numbered list; null without a rule.</summary>
    internal static RoundSkillText? Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var head = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = 0;
        if (lines[0].Trim() == "---" && Array.FindIndex(lines, 1, line => line.Trim() == "---") is var end and > 0)
        {
            foreach (var line in lines[1..end])
                if (line.Split(':', 2) is [var key, var value]) head[key.Trim()] = value.Trim().Trim('"', '\'');
            start = end + 1;
        }

        var sentence = "";
        var rules = new List<string>();
        var open = false;
        foreach (var line in lines[start..].Select(line => line.Trim()))
        {
            if (Rule().Match(line) is { Success: true } rule) { rules.Add(rule.Groups[1].Value); open = true; }
            else if (line.Length == 0 || line.StartsWith('#')) open = false;
            else if (open) rules[^1] += " " + line;
            else if (rules.Count == 0 && sentence.Length == 0) sentence = line;
        }
        if (rules.Count == 0) return null;
        return new(head.GetValueOrDefault("version") is { Length: > 0 } version ? version : null,
            sentence.Length > 0 ? sentence : head.GetValueOrDefault("description", ""), rules);
    }

    [GeneratedRegex(@"^\d+[.)]\s+(\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Rule();
}
