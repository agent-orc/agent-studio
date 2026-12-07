using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentStudio.Docs;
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
    private static readonly string[] RequiredDefaults =
        ["wait-for-builds", "codex-wait-loop", "self-check-before-delivery"];
    private static readonly JsonSerializerOptions MetadataJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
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

    internal Selection Select(string cli, string mode, string brief, string repositoryRoot)
    {
        var headings = Markdown.Parse(brief).OfType<HeadingBlock>()
            .Select(heading => string.Concat(heading.Inline!.FindDescendants<LiteralInline>()
                .Select(literal => literal.Content.ToString())).Trim())
            .ToArray();
        var result = new Selection();
        var remaining = CharacterLimit;
        var reserved = _platform.Select(rule => rule.Constraint.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var rule in _platform.Concat(ReadProject(repositoryRoot, result)))
        {
            var constraint = rule.Constraint;
            var reason = OmissionReason(rule, reserved, cli, mode, headings, remaining);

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
                rule.Hash, reason is null ? "included" : "skipped", reason ?? "matched-cli-and-mode"));
        }

        return result;
    }

    private static string? OmissionReason(Rule rule, HashSet<string> reserved, string cli,
        string mode, string[] headings, int remaining)
    {
        if (rule.Source == Project &&
            (reserved.Contains(rule.Constraint.Id) || IntakeRunner.IsBuiltInConstraintId(rule.Constraint.Id)))
            return "duplicate-id";
        if (HasHeading(headings, rule.Constraint.Title) || HasHeading(headings, rule.LegacyHeading))
            return "already-in-brief";
        if (!Matches(rule.AppliesTo.Cli, cli) || !Matches(rule.AppliesTo.Mode, mode))
            return "not-applicable";
        return rule.RenderedLength > remaining ? "rule-character-limit" : null;
    }

    private static IEnumerable<Rule> ReadProject(string repositoryRoot, Selection result)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot)) yield break;

        var folder = Path.Combine(repositoryRoot, RuntimeAssetContracts.PromptRuleFolder);
        string[] paths;
        try
        {
            if (!Directory.Exists(folder)) yield break;
            if (!ProjectStyleGuideService.IsSafeDescendant(repositoryRoot, folder))
                throw new InvalidDataException("The rule directory must be inside the repository and contain no symbolic links in its path.");
            paths = Directory.GetFiles(folder, "*.md")
                .Where(path => Path.GetExtension(path) == ".md").Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            result.Warnings.Add(new("project-rule-directory-unreadable", RuntimeAssetContracts.PromptRuleFolder, ex.Message));
            yield break;
        }

        foreach (var path in paths)
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var sourcePath = $"{RuntimeAssetContracts.PromptRuleFolder}/{Path.GetFileName(path)}";
            string? hash = null;
            Rule rule;
            try
            {
                if (!ProjectStyleGuideService.IsSafeDescendant(repositoryRoot, path))
                    throw new InvalidDataException("A rule file must be inside the repository and cannot be a symbolic link.");
                var bytes = ReadProjectBytes(repositoryRoot, Path.GetFileName(path));
                hash = Hash(bytes);
                rule = Parse(id, sourcePath, Project, bytes, hash);
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                const string reason = "invalid-project-rule";
                result.Warnings.Add(new(reason, sourcePath, ex.Message));
                result.Receipts.Add(new(id, null, Project, sourcePath, hash, "skipped", reason));
                continue;
            }

            yield return rule;
        }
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

    private static Rule Parse(string id, string path, string source, byte[] bytes, string? hash = null)
    {
        var content = StrictUtf8.GetString(bytes).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        if (!content.StartsWith("---\n", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a JSON metadata object between two --- lines.");
        var metadataEnd = content.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (metadataEnd < 0)
            throw new InvalidDataException("Expected a JSON metadata object between two --- lines.");
        var metadata = JsonSerializer.Deserialize<Metadata>(content[4..metadataEnd], MetadataJson);
        var body = content[(metadataEnd + 5)..].Trim();
        if (metadata is not { SchemaVersion: 1 } || metadata.Id != id ||
            !Regex.IsMatch(id, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z") ||
            metadata.Version is not { } version ||
            !Regex.IsMatch(version, @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z") ||
            !IsHeading(metadata.Heading) ||
            (metadata.LegacyHeading is not null && !IsHeading(metadata.LegacyHeading)) ||
            metadata.AppliesTo is not { } selectors ||
            !ValidSelector(selectors.Cli, CliTypes.IsValid) || !ValidSelector(selectors.Mode, TaskModes.IsValid) ||
            body.Length == 0)
        {
            throw new InvalidDataException("Expected schemaVersion 1, an id matching the filename, a MAJOR.MINOR.PATCH version, a heading, valid CLI and mode selectors, and Markdown instructions.");
        }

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
            IntakeRunner.RenderConstraintMarkdown(constraint).Length);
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
        Selectors? AppliesTo, string? LegacyHeading);
    private sealed record Selectors(string[]? Cli, string[]? Mode);
    private sealed record Rule(IntakeConstraintSelection Constraint, Selectors AppliesTo, string? LegacyHeading,
        string Source, string Hash, int RenderedLength);

    internal sealed record Selection
    {
        public List<IntakeConstraintSelection> Constraints { get; } = [];
        public List<PromptRuleReceipt> Receipts { get; } = [];
        public List<PromptRuleWarning> Warnings { get; } = [];
    }
}
