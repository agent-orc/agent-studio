using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Prompts;

/// <summary>
/// Reviews runtime prompts against registered consumers, repository references,
/// and project-level pipeline prompt overrides. Results are stored beside the
/// shipped Markdown as <c>&lt;name&gt;.md.meta.json</c>.
/// </summary>
public sealed partial class PromptReviewService
{
    private static readonly JsonSerializerOptions SidecarJson = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly RuntimePromptService _prompts;
    private readonly ProjectSettingsService _projectSettings;
    private readonly ILogger<PromptReviewService> _logger;
    private readonly ManagedRepositoryMutationService? _repositoryMutations;

    public PromptReviewService(
        RuntimePromptService prompts,
        ProjectSettingsService projectSettings,
        ILogger<PromptReviewService> logger,
        ManagedRepositoryMutationService? repositoryMutations = null)
    {
        _prompts = prompts;
        _projectSettings = projectSettings;
        _logger = logger;
        _repositoryMutations = repositoryMutations;
    }

    public PromptReviewSnapshot GetSnapshot(IReadOnlyList<string> names) => GetSnapshot(names, readGitRevisions: true);

    /// <summary>
    /// Companions and project overrides; <paramref name="readGitRevisions"/>
    /// false leaves <see cref="PromptReviewSnapshot.Revisions"/> empty and
    /// starts no Git process, for read requests that take history elsewhere.
    /// </summary>
    public PromptReviewSnapshot GetSnapshot(IReadOnlyList<string> names, bool readGitRevisions)
    {
        var revisions = readGitRevisions
            ? ReadGitRevisions(names)
            : new Dictionary<string, PromptSourceRevision>(StringComparer.OrdinalIgnoreCase);
        var reviews = names.ToDictionary(
            name => name,
            ReadSidecar,
            StringComparer.OrdinalIgnoreCase);
        return new PromptReviewSnapshot(revisions, reviews, ReadProjectOverrides());
    }

    public PromptReviewResult? Review(string name, string? reviewedBy)
    {
        if (!_prompts.EnumerateTemplateNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            return null;
        return ReviewCore(name, reviewedBy, ReadProjectOverrides());
    }

    public PromptReviewRunResponse ReviewAll(string? reviewedBy)
    {
        var overrides = ReadProjectOverrides();
        var results = _prompts.EnumerateTemplateNames()
            .Select(name => ReviewCore(name, reviewedBy, overrides))
            .Where(result => result is not null)
            .Cast<PromptReviewResult>()
            .ToList();

        return new PromptReviewRunResponse
        {
            ReviewedAt = results.Count == 0
                ? DateTimeOffset.UtcNow
                : results.Max(result => result.Metadata.LastReviewedAt),
            ReviewedCount = results.Count,
            FindingCount = results.Sum(result => result.Metadata.Findings.Count),
            Results = results,
            OrphanedOverrides = overrides.Where(item => item.Orphaned).ToList(),
        };
    }

    private PromptReviewResult? ReviewCore(
        string name,
        string? reviewedBy,
        IReadOnlyList<PromptProjectOverride> allOverrides)
    {
        var content = _prompts.TryReadDefault(name);
        if (content is null) return null;

        var findings = new List<PromptReviewFinding>();
        var usages = PromptUsageCatalog.For(name);
        if (PromptUsageCatalog.TryGetUnreachableReason(name, out var unreachableReason))
        {
            findings.Add(new PromptReviewFinding
            {
                Code = "dead-prompt",
                Severity = "error",
                Message = unreachableReason,
            });
        }
        else if (usages.Count == 0)
        {
            findings.Add(new PromptReviewFinding
            {
                Code = "unregistered-usage",
                Severity = "error",
                Message = "No live consumer is registered in PromptUsageCatalog.",
            });
        }

        findings.AddRange(FindBrokenRepositoryReferences(content));

        var promptOverrides = allOverrides
            .Where(item => string.Equals(item.PromptName, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var item in promptOverrides.Where(item => !item.MatchesDefault))
        {
            findings.Add(new PromptReviewFinding
            {
                Code = "project-override-differs",
                Severity = "info",
                Message = $"Project '{item.ProjectName}' has a prompt override for step '{item.StepId}' ({item.AddedLines} added, {item.RemovedLines} removed lines).",
                ProjectName = item.ProjectName,
                StepId = item.StepId,
            });
        }

        var status = findings.Any(finding => finding.Severity == "error")
            ? "stale"
            : findings.Any(finding => finding.Severity == "warning")
                ? "needs-review"
                : "current";
        var metadata = new PromptReviewMetadata
        {
            // The owner is curated in the companion; a review keeps it.
            Owner = ReadSidecar(name)?.Owner,
            LastReviewedAt = DateTimeOffset.UtcNow,
            ReviewedBy = string.IsNullOrWhiteSpace(reviewedBy) ? "prompt-admin" : reviewedBy.Trim(),
            Status = status,
            Findings = findings,
        };
        WriteSidecar(name, metadata);

        return new PromptReviewResult
        {
            Name = name,
            Metadata = metadata,
            ProjectOverrides = promptOverrides,
        };
    }

    private IReadOnlyList<PromptReviewFinding> FindBrokenRepositoryReferences(string content)
    {
        var repoRoot = DriftRepoRootLocator.Resolve();
        var findings = new List<PromptReviewFinding>();
        foreach (Match match in RepositoryPathRegex().Matches(content))
        {
            var relative = match.Groups["path"].Value.TrimEnd('.', ',', ':', ';', ')');
            var full = Path.GetFullPath(Path.Combine(
                repoRoot,
                relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(
                    Path.GetFullPath(repoRoot) + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal)
                || File.Exists(full)
                || Directory.Exists(full))
                continue;

            findings.Add(new PromptReviewFinding
            {
                Code = "missing-repository-reference",
                Severity = "warning",
                Message = $"Prompt references repository path '{relative}', but it does not exist.",
            });
        }

        return findings
            .GroupBy(finding => finding.Message, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
    }

    /// <summary>
    /// Replacements a project has stored for a pipeline step, from either the
    /// current per-type map (<see cref="ProjectSettings.PipelineStepsByType"/>)
    /// or the older untyped map (<see cref="ProjectSettings.PipelineSteps"/>)
    /// kept for compatibility with older callers and files. Both are resolved
    /// per <see cref="PipelineTypes.All"/> through <see cref="PipelineTypeSettings.ForType"/>
    /// - the same fallback every runtime consumer uses - so the list always
    /// matches what an agent would actually receive.
    /// Group matching text by recorded revision so each warning names the
    /// affected types. A legacy fallback without a revision can share the
    /// one recorded revision for that text when it is unambiguous.
    /// </summary>
    private IReadOnlyList<PromptProjectOverride> ReadProjectOverrides()
    {
        var result = new List<PromptProjectOverride>();
        foreach (var (projectName, settings) in _projectSettings.GetAll())
        {
            var stepsByType = PipelineTypes.All.ToDictionary(
                type => type,
                type => PipelineTypeSettings.ForType(settings, type)?.PipelineSteps);

            foreach (var stepId in ConfiguredStepIds(settings))
            {
                var byType = new Dictionary<string, PipelineStepSetting>(StringComparer.OrdinalIgnoreCase);
                foreach (var type in PipelineTypes.All)
                {
                    var effective = stepsByType[type]?.GetValueOrDefault(stepId);
                    if (effective is null || string.IsNullOrWhiteSpace(effective.Prompt)) continue;
                    byType[type] = effective;
                }
                if (byType.Count == 0) continue;

                // Reload expands legacy steps into typed maps. Only the text and
                // recorded revisions survive, so never guess between two revisions.
                var groups = byType.GroupBy(entry => Normalize(entry.Value.Prompt!))
                    .SelectMany(sameText =>
                    {
                        var revisions = sameText.Select(entry => entry.Value.PromptBaseDefaultSha)
                            .OfType<string>()
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        var sharedRevision = revisions.Count == 1 ? revisions[0] : null;
                        return sameText.GroupBy(entry => entry.Value.PromptBaseDefaultSha ?? sharedRevision,
                            StringComparer.OrdinalIgnoreCase);
                    });
                foreach (var group in groups)
                {
                    var types = group
                        .Select(entry => entry.Key)
                        .OrderBy(type => Array.IndexOf(PipelineTypes.All, type))
                        .ToList();
                    var setting = group.First().Value;
                    var promptName = PromptPipelineBindings.ForStep(stepId);
                    var defaultContent = promptName is null
                        ? null
                        : _prompts.TryReadDefault(promptName);
                    var currentDefaultSha = defaultContent is null
                        ? null
                        : RuntimePromptService.ContentSha(defaultContent);
                    var (added, removed) = DiffCounts(defaultContent, setting.Prompt!);
                    result.Add(new PromptProjectOverride
                    {
                        ProjectName = projectName,
                        StepId = stepId,
                        PromptName = promptName,
                        Content = setting.Prompt!,
                        Orphaned = promptName is null || defaultContent is null,
                        MatchesDefault = defaultContent is not null
                            && Normalize(defaultContent) == Normalize(setting.Prompt!),
                        AddedLines = added,
                        RemovedLines = removed,
                        BaseDefaultSha = group.Key,
                        DefaultChangedSinceOverride =
                            group.Key is not null
                            && currentDefaultSha is not null
                            && !string.Equals(
                                group.Key,
                                currentDefaultSha,
                                StringComparison.OrdinalIgnoreCase),
                        PipelineTypes = types,
                    });
                }
            }
        }

        return result
            .OrderBy(item => item.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.StepId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.PipelineTypes.Count > 0 ? item.PipelineTypes[0] : "", StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<string> ConfiguredStepIds(ProjectSettings settings)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings.PipelineSteps is not null)
            foreach (var id in settings.PipelineSteps.Keys) ids.Add(id);
        if (settings.PipelineStepsByType is not null)
            foreach (var map in settings.PipelineStepsByType.Values)
                foreach (var id in map.Keys) ids.Add(id);
        return ids;
    }

    private Dictionary<string, PromptSourceRevision> ReadGitRevisions(IReadOnlyList<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, PromptSourceRevision>(StringComparer.OrdinalIgnoreCase);
        var repoRoot = DriftRepoRootLocator.Resolve();
        var gitMarker = Path.Combine(repoRoot, ".git");
        if (!Directory.Exists(gitMarker) && !File.Exists(gitMarker)) return result;

        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("log");
            start.ArgumentList.Add("--format=%x1e%H%x1f%cI");
            start.ArgumentList.Add("--name-only");
            start.ArgumentList.Add("--");
            start.ArgumentList.Add("prompts/runtime");

            var git = AgentStudio.Git.GitProcessBoundary.Run(start, timeout: TimeSpan.FromSeconds(5));
            if (git.FailureKind == AgentStudio.Git.GitProcessFailureKind.TimedOut)
            {
                _logger.LogWarning("prompt-git-history-timeout");
                return result;
            }
            if (!git.Success) return result;
            var stdout = git.StandardOutput;

            foreach (var block in stdout.Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                var lines = block.Replace("\r\n", "\n")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length < 2) continue;
                var header = lines[0].Split('\u001f');
                if (header.Length != 2
                    || !DateTimeOffset.TryParse(header[1], out var changedAt))
                    continue;

                foreach (var path in lines.Skip(1))
                {
                    var name = Path.GetFileName(path.Trim());
                    if (!wanted.Contains(name) || result.ContainsKey(name)) continue;
                    result[name] = new PromptSourceRevision
                    {
                        ChangedAt = changedAt,
                        CommitSha = header[0],
                    };
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "prompt-git-history-failed");
        }

        return result;
    }

    private PromptReviewMetadata? ReadSidecar(string name)
    {
        var path = SidecarPath(name);
        if (path is null || !File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<PromptReviewMetadata>(
                File.ReadAllText(path),
                SidecarJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "prompt-review-sidecar-read-failed template={Template}",
                name);
            return new PromptReviewMetadata
            {
                Status = "needs-review",
                Findings =
                [
                    new PromptReviewFinding
                    {
                        Code = "invalid-review-sidecar",
                        Severity = "warning",
                        Message = "The prompt review sidecar could not be parsed.",
                    },
                ],
            };
        }
    }

    private void WriteSidecar(string name, PromptReviewMetadata metadata)
    {
        var path = SidecarPath(name)
            ?? throw new InvalidOperationException(
                $"No shipped prompt path exists for '{name}'.");
        void Write()
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(metadata, SidecarJson));
            File.Move(temp, path, overwrite: true);
        }

        var repoRoot = Path.GetFullPath(DriftRepoRootLocator.Resolve());
        var fullPath = Path.GetFullPath(path);
        var rootPrefix = repoRoot.EndsWith(Path.DirectorySeparatorChar)
            ? repoRoot
            : repoRoot + Path.DirectorySeparatorChar;
        if (_repositoryMutations == null
            || !fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            Write();
            return;
        }

        var relativePath = Path.GetRelativePath(repoRoot, fullPath).Replace('\\', '/');
        var mutation = _repositoryMutations.Execute(
            "runtime-prompts",
            repoRoot,
            $"prompt-review-{name}",
            $"chore(prompts): review {name}",
            [relativePath],
            Write);
        if (!mutation.Success)
            throw new InvalidOperationException(
                $"Prompt review metadata could not be persisted: {mutation.Error}");
    }

    private string? SidecarPath(string name)
        => _prompts.TryGetReviewCompanionPath(name);

    private static (int Added, int Removed) DiffCounts(
        string? defaultContent,
        string overrideContent)
    {
        if (defaultContent is null)
            return (Normalize(overrideContent).Split('\n').Length, 0);

        var leftCounts = Normalize(defaultContent)
            .Split('\n')
            .GroupBy(line => line)
            .ToDictionary(group => group.Key, group => group.Count());
        var rightCounts = Normalize(overrideContent)
            .Split('\n')
            .GroupBy(line => line)
            .ToDictionary(group => group.Key, group => group.Count());
        var added = 0;
        var removed = 0;
        foreach (var line in leftCounts.Keys.Concat(rightCounts.Keys).Distinct())
        {
            leftCounts.TryGetValue(line, out var before);
            rightCounts.TryGetValue(line, out var after);
            if (after > before) added += after - before;
            if (before > after) removed += before - after;
        }
        return (added, removed);
    }

    private static string Normalize(string value) =>
        value.Replace("\r\n", "\n").Trim();

    [GeneratedRegex(@"(?<path>(?:backend|frontend|docs|prompts|runner)/[A-Za-z0-9_./-]+\.(?:cs|ts|md|json|html|scss))")]
    private static partial Regex RepositoryPathRegex();
}

public sealed record PromptReviewSnapshot(
    IReadOnlyDictionary<string, PromptSourceRevision> Revisions,
    IReadOnlyDictionary<string, PromptReviewMetadata?> Reviews,
    IReadOnlyList<PromptProjectOverride> ProjectOverrides);

public sealed class PromptSourceRevision
{
    public DateTimeOffset ChangedAt { get; set; }
    public string CommitSha { get; set; } = "";
}

public sealed class PromptReviewMetadata
{
    /// <summary>Owner team member id of the prompt (Instructions family, AGT-4787).</summary>
    public string? Owner { get; set; }
    public DateTimeOffset LastReviewedAt { get; set; }
    public string ReviewedBy { get; set; } = "";
    public string Status { get; set; } = "needs-review";
    public List<PromptReviewFinding> Findings { get; set; } = [];
}

public sealed class PromptReviewFinding
{
    public string Code { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Message { get; set; } = "";
    public string? ProjectName { get; set; }
    public string? StepId { get; set; }
}

public sealed class PromptProjectOverride
{
    public string ProjectName { get; set; } = "";
    public string StepId { get; set; } = "";
    public string? PromptName { get; set; }
    public string Content { get; set; } = "";
    public bool Orphaned { get; set; }
    public bool MatchesDefault { get; set; }
    public int AddedLines { get; set; }
    public int RemovedLines { get; set; }
    public string? BaseDefaultSha { get; set; }
    public bool DefaultChangedSinceOverride { get; set; }
    /// <summary>
    /// Pipeline types (<see cref="AgentStudio.Shared.PipelineTypes"/>) whose effective
    /// step configuration resolves to this exact text. Usually one type; several when
    /// an older, untyped file and/or more than one type share identical text.
    /// </summary>
    public List<string> PipelineTypes { get; set; } = [];
}

public sealed class PromptReviewResult
{
    public string Name { get; set; } = "";
    public PromptReviewMetadata Metadata { get; set; } = new();
    public List<PromptProjectOverride> ProjectOverrides { get; set; } = [];
}

public sealed class PromptReviewRunResponse
{
    public DateTimeOffset ReviewedAt { get; set; }
    public int ReviewedCount { get; set; }
    public int FindingCount { get; set; }
    public List<PromptReviewResult> Results { get; set; } = [];
    public List<PromptProjectOverride> OrphanedOverrides { get; set; } = [];
}
