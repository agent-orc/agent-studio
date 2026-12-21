using System.Security.Cryptography;
using System.Text;
using AgentStudio.DecisionRecords;
using AgentStudio.Shared;
using AgentStudio.Runner;
using AgentStudio.TeamMembers;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Instructions;

/// <summary>
/// One catalogue of everything agents read (Owner decision E17, AGT-4787):
/// runtime prompts and their overrides, skills, agent docs and team member
/// charters, each with its owner team member, last change and release history.
/// The catalogue reads files and published history only; it never starts Git
/// (history comes from <see cref="InstructionHistoryService"/>).
/// </summary>
public sealed class InstructionCatalogService
{
    private const int MaxContentChars = 256 * 1024;

    private readonly RuntimePromptService _prompts;
    private readonly PromptReviewService _reviews;
    private readonly PromptAdminService _promptAdmin;
    private readonly TeamMemberCatalogue _teamMembers;
    private readonly InstructionOwnerMap _owners;
    private readonly InstructionHistoryService _history;
    private readonly InstructionProductStates? _productStates;
    private readonly StudioDecisionStore? _versions;
    private readonly string _repositoryRoot;

    public InstructionCatalogService(
        RuntimePromptService prompts,
        PromptReviewService reviews,
        PromptAdminService promptAdmin,
        TeamMemberCatalogue teamMembers,
        InstructionOwnerMap owners,
        InstructionHistoryService history,
        IConfiguration configuration,
        InstructionProductStates? productStates = null,
        StudioDecisionStore? versions = null)
    {
        _prompts = prompts;
        _reviews = reviews;
        _promptAdmin = promptAdmin;
        _teamMembers = teamMembers;
        _owners = owners;
        _history = history;
        _productStates = productStates;
        _versions = versions;
        _repositoryRoot = InstructionRepository.Root(configuration);
    }

    public InstructionCatalogResponse GetCatalog()
    {
        var read = _history.Read();
        var items = BuildItems(read.Snapshot).Select(entry => entry.Item).ToList();
        var productStates = _productStates?.Apply(items);
        return new InstructionCatalogResponse
        {
            Items = items,
            Owners = _teamMembers.Entries
                .Select(entry => new InstructionOwnerOption(entry.Descriptor.Id, entry.Descriptor.Title))
                .ToList(),
            History = HistoryStatus(read),
            ProductStates = productStates,
        };
    }

    /// <summary>One instruction with its content and full release history, or null for an unknown id.</summary>
    public InstructionDetail? GetDetail(string id)
    {
        var read = _history.Read();
        var entry = BuildItems(read.Snapshot)
            .FirstOrDefault(candidate => string.Equals(candidate.Item.Id, id, StringComparison.Ordinal));
        if (entry is null) return null;
        _productStates?.Apply([entry.Item]);
        var content = entry.Content();
        return new InstructionDetail
        {
            Item = entry.Item,
            Content = content is { Length: > MaxContentChars } ? content[..MaxContentChars] : content,
            ContentTruncated = content is { Length: > MaxContentChars },
            History = read.Snapshot?.For(entry.Item.Path).ToList() ?? [],
            HistoryStatus = HistoryStatus(read),
        };
    }

    /// <summary>
    /// The instructions a team member owns and the ones its runs read: its charter
    /// and the runtime prompts of a team member research card. Null for a team member
    /// outside the built-in catalogue.
    /// </summary>
    public TeamMemberInstructionsResponse? GetTeamMemberInstructions(string teamMemberId)
    {
        var teamMember = _teamMembers.Find(teamMemberId);
        if (teamMember is null) return null;
        var read = _history.Read();
        var items = BuildItems(read.Snapshot).Select(entry => entry.Item).ToList();
        var byId = items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var reads = new List<TeamMemberInstructionRead>();
        foreach (var (id, reason) in TeamMemberRunReads(teamMember.Descriptor.Id))
        {
            if (byId.TryGetValue(id, out var item)) reads.Add(new TeamMemberInstructionRead(item, reason));
        }
        var owned = items.Where(item => string.Equals(item.Owner, teamMember.Descriptor.Id, StringComparison.Ordinal)).ToList();
        _productStates?.Apply([.. owned, .. reads.Select(entry => entry.Item)]);
        return new TeamMemberInstructionsResponse
        {
            TeamMemberId = teamMember.Descriptor.Id,
            Title = teamMember.Descriptor.Title,
            Owned = owned,
            Reads = reads,
            History = HistoryStatus(read),
        };
    }

    /// <summary>
    /// What every run of a catalogue team member reads. The charter goes into the
    /// team member's run prompt (<c>TeamMemberOccurrence</c>) and its research-card
    /// brief (<c>TeamMemberResearchCard</c>); a research card runs as a Research
    /// mode card and so reads the runner, mode-framing and summary prompts.
    /// </summary>
    internal static IReadOnlyList<(string Id, string Reason)> TeamMemberRunReads(string teamMemberId)
    {
        var reads = new List<(string, string)>
        {
            (InstructionIds.Charter(teamMemberId), "Charter, put into the team member's run prompt and its research-card brief."),
            (InstructionIds.Prompt(RuntimePromptService.RunnerFreshStart), "Research cards start from this runner prompt."),
        };
        if (TaskModes.IsReportOnly(TaskModes.Research))
            reads.Add((InstructionIds.Prompt(RuntimePromptService.ModeFramingReadOnly), "Research cards run read-only."));
        reads.Add((InstructionIds.Prompt(RuntimePromptService.ModeFramingResearch), "Delivery contract of a research card."));
        reads.Add((InstructionIds.Prompt(RuntimePromptService.SummaryProtocol), "Closing summary of each card run, research cards included."));
        return reads;
    }

    private static InstructionHistoryStatus HistoryStatus(InstructionHistoryRead read) => new()
    {
        State = read.State,
        RefreshedAt = read.Snapshot?.RefreshedAt,
        Reason = read.Snapshot?.Reason,
        ReleasesKnown = read.Snapshot?.ReleasesKnown ?? false,
    };

    private sealed record CatalogEntry(InstructionItem Item, Func<string?> Content);

    private List<CatalogEntry> BuildItems(InstructionHistorySnapshot? history)
    {
        var entries = new List<CatalogEntry>();
        AddPrompts(entries, history);
        AddSkills(entries, history);
        AddAgentDocs(entries, history);
        AddCharters(entries, history);
        foreach (var entry in entries)
            entry.Item.OwnerTitle = entry.Item.Owner is { } owner ? _teamMembers.Find(owner)?.Descriptor.Title : null;
        return entries;
    }

    private void AddPrompts(List<CatalogEntry> entries, InstructionHistorySnapshot? history)
    {
        var names = _prompts.EnumerateTemplateNames();
        var snapshot = _reviews.GetSnapshot(names, readGitRevisions: false);
        var kept = KeptPromptNumbers();
        var owners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var meta = PromptDescriptionCatalog.Describe(name);
            snapshot.Reviews.TryGetValue(name, out var review);
            var hasDefault = _prompts.TryGetDefaultPath(name) is not null;
            var owner = review?.Owner;
            owners[name] = owner;
            if (hasDefault)
            {
                var path = "prompts/runtime/" + name;
                entries.Add(new CatalogEntry(new InstructionItem
                {
                    Id = InstructionIds.Prompt(name),
                    Type = InstructionTypes.Prompt,
                    Name = name,
                    Title = meta.Title,
                    Description = meta.Description,
                    Group = meta.Group,
                    Path = path,
                    Owner = owner,
                    OwnerSource = owner is null ? null : InstructionOwnerSources.PromptCompanion,
                    Version = PromptVersion(kept, name, _prompts.TryReadDefault(name)),
                    LastChange = history?.For(path).FirstOrDefault(),
                    ReviewStatus = review?.Status,
                    LastReviewedAt = review is null || review.LastReviewedAt == default ? null : review.LastReviewedAt,
                    ReviewFindingCount = review?.Findings.Count,
                }, () => _prompts.TryReadDefault(name)));
            }

            if (!_prompts.HasOverride(name)) continue;
            var sidecar = _promptAdmin.ReadOverrideSidecar(name);
            var overrideOwner = string.IsNullOrWhiteSpace(sidecar?.Owner)
                ? new InstructionOwner(owner, owner is null ? null : InstructionOwnerSources.Inherited)
                : new InstructionOwner(sidecar!.Owner, InstructionOwnerSources.Override);
            entries.Add(new CatalogEntry(new InstructionItem
            {
                Id = InstructionIds.GlobalOverride(name),
                Type = InstructionTypes.Prompt,
                Name = name,
                Title = meta.Title + " (override)",
                Description = hasDefault
                    ? "Application-wide override of the shipped prompt; it wins over the default on this installation."
                    : "Application-wide prompt without a shipped default.",
                Group = meta.Group,
                Path = Path.Combine(_prompts.OverrideDirectory, name),
                Owner = overrideOwner.TeamMember,
                OwnerSource = overrideOwner.Source,
                Version = PromptVersion(kept, name, _prompts.TryReadOverride(name)),
                IsOverride = true,
                OverrideScope = InstructionOverrideScopes.Global,
                OverrideOf = hasDefault ? InstructionIds.Prompt(name) : null,
                OverrideUpdatedAt = sidecar?.UpdatedAt,
            }, () => _prompts.TryReadOverride(name)));
        }

        foreach (var projectOverride in snapshot.ProjectOverrides)
        {
            if (projectOverride.PromptName is null || projectOverride.Orphaned) continue;
            var meta = PromptDescriptionCatalog.Describe(projectOverride.PromptName);
            var owner = owners.GetValueOrDefault(projectOverride.PromptName);
            var content = projectOverride.Content;
            entries.Add(new CatalogEntry(new InstructionItem
            {
                Id = InstructionIds.ProjectOverride(projectOverride.ProjectName, projectOverride.StepId),
                Type = InstructionTypes.Prompt,
                Name = projectOverride.PromptName,
                Title = $"{meta.Title} (override in {projectOverride.ProjectName})",
                Description = $"Project override of pipeline step '{projectOverride.StepId}' in project settings.",
                Group = meta.Group,
                Owner = owner,
                OwnerSource = owner is null ? null : InstructionOwnerSources.Inherited,
                Version = PromptVersion(null, projectOverride.PromptName, content),
                IsOverride = true,
                OverrideScope = InstructionOverrideScopes.Project,
                OverrideProject = projectOverride.ProjectName,
                OverrideStep = projectOverride.StepId,
                OverrideOf = InstructionIds.Prompt(projectOverride.PromptName),
            }, () => content));
        }
    }

    private void AddSkills(List<CatalogEntry> entries, InstructionHistorySnapshot? history)
    {
        var installedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in RunSkillSelector.InstalledPackages())
        {
            var metadata = SkillLibrary.Entry(package);
            var content = RunSkillSelector.ReadResource($"{package.Package}.SKILL.md");
            if (metadata.Error is not null || content is null) continue;

            var path = $".agents/skills/{package.Package}/SKILL.md";
            var id = InstructionIds.File(InstructionTypes.Skill, path);
            var heading = InstructionHeading.Parse(content);
            var owner = metadata.OwnerRoleId is { } role && _teamMembers.Find(role) is not null
                ? new InstructionOwner(role, InstructionOwnerSources.Package)
                : _owners.Resolve(id, InstructionTypes.Skill);
            entries.Add(new CatalogEntry(new InstructionItem
            {
                Id = id,
                Type = InstructionTypes.Skill,
                Name = "SKILL.md",
                Title = heading.Title ?? package.Package,
                Description = heading.Description ?? "Portable specialist workflow for agents.",
                Group = "Agent skills",
                Path = path,
                Owner = owner.TeamMember,
                OwnerSource = owner.Source,
                Version = new InstructionVersion(metadata.Version!, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
                    InstructionVersionSources.Package),
                LastChange = history?.For(path).FirstOrDefault(),
            }, () => content));
            installedPaths.Add(path);
        }

        foreach (var path in SkillPaths())
        {
            if (installedPaths.Contains(path)) continue;
            var full = FullPath(path);
            var heading = InstructionHeading.Read(full);
            var isSkillFolder = path.EndsWith("/SKILL.md", StringComparison.Ordinal);
            var fallbackTitle = isSkillFolder
                ? Path.GetFileName(Path.GetDirectoryName(full)) ?? path
                : Path.GetFileNameWithoutExtension(path);
            AddFile(entries, history, InstructionTypes.Skill, path, heading.Title ?? fallbackTitle,
                heading.Description ?? (isSkillFolder ? "Portable specialist workflow for agents." : "CLI skill document for agents."),
                isSkillFolder ? "Agent skills" : "CLI skills");
        }
    }

    private void AddAgentDocs(List<CatalogEntry> entries, InstructionHistorySnapshot? history)
    {
        if (!File.Exists(Path.Combine(_repositoryRoot, "AGENTS.md"))) return;
        foreach (var path in ProjectSteeringDocsService.AgentDocRelPaths(_repositoryRoot))
            AddFile(entries, history, InstructionTypes.AgentDoc, path, path,
                ProjectSteeringDocsService.WhyFor(path), "Agent docs");
    }

    private void AddFile(List<CatalogEntry> entries, InstructionHistorySnapshot? history, string type,
        string path, string title, string description, string group)
    {
        var id = InstructionIds.File(type, path);
        var owner = _owners.Resolve(id, type);
        var full = FullPath(path);
        entries.Add(new CatalogEntry(new InstructionItem
        {
            Id = id,
            Type = type,
            Name = Path.GetFileName(path),
            Title = title,
            Description = description,
            Group = group,
            Path = path,
            Owner = owner.TeamMember,
            OwnerSource = owner.Source,
            Version = FileVersion(history, path, full),
            LastChange = history?.For(path).FirstOrDefault(),
        }, () => ReadText(full)));
    }

    private void AddCharters(List<CatalogEntry> entries, InstructionHistorySnapshot? history)
    {
        foreach (var entry in _teamMembers.Entries)
        {
            var descriptor = entry.Descriptor;
            var id = InstructionIds.Charter(descriptor.Id);
            var path = $"backend/Policies/team-members/{descriptor.Id}{TeamMemberCatalogue.ResourceSuffix}";
            var owner = _owners.Resolve(id, InstructionTypes.Charter, descriptor.Id);
            var charter = descriptor.Charter + "\n\n" + TeamMemberNotesMarkdown.Charter;
            entries.Add(new CatalogEntry(new InstructionItem
            {
                Id = id,
                Type = InstructionTypes.Charter,
                Name = descriptor.Id,
                Title = descriptor.Title + " charter",
                Description = "Team member charter, put into the team member's run prompts.",
                Group = "Team member charters",
                Path = path,
                Owner = owner.TeamMember,
                OwnerSource = owner.Source,
                Revision = descriptor.Revision,
                Version = new InstructionVersion(descriptor.Revision, descriptor.Revision, InstructionVersionSources.Revision),
                LastChange = history?.For(path).FirstOrDefault(),
            }, () => charter));
        }
    }

    /// <summary><c>.agents/skills/*/SKILL.md</c> and the CLI skill documents, without the README indexes.</summary>
    private IEnumerable<string> SkillPaths()
    {
        var skills = Path.Combine(_repositoryRoot, ".agents", "skills");
        if (Directory.Exists(skills))
        {
            foreach (var folder in Directory.EnumerateDirectories(skills).Order(StringComparer.Ordinal))
            {
                if (File.Exists(Path.Combine(folder, "SKILL.md")))
                    yield return $".agents/skills/{Path.GetFileName(folder)}/SKILL.md";
            }
        }
        var cli = Path.Combine(_repositoryRoot, "docs", "system", "cli", "skills");
        if (Directory.Exists(cli))
        {
            foreach (var file in Directory.EnumerateFiles(cli, "*.md").Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                if (!string.Equals(name, "README.md", StringComparison.OrdinalIgnoreCase))
                    yield return "docs/system/cli/skills/" + name;
            }
        }
    }

    /// <summary>
    /// The numbers the Studio database keeps for each runtime prompt version (AGT-4976). The
    /// fact producer keeps every effective prompt, so the numbers exist without a Git checkout.
    /// </summary>
    private IReadOnlyDictionary<(string Id, string Version), int> KeptPromptNumbers()
    {
        if (_versions is null) return new Dictionary<(string Id, string Version), int>();
        try
        {
            return _versions.KeptVersionNumbers(StudioVersionKinds.Prompt);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or SqliteException)
        {
            SilentCatch.Warn(ex, "The Instructions catalogue could not read the kept prompt versions.");
            return new Dictionary<(string Id, string Version), int>();
        }
    }

    /// <summary>A prompt version: its kept number when the Studio keeps this content, else the content digest.</summary>
    private static InstructionVersion? PromptVersion(IReadOnlyDictionary<(string Id, string Version), int>? kept,
        string name, string? content)
    {
        if (content is null) return null;
        var digest = RuntimePromptService.ContentSha(content);
        return kept is not null && kept.TryGetValue((name, digest), out var number)
            ? new InstructionVersion("v" + number, "sha256:" + digest, InstructionVersionSources.Kept)
            : Digest(digest);
    }

    /// <summary>A repository file version: its commit count from the published history, else the content digest.</summary>
    private static InstructionVersion? FileVersion(InstructionHistorySnapshot? history, string path, string fullPath)
    {
        var commits = history?.For(path) ?? [];
        if (commits.Count > 0)
            return new InstructionVersion("v" + commits.Count, commits[0].Sha, InstructionVersionSources.Git);
        return ReadText(fullPath) is { } content ? Digest(RuntimePromptService.ContentSha(content)) : null;
    }

    private static InstructionVersion Digest(string digest) =>
        new(digest[..7], "sha256:" + digest, InstructionVersionSources.Digest);

    private string FullPath(string relative) =>
        Path.Combine(_repositoryRoot, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string? ReadText(string fullPath)
    {
        try { return File.Exists(fullPath) ? File.ReadAllText(fullPath) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>The four instruction types.</summary>
public static class InstructionTypes
{
    public const string Prompt = "prompt";
    public const string Skill = "skill";
    public const string AgentDoc = "agent-doc";
    public const string Charter = "charter";
}

public static class InstructionOverrideScopes
{
    public const string Global = "global";
    public const string Project = "project";
}

/// <summary>Stable instruction ids. File-backed ids carry the repository-relative path.</summary>
public static class InstructionIds
{
    public static string Prompt(string name) => "prompt:" + name;
    public static string GlobalOverride(string name) => "prompt-override:global:" + name;
    public static string ProjectOverride(string project, string step) => $"prompt-override:project:{project}:{step}";
    public static string Charter(string teamMemberId) => "charter:" + teamMemberId;
    public static string File(string type, string path) => type + ":" + path;
}

/// <summary>Title and description from a Markdown file's front matter, else its first heading.</summary>
internal static class InstructionHeading
{
    public static (string? Title, string? Description) Read(string fullPath)
    {
        string[] lines;
        try { lines = File.ReadLines(fullPath).Take(40).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, null); }
        return ParseLines(lines);
    }

    public static (string? Title, string? Description) Parse(string content)
    {
        using var reader = new StringReader(content);
        var lines = new List<string>();
        while (lines.Count < 40 && reader.ReadLine() is { } line)
            lines.Add(line);
        return ParseLines(lines.ToArray());
    }

    private static (string? Title, string? Description) ParseLines(string[] lines)
    {
        string? title = null, description = null;
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            foreach (var line in lines.Skip(1))
            {
                if (line.Trim() == "---") break;
                if (line.StartsWith("name:", StringComparison.Ordinal)) title = Unquote(line["name:".Length..]);
                else if (line.StartsWith("description:", StringComparison.Ordinal)) description = Unquote(line["description:".Length..]);
            }
        }
        title ??= lines.FirstOrDefault(line => line.StartsWith("# ", StringComparison.Ordinal))?[2..].Trim();
        return (string.IsNullOrWhiteSpace(title) ? null : title, string.IsNullOrWhiteSpace(description) ? null : description);
    }

    private static string Unquote(string value) => value.Trim().Trim('"', '\'');
}

/// <summary>Where an <see cref="InstructionVersion"/> comes from.</summary>
public static class InstructionVersionSources
{
    /// <summary>The number the Studio database keeps for this prompt content.</summary>
    public const string Kept = "kept";
    /// <summary>The commit count of the file in the published Git history.</summary>
    public const string Git = "git";
    /// <summary>The descriptor revision of a team member charter.</summary>
    public const string Revision = "revision";
    /// <summary>The first characters of the SHA-256 content digest, without a kept number or Git history.</summary>
    public const string Digest = "digest";
    /// <summary>The semantic version of an installed skill package.</summary>
    public const string Package = "package";
}

/// <summary>
/// The version of one instruction (AGT-5118): <paramref name="Label"/> is shown in the
/// Version column, <paramref name="Id"/> is the full version (content digest, commit or
/// revision) and <paramref name="Source"/> one of <see cref="InstructionVersionSources"/>.
/// </summary>
public sealed record InstructionVersion(string Label, string Id, string Source);

public sealed class InstructionItem
{
    public string Id { get; init; } = "";
    /// <summary><see cref="InstructionTypes"/>.</summary>
    public string Type { get; init; } = "";
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string Group { get; init; } = "";
    /// <summary>Repository-relative path; the override file path for a global override; null for a project override.</summary>
    public string? Path { get; init; }
    /// <summary>Owner team member id; null when nobody owns the instruction.</summary>
    public string? Owner { get; init; }
    /// <summary>Title of the owner team member; null when unowned or the id names no catalogue team member.</summary>
    public string? OwnerTitle { get; set; }
    /// <summary><see cref="InstructionOwnerSources"/>; null when unowned.</summary>
    public string? OwnerSource { get; init; }
    /// <summary>Descriptor revision of a team member charter.</summary>
    public string? Revision { get; init; }
    /// <summary>The version the Version column shows (AGT-5118); null when the content cannot be read.</summary>
    public InstructionVersion? Version { get; init; }
    /// <summary>Latest commit that changed <see cref="Path"/>; null when history is pending, unavailable, or the file is not in Git.</summary>
    public InstructionCommit? LastChange { get; init; }
    public string? ReviewStatus { get; init; }
    public DateTimeOffset? LastReviewedAt { get; init; }
    public int? ReviewFindingCount { get; init; }
    public bool IsOverride { get; init; }
    /// <summary><see cref="InstructionOverrideScopes"/> of an override.</summary>
    public string? OverrideScope { get; init; }
    public string? OverrideProject { get; init; }
    public string? OverrideStep { get; init; }
    /// <summary>Id of the shipped prompt an override replaces.</summary>
    public string? OverrideOf { get; init; }
    public DateTimeOffset? OverrideUpdatedAt { get; init; }
    /// <summary>
    /// Product state of the repository file (AGT-4785 entry, filled by
    /// <see cref="InstructionProductStates"/>): live, released, on develop or
    /// changed on develop after its live release. Null for overrides and when
    /// the installation has no Studio source project.
    /// </summary>
    public AgentStudio.Deploy.ProductStateEntry? ProductState { get; set; }
}

public sealed record InstructionOwnerOption(string Id, string Title);

public sealed class InstructionHistoryStatus
{
    /// <summary><c>ready</c>, <c>pending</c> or <c>unavailable</c>.</summary>
    public string State { get; init; } = "pending";
    public DateTimeOffset? RefreshedAt { get; init; }
    public string? Reason { get; init; }
    /// <summary>False when release names could not be read: a null release then means unknown.</summary>
    public bool ReleasesKnown { get; init; }
}

public sealed class InstructionCatalogResponse
{
    public List<InstructionItem> Items { get; init; } = [];
    public List<InstructionOwnerOption> Owners { get; init; } = [];
    public InstructionHistoryStatus History { get; init; } = new();
    /// <summary>Where the product states come from and whether they are warm; null without a Studio source project.</summary>
    public InstructionProductStateStatus? ProductStates { get; init; }
}

public sealed class InstructionDetail
{
    public InstructionItem Item { get; init; } = new();
    public string? Content { get; init; }
    public bool ContentTruncated { get; init; }
    /// <summary>Newest first, at most <see cref="InstructionHistoryService.MaxEntriesPerPath"/> commits.</summary>
    public List<InstructionCommit> History { get; init; } = [];
    public InstructionHistoryStatus HistoryStatus { get; init; } = new();
}

public sealed record TeamMemberInstructionRead(InstructionItem Item, string Reason);

public sealed class TeamMemberInstructionsResponse
{
    public string TeamMemberId { get; init; } = "";
    public string Title { get; init; } = "";
    public List<InstructionItem> Owned { get; init; } = [];
    public List<TeamMemberInstructionRead> Reads { get; init; } = [];
    public InstructionHistoryStatus History { get; init; } = new();
}
