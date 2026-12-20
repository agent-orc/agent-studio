using System.Text.Json;

namespace AgentStudio.TaskServer.Contracts;

public enum RuntimeAssetSource { Checkout, GitBlob, HostCopy, EmbeddedResource }

public sealed record RuntimeAssetReader(string Role, RuntimeAssetSource Source, string RevisionRule, string FailureScope);

/// <summary>A recognized capability and the field or action that implicitly requires it in legacy content.</summary>
public sealed record RuntimeAssetRequirement(string Capability, string RequiredBy);

public sealed record RuntimeAssetContract(string PathPattern, IReadOnlyList<int> FormatMajors,
    IReadOnlyList<RuntimeAssetRequirement> Requirements, IReadOnlyList<RuntimeAssetReader> Readers)
{
    public string? UnsupportedRequirement(string? capability)
        => Requirements.Any(requirement => requirement.Capability == capability) ? null
            : $"{PathPattern} requires unsupported reader capability '{capability}'.";

    /// <summary>Only the extensions object is opaque. Every other root member belongs to the format.</summary>
    public void ValidateJsonObject(JsonElement root, params string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{PathPattern} must contain an object.");
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is not ("schemaVersion" or "requiredCapabilities" or "extensions")
                && !fields.Contains(property.Name, StringComparer.Ordinal))
                throw new InvalidDataException($"{PathPattern} $.{property.Name} is unsupported.");
        }
        // The review array is the legacy form. Each object uses its family's current major.
        var major = FormatMajors[^1];
        if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var number) || number != major)
            throw new InvalidDataException($"{PathPattern} $.schemaVersion must be {major} for this object.");
        if (root.TryGetProperty("extensions", out var extra) && extra.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{PathPattern} $.extensions must be an object.");
        if (!root.TryGetProperty("requiredCapabilities", out var requirements)) return;
        if (requirements.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"{PathPattern} $.requiredCapabilities must be an array.");
        var index = 0;
        foreach (var item in requirements.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"{PathPattern} $.requiredCapabilities[{index}] must be a string.");
            if (UnsupportedRequirement(item.GetString()) is { } error)
                throw new InvalidDataException($"$.requiredCapabilities[{index}]: {error}");
            index++;
        }
    }
}

public static class RuntimeAssetContracts
{
    public const string ReviewPath = ".agent-studio/review-base.json";
    public const string MergeWindowChecksPath = ".agent-studio/merge-window-checks.json";
    public const string QualityPath = ".quality/agent-studio.json";
    public const string PromptRuleFolder = ".agent-studio/prompt-rules";
    public const string PlatformPromptRulePattern = "backend/Policies/prompt-rules/*.md";
    public const string TeamMemberPattern = "backend/Policies/team-members/*.team-member.json";

    public static readonly RuntimeAssetContract Project = new(ProjectPreparationPaths.Definition, [1, 2],
        [new("project.commands", "commands")],
        [
            new("Project preparation and planning", RuntimeAssetSource.Checkout, "Definition and references in the selected worktree", "Project execution definition"),
            new("Runner author-check routing", RuntimeAssetSource.Checkout, "Definition in the coding worktree compared with the approved plan SHA-256", "Advisory route and local plan selection"),
            new("Build profile preview and build/test gate", RuntimeAssetSource.GitBlob, "Definition and references at the verification revision", "Effective stage command and resources"),
            new("Review, release and deployment", RuntimeAssetSource.GitBlob, "Definition at the supplied commit or tree", "Operation on that revision"),
            new("Task Server author check", RuntimeAssetSource.HostCopy, "File at ProjectDefinitionPath matching the approved plan SHA-256", "Author check plan"),
        ]);

    public static readonly RuntimeAssetContract Quality = new(QualityPath, [1], [new("quality.step-overrides", "steps")],
        [new("Quality analysis", RuntimeAssetSource.Checkout, "Selected analysis checkout", "Requested analysis")]);

    public static readonly RuntimeAssetContract Review = new(ReviewPath, [1, 2], [new("review.required-classes", "requiredClasses on a check")],
        [new("Fixed review check planner", RuntimeAssetSource.Checkout, "Planner's project checkout", "Applicable review plan")]);

    public static readonly RuntimeAssetContract MergeWindowChecks = new(MergeWindowChecksPath, [1], [],
        [new("Post-merge runner", RuntimeAssetSource.Checkout, "Pinned integration tip", "Applicable merge-window plan")]);

    public static readonly RuntimeAssetContract TeamMember = new(TeamMemberPattern, [1], [new("team-member.operations", "operations")],
        [new("Built-in team member catalogue", RuntimeAssetSource.EmbeddedResource, "Installed Studio assembly", "Construction of that catalogue")]);

    public static readonly RuntimeAssetContract RunbookSource = new("deploy/runbooks/<step>.sh", [1],
        [new(PortableScriptCapabilities.BoundRunbook, "script digest binding")],
        [new("Runbook request", RuntimeAssetSource.GitBlob, "Bytes at the definition commit", "Requested runbook")]);

    public static readonly RuntimeAssetContract Runbook = new("<scriptRoot>/<project>/<step>.sh", [1],
        [new(PortableScriptCapabilities.BoundRunbook, "execution of an installed step identifier")],
        [new("Deploy host runbook executor", RuntimeAssetSource.HostCopy,
            "Private snapshot matching the approved script digests", "Claimed runbook")]);

    public static readonly RuntimeAssetContract ProjectPromptRule = new(PromptRuleFolder + "/*.md", [1], [],
        [new("Prompt enrichment", RuntimeAssetSource.Checkout, "Legacy files in the configured project repository until the project's rules migrate to the Studio data repository (AGT-4983)", "Skip the unreadable rule and record a warning")]);

    public static readonly RuntimeAssetContract PlatformPromptRule = new(PlatformPromptRulePattern, [1], [],
        [new("Prompt enrichment", RuntimeAssetSource.EmbeddedResource, "Installed Studio assembly", "Reject host startup")]);

    public static readonly RuntimeAssetContract BenchKitManifest = new("kit/<version>/**", [1], [],
        [new("Benchmark creation", RuntimeAssetSource.GitBlob, "Manifest and listed file bytes at the resolved kit ref", "Requested benchmark run")]);

    public static readonly RuntimeAssetContract BenchReviewedFile = new("<benchmark-project>/<file>", [1], [],
        [new("Benchmark file check", RuntimeAssetSource.GitBlob, "Bounded file bytes at the reviewed deployment commit", "Phase check result")]);

    public static IReadOnlyList<RuntimeAssetContract> All { get; } =
        [Project, Quality, Review, MergeWindowChecks, TeamMember, RunbookSource, Runbook, ProjectPromptRule, PlatformPromptRule, BenchKitManifest, BenchReviewedFile];
}
