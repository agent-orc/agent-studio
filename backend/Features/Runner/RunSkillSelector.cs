using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using System.Text.Json;
using AgentStudio.Dispatch;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

/// <summary>
/// The role a selection reads: its id, revision, skill declarations and the frozen
/// descriptor content that carries the declared kinds into retries and delivery.
/// </summary>
internal sealed record RunSkillRole(string Id, string Revision, IReadOnlyList<RoleSkillDeclaration>? Skills, string Content)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static RunSkillRole Developer()
    {
        var role = AgentRoleDescriptorJson.ReadBuiltIn<DeveloperRoleDescriptorV1>("developer");
        return new(role.Id, role.Revision, role.Skills, JsonSerializer.Serialize(role, Json));
    }

    /// <summary>A team member's role. The content matches the role version its run records.</summary>
    internal static RunSkillRole TeamMember(TeamMemberActivationV1 activation) =>
        new(activation.RoleId ?? activation.Descriptor.Id, activation.DescriptorRevision, activation.Descriptor.Skills,
            JsonSerializer.Serialize(activation.Descriptor, Json));
}

/// <param name="catalogue">The installed packages; tests replace them to change a package text.</param>
internal sealed partial class RunSkillSelector(DispatchStore? dispatch, ProjectSkillPinService? pins = null,
    Func<IReadOnlyList<InstalledSkillPackage>>? catalogue = null, WorkspaceSkillStore? workspaceSkills = null)
{
    private static string PinPath(string folder, string mode) =>
        Path.Combine(folder, "intake", $"developer-skill-selection-{TaskModes.Normalize(mode)}.json");

    // Match path-shaped citations as whole tokens. Typed citations also carry
    // paths with spaces and root-level names.
    [GeneratedRegex(@"(?<![\w./\\:-])(?:[\w.-]+[/\\])+[\w.*-]*|(?<![\w./\\:-])[\w.-]+\.(?:cs|csproj)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex BriefPath();

    internal RunSkillSelection Prepare(TaskInfo task, string authoredPrompt)
    {
        var existing = ReadPin(task);
        if (existing is not null) return existing;
        var taskKey = string.IsNullOrWhiteSpace(task.TaskKey) ? task.Key ?? task.Id : task.TaskKey;
        var forecast = dispatch?.Read(task.ProjectName, taskKey);
        return Select(task.Key ?? taskKey, TaskModes.Normalize(task.Mode), forecast,
            task.CitedPaths.Concat(BriefPath().Matches(authoredPrompt).Select(match => match.Value.TrimEnd('.'))),
            catalogue?.Invoke() ?? workspaceSkills?.Catalogue(task), pins?.Texts(task.ProjectName));
    }

    /// <param name="pinned">AGT-5258: the project's pinned texts by skill id. A pinned skill
    /// delivers that text, version and digest instead of the package of the running build.</param>
    internal static RunSkillSelection Select(string taskKey, string mode, TouchForecastV1? forecast,
        IEnumerable<string> briefPaths, IReadOnlyList<InstalledSkillPackage>? catalogue = null,
        IReadOnlyDictionary<string, PinnedSkillText>? pinned = null) =>
        Select(RunSkillRole.Developer(), taskKey, mode, forecast,
            (forecast?.ForecastFiles ?? []).Concat(forecast?.CitedFiles ?? []).Concat(briefPaths), catalogue, pinned);

    /// <summary>
    /// Selection for a run outside a card, such as a team member session. Null paths match
    /// on role and mode alone; named paths also apply the path triggers. Project pins apply
    /// only to card selections.
    /// </summary>
    internal static RunSkillSelection Select(RunSkillRole role, string runKey, string mode,
        IEnumerable<string>? paths, IReadOnlyList<InstalledSkillPackage>? catalogue = null) =>
        Select(role, runKey, mode, null, paths, catalogue, null);

    private static RunSkillSelection Select(RunSkillRole role, string taskKey, string mode, TouchForecastV1? forecast,
        IEnumerable<string>? runPaths, IReadOnlyList<InstalledSkillPackage>? catalogue,
        IReadOnlyDictionary<string, PinnedSkillText>? pinned)
    {
        var paths = runPaths?.Distinct(StringComparer.Ordinal).ToArray();
        var eligible = (catalogue ?? InstalledPackages())
            .Where(package => package.Sidecar is not null && !SkillCatalogue.IsRejected(package))
            .Where(package => package.Replacing is not { } target || pinned?.ContainsKey(target) != true)
            .OrderBy(package => package.Sidecar!.Id, StringComparer.Ordinal).ToArray();
        var installed = SkillReleases.ApplyRequirements(eligible, pinned);
        // AGT-5259: a workspace package that replaces a product skill fills the role's
        // declaration of that id. The product package stays available to requirements.
        var replaced = installed.Select(package => package.Replacing is { } id
            && package.ReleaseStatus is null or "released" && package.Sidecar!.Roles.Contains(role.Id) ? id : null)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var packages = new List<RunSkillPackage>();
        var candidates = new List<RunSkillCandidate>();
        var pinnedIds = new List<string>();
        foreach (var package in installed)
        {
            var sidecar = package.Sidecar!;
            if (!sidecar.Roles.Contains(role.Id) || replaced.Contains(sidecar.Id)) continue;
            var declaration = role.Skills?.FirstOrDefault(skill => skill.Id == sidecar.Id)
                ?? role.Skills?.FirstOrDefault(skill => skill.Id == package.Replacing);
            if (declaration is null) continue;
            var pin = pinned?.GetValueOrDefault(sidecar.Id);
            if (pin is not null) pinnedIds.Add(sidecar.Id);
            var (frozen, candidate) = Freeze(package, installed, "", pin);
            packages.Add(frozen);
            candidates.Add(candidate with { Reason = Omission(package, pin) ?? Reason(declaration, frozen, sidecar, mode, paths) });
        }

        // Required skills need no role declaration. Freeze the whole closure so
        // a delivery extension can bring a requirement along; requirement
        // expansion below marks the ones an included skill needs.
        var pending = new Queue<RunSkillPackage>(packages);
        while (pending.TryDequeue(out var dependent))
        {
            foreach (var id in dependent.Requires ?? [])
            {
                if (packages.Any(package => package.SkillId == id)
                    || installed.FirstOrDefault(package => package.Sidecar!.Id == id
                        && package.Sidecar.Roles.Contains(role.Id)) is not { } required) continue;
                var pin = pinned?.GetValueOrDefault(id);
                if (pin is not null) pinnedIds.Add(id);
                var (frozen, candidate) = Freeze(required, installed,
                    Omission(required, pin) ?? RunSkillSelection.ExcludedDependency, pin);
                packages.Add(frozen);
                candidates.Add(candidate);
                pending.Enqueue(frozen);
            }
        }
        packages.Sort((left, right) => string.CompareOrdinal(left.SkillId, right.SkillId));
        candidates.Sort((left, right) => string.CompareOrdinal(left.SkillId, right.SkillId));

        // Old forecasts have no independent ID. These immutable forecast facts
        // identify the exact dispatcher snapshot without including its deliveries.
        var forecastId = forecast is null ? null : Digest(System.Text.Json.JsonSerializer.Serialize(new
        {
            taskKey, forecast.IndexRevision, forecast.PromptRevision, forecast.ComputedAt,
            forecast.IntegrationTip, forecast.Confidence, forecast.ForecastFiles, forecast.CitedFiles,
        }));
        var selection = new RunSkillSelection(new(Guid.NewGuid().ToString("N"), taskKey, "", mode, role.Id, role.Revision,
            forecastId, forecast?.IntegrationTip, forecast?.Confidence, 1, candidates), packages)
            {
                RoleContent = role.Content,
                PinnedSkillIds = pinnedIds,
            };
        selection = selection with { Receipt = selection.Receipt with { Candidates = MonolithTransitionAdapter.RequireSkills(selection) } };
        return selection with { Receipt = selection.Receipt with { Candidates = MonolithTransitionAdapter.BudgetSkills(selection) } };
    }

    private static string? Omission(InstalledSkillPackage package, PinnedSkillText? pin) =>
        pin is null && package.ReleaseStatus is "paused" or "candidate" ? package.ReleaseStatus : null;

    private static (RunSkillPackage Package, RunSkillCandidate Candidate) Freeze(InstalledSkillPackage installed,
        IReadOnlyList<InstalledSkillPackage> catalogue, string reason, PinnedSkillText? pin = null)
    {
        var sidecar = installed.Sidecar!;
        var text = pin is null ? installed.Bundle : pin.Text;
        if (Omission(installed, pin) is not null) text = null;
        var package = new RunSkillPackage(sidecar.Id, text, sidecar.Triggers.Modes,
            sidecar.Triggers.AnyOf.SelectMany(selector => selector.Paths).ToArray())
        {
            Requires = sidecar.RequiredSkills.Select(requirement => requirement.Id).ToArray(),
            ConflictsWith = SkillCatalogue.ConflictsOf(catalogue, sidecar.Id),
            Replaces = installed.Replacing,
        };
        // The build's design rule revision describes only the build's own design skill text.
        if (sidecar.GeneratedFrom == DesignReviewReferences.RulesPath && text is not null
            && text == SkillCatalogue.Installed.FirstOrDefault(item => item.Sidecar?.Id == sidecar.Id)?.Bundle)
            package = package with
            {
                RuleVersion = DesignRulesRevision(),
                RuleContent = SkillCatalogue.ReadDesignRules(),
            };
        // A pin whose kept text is gone still names its version and digest beside source-missing.
        return (package, new(sidecar.Id, pin?.Version ?? sidecar.Version, pin?.Digest ?? (text is null ? null : Digest(text)),
            text is null ? null : IntakeRunner.EstimateTokens(text.Length), reason));
    }

    private static string Reason(RoleSkillDeclaration declaration, RunSkillPackage package,
        SkillSidecarV1 sidecar, string mode, IReadOnlyList<string>? paths)
    {
        if (string.IsNullOrWhiteSpace(package.Text) || sidecar.Kind != declaration.Kind)
            return RunSkillSelection.SourceMissing;
        if (mode is not ("coding" or "concept") || !package.Modes.Contains(mode)) return "excluded-mode";
        return paths is null || MonolithTransitionAdapter.MatchesSkill(package, mode, paths)
            ? RunSkillSelection.Included : "excluded-trigger";
    }

    /// <summary>
    /// Binds the selection to an attempt and writes its receipt. An admitted
    /// selection is pinned; a refused one records failed delivery evidence for
    /// the skills that caused <paramref name="failure"/>.
    /// </summary>
    internal static RunSkillSelection Bind(TaskInfo task, RunSkillSelection selection, string attemptId,
        RunSkillAdmissionFailure? failure = null)
    {
        var bound = selection with { Receipt = selection.Receipt with { AttemptId = attemptId } };
        var pin = failure is null;
        if (pin)
        {
            var existing = ReadPin(task);
            if (existing is null)
                RunSkillSelection.WriteAtomic(PinPath(task.FolderPath, task.Mode), bound, overwrite: false);
            else if (existing.Receipt.SelectionId != bound.Receipt.SelectionId)
                throw new InvalidOperationException("Developer skill selection changed during admission. Retry the claim.");
        }
        bound.WriteReceipt(TaskPaths.ResultsDir(task.FolderPath));
        if (failure is not null)
            bound.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", failure.Code, failure.Skills);
        return bound;
    }

    internal static IReadOnlyList<InstalledSkillPackage> InstalledPackages() => SkillCatalogue.Installed;

    internal static RunSkillSelection? ReadPin(TaskInfo task) => RunSkillSelection.Read(PinPath(task.FolderPath, task.Mode));

    internal static string? DesignRulesRevision()
    {
        var assembly = typeof(RunSkillSelector).Assembly;
        var revision = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "StudioDesignRuleRevision")?.Value;
        return revision is { Length: 40 } && revision.All(Uri.IsHexDigit) ? revision : null;
    }

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
