using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgentStudio.Runner;

/// <summary>Loads versioned rule data for the existing intake constraint renderer.</summary>
internal sealed class PromptRuleCatalogue
{
    internal const int CharacterLimit = 12_000;
    private const int FileByteLimit = 16_384;
    private const string Platform = "platform-default";
    internal const string Project = "project";
    private const string ResourcePrefix = "backend/Policies/prompt-rules/";
    internal const string ProjectAddition = "project-addition";
    private static readonly string[] RequiredDefaults =
        ["wait-for-builds", "codex-wait-loop", "self-check-before-delivery", CardWritingGuide.Id];
    private static readonly JsonSerializerOptions MetadataJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Rule[] _platform;

    private PromptRuleCatalogue(Rule[] platform) => _platform = platform;

    private static readonly Lazy<PromptRuleCatalogue> Installed = new(() => LoadPlatform(OpenEmbedded));

    internal static PromptRuleCatalogue Default => Installed.Value;

    private static Stream? OpenEmbedded(string file) =>
        typeof(PromptRuleCatalogue).Assembly.GetManifestResourceStream(ResourcePrefix + file);

    internal static PromptRuleCatalogue LoadPlatform(Func<string, Stream?> open)
    {
        var platform = RequiredDefaults.Select(id =>
        {
            var file = id + ".md";
            try
            {
                using var stream = open(file) ?? throw new InvalidDataException("Embedded resource is missing.");
                return Parse(id, ResourcePrefix + file, Platform, Read(stream));
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                throw new InvalidOperationException($"Could not load platform prompt rule '{id}'.", ex);
            }
        }).ToArray();
        if (platform.Sum(rule => rule.RenderedLength) > CharacterLimit)
            throw new InvalidOperationException("Platform prompt rules exceed the mandatory rule character limit.");
        return new(platform);
    }

    /// <summary>Rules for a task launch, matched by launch CLI and card mode.</summary>
    internal Selection Select(string cli, string mode, string brief, string repositoryRoot)
    {
        var headings = Markdown.Parse(brief).OfType<HeadingBlock>()
            .Select(heading => string.Concat(heading.Inline!.FindDescendants<LiteralInline>()
                .Select(literal => literal.Content.ToString())).Trim())
            .ToArray();
        return Choose(repositoryRoot, headings, "matched-cli-and-mode",
            rule => Matches(rule.AppliesTo.Cli, cli) && Matches(rule.AppliesTo.Mode, mode));
    }

    /// <summary>
    /// Rules for a prompt that is not a task launch, such as a team member run or a
    /// one-shot drafter, matched by the author role it declares.
    /// </summary>
    internal Selection SelectRole(string role, string? repositoryRoot) =>
        Choose(repositoryRoot ?? "", [], "matched-role",
            rule => rule.AppliesTo.Role?.Contains(role, StringComparer.Ordinal) == true);

    /// <summary>
    /// The text of one platform rule with the project addition, if the project
    /// has a valid one. Returns null for an unknown id.
    /// </summary>
    internal EffectiveRule? Effective(string id, string? repositoryRoot)
    {
        var platform = _platform.FirstOrDefault(rule => rule.Constraint.Id == id);
        if (platform is null) return null;
        var selection = new Selection();
        var rule = Merge(platform, ReadProject(repositoryRoot ?? "", selection).Additions);
        var constraint = rule.Constraint;
        return new(constraint.Id, constraint.Title, constraint.Revision, constraint.Text,
            Hash(StrictUtf8.GetBytes(IntakeRunner.RenderConstraintMarkdown(constraint))),
            platform.Constraint.Revision, rule.Addition?.Version, rule.Addition?.SourcePath,
            selection.Warnings.Where(warning => warning.SourcePath == AdditionPath(id)).ToList());
    }

    /// <summary>Repository-owned rules and additions, with their citable paths.</summary>
    internal IReadOnlyDictionary<string, string> ProjectRules(string repositoryRoot, string cli, string mode,
        Func<string, bool> pathAllowed)
    {
        var project = ReadProject(repositoryRoot, new Selection());
        var reserved = _platform.Select(rule => rule.Constraint.Id).ToHashSet(StringComparer.Ordinal);
        var rules = project.Rules.Where(rule => OmissionReason(rule, reserved,
                candidate => Matches(candidate.AppliesTo.Cli, cli) && Matches(candidate.AppliesTo.Mode, mode),
                [], CharacterLimit) is null)
            .Select(rule => (Path: rule.Constraint.Source, Text: rule.Constraint.Text))
            .Concat(project.Additions.Values.Select(addition => (Path: addition.SourcePath, addition.Text)));
        var remaining = CharacterLimit;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, body) in rules)
        {
            if (!pathAllowed(path) || path.Length + body.Length > remaining) continue;
            if (result.TryAdd(path, body)) remaining -= path.Length + body.Length;
        }
        return result;
    }

    private Selection Choose(string repositoryRoot, string[] headings, string matched, Func<Rule, bool> applies)
    {
        var result = new Selection();
        var remaining = CharacterLimit;
        var reserved = _platform.Select(rule => rule.Constraint.Id).ToHashSet(StringComparer.Ordinal);
        var project = ReadProject(repositoryRoot, result);

        foreach (var candidate in _platform.Concat(project.Rules))
        {
            var rule = Merge(candidate, project.Additions);
            var reason = OmissionReason(rule, reserved, applies, headings, remaining);
            // A project addition that does not fit must not take the platform default with it.
            Addition? dropped = null;
            if (reason == "rule-character-limit" && rule.Addition is { } oversized &&
                OmissionReason(candidate, reserved, applies, headings, remaining) is null)
            {
                (rule, reason, dropped) = (candidate, null, oversized);
            }
            var constraint = rule.Constraint;

            if (reason is null)
            {
                remaining -= rule.RenderedLength;
                result.Constraints.Add(constraint);
            }
            else if (reason is "duplicate-id" or "rule-character-limit")
            {
                result.Warnings.Add(new(reason, constraint.Source,
                    reason == "duplicate-id"
                        ? "This id is reserved by a platform rule."
                        : "The rule exceeds the remaining mandatory rule character allowance."));
            }

            result.Receipts.Add(new(constraint.Id, constraint.Revision, rule.Source, constraint.Source,
                rule.Hash, reason is null ? "included" : "skipped", reason ?? matched));
            if (rule.Addition is { } addition)
                result.Receipts.Add(new(constraint.Id, addition.Version, Project, addition.SourcePath,
                    addition.Hash, reason is null ? "included" : "skipped", reason ?? ProjectAddition));
            if (dropped is not null)
            {
                result.Warnings.Add(new("rule-character-limit", dropped.SourcePath,
                    "The project addition exceeds the remaining mandatory rule character allowance; the platform default applies alone."));
                result.Receipts.Add(new(constraint.Id, dropped.Version, Project, dropped.SourcePath,
                    dropped.Hash, "skipped", "rule-character-limit"));
            }
        }

        return result;
    }

    private static string? OmissionReason(Rule rule, HashSet<string> reserved, Func<Rule, bool> applies,
        string[] headings, int remaining)
    {
        if (rule.Source == Project &&
            (reserved.Contains(rule.Constraint.Id) || IntakeRunner.IsBuiltInConstraintId(rule.Constraint.Id)))
            return "duplicate-id";
        if (HasHeading(headings, rule.Constraint.Title) || HasHeading(headings, rule.LegacyHeading))
            return "already-in-brief";
        if (!applies(rule))
            return "not-applicable";
        return rule.RenderedLength > remaining ? "rule-character-limit" : null;
    }

    /// <summary>
    /// Appends a project addition to a platform rule that accepts one. The
    /// platform heading and selectors stay; the addition follows the default body.
    /// </summary>
    private static Rule Merge(Rule platform, IReadOnlyDictionary<string, Addition> additions)
    {
        if (!platform.AcceptsProjectAddition ||
            !additions.TryGetValue(platform.Constraint.Id, out var addition)) return platform;
        var constraint = platform.Constraint with
        {
            Text = platform.Constraint.Text + "\n\n" + addition.Text,
            Revision = $"{platform.Constraint.Revision}+project.{addition.Version}",
        };
        return platform with
        {
            Constraint = constraint,
            Addition = addition,
            RenderedLength = IntakeRunner.RenderConstraintMarkdown(constraint).Length,
        };
    }

    private static string AdditionPath(string id) => $"{RuntimeAssetContracts.PromptRuleFolder}/{id}.md";

    private ProjectFiles ReadProject(string repositoryRoot, Selection result)
    {
        var files = new ProjectFiles();
        if (string.IsNullOrWhiteSpace(repositoryRoot)) return files;

        var folder = Path.Combine(repositoryRoot, RuntimeAssetContracts.PromptRuleFolder);
        string[] paths;
        try
        {
            if (!Directory.Exists(folder)) return files;
            if (!ProjectStyleGuideService.IsSafeDescendant(repositoryRoot, folder))
                throw new InvalidDataException("The rule directory must be inside the repository and contain no symbolic links in its path.");
            paths = Directory.GetFiles(folder, "*.md")
                .Where(path => Path.GetExtension(path) == ".md").Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            result.Warnings.Add(new("project-rule-directory-unreadable", RuntimeAssetContracts.PromptRuleFolder, ex.Message));
            return files;
        }

        var extensible = _platform.Where(rule => rule.AcceptsProjectAddition)
            .Select(rule => rule.Constraint.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var sourcePath = $"{RuntimeAssetContracts.PromptRuleFolder}/{Path.GetFileName(path)}";
            string? hash = null;
            try
            {
                if (!ProjectStyleGuideService.IsSafeDescendant(repositoryRoot, path))
                    throw new InvalidDataException("A rule file must be inside the repository and cannot be a symbolic link.");
                var bytes = ReadProjectBytes(repositoryRoot, Path.GetFileName(path));
                hash = Hash(bytes);
                if (extensible.Contains(id))
                    files.Additions[id] = ParseAddition(id, sourcePath, bytes, hash);
                else
                    files.Rules.Add(Parse(id, sourcePath, Project, bytes, hash));
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                const string reason = "invalid-project-rule";
                result.Warnings.Add(new(reason, sourcePath, ex.Message));
                result.Receipts.Add(new(id, null, Project, sourcePath, hash, "skipped", reason));
            }
        }
        return files;
    }

    private static byte[] ReadProjectBytes(string repositoryRoot, string file)
    {
        using var stream = File.OpenRead(Path.Combine(repositoryRoot, RuntimeAssetContracts.PromptRuleFolder, file));
        return Read(stream);
    }

    private static byte[] Read(Stream stream)
    {
        var bytes = new byte[FileByteLimit + 1];
        var length = stream.ReadAtLeast(bytes, bytes.Length, false);
        if (length > FileByteLimit)
            throw new InvalidDataException($"A rule file may contain at most {FileByteLimit} bytes.");
        return bytes[..length];
    }

    private static (Metadata? Metadata, string Body) Split(byte[] bytes)
    {
        var content = StrictUtf8.GetString(bytes).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        if (!content.StartsWith("---\n", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a JSON metadata object between two --- lines.");
        var metadataEnd = content.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (metadataEnd < 0)
            throw new InvalidDataException("Expected a JSON metadata object between two --- lines.");
        return (JsonSerializer.Deserialize<Metadata>(content[4..metadataEnd], MetadataJson),
            content[(metadataEnd + 5)..].Trim());
    }

    private static bool ValidIdentity(Metadata? metadata, string id) =>
        metadata is { SchemaVersion: 1 } && metadata.Id == id &&
        Regex.IsMatch(id, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z") &&
        metadata.Version is { } version &&
        Regex.IsMatch(version, @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z");

    private static Addition ParseAddition(string id, string path, byte[] bytes, string hash)
    {
        var (metadata, body) = Split(bytes);
        if (!ValidIdentity(metadata, id) || metadata!.Heading is not null || metadata.LegacyHeading is not null ||
            metadata.AppliesTo is not null || metadata.ProjectAddition is not null || body.Length == 0)
        {
            throw new InvalidDataException("A project addition to a platform rule expects schemaVersion 1, the platform rule id as filename and id, a MAJOR.MINOR.PATCH version, no heading or selectors, and Markdown instructions.");
        }
        return new(metadata.Version!, path, hash, body);
    }

    private static Rule Parse(string id, string path, string source, byte[] bytes, string? hash = null)
    {
        var (metadata, body) = Split(bytes);
        if (!ValidIdentity(metadata, id) ||
            !IsHeading(metadata!.Heading) ||
            (metadata.LegacyHeading is not null && !IsHeading(metadata.LegacyHeading)) ||
            metadata.AppliesTo is not { } selectors ||
            !ValidSelector(selectors.Cli, CliTypes.IsValid) || !ValidSelector(selectors.Mode, TaskModes.IsValid) ||
            (selectors.Role is not null && !ValidSelector(selectors.Role, PromptRuleRoles.IsValid)) ||
            (metadata.ProjectAddition is not null && source != Platform) ||
            body.Length == 0)
        {
            throw new InvalidDataException("Expected schemaVersion 1, an id matching the filename, a MAJOR.MINOR.PATCH version, a heading, valid CLI, mode and optional role selectors, and Markdown instructions.");
        }
        var version = metadata.Version!;

        var constraint = new IntakeConstraintSelection
        {
            Id = id,
            Title = metadata.Heading!,
            Revision = version,
            Source = path,
            SourceVerification = source == Platform ? Platform : "project-rule-file",
            Text = body,
            Mandatory = true,
            Tier = "mandatory-project-policy",
        };
        return new(constraint, selectors, metadata.LegacyHeading, source, hash ?? Hash(bytes),
            IntakeRunner.RenderConstraintMarkdown(constraint).Length, metadata.ProjectAddition == true);
    }

    private static bool IsHeading(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value == value.Trim() && !value.Contains('\n') && !value.Contains('\r');

    private static bool ValidSelector(string[]? values, Func<string, bool> isValid) =>
        values is { Length: > 0 } && (values is ["*"] ||
            values.All(value => value is not null && value == value.Trim().ToLowerInvariant() && isValid(value)));

    private static bool Matches(string[]? values, string value) =>
        values is ["*"] || values!.Contains(value, StringComparer.Ordinal);

    private static bool HasHeading(IEnumerable<string> headings, string? title) =>
        title is not null && headings.Any(heading =>
            heading.Equals(title, StringComparison.OrdinalIgnoreCase) ||
            (heading.StartsWith(title + " (", StringComparison.OrdinalIgnoreCase) && heading.EndsWith(')')));

    private static bool IsReadError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException;

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record Metadata(int SchemaVersion, string? Id, string? Version, string? Heading,
        Selectors? AppliesTo, string? LegacyHeading, bool? ProjectAddition);
    private sealed record Selectors(string[]? Cli, string[]? Mode, string[]? Role);
    private sealed record Rule(IntakeConstraintSelection Constraint, Selectors AppliesTo, string? LegacyHeading,
        string Source, string Hash, int RenderedLength, bool AcceptsProjectAddition)
    {
        public Addition? Addition { get; init; }
    }
    private sealed record Addition(string Version, string SourcePath, string Hash, string Text);

    private sealed class ProjectFiles
    {
        public List<Rule> Rules { get; } = [];
        public Dictionary<string, Addition> Additions { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>One platform rule as an author receives it, with the project addition when present.</summary>
    internal sealed record EffectiveRule(string Id, string Heading, string Version, string Markdown, string Hash,
        string PlatformVersion, string? ProjectVersion, string? ProjectSourcePath, IReadOnlyList<PromptRuleWarning> Warnings);

    internal sealed record Selection
    {
        public List<IntakeConstraintSelection> Constraints { get; } = [];
        public List<PromptRuleReceipt> Receipts { get; } = [];
        public List<PromptRuleWarning> Warnings { get; } = [];
    }
}
