using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
        foreach (var (package, sidecar) in ReadPackages())
        {
            var id = package.SkillId;
            var text = package.Text;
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
        return new(new(Guid.NewGuid().ToString("N"), taskKey, "", mode, role.Id, role.Revision,
            forecastId, forecast?.IntegrationTip, forecast?.Confidence, 1, MonolithTransitionAdapter.BudgetSkills(candidates)), packages)
        {
            RoleDescriptor = JsonSerializer.Serialize(role, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        };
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
        return bound;
    }

    internal static RunSkillSelection? ReadPin(TaskInfo task) => RunSkillSelection.Read(PinPath(task.FolderPath, task.Mode));

    internal static bool IsPackagedSkillPath(string path) =>
        Sources.Any(source => path == $".agents/skills/{source.Folder}/SKILL.md");

    internal static IEnumerable<(RunSkillPackage Package, SkillSidecarV1? Sidecar)> ReadPackages()
    {
        foreach (var (id, folder) in Sources)
        {
            var prefix = $"RoleSkills.{folder}.";
            var metadata = ReadResource(prefix + "skill.json");
            var sidecar = metadata is null ? null : SkillSidecarValidator.Parse(metadata);
            var text = ReadResource(prefix + "SKILL.md");
            if (text is not null && sidecar is not null)
                text = AppendDeliveryFiles(text, sidecar.DeliveryFiles, path => ReadResource(prefix + path));

            var package = new RunSkillPackage(id, text, sidecar?.Triggers.Modes ?? [],
                sidecar?.Triggers.AnyOf.SelectMany(selector => selector.Paths).ToArray() ?? [])
            {
                RuleSource = sidecar?.GeneratedFrom == DesignReviewReferences.RulesPath ? ReadDesignRuleSource() : null,
            };
            yield return (package, sidecar);
        }
    }

    internal static string? AppendDeliveryFiles(string text, IReadOnlyList<string> files, Func<string, string?> read)
    {
        var delivered = new StringBuilder(text);
        foreach (var file in files)
        {
            if (read(file) is not { } content) return null;
            delivered.Append("\n\n## Skill reference: ").Append(file).Append("\n\n").Append(content);
        }
        return delivered.ToString();
    }

    private static RunSkillRuleSource? ReadDesignRuleSource()
    {
        var commit = typeof(RunSkillSelector).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "StudioDesignRuleCommit")?.Value;
        return commit is not null && ReadResource("RoleSkills.DesignRules") is { } text
            ? new(DesignReviewReferences.RulesPath, commit, text) : null;
    }

    private static string? ReadResource(string resource)
    {
        var assembly = typeof(RunSkillSelector).Assembly;
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? assembly.GetManifestResourceStream(resource.Replace('/', '\\'));
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static string ContentVersion(string text) => "sha256:" + Digest(text);

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
