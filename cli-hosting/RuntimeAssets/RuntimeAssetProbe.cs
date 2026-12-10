using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting.RuntimeAssets;

public sealed record RuntimeAssetProbeRequest(string Fixture, bool Project, bool Review, bool Quality);
public sealed record RuntimeAssetProbeResult(bool Compatible, string? Detail)
{
    public bool ProjectCheckedStrictly { get; init; }
    public bool ProjectDefinitionIncompatible { get; init; }
}

/// <summary>Runs production readers over a private fixture without starting a service or executing project commands.</summary>
public static class RuntimeAssetProbe
{
    public const string Flag = "--runtime-asset-probe";
    public const string LegacyFlag = "--runtime-asset-assembly-probe";

    public static bool TryRun(string[] args, Assembly host, out int exitCode)
    {
        exitCode = 0;
        if (args is not ([Flag, _] or [LegacyFlag, _, _])) return false;
        try
        {
            var request = JsonSerializer.Deserialize<RuntimeAssetProbeRequest>(File.ReadAllText(args[1]))
                ?? throw new InvalidDataException("Runtime asset probe request is empty.");
            var reader = args.Length == 2 ? host
                : new ReleaseLoadContext(args[2]).LoadFromAssemblyPath(args[2]);
            var result = Check(request, reader);
            Console.WriteLine(JsonSerializer.Serialize(result));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or TypeLoadException or BadImageFormatException
            or MissingMemberException or FileLoadException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Runtime asset probe unavailable: {ex.Message}");
            exitCode = 2;
        }
        return true;
    }

    public static RuntimeAssetProbeResult Check(RuntimeAssetProbeRequest request, Assembly reader)
    {
        var path = RuntimeAssetTree.Definition;
        var projectChecked = false;
        try
        {
            if (request.Project && File.Exists(Path.Combine(request.Fixture, path)))
            {
                var issues = ReadProjectIssues(request.Fixture, reader);
                if (issues.Length > 0)
                    return new(false, ProjectDefinitionIssueText.RefusalReason(issues))
                    {
                        ProjectCheckedStrictly = true,
                        ProjectDefinitionIncompatible = issues.Any(ProjectDefinitionIssueText.IsCompatibilityIssue),
                    };
                projectChecked = true;
            }

            path = RuntimeAssetContracts.ReviewPath;
            if (request.Review && File.Exists(Path.Combine(request.Fixture, path)))
                CheckReview(request.Fixture, reader);

            path = RuntimeAssetContracts.QualityPath;
            if (request.Quality)
                Invoke(RequiredType(reader, "AgentStudio.Pipeline.QualityAnalysisPolicy"), "Resolve",
                    request.Fixture, new[] { "backend/RuntimeAssetFixture.cs" });
            return new(true, null) { ProjectCheckedStrictly = projectChecked };
        }
        catch (TargetInvocationException ex) when (ex.InnerException is JsonException
            or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            return new(false, $"{path}: {ex.InnerException!.Message}");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return new(false, $"{path}: {ex.Message}");
        }
    }

    private static ProjectDefinitionIssue[] ReadProjectIssues(string root, Assembly reader)
    {
        var contracts = reader.GetName().Name == typeof(ProjectDefinitionReader).Assembly.GetName().Name
            ? reader : (AssemblyLoadContext.GetLoadContext(reader) ?? AssemblyLoadContext.Default)
                .LoadFromAssemblyName(typeof(ProjectDefinitionReader).Assembly.GetName());
        var type = RequiredType(contracts, typeof(ProjectDefinitionReader).FullName!);
        // Historical releases also expose the strict authoring parser, even
        // when their workspace reader treats unknown fields as warnings.
        var parse = type.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .SingleOrDefault(method => method.Name == "Parse" && method.GetParameters() is [_, var workspace, ..]
                && workspace.ParameterType == typeof(string))
            ?? throw new MissingMethodException(type.FullName, "Parse(string, string, ...)");
        var yaml = File.ReadAllText(Path.Combine(root, ProjectPreparationPaths.Definition));
        var result = parse.Invoke(null, WithDefaults(parse, yaml, root))!;
        if (Property(result, "IsValid") is true) return [];
        var parsed = Property(result, "Parsed");
        var schemaVersion = parsed is null ? null : Property(parsed, "SchemaVersion") as int?;
        var issues = ((IEnumerable)Property(result, "Issues")!).Cast<object>()
            .Select(issue => new ProjectDefinitionIssue(
                (string)Property(issue, "Path")!, (string)Property(issue, "Code")!,
                (string)Property(issue, "Message")!, (int?)Property(issue, "Line")))
            .Select(issue => issue is { Path: "schemaVersion", Code: "unsupported-version" } && schemaVersion > 0
                ? issue with { Code = ProjectDefinitionIssueText.RequiresPlatform }
                : issue)
            .ToArray();
        return issues.Length > 0 ? issues
            : throw new InvalidDataException("The released project reader supplied no reason for its refusal.");
    }

    private static void CheckReview(string root, Assembly reader)
    {
        var planner = RequiredGateType(reader, "VerifyCommandPlanner");
        var declared = Invoke(planner, "Plan", root, null)!;
        if (Property(declared, "Source") as string != "project.yml")
            throw new InvalidDataException("The reader could not plan from the declared project definition.");
        var apply = RequiredGateType(reader, "ReviewBaseChecks")
            .GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("ReviewBaseChecks.Apply");
        var planType = apply.GetParameters()[2].ParameterType;
        var commandsType = planType.GetProperty("Commands")!.PropertyType.GetGenericArguments()[0];
        var auditType = RequiredGateType(reader, "TestSelectionAudit");
        var selection = Activator.CreateInstance(planType, Array.CreateInstance(commandsType, 0),
            Activator.CreateInstance(auditType));
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, RuntimeAssetContracts.ReviewPath)));
        var rows = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("checks", out var checks)
                ? checks : default;

        // The synthetic .NET path makes the legacy production selector open the policy.
        apply.Invoke(null, WithDefaults(apply, root, declared, selection, new[] { "backend/RuntimeAssetFixture.cs" }));
        if (rows.ValueKind != JsonValueKind.Array) return;
        var expected = rows.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object)
            .SelectMany(row => row.EnumerateObject())
            .Where(property => property.Name.Equals("requiredClasses", StringComparison.OrdinalIgnoreCase))
            .SelectMany(property => property.Value.EnumerateArray())
            .Select(value => value.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (expected.Count == 0) return;

        // An unfiltered plan must freeze every mandatory class into a proof obligation.
        var result = apply.Invoke(null, WithDefaults(apply, root, declared, selection, null))!;
        var observed = ((IEnumerable)Property(result, "Commands")!).Cast<object>()
            .Select(command => Property(command, "RequiredTests")).OfType<object>()
            .SelectMany(proof => (IEnumerable<string>)Property(proof, "Classes")!).ToHashSet(StringComparer.Ordinal);
        if (!expected.SetEquals(observed))
            throw new InvalidDataException("The reader did not preserve requiredClasses as test receipt obligations.");
    }

    // Readers may add optional parameters; pass their declared defaults.
    private static object?[] WithDefaults(MethodInfo method, params object?[] leading)
        => method.GetParameters().Select((parameter, index) => index < leading.Length ? leading[index]
            : parameter.HasDefaultValue ? parameter.DefaultValue
            : throw new MissingMethodException($"{method.Name} requires parameter {parameter.Name}.")).ToArray();

    private static object? Property(object value, string name) => value.GetType().GetProperty(name)?.GetValue(value);

    private static Type RequiredType(Assembly assembly, string name) => assembly.GetType(name, throwOnError: true)!;

    // The legacy probe can load a release built before the Gates namespace existed.
    private static Type RequiredGateType(Assembly assembly, string name) =>
        assembly.GetType($"AgentStudio.Gates.{name}") ?? RequiredType(assembly, $"AgentStudio.Pipeline.{name}");

    private static object? Invoke(Type owner, string method, params object?[] args)
        => (owner.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .SingleOrDefault(candidate => candidate.Name == method && candidate.GetParameters().Length == args.Length)
            ?? throw new MissingMethodException(owner.FullName, method)).Invoke(null, args);

    private sealed class ReleaseLoadContext(string entry) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(entry);

        protected override Assembly? Load(AssemblyName name)
        {
            if (_resolver.ResolveAssemblyToPath(name) is { } path) return LoadFromAssemblyPath(path);
            var besideEntry = Path.Combine(Path.GetDirectoryName(entry)!, name.Name + ".dll");
            if (File.Exists(besideEntry)) return LoadFromAssemblyPath(besideEntry);
            // Never fill a missing released application dependency from the verifier.
            if (name.Name == typeof(ProjectDefinitionReader).Assembly.GetName().Name
                || name.Name?.StartsWith("AgentStudio.", StringComparison.Ordinal) == true
                || name.Name is "Orchestration.Decisions" or "Operations.Contracts")
                throw new FileNotFoundException($"The release artifact is missing {name.Name}.");
            return null;
        }
    }
}
