using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

public enum ProjectStageKind { Build, Test, Lint }

public sealed record ProjectStageResources(long MemoryBytes, int? MaxPerHost = null,
    long? MeasuredFloorBytes = null, int? PeakMarginPercent = null, string? MeasurementGroup = null);

public sealed record ProjectExecutionStage(string Id, ProjectStageKind Kind, string Command,
    ProjectStageResources? Resources = null, int? TimeoutSeconds = null)
{
    public IReadOnlyDictionary<string, string> Environment { get; init; } = TestEnvelope.EmptyEnvironment;
    /// <summary>Adjacent commands in the same full-gate phase may run concurrently.</summary>
    public string? ParallelGroup { get; init; }
}

public static class ProjectExecutionStagePolicy
{
    internal const long MiB = 1024L * 1024;
    private const long MaxMemory = 1024 * 1024 * MiB;
    private static readonly Regex Id = new(@"\A[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EnvironmentName = new(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Reserved = new(
        TestEnvelope.BuildEnvironment(TestEnvelope.EmptyEnvironment, "home", "temp", _ => null).Keys
            .Concat([TestEnvelope.CompilationId, "PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "NPM_CONFIG_CACHE",
                "NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH", "BASH_ENV", "ENV", "SystemRoot", "windir"]),
        StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> MergeEnvironment(
        IReadOnlyDictionary<string, string> project, ProjectExecutionStage? stage)
        => MergeEnvironment(project, stage?.Environment);

    /// <summary>The project environment with a stage's declared variables layered over it.</summary>
    public static IReadOnlyDictionary<string, string> MergeEnvironment(
        IReadOnlyDictionary<string, string> project, IReadOnlyDictionary<string, string>? stage)
    {
        if (stage is not { Count: > 0 } overrides) return project;
        var effective = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in project) effective[key] = value;
        foreach (var (key, value) in overrides)
        {
            effective.Remove(key);
            effective.Add(key, value);
        }
        return effective;
    }

    internal static long? ParseMemory(string? text)
    {
        var match = Regex.Match(text ?? "", @"\A([0-9]+)\s*(MiB|GiB)\z", RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var units))
            return null;
        return units * (match.Groups[2].Value == "GiB" ? 1024 * MiB : MiB);
    }

    public static IReadOnlyList<ProjectDefinitionIssue> Validate(IReadOnlyList<ProjectExecutionStage> stages,
        ProjectCommandSet commands)
    {
        var issues = new List<ProjectDefinitionIssue>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var bindings = new HashSet<(ProjectStageKind, string)>();
        for (var index = 0; index < stages.Count; index++)
        {
            var path = $"stages[{index}]";
            void Error(string field, string message) => issues.Add(new($"{path}.{field}", "stage-invalid", message));
            var stage = stages[index];
            if (stage is null)
            {
                Error("id", "A stage declaration must be a mapping.");
                continue;
            }

            if (stage.Id is null || !Id.IsMatch(stage.Id) || !ids.Add(stage.Id))
                Error("id", "Stage IDs must be unique and use up to 63 lowercase letters, digits or hyphens.");
            var declared = stage.Kind switch
            {
                ProjectStageKind.Build => commands.Build,
                ProjectStageKind.Test => commands.Test,
                ProjectStageKind.Lint => commands.Lint,
                _ => [],
            };
            if (string.IsNullOrWhiteSpace(stage.Command) || !bindings.Add((stage.Kind, stage.Command.Trim()))
                || declared.Count(command => string.Equals(command?.Trim(), stage.Command.Trim(), StringComparison.Ordinal)) != 1)
                Error("command", "Each stage must bind a distinct command from its declared command list.");
            if (stage.ParallelGroup is { } parallelGroup && !Id.IsMatch(parallelGroup))
                Error("parallelGroup", "Parallel groups must use the stage ID format.");
            if (stage.TimeoutSeconds is < 1 or > 43200)
                Error("timeoutSeconds", "Stage timeout must be between 1 and 43200 seconds.");
            if (stage.Resources is { } resources)
            {
                if (resources.MemoryBytes is < MiB or > MaxMemory || resources.MemoryBytes % MiB != 0)
                    Error("memory", "Memory must be a whole number of MiB or GiB between 1 MiB and 1 TiB.");
                if (resources.MaxPerHost is < 1 or > 64)
                    Error("maxPerHost", "The per-host stage cap must be between 1 and 64.");
                if (resources.MeasuredFloorBytes is { } floor && (floor < MiB || floor > resources.MemoryBytes || floor % MiB != 0)
                    || resources.PeakMarginPercent is < 0 or > 100
                    || resources.MeasuredFloorBytes.HasValue != resources.PeakMarginPercent.HasValue
                    || resources.MeasurementGroup is { } group && (resources.MeasuredFloorBytes is null || !Id.IsMatch(group)))
                    Error("measuredFloor", "Measurement requires a floor within the startup reservation and a margin from 0 to 100 percent. A group may use the stage ID format.");
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (stage.Environment is null)
                Error("environment", "Stage environment must be a mapping.");
            foreach (var (name, value) in stage.Environment ?? TestEnvelope.EmptyEnvironment)
                if (!EnvironmentName.IsMatch(name) || !names.Add(name) || TestEnvelope.IsCredential(name)
                    || Reserved.Contains(name) || HostListenerEnvironment.Carries(name)
                    || name.EndsWith("PRIVATE_KEY", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("TEST_ENVELOPE_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("AGENTSTUDIO_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("RUNNER_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("AGENT_HOST_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("LD_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase)
                    || value is null || value.Length > 4096 || value.Any(char.IsControl))
                    Error("environment", $"Stage environment entry '{name}' is invalid or reserved by the executor.");
        }
        return issues;
    }
}

public static partial class ProjectDefinitionReader
{
    private static IReadOnlyList<ProjectExecutionStage> ParseStages(IReadOnlyList<YamlLine> lines,
        List<ProjectDefinitionIssue> issues)
    {
        var headers = lines.Where(line => line.Indent == 0 && KeyValue(line.Text).Key == "stages").ToArray();
        if (headers.Length == 0) return [];
        var stages = new List<ProjectExecutionStage>();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        YamlLine? row = null;
        var inEnvironment = false;
        void Error(string field, string message, int line)
            => issues.Add(new($"stages[{stages.Count}].{field}", "stage-invalid", message, line));
        void Add()
        {
            if (row is null) return;
            var kind = fields.GetValueOrDefault("kind") switch
            {
                "build" => ProjectStageKind.Build,
                "test" => ProjectStageKind.Test,
                "lint" => ProjectStageKind.Lint,
                _ => (ProjectStageKind?)null,
            };
            if (kind is null) Error("kind", "Stage kind must be build, test or lint.", row.Number);
            int? Integer(string field)
            {
                if (!fields.TryGetValue(field, out var value)) return null;
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return number;
                Error(field, "Expected a whole number.", row.Number);
                return null;
            }
            long? Memory(string field)
            {
                if (!fields.TryGetValue(field, out var value)) return null;
                var parsed = ProjectExecutionStagePolicy.ParseMemory(value);
                if (parsed is null) Error(field, "Expected a whole number with a MiB or GiB unit.", row.Number);
                return parsed;
            }
            ProjectStageResources? resources = null;
            if (fields.Keys.Any(key => key is "memory" or "maxPerHost" or "measuredFloor" or "peakMarginPercent" or "measurementGroup"))
                resources = new(Memory("memory") ?? 0, Integer("maxPerHost"), Memory("measuredFloor"),
                    Integer("peakMarginPercent"), fields.GetValueOrDefault("measurementGroup"));
            stages.Add(new(fields.GetValueOrDefault("id") ?? "", kind ?? (ProjectStageKind)(-1),
                fields.GetValueOrDefault("command") ?? "", resources, Integer("timeoutSeconds"))
            {
                Environment = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase),
                ParallelGroup = fields.GetValueOrDefault("parallelGroup"),
            });
            fields.Clear();
            environment.Clear();
        }
        if (headers.Length > 1 || KeyValue(headers[0].Text).Value is not ("" or "[]"))
            Error("id", "Stages must be one sequence of mappings.", headers[0].Number);
        var body = Section(lines, "stages");
        if (KeyValue(headers[0].Text).Value == "[]" && body.Count > 0)
            Error("id", "An empty stage sequence cannot have entries.", headers[0].Number);
        foreach (var line in body)
        {
            var startsRow = line.Indent == 2 && line.Text.StartsWith("- ", StringComparison.Ordinal);
            if (startsRow)
            {
                Add();
                row = line;
                inEnvironment = false;
            }
            if (row is not null && inEnvironment && line.Indent == 6)
            {
                var (name, raw) = KeyValue(line.Text);
                if (raw.Length == 0 || !environment.TryAdd(name, Value(raw)))
                    Error("environment", "Stage environment entries need scalar values and unique names.", line.Number);
                continue;
            }
            inEnvironment = false;
            if (!startsRow && (row is null || line.Indent != 4))
            {
                Error("id", "Unexpected content in stage sequence.", line.Number);
                continue;
            }

            var (key, value) = KeyValue(startsRow ? line.Text[2..] : line.Text);
            if (key is not ("id" or "kind" or "command" or "memory" or "maxPerHost" or "timeoutSeconds"
                or "measuredFloor" or "peakMarginPercent" or "measurementGroup" or "environment" or "parallelGroup")
                || !fields.TryAdd(key, Value(value)))
                Error(key, $"Unsupported or duplicate stage field '{key}'.", line.Number);
            if (key == "environment")
            {
                inEnvironment = value.Length == 0;
                if (!inEnvironment)
                    Error(key, "Stage environment must be an indented mapping.", line.Number);
            }
        }
        Add();
        if (stages.Count == 0 && KeyValue(headers[0].Text).Value.Length == 0)
            Error("id", "Use an explicit empty stage sequence or declare at least one stage.", headers[0].Number);
        return stages;
    }
}
