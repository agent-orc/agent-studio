
namespace AgentStudio.Runner;

/// <summary>Author roles a rule block can target outside a task launch.</summary>
public static class PromptRuleRoles
{
    /// <summary>A prompt that writes or proposes card text, such as a team member run or the task spawner.</summary>
    public const string CardAuthor = "card-author";

    public static readonly string[] All = [CardAuthor];

    public static bool IsValid(string value) => Array.IndexOf(All, value) >= 0;
}

/// <summary>The effective card-writing guide of a project, as the read endpoint returns it.</summary>
public sealed record CardWritingGuideResponse(
    string Id,
    string Heading,
    string Version,
    string Hash,
    string Markdown,
    string ChecklistMarkdown,
    string PlatformVersion,
    string? ProjectVersion,
    string? ProjectSourcePath,
    IReadOnlyList<PromptRuleWarning> Warnings)
{
    /// <summary>The data-repository file version of the project addition (AGT-4983), or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectFileVersion { get; init; }
}

/// <summary>
/// The card-writing guide (AGT-4726): the platform rule block
/// <c>card-writing-guide</c> plus the optional project addition, the project rule
/// <c>card-writing-guide.md</c> in the installation data repository (AGT-4983). Task launches in
/// the authoring modes receive it through <see cref="PromptRuleCatalogue.Select"/>;
/// prompts outside a task launch that author cards append
/// <see cref="RenderForAuthor"/>; people and scripts read it through
/// <c>GET /api/projects/{projectName}/card-writing-guide</c>. All three use the same text.
/// </summary>
public sealed class CardWritingGuide(ProjectStyleGuideService? projects = null,
    AgentStudio.StudioData.StudioProjectData? projectData = null)
{
    public const string Id = "card-writing-guide";
    private const string ChecklistHeading = "#### Checklist";

    /// <summary>The effective guide, or null for a project without a resolvable repository.</summary>
    public CardWritingGuideResponse? Read(string projectName) =>
        projects?.GetRepositoryRoot(projectName) is { } root
            ? Read(PromptRuleCatalogue.Default,
                projectData?.PublishedRules(projectName, root) ?? PromptRuleCatalogue.ReadCheckout(root))
            : null;

    /// <summary>The rule files of a project: the data repository, and until migration the legacy checkout.</summary>
    internal ProjectRuleFiles Rules(string? projectName, string? repositoryRoot) =>
        projectData?.Rules(projectName, repositoryRoot) ?? PromptRuleCatalogue.ReadCheckout(repositoryRoot);

    /// <summary>
    /// The rule blocks for a card author outside a task launch, rendered as in a
    /// launch prompt. A null project yields the platform default alone.
    /// </summary>
    public string RenderForAuthor(string? projectName) => AuthorContext(projectName).Prompt;

    internal (string Prompt, IReadOnlyList<PromptRuleReceipt> Rules, IReadOnlyDictionary<string, int?> RuleTokens) AuthorContext(string? projectName)
    {
        var selection = PromptRuleCatalogue.Default.SelectRole(PromptRuleRoles.CardAuthor,
            projectName is null ? null : Rules(projectName, projects?.GetRepositoryRoot(projectName)));
        return (Render(selection), selection.Receipts, selection.Constraints
            .ToDictionary(rule => rule.Id, rule => PromptTokenEstimator.EstimateOrNull(IntakeRunner.RenderConstraintMarkdown(rule))));
    }

    internal static CardWritingGuideResponse Read(PromptRuleCatalogue catalogue, ProjectRuleFiles? project)
    {
        var rule = catalogue.Effective(Id, project)
                   ?? throw new InvalidOperationException("The platform card-writing guide is not installed.");
        return new(rule.Id, rule.Heading, rule.Version, rule.Hash, rule.Markdown, Checklist(rule.Markdown),
            rule.PlatformVersion, rule.ProjectVersion, rule.ProjectSourcePath, rule.Warnings)
        {
            ProjectFileVersion = rule.ProjectFileVersion,
        };
    }

    internal static string Render(PromptRuleCatalogue catalogue, ProjectRuleFiles? project) =>
        Render(catalogue.SelectRole(PromptRuleRoles.CardAuthor, project));

    private static string Render(PromptRuleCatalogue.Selection selection) =>
        string.Concat(selection.Constraints.Select(IntakeRunner.RenderConstraintMarkdown)).TrimEnd();

    /// <summary>The checklist sections of the guide, used by the brief check.</summary>
    internal static string Checklist(string markdown)
    {
        var sections = new List<string>();
        List<string>? current = null;
        var fenced = false;
        foreach (var line in markdown.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) fenced = !fenced;
            if (!fenced && line.StartsWith("#### ", StringComparison.Ordinal))
            {
                if (current is not null) sections.Add(string.Join('\n', current).Trim());
                current = line.TrimEnd() == ChecklistHeading ? [] : null;
                continue;
            }
            current?.Add(line);
        }
        if (current is not null) sections.Add(string.Join('\n', current).Trim());
        return string.Join("\n\n", sections.Where(section => section.Length > 0));
    }
}
