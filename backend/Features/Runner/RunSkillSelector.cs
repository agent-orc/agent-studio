using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using System.Text.Json;
using AgentStudio.Dispatch;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

internal sealed partial class RunSkillSelector(DispatchStore? dispatch)
{
    private static readonly (string Id, string Folder)[] Sources =
    [
        ("studio/angular", "studio-angular"),
        ("studio/dotnet", "studio-dotnet"),
        ("studio/design", "studio-design"),
        ("studio/operator", "operator"),
        ("studio/task-api", "task-api"),
    ];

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
            task.CitedPaths.Concat(BriefPath().Matches(authoredPrompt).Select(match => match.Value.TrimEnd('.'))));
    }

    internal static RunSkillSelection Select(string taskKey, string mode, TouchForecastV1? forecast,
        IEnumerable<string> briefPaths)
    {
        var role = AgentRoleDescriptorJson.ReadBuiltIn<DeveloperRoleDescriptorV1>("developer");
        var paths = (forecast?.ForecastFiles ?? []).Concat(forecast?.CitedFiles ?? []).Concat(briefPaths)
            .Distinct(StringComparer.Ordinal).ToArray();
        var packages = new List<RunSkillPackage>();
        var candidates = new List<RunSkillCandidate>();
        foreach (var (id, folder) in Sources)
        {
            var metadata = ReadResource(folder, "skill.json");
            var sidecar = metadata is null ? null : SkillSidecarValidator.Parse(metadata);
            var text = ReadBundle(folder, sidecar);
            var package = new RunSkillPackage(id, text, sidecar?.Triggers.Modes ?? [],
                sidecar?.Triggers.AnyOf.SelectMany(selector => selector.Paths).ToArray() ?? []);
            if (sidecar?.GeneratedFrom == DesignReviewReferences.RulesPath)
                package = package with
                {
                    RuleVersion = DesignRulesRevision(),
                    RuleContent = ReadResource("DesignRules"),
                };
            packages.Add(package);
            var declaration = role.Skills?.SingleOrDefault(skill => skill.Id == id);
            var reason = Reason(role.Id, declaration, id, package, sidecar, mode, paths);
            candidates.Add(new(id, sidecar?.Version, text is null ? null : Digest(text),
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
            { RoleContent = JsonSerializer.Serialize(role, new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        return selection with { Receipt = selection.Receipt with { Candidates = MonolithTransitionAdapter.BudgetSkills(selection) } };
    }

    private static string Reason(string roleId, RoleSkillDeclaration? declaration, string id, RunSkillPackage package,
        SkillSidecarV1? sidecar, string mode, IReadOnlyList<string> paths)
    {
        if (declaration is null || sidecar is not null && !sidecar.Roles.Contains(roleId)) return "not-in-role";
        if (sidecar is null || string.IsNullOrWhiteSpace(package.Text) || sidecar.Id != id || sidecar.Kind != declaration.Kind)
            return RunSkillSelection.SourceMissing;
        if (mode is not ("coding" or "concept") || !package.Modes.Contains(mode)) return "excluded-mode";
        return MonolithTransitionAdapter.MatchesSkill(package, mode, paths) ? RunSkillSelection.Included : "excluded-trigger";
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
        if (!pin) bound.WriteDeliveryEvidence(TaskPaths.ResultsDir(task.FolderPath), "failed", RunSkillSelection.Overflow,
            bound.Receipt.Candidates.Where(entry => AiOperatorDecisionGateway.AdmitSkillContext(bound, [entry]) is not null).ToArray());
        return bound;
    }

    /// <summary>The skill packages this installation delivers, with each package's sidecar text (AGT-5076).</summary>
    internal static IReadOnlyList<SkillPackageSource> InstalledPackages() =>
        Sources.Select(source => new SkillPackageSource(source.Folder, ReadResource(source.Folder, "skill.json"))).ToArray();

    internal static RunSkillSelection? ReadPin(TaskInfo task) => RunSkillSelection.Read(PinPath(task.FolderPath, task.Mode));

    private static string? ReadBundle(string folder, SkillSidecarV1? sidecar)
    {
        var main = ReadResource(folder, "SKILL.md");
        if (main is null || sidecar is null) return main;
        var bundle = new StringBuilder(main);
        foreach (var path in sidecar.DeliveryFiles)
        {
            var reference = ReadResource(folder, path);
            if (reference is null) return null;
            bundle.Append("\n\n## ").Append(path).Append("\n\n").Append(reference);
        }
        return bundle.ToString();
    }

    internal static string? DesignRulesRevision()
    {
        var assembly = typeof(RunSkillSelector).Assembly;
        var revision = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "StudioDesignRuleRevision")?.Value;
        return revision is { Length: 40 } && revision.All(Uri.IsHexDigit) ? revision : null;
    }

    private static string? ReadResource(string package, string file) =>
        ReadResource($"{package}.{file.Replace('/', Path.DirectorySeparatorChar)}");

    internal static string? ReadResource(string name)
    {
        using var stream = typeof(RunSkillSelector).Assembly.GetManifestResourceStream($"RoleSkills.{name}");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
