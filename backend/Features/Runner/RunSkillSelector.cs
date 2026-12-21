using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using System.Text.Json;
using AgentStudio.Dispatch;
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
    Func<IReadOnlyList<InstalledSkillPackage>>? catalogue = null)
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
            catalogue?.Invoke(), pins?.Texts(task.ProjectName));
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
        var packages = new List<RunSkillPackage>();
        var candidates = new List<RunSkillCandidate>();
        var pinnedIds = new List<string>();
        foreach (var installed in (catalogue ?? InstalledPackages()).OrderBy(package => package.Sidecar?.Id, StringComparer.Ordinal))
        {
            if (installed.Sidecar is not { } sidecar || installed.Error == "duplicate-skill-id"
                || !sidecar.Roles.Contains(role.Id)) continue;
            var id = sidecar.Id;
            var declaration = role.Skills?.SingleOrDefault(skill => skill.Id == id);
            if (declaration is null) continue;
            var pin = pinned?.GetValueOrDefault(id);
            if (pin is not null) pinnedIds.Add(id);
            var text = pin is null ? installed.Bundle : pin.Text;
            var package = new RunSkillPackage(id, text, sidecar.Triggers.Modes,
                sidecar.Triggers.AnyOf.SelectMany(selector => selector.Paths).ToArray());
            // The build's design rule revision describes only the build's own design skill text.
            if (sidecar.GeneratedFrom == DesignReviewReferences.RulesPath && (pin is null || pin.Text == installed.Bundle))
                package = package with
                {
                    RuleVersion = DesignRulesRevision(),
                    RuleContent = SkillCatalogue.ReadDesignRules(),
                };
            packages.Add(package);
            var reason = Reason(declaration, package, sidecar, mode, paths);
            // A pin whose kept text is gone still names its version and digest beside source-missing.
            candidates.Add(new(id, pin?.Version ?? sidecar.Version, pin?.Digest ?? (text is null ? null : Digest(text)),
                text is null ? null : IntakeRunner.EstimateTokens(text.Length), reason));
        }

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
        return selection with { Receipt = selection.Receipt with { Candidates = MonolithTransitionAdapter.BudgetSkills(selection) } };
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

    internal static RunSkillSelection Bind(TaskInfo task, RunSkillSelection selection, string attemptId, bool pin = true)
    {
        var bound = selection with { Receipt = selection.Receipt with { AttemptId = attemptId } };
        if (pin)
        {
            var existing = ReadPin(task);
            if (existing is null)
                RunSkillSelection.WriteAtomic(PinPath(task.FolderPath, task.Mode), bound, overwrite: false);
            else if (existing.Receipt.SelectionId != bound.Receipt.SelectionId)
                throw new InvalidOperationException("Developer skill selection changed during admission. Retry the claim.");
        }
        bound.WriteReceipt(TaskPaths.ResultsDir(task.FolderPath));
        if (!pin)
            foreach (var refused in bound.Receipt.Candidates
                .Select(entry => (Entry: entry, Failure: AiOperatorDecisionGateway.AdmitSkillContext(bound, [entry])))
                .Where(pair => pair.Failure is not null).GroupBy(pair => pair.Failure!))
                bound.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", refused.Key,
                    refused.Select(pair => pair.Entry).ToArray());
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
