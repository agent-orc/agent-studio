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
    internal const int FileByteLimit = 16_384;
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
    internal Selection Select(string cli, string mode, string brief, ProjectRuleFiles? project)
    {
        var headings = Markdown.Parse(brief).OfType<HeadingBlock>()
            .Select(heading => string.Concat(heading.Inline!.FindDescendants<LiteralInline>()
                .Select(literal => literal.Content.ToString())).Trim())
            .ToArray();
        return Choose(project, headings, "matched-cli-and-mode",
            rule => Matches(rule.AppliesTo.Cli, cli) && Matches(rule.AppliesTo.Mode, mode));
    }

    /// <summary>
    /// Rules for a prompt that is not a task launch, such as a team member run or a
    /// one-shot drafter, matched by the author role it declares.
    /// </summary>
    internal Selection SelectRole(string role, ProjectRuleFiles? project) =>
        Choose(project, [], "matched-role",
            rule => rule.AppliesTo.Role?.Contains(role, StringComparer.Ordinal) == true);

    /// <summary>
    /// The text of one platform rule with the project addition, if the project
    /// has a valid one. Returns null for an unknown id.
    /// </summary>
    internal EffectiveRule? Effective(string id, ProjectRuleFiles? project)
    {
        var platform = _platform.FirstOrDefault(rule => rule.Constraint.Id == id);
        if (platform is null) return null;
        var selection = new Selection();
        var rule = Merge(platform, ReadProject(project, selection).Additions);
        var constraint = rule.Constraint;
        var additionPath = project?.Files.FirstOrDefault(file => file.Id == id)?.SourcePath;
        return new(constraint.Id, constraint.Title, constraint.Revision, constraint.Text,
            Hash(StrictUtf8.GetBytes(IntakeRunner.RenderConstraintMarkdown(constraint))),
            platform.Constraint.Revision, rule.Addition?.Version, rule.Addition?.SourcePath,
            selection.Warnings.Where(warning => warning.SourcePath == additionPath).ToList())
        {
            ProjectFileVersion = rule.Addition?.FileVersion,
        };
    }

    /// <summary>
    /// Project-owned rules and additions, with their citable paths and file versions. A rule is
    /// offered only when <paramref name="pathAllowed"/> allows both its path and its legacy path.
    /// </summary>
    internal IReadOnlyList<ProjectRuleText> ProjectRules(ProjectRuleFiles? files, string cli, string mode,
        Func<string, bool> pathAllowed)
    {
        var project = ReadProject(files, new Selection());
        var reserved = _platform.Select(rule => rule.Constraint.Id).ToHashSet(StringComparer.Ordinal);
        var rules = project.Rules.Where(rule => OmissionReason(rule, reserved,
                candidate => Matches(candidate.AppliesTo.Cli, cli) && Matches(candidate.AppliesTo.Mode, mode),
                [], CharacterLimit) is null)
            .Select(rule => new ProjectRuleText(rule.Constraint.Source, rule.LegacyPath, rule.Constraint.Text, rule.Constraint.FileVersion))
            .Concat(project.Additions.Values.Select(addition =>
                new ProjectRuleText(addition.SourcePath, addition.LegacyPath, addition.Text, addition.FileVersion)));
        var remaining = CharacterLimit;
        var result = new List<ProjectRuleText>();
        foreach (var rule in rules)
        {
            if (!pathAllowed(rule.Path) || !pathAllowed(rule.LegacyPath) ||
                rule.Path.Length + rule.Text.Length > remaining || result.Any(kept => kept.Path == rule.Path)) continue;
            result.Add(rule);
            remaining -= rule.Path.Length + rule.Text.Length;
        }
        return result;
    }

    private Selection Choose(ProjectRuleFiles? files, string[] headings, string matched, Func<Rule, bool> applies)
    {
        var result = new Selection();
        var remaining = CharacterLimit;
        var reserved = _platform.Select(rule => rule.Constraint.Id).ToHashSet(StringComparer.Ordinal);
        var project = ReadProject(files, result);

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
                rule.Hash, reason is null ? "included" : "skipped", reason ?? matched) { FileVersion = constraint.FileVersion });
            if (rule.Addition is { } addition)
                result.Receipts.Add(new(constraint.Id, addition.Version, Project, addition.SourcePath,
                    addition.Hash, reason is null ? "included" : "skipped", reason ?? ProjectAddition) { FileVersion = addition.FileVersion });
            if (dropped is not null)
            {
                result.Warnings.Add(new("rule-character-limit", dropped.SourcePath,
                    "The project addition exceeds the remaining mandatory rule character allowance; the platform default applies alone."));
                result.Receipts.Add(new(constraint.Id, dropped.Version, Project, dropped.SourcePath,
                    dropped.Hash, "skipped", "rule-character-limit") { FileVersion = dropped.FileVersion });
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

    private ProjectFiles ReadProject(ProjectRuleFiles? files, Selection result)
    {
        var project = new ProjectFiles();
        if (files is null) return project;
        result.Warnings.AddRange(files.Warnings);
        var extensible = _platform.Where(rule => rule.AcceptsProjectAddition)
            .Select(rule => rule.Constraint.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var file in files.Files.OrderBy(file => file.Id + ".md", StringComparer.Ordinal))
        {
            string? hash = null;
            try
            {
                if (file.Error is { } error) throw new InvalidDataException(error);
                var bytes = file.Bytes!;
                if (bytes.Length > FileByteLimit)
                    throw new InvalidDataException($"A rule file may contain at most {FileByteLimit} bytes.");
                hash = Hash(bytes);
                if (extensible.Contains(file.Id))
                    project.Additions[file.Id] = ParseAddition(file, bytes, hash);
                else
                {
                    var rule = Parse(file.Id, file.SourcePath, Project, bytes, hash);
                    project.Rules.Add(rule with
                    {
                        LegacyPath = file.LegacyPath,
                        Constraint = rule.Constraint with { FileVersion = file.FileVersion },
                    });
                }
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                const string reason = "invalid-project-rule";
                result.Warnings.Add(new(reason, file.SourcePath, ex.Message));
                result.Receipts.Add(new(file.Id, null, Project, file.SourcePath, hash, "skipped", reason) { FileVersion = file.FileVersion });
            }
        }
        return project;
    }

    /// <summary>
    /// The legacy rule files of a project checkout, read until the project's rules are
    /// migrated into the Studio data repository (AGT-4983).
    /// </summary>
    internal static ProjectRuleFiles ReadCheckout(string? repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot)) return ProjectRuleFiles.None;
        var folder = Path.Combine(repositoryRoot, RuntimeAssetContracts.PromptRuleFolder);
        string[] paths;
        try
        {
            if (!Directory.Exists(folder)) return ProjectRuleFiles.None;
            if (!ProjectStyleGuideService.IsSafeDescendant(repositoryRoot, folder))
                throw new InvalidDataException("The rule directory must be inside the repository and contain no symbolic links in its path.");
            paths = Directory.GetFiles(folder, "*.md")
                .Where(path => Path.GetExtension(path) == ".md").Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            return new([], [new("project-rule-directory-unreadable", RuntimeAssetContracts.PromptRuleFolder, ex.Message)]);
        }

        var files = new List<ProjectRuleFile>();
        foreach (var path in paths)
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var sourcePath = $"{RuntimeAssetContracts.PromptRuleFolder}/{Path.GetFileName(path)}";
            try
            {
                if (!ProjectStyleGuideService.IsSafeDescendant(repositoryRoot, path))
                    throw new InvalidDataException("A rule file must be inside the repository and cannot be a symbolic link.");
                files.Add(new(id, sourcePath, sourcePath, ReadProjectBytes(repositoryRoot, Path.GetFileName(path)), null));
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                files.Add(new(id, sourcePath, sourcePath, null, null, ex.Message));
            }
        }
        return new(files, []);
    }

    private static byte[] ReadProjectBytes(string repositoryRoot, string file)
    {
        using var stream = File.OpenRead(Path.Combine(repositoryRoot, RuntimeAssetContracts.PromptRuleFolder, file));
        return Read(stream);
    }

    /// <summary>The file error of a project rule as the data repository validates it, or null.</summary>
    internal static string? DataFileError(string id, string content)
    {
        if (!Regex.IsMatch(id, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
            return "A rule file name is a lowercase id with hyphens and the .md extension.";
        return StrictUtf8.GetByteCount(content) > FileByteLimit
            ? $"A rule file may contain at most {FileByteLimit} bytes." : null;
    }

    /// <summary>The parse error of a project rule file, as a launch would skip it, or null.</summary>
    internal string? ProjectFileError(string id, string content)
    {
        if (DataFileError(id, content) is { } error) return error;
        try
        {
            var bytes = StrictUtf8.GetBytes(content);
            if (_platform.Any(rule => rule.AcceptsProjectAddition && rule.Constraint.Id == id))
                ParseAddition(new ProjectRuleFile(id, id + ".md", id + ".md", bytes, null), bytes, Hash(bytes));
            else if (_platform.Any(rule => rule.Constraint.Id == id) || IntakeRunner.IsBuiltInConstraintId(id))
                return "This id is reserved by a platform rule.";
            else Parse(id, id + ".md", Project, bytes);
            return null;
        }
        catch (Exception ex) when (IsReadError(ex)) { return ex.Message; }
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

    private static Addition ParseAddition(ProjectRuleFile file, byte[] bytes, string hash)
    {
        var id = file.Id;
        var (metadata, body) = Split(bytes);
        if (!ValidIdentity(metadata, id) || metadata!.Heading is not null || metadata.LegacyHeading is not null ||
            metadata.AppliesTo is not null || metadata.ProjectAddition is not null || body.Length == 0)
        {
            throw new InvalidDataException("A project addition to a platform rule expects schemaVersion 1, the platform rule id as filename and id, a MAJOR.MINOR.PATCH version, no heading or selectors, and Markdown instructions.");
        }
        return new(metadata.Version!, file.SourcePath, file.LegacyPath, hash, body, file.FileVersion);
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
        public string LegacyPath { get; init; } = Constraint.Source;
    }
    private sealed record Addition(string Version, string SourcePath, string LegacyPath, string Hash, string Text, string? FileVersion);

    private sealed class ProjectFiles
    {
        public List<Rule> Rules { get; } = [];
        public Dictionary<string, Addition> Additions { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>One platform rule as an author receives it, with the project addition when present.</summary>
    internal sealed record EffectiveRule(string Id, string Heading, string Version, string Markdown, string Hash,
        string PlatformVersion, string? ProjectVersion, string? ProjectSourcePath, IReadOnlyList<PromptRuleWarning> Warnings)
    {
        public string? ProjectFileVersion { get; init; }
    }

    /// <summary>One project rule or addition body with its citable path, legacy path and file version.</summary>
    internal sealed record ProjectRuleText(string Path, string LegacyPath, string Text, string? FileVersion);

    internal sealed record Selection
    {
        public List<IntakeConstraintSelection> Constraints { get; } = [];
        public List<PromptRuleReceipt> Receipts { get; } = [];
        public List<PromptRuleWarning> Warnings { get; } = [];
    }
}

/// <summary>
/// One project rule file: its id, the path a prompt cites, the legacy checkout path that
/// scope rules check, the bytes and the data-repository file version (AGT-4983).
/// </summary>
internal sealed record ProjectRuleFile(string Id, string SourcePath, string LegacyPath, byte[]? Bytes, string? FileVersion,
    string? Error = null);

/// <summary>The rule files of one project, with warnings for an unreadable source.</summary>
internal sealed record ProjectRuleFiles(IReadOnlyList<ProjectRuleFile> Files, IReadOnlyList<PromptRuleWarning> Warnings)
{
    internal static readonly ProjectRuleFiles None = new([], []);
}
