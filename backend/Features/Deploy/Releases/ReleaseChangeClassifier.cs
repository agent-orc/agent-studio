using AgentStudio.Git;

namespace AgentStudio.Deploy;

/// <summary>What a release page lists for one changed path (AGT-4788).</summary>
public static class ReleaseChangeGroups
{
    public const string Document = "document";
    public const string Instruction = "instruction";
    public const string TeamMember = "team-member";
}

/// <summary>
/// Kinds a release page groups changed paths by. Documents: <c>current-state</c>
/// (designated-topic pages), <c>guide</c> (start, operations and quality),
/// <c>reference</c> (system), <c>dossier</c> (a Dossier folder) and
/// <c>document</c>. Instructions: <c>prompt</c>, <c>skill</c>, <c>agent-doc</c>,
/// <c>rule</c> and <c>charter</c>.
/// </summary>
public static class ReleaseChangeKinds
{
    public const string CurrentState = "current-state";
    public const string Guide = "guide";
    public const string Reference = "reference";
    public const string Dossier = "dossier";
    public const string Document = "document";
    public const string Prompt = "prompt";
    public const string Skill = "skill";
    public const string AgentDoc = "agent-doc";
    public const string Rule = "rule";
    public const string Charter = "charter";
}

/// <summary>
/// Where the Studio shows a changed path: <c>wiki</c> (a page under docs/, by
/// its docs-relative path), <c>steering</c> (Agent Docs), <c>prompts</c>,
/// <c>team member</c> (the team member sheet, by id) or <c>none</c> when the Studio
/// has no page for it.
/// </summary>
public static class ReleaseChangeLinks
{
    public const string Wiki = "wiki";
    public const string Steering = "steering";
    public const string Prompts = "prompts";
    public const string TeamMember = "team-member";
    public const string None = "none";
}

/// <param name="Status"><c>added</c>, <c>changed</c>, <c>removed</c> or <c>renamed</c>.</param>
/// <param name="Link">One of <see cref="ReleaseChangeLinks"/>; <see cref="LinkTarget"/> is the wiki path or team member id.</param>
public sealed record ReleaseChangedPath(string Group, string Kind, string Path, string Status, string? OldPath,
    string Link, string? LinkTarget);

/// <summary>Sorts the paths of a release diff into documents, instructions and team members. Pure.</summary>
public static class ReleaseChangeClassifier
{
    /// <summary>The pathspecs a release diff reads; everything else is product code.</summary>
    public static readonly IReadOnlyList<string> Pathspecs =
    [
        "docs", "prompts", ".agents/skills", "agent-rules", "backend/Policies/team-members",
        "backend/Policies/prompt-rules", ".agent-studio/prompt-rules", ".github/copilot-instructions.md",
        ":(glob)**/AGENTS.md", ":(glob)**/CLAUDE.md", ":(glob)**/GEMINI.md",
    ];

    private static readonly HashSet<string> GuideSections = new(StringComparer.Ordinal) { "start", "operations", "quality" };

    private static readonly HashSet<string> SharedSections = new(StringComparer.Ordinal)
        { "start", "operations", "quality", "system", "concepts", "research", "archive", "app", "assets", "media", "website" };

    private static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".md", ".html", ".htm" };

    private const string TeamMemberFolder = "backend/Policies/team-members/";
    public const string TeamMemberSuffix = ".team-member.json";
    private const string RoleSuffix = ".role.v1.json";

    /// <summary>The page entry for one diff line, or null for a path the page does not list (assets, sidecars, locks).</summary>
    public static ReleaseChangedPath? Classify(GitPathChange change)
    {
        var path = change.Path.Replace('\\', '/');
        var status = change.Status switch { "A" => "added", "D" => "removed", "R" => "renamed", _ => "changed" };
        var name = System.IO.Path.GetFileName(path);
        var extension = System.IO.Path.GetExtension(path);

        if (path.StartsWith(TeamMemberFolder, StringComparison.Ordinal) && !path[TeamMemberFolder.Length..].Contains('/'))
        {
            if (name.EndsWith(TeamMemberSuffix, StringComparison.Ordinal))
            {
                var id = name[..^TeamMemberSuffix.Length];
                return new(ReleaseChangeGroups.TeamMember, ReleaseChangeGroups.TeamMember, path, status, change.OldPath,
                    ReleaseChangeLinks.TeamMember, id);
            }
            if (name.EndsWith(RoleSuffix, StringComparison.Ordinal))
                return Instruction(ReleaseChangeKinds.Charter, ReleaseChangeLinks.None);
            return null;
        }

        if (path.StartsWith("docs/", StringComparison.Ordinal))
        {
            if (!PageExtensions.Contains(extension)) return null;
            var relative = path["docs/".Length..];
            var parts = relative.Split('/');
            var kind = parts.Length == 1 ? ReleaseChangeKinds.Document
                : relative.StartsWith("concepts/designated-topics/", StringComparison.Ordinal) ? ReleaseChangeKinds.CurrentState
                : GuideSections.Contains(parts[0]) ? ReleaseChangeKinds.Guide
                : parts[0] == "system" ? ReleaseChangeKinds.Reference
                : SharedSections.Contains(parts[0]) ? ReleaseChangeKinds.Document
                : ReleaseChangeKinds.Dossier;
            return new(ReleaseChangeGroups.Document, kind, path, status, change.OldPath,
                status == "removed" ? ReleaseChangeLinks.None : ReleaseChangeLinks.Wiki,
                status == "removed" ? null : relative);
        }

        if (name is "AGENTS.md" or "CLAUDE.md" or "GEMINI.md" || path == ".github/copilot-instructions.md")
            return Instruction(ReleaseChangeKinds.AgentDoc, ReleaseChangeLinks.Steering);
        if (path.StartsWith(".agents/skills/", StringComparison.Ordinal))
            return extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
                ? Instruction(ReleaseChangeKinds.Skill, ReleaseChangeLinks.None) : null;
        if (path.StartsWith("agent-rules/", StringComparison.Ordinal))
            return Instruction(ReleaseChangeKinds.Rule, ReleaseChangeLinks.None);
        if (path.StartsWith("prompts/", StringComparison.Ordinal)
            || path.StartsWith("backend/Policies/prompt-rules/", StringComparison.Ordinal)
            || path.StartsWith(".agent-studio/prompt-rules/", StringComparison.Ordinal))
            return extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
                ? Instruction(ReleaseChangeKinds.Prompt, ReleaseChangeLinks.Prompts) : null;
        return null;

        ReleaseChangedPath Instruction(string kind, string link)
            => new(ReleaseChangeGroups.Instruction, kind, path, status, change.OldPath,
                status == "removed" ? ReleaseChangeLinks.None : link, null);
    }
}
