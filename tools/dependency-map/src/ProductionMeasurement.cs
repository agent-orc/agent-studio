// AGT-4752 backend dependency map.
//
// Rebuilds the backend compilation from the compiler inputs that MSBuild
// resolved (docs/backend-cut-plan/analysis/run.sh), binds every name with the Roslyn semantic
// model and attributes each reference to the area that declares the target
// symbol. An area is backend/Features/<Area>, backend/Shared or backend/Host.
//
// Usage:
//   dotnet run --project tools/dependency-map/src -c Release -- measure-production
//     --inputs <backend-inputs.json> --project-dir <repo>/backend
//                            --repo <repo> --out <dir> [--generators] [--threads N]
//
// Output (all CSV with a header row, UTF-8, LF):
//   files.csv          one row per source file: area, physical and code lines, declared types
//   types.csv          one row per declared named type: shape facts used by the cut planner
//   refs-by-file.csv   cross-area references aggregated by source file x target symbol x kind, with the first line
//   type-edges.csv     top-level type to top-level type references, including those inside one area
//   di.csv             service registrations (Add*/TryAdd* from Microsoft.Extensions.DependencyInjection)
//   resolves.csv       service-locator reads (GetService/GetRequiredService/GetServices/Keyed variants)
//   endpoints.csv      minimal-API route wiring (Map*/MapGroup/MapHub) with handler symbol
//   modules.csv        calls to source-defined Add*/Map*/Use* extension methods (feature modules)
//   diagnostics.csv    compiler errors by id, so the binding quality is visible
//   summary.json       totals, binding quality and timings
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace AgentStudio.DependencyMap.Production;

internal static class ProductionMeasurement
{
    public static int Run(string[] args)
    {
        var options = Options.Parse(args);
        var clock = Stopwatch.StartNew();
        var timings = new Dictionary<string, double>();

        var inputs = CompilerInputs.Load(options.InputsPath);
        var projectDir = Path.GetFullPath(options.ProjectDir);
        var repo = Path.GetFullPath(options.RepoRoot);

        var parseOptions = new CSharpParseOptions(
                inputs.LanguageVersion,
                DocumentationMode.None,
                SourceCodeKind.Regular,
                inputs.PreprocessorSymbols)
            .WithFeatures(inputs.Features);

        var trees = new ConcurrentBag<SyntaxTree>();
        Parallel.ForEach(inputs.CompileFiles, new ParallelOptions { MaxDegreeOfParallelism = options.Threads }, path =>
        {
            var text = File.ReadAllText(path);
            trees.Add(CSharpSyntaxTree.ParseText(text, parseOptions, path, Encoding.UTF8));
        });
        var orderedTrees = trees.OrderBy(t => t.FilePath, StringComparer.Ordinal).ToList();
        timings["parse"] = clock.Elapsed.TotalSeconds;

        var references = inputs.ReferencePaths
            .Select(r => (MetadataReference)MetadataReference.CreateFromFile(
                r.Path, new MetadataReferenceProperties(aliases: r.Aliases)))
            .ToList();

        var compilationOptions = new CSharpCompilationOptions(
                OutputKind.ConsoleApplication,
                nullableContextOptions: inputs.Nullable,
                allowUnsafe: inputs.AllowUnsafe,
                concurrentBuild: true)
            .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default);

        Compilation compilation = CSharpCompilation.Create(
            inputs.AssemblyName, orderedTrees, references, compilationOptions);

        var generatedTrees = new HashSet<SyntaxTree>();
        if (options.RunGenerators)
        {
            compilation = SourceGenerators.Run(compilation, inputs.AnalyzerPaths, parseOptions, generatedTrees);
        }
        timings["compilation"] = clock.Elapsed.TotalSeconds;

        // Area of every hand-written tree. Generated trees carry no area: their
        // references are produced from hand-written call sites that are walked anyway.
        var areaOfTree = new Dictionary<SyntaxTree, string>();
        var relPathOfTree = new Dictionary<SyntaxTree, string>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (generatedTrees.Contains(tree)) continue;
            var area = Areas.Of(tree.FilePath, projectDir);
            areaOfTree[tree] = area;
            relPathOfTree[tree] = Path.GetRelativePath(repo, tree.FilePath).Replace('\\', '/');
        }

        var diagnostics = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        timings["diagnostics"] = clock.Elapsed.TotalSeconds;

        var collector = new Collector(compilation, areaOfTree, relPathOfTree);
        Parallel.ForEach(areaOfTree.Keys, new ParallelOptions { MaxDegreeOfParallelism = options.Threads }, collector.Walk);
        timings["walk"] = clock.Elapsed.TotalSeconds;

        Directory.CreateDirectory(options.OutDir);
        Output.WriteFiles(options.OutDir, collector, areaOfTree, relPathOfTree);
        Output.WriteTypes(options.OutDir, collector);
        Output.WriteReferences(options.OutDir, collector);
        Output.WriteTypeEdges(options.OutDir, collector);
        Output.WriteDi(options.OutDir, collector);
        Output.WriteEndpoints(options.OutDir, collector);
        Output.WriteDiagnostics(options.OutDir, diagnostics, areaOfTree);
        timings["write"] = clock.Elapsed.TotalSeconds;

        var consumerSummary = new Dictionary<string, object?>();
        foreach (var (name, consumerInputsPath) in options.Consumers)
        {
            consumerSummary[name] = Consumers.Analyze(name, consumerInputsPath, compilation, areaOfTree, relPathOfTree,
                repo, options);
        }
        timings["consumers"] = clock.Elapsed.TotalSeconds;

        var summary = new Dictionary<string, object?>
        {
            ["consumers"] = consumerSummary,
            ["assembly"] = inputs.AssemblyName,
            ["languageVersion"] = inputs.LanguageVersion.ToDisplayString(),
            ["sourceFiles"] = areaOfTree.Count,
            ["generatedFiles"] = generatedTrees.Count,
            ["generatorsRun"] = options.RunGenerators,
            ["metadataReferences"] = references.Count,
            ["compilerErrors"] = diagnostics.Count,
            ["namesVisited"] = collector.NamesVisited,
            ["namesBoundToSymbol"] = collector.NamesBound,
            ["namesBoundToCandidate"] = collector.NamesCandidate,
            ["namesUnbound"] = collector.NamesUnbound,
            ["referencesToSourceSymbols"] = collector.SourceReferences,
            ["crossAreaReferences"] = collector.CrossAreaReferences,
            ["timingsSeconds"] = timings,
        };
        File.WriteAllText(Path.Combine(options.OutDir, "summary.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return 0;
    }
}

internal sealed record Options(
    string InputsPath, string ProjectDir, string RepoRoot, string OutDir, bool RunGenerators, int Threads,
    IReadOnlyList<(string Name, string InputsPath)> Consumers)
{
    public static Options Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            var key = args[i][2..];
            var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
            map[key] = value;
        }
        string Required(string key) => map.TryGetValue(key, out var v) ? v : throw new ArgumentException($"--{key} is required");
        return new Options(
            Required("inputs"), Required("project-dir"), Required("repo"), Required("out"),
            map.ContainsKey("generators"),
            map.TryGetValue("threads", out var t) ? int.Parse(t, CultureInfo.InvariantCulture) : Math.Min(8, Environment.ProcessorCount),
            map.TryGetValue("consumers", out var c)
                ? c.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('=', 2)).Select(x => (x[0], x[1])).ToList()
                : []);
    }
}

internal sealed record ReferencePath(string Path, System.Collections.Immutable.ImmutableArray<string> Aliases);

/// <summary>The subset of MSBuild items and properties the C# compiler receives.</summary>
internal sealed class CompilerInputs
{
    public required string AssemblyName { get; init; }
    public string ProjectAssemblyName { get; init; } = "";
    public required List<string> CompileFiles { get; init; }
    public required List<ReferencePath> ReferencePaths { get; init; }
    public required List<string> AnalyzerPaths { get; init; }
    public required string[] PreprocessorSymbols { get; init; }
    public required LanguageVersion LanguageVersion { get; init; }
    public required NullableContextOptions Nullable { get; init; }
    public required bool AllowUnsafe { get; init; }
    public required Dictionary<string, string> Features { get; init; }

    public static CompilerInputs Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var props = doc.RootElement.GetProperty("Properties");
        var items = doc.RootElement.GetProperty("Items");
        string Prop(string name) => props.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
        IEnumerable<JsonElement> Items(string name) =>
            items.TryGetProperty(name, out var v) ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();
        string Meta(JsonElement item, string name) =>
            item.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

        var compile = Items("Compile").Select(i => Meta(i, "FullPath")).Where(File.Exists).Distinct().ToList();

        // GlobalUsings.g.cs is written by the GenerateGlobalUsings target, which the
        // reference-only MSBuild run does not execute; rebuild it from the Using items.
        var globalUsings = compile.FirstOrDefault(f => f.EndsWith(".GlobalUsings.g.cs", StringComparison.Ordinal));
        var expectedGlobalUsings = Items("Compile").Select(i => Meta(i, "FullPath"))
            .FirstOrDefault(f => f.EndsWith(".GlobalUsings.g.cs", StringComparison.Ordinal));
        if (globalUsings is null && expectedGlobalUsings is not null)
        {
            var generatedDir = Path.Combine(Path.GetTempPath(), "agt4752-depmap");
            Directory.CreateDirectory(generatedDir);
            var file = Path.Combine(generatedDir, Path.GetFileName(expectedGlobalUsings));
            var sb = new StringBuilder("// <auto-generated/>\n");
            foreach (var u in Items("Using"))
            {
                var name = Meta(u, "Identity");
                var alias = Meta(u, "Alias");
                var isStatic = string.Equals(Meta(u, "Static"), "true", StringComparison.OrdinalIgnoreCase);
                sb.Append("global using ");
                if (isStatic) sb.Append("static ");
                if (alias.Length > 0) sb.Append(alias).Append(" = ");
                sb.Append("global::").Append(name).Append(";\n");
            }
            File.WriteAllText(file, sb.ToString());
            compile.Add(file);
        }

        // The AssemblyInfo file carrying [InternalsVisibleTo] is also written by a build target; rebuild it
        // so consumer projects (tests) bind internal members the way the real build does.
        var friends = Items("InternalsVisibleTo").Select(i => Meta(i, "Identity")).Where(n => n.Length > 0).ToList();
        if (friends.Count > 0 && !compile.Any(f => f.EndsWith(".AssemblyInfo.cs", StringComparison.Ordinal)))
        {
            var generatedDir = Path.Combine(Path.GetTempPath(), "agt4752-depmap");
            Directory.CreateDirectory(generatedDir);
            var file = Path.Combine(generatedDir, Path.GetFileNameWithoutExtension(path) + ".InternalsVisibleTo.g.cs");
            File.WriteAllText(file, "// <auto-generated/>\n" + string.Concat(friends.Select(n =>
                $"[assembly: global::System.Runtime.CompilerServices.InternalsVisibleTo(\"{n}\")]\n")));
            compile.Add(file);
        }

        var langVersion = LanguageVersion.Default;
        if (!LanguageVersionFacts.TryParse(Prop("LangVersion"), out langVersion)) langVersion = LanguageVersion.Preview;

        var features = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Prop("Features").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            features[kv[0]] = kv.Length > 1 ? kv[1] : "true";
        }
        var interceptors = string.Join(';', new[] { Prop("InterceptorsNamespaces"), Prop("InterceptorsPreviewNamespaces") }
            .SelectMany(s => s.Split(';', StringSplitOptions.RemoveEmptyEntries)).Distinct());
        if (interceptors.Length > 0) features["InterceptorsNamespaces"] = interceptors;

        return new CompilerInputs
        {
            AssemblyName = "OrchestratorApi",
            ProjectAssemblyName = Prop("AssemblyName"),
            CompileFiles = compile,
            ReferencePaths = Items("ReferencePathWithRefAssemblies")
                .Select(i => new ReferencePath(
                    Meta(i, "FullPath"),
                    Meta(i, "Aliases").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(a => a != "global").ToImmutableArrayOrEmpty()))
                .Where(r => File.Exists(r.Path))
                .ToList(),
            AnalyzerPaths = Items("Analyzer").Select(i => Meta(i, "FullPath")).Where(File.Exists).ToList(),
            PreprocessorSymbols = Prop("DefineConstants").Split(';', StringSplitOptions.RemoveEmptyEntries),
            LanguageVersion = langVersion,
            Nullable = Prop("Nullable").ToLowerInvariant() switch
            {
                "enable" => NullableContextOptions.Enable,
                "warnings" => NullableContextOptions.Warnings,
                "annotations" => NullableContextOptions.Annotations,
                _ => NullableContextOptions.Disable,
            },
            AllowUnsafe = string.Equals(Prop("AllowUnsafeBlocks"), "true", StringComparison.OrdinalIgnoreCase),
            Features = features,
        };
    }
}

internal static class EnumerableExtensions
{
    public static System.Collections.Immutable.ImmutableArray<string> ToImmutableArrayOrEmpty(this IEnumerable<string> values)
    {
        var list = values.ToList();
        return list.Count == 0
            ? System.Collections.Immutable.ImmutableArray<string>.Empty
            : System.Collections.Immutable.ImmutableArray.CreateRange(list);
    }
}

internal static class Areas
{
    /// <summary>backend/Features/&lt;Area&gt;/**, backend/Shared/**, backend/Host/**; anything else is a pseudo-area.</summary>
    public static string Of(string fullPath, string projectDir)
    {
        var rel = Path.GetRelativePath(projectDir, fullPath).Replace('\\', '/');
        if (rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel))
            return rel.Contains("/tmp/", StringComparison.Ordinal) || fullPath.Contains("agt4752-depmap", StringComparison.Ordinal)
                ? "(generated)"
                : "(linked)";
        var parts = rel.Split('/');
        if (parts[0] == "obj") return "(generated)";
        if (parts[0] == "Features" && parts.Length > 2) return parts[1];
        if (parts[0] == "Host") return "Host";
        if (parts[0] == "Shared") return "Shared";
        return "(root)";
    }
}

/// <summary>
/// Projects that reference the backend (test projects, tools). Each is compiled against the in-memory
/// backend compilation, so a reference into the backend resolves to a source symbol with an area.
/// </summary>
internal static class Consumers
{
    public static object Analyze(string name, string inputsPath, Compilation backend,
        Dictionary<SyntaxTree, string> backendAreas, Dictionary<SyntaxTree, string> backendPaths, string repo, Options options)
    {
        var inputs = CompilerInputs.Load(inputsPath);
        var parseOptions = new CSharpParseOptions(inputs.LanguageVersion, DocumentationMode.None, SourceCodeKind.Regular,
            inputs.PreprocessorSymbols).WithFeatures(inputs.Features);
        var trees = inputs.CompileFiles
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path, Encoding.UTF8))
            .OrderBy(t => t.FilePath, StringComparer.Ordinal)
            .ToList();
        var backendReference = backend.ToMetadataReference();
        var references = new List<MetadataReference>();
        var replaced = false;
        foreach (var r in inputs.ReferencePaths)
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(r.Path), "OrchestratorApi", StringComparison.Ordinal))
            {
                references.Add(backendReference.WithAliases(r.Aliases));
                replaced = true;
            }
            else
            {
                references.Add(MetadataReference.CreateFromFile(r.Path, new MetadataReferenceProperties(aliases: r.Aliases)));
            }
        }
        var compilation = (Compilation)CSharpCompilation.Create(
            inputs.ProjectAssemblyName.Length > 0 ? inputs.ProjectAssemblyName : name, trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: inputs.Nullable,
                allowUnsafe: inputs.AllowUnsafe, concurrentBuild: true));
        var generated = new HashSet<SyntaxTree>();
        if (options.RunGenerators)
            compilation = SourceGenerators.Run(compilation, inputs.AnalyzerPaths, parseOptions, generated);

        var areas = new Dictionary<SyntaxTree, string>(backendAreas);
        var paths = new Dictionary<SyntaxTree, string>(backendPaths);
        var own = new List<SyntaxTree>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (generated.Contains(tree)) continue;
            var rel = Path.GetRelativePath(repo, tree.FilePath).Replace('\\', '/');
            var area = rel.StartsWith("../", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)
                ? "(generated)"
                : "test:" + name;
            areas[tree] = area;
            paths[tree] = rel;
            if (area != "(generated)") own.Add(tree);
        }
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        var collector = new Collector(compilation, areas, paths);
        Parallel.ForEach(own, new ParallelOptions { MaxDegreeOfParallelism = options.Threads }, collector.Walk);

        var outDir = Path.Combine(options.OutDir, "consumers", name);
        Directory.CreateDirectory(outDir);
        Output.WriteFiles(outDir, collector, areas, paths);
        Output.WriteReferences(outDir, collector);
        Output.WriteDiagnostics(outDir, errors, areas);
        return new Dictionary<string, object?>
        {
            ["sourceFiles"] = own.Count,
            ["backendReferenceReplaced"] = replaced,
            ["compilerErrors"] = errors.Count,
            ["namesVisited"] = collector.NamesVisited,
            ["namesUnbound"] = collector.NamesUnbound,
            ["referencesIntoBackend"] = collector.References.Where(r => !r.Key.TargetArea.StartsWith("test:", StringComparison.Ordinal))
                .Sum(r => r.Value),
        };
    }
}

/// <summary>Runs the source generators the backend build runs, so generated members bind.</summary>
internal static class SourceGenerators
{
    public static Compilation Run(Compilation compilation, List<string> analyzerPaths, CSharpParseOptions parseOptions,
        HashSet<SyntaxTree> generatedTrees)
    {
        var loader = new AnalyzerLoader();
        var generators = new List<ISourceGenerator>();
        foreach (var path in analyzerPaths)
        {
            try
            {
                var reference = new AnalyzerFileReference(path, loader);
                generators.AddRange(reference.GetGenerators(LanguageNames.CSharp));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"generator load skipped: {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        var before = compilation.SyntaxTrees.ToHashSet();
        var driver = CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);
        foreach (var d in generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(20))
            Console.Error.WriteLine($"generator diagnostic: {d}");
        foreach (var tree in updated.SyntaxTrees)
            if (!before.Contains(tree)) generatedTrees.Add(tree);
        Console.Error.WriteLine($"generators: {generators.Count} loaded, {generatedTrees.Count} trees generated");
        return updated;
    }

    private sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
    {
        private readonly ConcurrentDictionary<string, byte> _directories = new(StringComparer.Ordinal);

        public AnalyzerLoader()
        {
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                foreach (var directory in _directories.Keys)
                {
                    var candidate = Path.Combine(directory, name.Name + ".dll");
                    if (File.Exists(candidate)) return context.LoadFromAssemblyPath(candidate);
                }
                return null;
            };
        }

        public void AddDependencyLocation(string fullPath) => _directories.TryAdd(Path.GetDirectoryName(fullPath)!, 0);

        public Assembly LoadFromPath(string fullPath)
        {
            AddDependencyLocation(fullPath);
            var name = AssemblyName.GetAssemblyName(fullPath);
            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name));
            return loaded ?? AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
        }
    }
}

/// <summary>One declared named type and the shape facts the cut planner needs.</summary>
internal sealed record TypeFact(
    string Id, string Container, string Display, string Area, string File, int Line, string Kind, string Accessibility,
    bool IsStatic, bool IsAbstract, int Locations, int CtorParameters, int Methods, int Properties, int Fields,
    int Lines, string BaseType, string Interfaces);

internal sealed record DiFact(
    string File, string Area, int Line, string Method, string ServiceType, string ServiceArea,
    string ImplementationType, string ImplementationArea, string Form);

internal sealed record ResolveFact(string File, string Area, int Line, string Method, string Type, string TypeArea);

internal sealed record EndpointFact(
    string File, string Area, int Line, string Method, string Route, string Handler, string HandlerArea);

internal sealed record ModuleFact(string File, string Area, int Line, string Method, string MethodArea, string Receiver);

internal sealed record FileFact(string File, string Area, int PhysicalLines, int CodeLines);

/// <summary>Aggregation key of one cross-area reference.</summary>
internal readonly record struct RefKey(
    string SourceFile, string SourceArea, string SourceType, string TargetArea, string TargetFile, string TargetTopType,
    string TargetType, string TargetSymbol, string SymbolKind, string TargetAccess, string Kind);

/// <summary>Top-level type to top-level type reference; Declaration marks signature, field, base-list and attribute positions.</summary>
internal readonly record struct TypeEdgeKey(string SourceType, string SourceArea, string TargetType, string TargetArea, bool Declaration);

internal sealed class Collector(
    Compilation compilation,
    IReadOnlyDictionary<SyntaxTree, string> areaOfTree,
    IReadOnlyDictionary<SyntaxTree, string> relPathOfTree)
{
    public readonly ConcurrentDictionary<RefKey, int> References = new();
    public readonly ConcurrentDictionary<TypeEdgeKey, int> TypeEdges = new();
    public readonly ConcurrentDictionary<RefKey, int> FirstLine = new();
    public readonly ConcurrentDictionary<string, TypeFact> Types = new(StringComparer.Ordinal);
    public readonly ConcurrentBag<DiFact> Di = new();
    public readonly ConcurrentBag<ResolveFact> Resolves = new();
    public readonly ConcurrentBag<EndpointFact> Endpoints = new();
    public readonly ConcurrentBag<ModuleFact> Modules = new();
    public readonly ConcurrentBag<FileFact> Files = new();

    private long _namesVisited, _namesBound, _namesCandidate, _namesUnbound, _sourceReferences, _crossAreaReferences;
    public long NamesVisited => _namesVisited;
    public long NamesBound => _namesBound;
    public long NamesCandidate => _namesCandidate;
    public long NamesUnbound => _namesUnbound;
    public long SourceReferences => _sourceReferences;
    public long CrossAreaReferences => _crossAreaReferences;

    private static readonly SymbolDisplayFormat TypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    public void Walk(SyntaxTree tree)
    {
        var area = areaOfTree[tree];
        if (area == "(generated)") return; // GlobalUsings and other build-generated files
        var file = relPathOfTree[tree];
        var model = compilation.GetSemanticModel(tree, ignoreAccessibility: false);
        var root = tree.GetRoot();

        Files.Add(new FileFact(file, area, tree.GetText().Lines.Count, CodeLines(root)));

        foreach (var node in root.DescendantNodes(descendIntoTrivia: false))
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    RecordType(model, (MemberDeclarationSyntax)node, area, file);
                    break;
                case SimpleNameSyntax name:
                    VisitName(model, name, area, file);
                    break;
                case ImplicitObjectCreationExpressionSyntax implicitNew:
                    VisitSymbol(model.GetSymbolInfo(implicitNew), implicitNew, area, file, "new");
                    break;
                case ConstructorInitializerSyntax initializer:
                    VisitSymbol(model.GetSymbolInfo(initializer), initializer, area, file, "inherit");
                    break;
            }
            if (node is InvocationExpressionSyntax invocation)
                VisitInvocation(model, invocation, area, file);
        }
    }

    private static int CodeLines(SyntaxNode root)
    {
        var lines = new HashSet<int>();
        foreach (var token in root.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.EndOfFileToken)) continue;
            var span = token.GetLocation().GetLineSpan();
            for (var l = span.StartLinePosition.Line; l <= span.EndLinePosition.Line; l++) lines.Add(l);
        }
        return lines.Count;
    }

    private void VisitName(SemanticModel model, SimpleNameSyntax name, string area, string file)
    {
        if (name.IsVar || name is IdentifierNameSyntax { Identifier.ValueText: "nameof" or "_" }) return;
        if (name.Parent is NameColonSyntax) return; // named argument -> parameter
        Interlocked.Increment(ref _namesVisited);
        var info = model.GetSymbolInfo(name);
        if (info.Symbol is not null) Interlocked.Increment(ref _namesBound);
        else if (!info.CandidateSymbols.IsEmpty) Interlocked.Increment(ref _namesCandidate);
        else
        {
            Interlocked.Increment(ref _namesUnbound);
            return;
        }
        VisitSymbol(info, name, area, file, null);
    }

    private void VisitSymbol(SymbolInfo info, SyntaxNode node, string area, string file, string? forcedKind)
    {
        var symbol = info.Symbol ?? (info.CandidateSymbols.IsEmpty ? null : info.CandidateSymbols[0]);
        var target = Normalize(symbol);
        if (target is null) return;
        var declaration = Declaration(target);
        if (declaration is null) return;
        Interlocked.Increment(ref _sourceReferences);
        var (targetArea, targetFile) = declaration.Value;

        var type = target as INamedTypeSymbol ?? target.ContainingType;
        var typeId = type is null ? "" : type.OriginalDefinition.ToDisplayString(TypeFormat);
        var topType = type;
        while (topType?.ContainingType is not null) topType = topType.ContainingType;
        var topTypeId = topType is null ? "" : topType.OriginalDefinition.ToDisplayString(TypeFormat);
        var kind = forcedKind ?? Classify(node, target);
        var sourceType = SourceTypeOf(node);

        // Type-level graph including references inside one area: the input for move closures.
        var declarationPosition = kind is "signature" or "field" or "inherit" or "constructor parameter" or "attribute";
        TypeEdges.AddOrUpdate(new TypeEdgeKey(sourceType, area, topTypeId, targetArea, declarationPosition), 1, (_, c) => c + 1);

        if (targetArea == area) return;
        Interlocked.Increment(ref _crossAreaReferences);
        var symbolId = target is INamedTypeSymbol ? typeId : $"{typeId}.{MemberName(target)}";
        var key = new RefKey(file, area, sourceType, targetArea, targetFile, topTypeId, typeId, symbolId,
            SymbolKind(target), EffectiveAccess(target), kind);
        References.AddOrUpdate(key, 1, (_, count) => count + 1);
        var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        FirstLine.AddOrUpdate(key, line, (_, existing) => Math.Min(existing, line));
    }

    /// <summary>"public" when the symbol and every containing type are public; otherwise the narrowest level on the chain.</summary>
    private static string EffectiveAccess(ISymbol symbol)
    {
        var narrowest = Accessibility.Public;
        for (var cur = symbol; cur is not null && cur is not INamespaceSymbol; cur = cur.ContainingSymbol)
        {
            if (cur.DeclaredAccessibility != Accessibility.NotApplicable && cur.DeclaredAccessibility < narrowest)
                narrowest = cur.DeclaredAccessibility;
        }
        return narrowest switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal or Accessibility.ProtectedOrInternal => "internal",
            Accessibility.Protected or Accessibility.ProtectedAndInternal => "protected",
            _ => "private",
        };
    }

    /// <summary>Outermost type declaration that contains the node: the unit that moves when a type moves.</summary>
    private string SourceTypeOf(SyntaxNode node)
    {
        SyntaxNode? outer = null;
        for (var cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) outer = cur;
        }
        if (outer is null)
        {
            return node.FirstAncestorOrSelf<GlobalStatementSyntax>() is not null ? "(top-level statements)" : "(file scope)";
        }
        var model = compilation.GetSemanticModel(outer.SyntaxTree);
        return model.GetDeclaredSymbol(outer) is INamedTypeSymbol declared
            ? declared.OriginalDefinition.ToDisplayString(TypeFormat)
            : "(unknown)";
    }

    private static string MemberName(ISymbol member) => member switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } => ".ctor",
        IMethodSymbol m => m.Name + "()",
        _ => member.Name,
    };

    private static string SymbolKind(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            TypeKind.Struct => t.IsRecord ? "record struct" : "struct",
            _ => t.IsRecord ? "record" : t.IsStatic ? "static class" : "class",
        },
        IMethodSymbol { MethodKind: MethodKind.Constructor } => "constructor",
        IMethodSymbol m => m.IsExtensionMethod ? "extension method" : m.IsStatic ? "static method" : "method",
        IPropertySymbol p => p.IsStatic ? "static property" : "property",
        IFieldSymbol f => f.ContainingType?.TypeKind == TypeKind.Enum ? "enum member" : f.IsConst ? "const" : f.IsStatic ? "static field" : "field",
        IEventSymbol => "event",
        _ => "other",
    };

    /// <summary>The definition a reference points at; null for locals, parameters, namespaces and type parameters.</summary>
    internal static ISymbol? Normalize(ISymbol? symbol)
    {
        switch (symbol)
        {
            case null:
                return null;
            case IAliasSymbol alias:
                return Normalize(alias.Target);
            case IArrayTypeSymbol array:
                return Normalize(array.ElementType);
            case IPointerTypeSymbol pointer:
                return Normalize(pointer.PointedAtType);
            case INamedTypeSymbol type:
                // Tuples and anonymous types are structural and local to their use; they declare no dependency.
                if (type.IsAnonymousType) return null;
                return type.IsTupleType && type.TupleUnderlyingType is not null ? null : type.OriginalDefinition;
            case IMethodSymbol method:
                if (method.ReducedFrom is not null) method = method.ReducedFrom;
                if (method.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction) return null;
                return method.OriginalDefinition;
            case IPropertySymbol property:
                return property.ContainingType is { IsAnonymousType: true } ? null : property.OriginalDefinition;
            case IFieldSymbol field:
                return field.CorrespondingTupleField is not null && field.ContainingType.IsTupleType ? null : field.OriginalDefinition;
            case IEventSymbol @event:
                return @event.OriginalDefinition;
            default:
                return null;
        }
    }

    /// <summary>Area and file that declare the symbol, or null when it comes from metadata or generated code only.</summary>
    private (string Area, string File)? Declaration(ISymbol symbol)
    {
        (string, string)? best = null;
        string? bestPath = null;
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource || location.SourceTree is null) continue;
            if (!areaOfTree.TryGetValue(location.SourceTree, out var area)) continue;
            if (area == "(generated)") continue;
            var path = relPathOfTree[location.SourceTree];
            if (bestPath is null || string.CompareOrdinal(path, bestPath) < 0)
            {
                bestPath = path;
                best = (area, path);
            }
        }
        if (best is null && symbol is IMethodSymbol { IsImplicitlyDeclared: true } && symbol.ContainingType is { } owner)
            return Declaration(owner);
        return best;
    }

    /// <summary>Syntactic role of a reference: how the source uses the target.</summary>
    private static string Classify(SyntaxNode node, ISymbol target)
    {
        if (target is not INamedTypeSymbol)
        {
            for (var cur = node.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur is AttributeSyntax) return "attribute";
                if (cur is UsingDirectiveSyntax) return "using";
                if (cur is StatementSyntax or MemberDeclarationSyntax) break;
            }
            return target is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "new" : "member";
        }

        // Climb out of the type expression the name is part of.
        SyntaxNode current = node;
        while (current.Parent is TypeSyntax or TypeArgumentListSyntax or ArrayRankSpecifierSyntax or TupleElementSyntax
               || (current.Parent is QualifiedNameSyntax q && q.Right == current))
        {
            current = current.Parent!;
        }
        var parent = current.Parent;
        switch (parent)
        {
            case null:
                return "other";
            case UsingDirectiveSyntax:
                return "using";
            case BaseTypeSyntax:
                return "inherit";
            case TypeConstraintSyntax:
            case TypeParameterConstraintClauseSyntax:
                return "signature";
            case AttributeSyntax:
                return "attribute";
            case ParameterSyntax parameter:
                return parameter.Parent?.Parent switch
                {
                    ConstructorDeclarationSyntax => "constructor parameter",
                    TypeDeclarationSyntax => "constructor parameter",
                    BaseMethodDeclarationSyntax or DelegateDeclarationSyntax or IndexerDeclarationSyntax => "signature",
                    _ => "body",
                };
            case MethodDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax
                or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or DelegateDeclarationSyntax
                or EventDeclarationSyntax:
                return "signature";
            case VariableDeclarationSyntax variable:
                return variable.Parent is FieldDeclarationSyntax or EventFieldDeclarationSyntax ? "field" : "body";
            case ObjectCreationExpressionSyntax:
                return "new";
            case TypeOfExpressionSyntax:
                return "typeof";
            case MemberAccessExpressionSyntax access when access.Expression == current:
                return "static access";
            case QualifiedNameSyntax qualified when qualified.Left == current:
                return "static access";
        }
        for (var cur = parent; cur is not null; cur = cur.Parent)
        {
            if (cur is AttributeSyntax) return "attribute";
            if (cur is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } })
                return "nameof";
            if (cur is StatementSyntax or MemberDeclarationSyntax) break;
        }
        return "body";
    }

    private void RecordType(SemanticModel model, MemberDeclarationSyntax declaration, string area, string file)
    {
        if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type) return;
        var id = type.OriginalDefinition.ToDisplayString(TypeFormat);
        var instanceConstructors = type.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared || c.Parameters.Length > 0).ToList();
        var lines = declaration.GetLocation().GetLineSpan();
        var fact = new TypeFact(
            id,
            type.ContainingType is null ? "" : type.ContainingType.OriginalDefinition.ToDisplayString(TypeFormat),
            type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            area,
            file,
            lines.StartLinePosition.Line + 1,
            SymbolKind(type),
            type.DeclaredAccessibility.ToString().ToLowerInvariant(),
            type.IsStatic,
            type.IsAbstract && type.TypeKind == TypeKind.Class,
            type.Locations.Count(l => l.IsInSource),
            instanceConstructors.Count == 0 ? 0 : instanceConstructors.Max(c => c.Parameters.Length),
            type.GetMembers().OfType<IMethodSymbol>().Count(m => !m.IsImplicitlyDeclared && m.MethodKind is MethodKind.Ordinary or MethodKind.UserDefinedOperator or MethodKind.Conversion),
            type.GetMembers().OfType<IPropertySymbol>().Count(p => !p.IsImplicitlyDeclared),
            type.GetMembers().OfType<IFieldSymbol>().Count(f => !f.IsImplicitlyDeclared),
            lines.EndLinePosition.Line - lines.StartLinePosition.Line + 1,
            type.BaseType is { SpecialType: SpecialType.None } baseType && baseType.ToDisplayString() is var b && b != "object" && b != "System.ValueType" && b != "System.Enum"
                ? baseType.OriginalDefinition.ToDisplayString(TypeFormat)
                : "",
            string.Join(" ", type.Interfaces.Select(i => i.OriginalDefinition.ToDisplayString(TypeFormat))));
        // Partial types: keep the declaration in the lexically first file.
        Types.AddOrUpdate(id, fact, (_, existing) =>
            string.CompareOrdinal(existing.File, fact.File) <= 0
                ? existing with { Lines = existing.Lines + (existing.File == fact.File && existing.Line == fact.Line ? 0 : fact.Lines) }
                : fact with { Lines = fact.Lines + existing.Lines });
    }

    private void VisitInvocation(SemanticModel model, InvocationExpressionSyntax invocation, string area, string file)
    {
        var info = model.GetSymbolInfo(invocation);
        if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol method) return;
        var definition = method.ReducedFrom ?? method;
        var ns = definition.ContainingNamespace?.ToDisplayString() ?? "";
        var line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var name = method.Name;

        // Service registration and service location.
        if (ns.StartsWith("Microsoft.Extensions.DependencyInjection", StringComparison.Ordinal))
        {
            if (name.StartsWith("Add", StringComparison.Ordinal) || name.StartsWith("TryAdd", StringComparison.Ordinal))
            {
                RecordRegistration(model, invocation, method, area, file, line);
                return;
            }
            if (name is "GetService" or "GetRequiredService" or "GetServices" or "GetKeyedService" or "GetRequiredKeyedService"
                or "GetKeyedServices")
            {
                foreach (var typeArgument in method.TypeArguments)
                {
                    var (t, a) = Describe(typeArgument);
                    Resolves.Add(new ResolveFact(file, area, line, name, t, a));
                }
                foreach (var argument in invocation.ArgumentList.Arguments)
                {
                    if (argument.Expression is TypeOfExpressionSyntax typeOf
                        && model.GetTypeInfo(typeOf.Type).Type is { } resolved)
                    {
                        var (t, a) = Describe(resolved);
                        Resolves.Add(new ResolveFact(file, area, line, name, t, a));
                    }
                }
                return;
            }
        }

        // Minimal-API route wiring.
        if ((ns.StartsWith("Microsoft.AspNetCore.Builder", StringComparison.Ordinal)
             || ns.StartsWith("Microsoft.AspNetCore.Routing", StringComparison.Ordinal))
            && name.StartsWith("Map", StringComparison.Ordinal))
        {
            var route = "";
            var handler = "";
            var handlerArea = "";
            foreach (var argument in invocation.ArgumentList.Arguments)
            {
                var constant = model.GetConstantValue(argument.Expression);
                if (route.Length == 0 && constant is { HasValue: true, Value: string s }) route = s;
                if (argument.Expression is LambdaExpressionSyntax) handler = "(lambda)";
                else if (model.GetSymbolInfo(argument.Expression) is var hi
                         && (hi.Symbol ?? hi.CandidateSymbols.FirstOrDefault()) is IMethodSymbol target)
                {
                    target = target.ReducedFrom ?? target;
                    handler = $"{target.ContainingType?.ToDisplayString(TypeFormat)}.{target.Name}";
                    handlerArea = Declaration(target.OriginalDefinition)?.Area ?? "(external)";
                }
            }
            if (name == "MapHub" && method.TypeArguments.Length == 1)
            {
                var (t, a) = Describe(method.TypeArguments[0]);
                handler = t;
                handlerArea = a;
            }
            Endpoints.Add(new EndpointFact(file, area, line, name, route, handler, handlerArea));
            return;
        }

        // Feature modules: source-defined methods that take the composition surface as their first
        // parameter (services.AddDispatch(), app.MapTaskCrudEndpoints(), XEndpoints.Map(app), ...).
        var receiver = definition.Parameters.FirstOrDefault()?.Type.OriginalDefinition.ToDisplayString(TypeFormat) ?? "";
        if (CompositionSurfaces.Contains(receiver) && Declaration(definition.OriginalDefinition) is { } declared)
        {
            Modules.Add(new ModuleFact(file, area, line, name, declared.Area, receiver));
        }
    }

    private static readonly HashSet<string> CompositionSurfaces = new(StringComparer.Ordinal)
    {
        "Microsoft.Extensions.DependencyInjection.IServiceCollection",
        "Microsoft.AspNetCore.Routing.IEndpointRouteBuilder",
        "Microsoft.AspNetCore.Builder.WebApplication",
        "Microsoft.AspNetCore.Builder.WebApplicationBuilder",
        "Microsoft.AspNetCore.Routing.RouteGroupBuilder",
        "Microsoft.AspNetCore.Builder.IApplicationBuilder",
        "Microsoft.Extensions.Hosting.IHostApplicationBuilder",
    };

    private void RecordRegistration(SemanticModel model, InvocationExpressionSyntax invocation, IMethodSymbol method,
        string area, string file, int line)
    {
        var name = method.Name;
        var types = new List<ITypeSymbol>(method.TypeArguments);
        var form = types.Count > 0 ? "generic" : "";
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            switch (argument.Expression)
            {
                case TypeOfExpressionSyntax typeOf when model.GetTypeInfo(typeOf.Type).Type is { } t:
                    types.Add(t);
                    form = form.Length == 0 ? "typeof" : form;
                    break;
                case LambdaExpressionSyntax lambda when lambda.ExpressionBody is { } body
                                                     && model.GetTypeInfo(body).Type is { } produced:
                    if (types.Count < 2) types.Add(produced);
                    form = form.Length == 0 ? "factory" : form + "+factory";
                    break;
                case LambdaExpressionSyntax:
                    form = form.Length == 0 ? "factory" : form + "+factory";
                    break;
                case ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                    when model.GetTypeInfo(argument.Expression).Type is { } instance:
                    if (types.Count < 2) types.Add(instance);
                    form = form.Length == 0 ? "instance" : form + "+instance";
                    break;
            }
        }
        if (types.Count == 0)
        {
            // Configuration-style registrations (AddHttpClient(), AddSignalR(), ...) carry no service type.
            Di.Add(new DiFact(file, area, line, name, "", "", "", "", "framework"));
            return;
        }
        var (serviceType, serviceArea) = Describe(types[0]);
        var (implementationType, implementationArea) = types.Count > 1 ? Describe(types[^1]) : (serviceType, serviceArea);
        Di.Add(new DiFact(file, area, line, name, serviceType, serviceArea, implementationType, implementationArea,
            form.Length == 0 ? "other" : form));
    }

    private (string Type, string Area) Describe(ITypeSymbol type)
    {
        var normalized = Normalize(type) ?? type;
        var area = Declaration(normalized)?.Area ?? "(external)";
        return (normalized.ToDisplayString(TypeFormat), area);
    }
}

internal static class Output
{
    private static string Csv(string? value)
    {
        value ??= "";
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private static void Write(string path, string header, IEnumerable<string[]> rows)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.NewLine = "\n";
        writer.WriteLine(header);
        foreach (var row in rows) writer.WriteLine(string.Join(',', row.Select(Csv)));
    }

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string B(bool value) => value ? "1" : "0";

    public static void WriteFiles(string outDir, Collector collector, IReadOnlyDictionary<SyntaxTree, string> areaOfTree,
        IReadOnlyDictionary<SyntaxTree, string> relPathOfTree)
    {
        var typesPerFile = collector.Types.Values.GroupBy(t => t.File).ToDictionary(g => g.Key, g => g.Count());
        Write(Path.Combine(outDir, "files.csv"), "file,area,physical_lines,code_lines,types_declared",
            collector.Files.OrderBy(f => f.File, StringComparer.Ordinal)
                .Select(f => new[] { f.File, f.Area, I(f.PhysicalLines), I(f.CodeLines), I(typesPerFile.GetValueOrDefault(f.File)) }));
    }

    public static void WriteTypes(string outDir, Collector collector)
    {
        Write(Path.Combine(outDir, "types.csv"),
            "type,container,display,area,file,line,kind,accessibility,is_static,is_abstract,partial_locations,ctor_parameters,methods,properties,fields,lines,base_type,interfaces",
            collector.Types.Values.OrderBy(t => t.Id, StringComparer.Ordinal).Select(t => new[]
            {
                t.Id, t.Container, t.Display, t.Area, t.File, I(t.Line), t.Kind, t.Accessibility, B(t.IsStatic), B(t.IsAbstract),
                I(t.Locations), I(t.CtorParameters), I(t.Methods), I(t.Properties), I(t.Fields), I(t.Lines), t.BaseType, t.Interfaces,
            }));
    }

    public static void WriteReferences(string outDir, Collector collector)
    {
        Write(Path.Combine(outDir, "refs-by-file.csv"),
            "source_file,first_line,source_area,source_type,target_area,target_file,target_top_type,target_type,target_symbol,symbol_kind,target_access,kind,count",
            collector.References
                .OrderBy(r => r.Key.SourceFile, StringComparer.Ordinal)
                .ThenBy(r => r.Key.TargetSymbol, StringComparer.Ordinal)
                .ThenBy(r => r.Key.Kind, StringComparer.Ordinal)
                .Select(r => new[]
                {
                    r.Key.SourceFile, I(collector.FirstLine[r.Key]), r.Key.SourceArea, r.Key.SourceType, r.Key.TargetArea, r.Key.TargetFile,
                    r.Key.TargetTopType, r.Key.TargetType, r.Key.TargetSymbol, r.Key.SymbolKind, r.Key.TargetAccess, r.Key.Kind,
                    I(r.Value),
                }));
    }

    public static void WriteTypeEdges(string outDir, Collector collector)
    {
        Write(Path.Combine(outDir, "type-edges.csv"), "source_type,source_area,target_type,target_area,position,count",
            collector.TypeEdges
                .Where(e => e.Key.SourceType != e.Key.TargetType)
                .OrderBy(e => e.Key.SourceType, StringComparer.Ordinal)
                .ThenBy(e => e.Key.TargetType, StringComparer.Ordinal)
                .ThenBy(e => e.Key.Declaration)
                .Select(e => new[]
                {
                    e.Key.SourceType, e.Key.SourceArea, e.Key.TargetType, e.Key.TargetArea,
                    e.Key.Declaration ? "declaration" : "body", I(e.Value),
                }));
    }

    public static void WriteDi(string outDir, Collector collector)
    {
        Write(Path.Combine(outDir, "di.csv"),
            "file,area,line,method,service_type,service_area,implementation_type,implementation_area,form",
            collector.Di.OrderBy(d => d.File, StringComparer.Ordinal).ThenBy(d => d.Line)
                .Select(d => new[] { d.File, d.Area, I(d.Line), d.Method, d.ServiceType, d.ServiceArea, d.ImplementationType, d.ImplementationArea, d.Form }));
        Write(Path.Combine(outDir, "resolves.csv"), "file,area,line,method,type,type_area",
            collector.Resolves.OrderBy(d => d.File, StringComparer.Ordinal).ThenBy(d => d.Line)
                .Select(d => new[] { d.File, d.Area, I(d.Line), d.Method, d.Type, d.TypeArea }));
        Write(Path.Combine(outDir, "modules.csv"), "file,area,line,method,method_area,receiver",
            collector.Modules.OrderBy(d => d.File, StringComparer.Ordinal).ThenBy(d => d.Line)
                .Select(d => new[] { d.File, d.Area, I(d.Line), d.Method, d.MethodArea, d.Receiver }));
    }

    public static void WriteEndpoints(string outDir, Collector collector)
    {
        Write(Path.Combine(outDir, "endpoints.csv"), "file,area,line,method,route,handler,handler_area",
            collector.Endpoints.OrderBy(d => d.File, StringComparer.Ordinal).ThenBy(d => d.Line)
                .Select(d => new[] { d.File, d.Area, I(d.Line), d.Method, d.Route, d.Handler, d.HandlerArea }));
    }

    public static void WriteDiagnostics(string outDir, List<Diagnostic> diagnostics, IReadOnlyDictionary<SyntaxTree, string> areaOfTree)
    {
        Write(Path.Combine(outDir, "diagnostics.csv"), "id,count,areas,sample",
            diagnostics.GroupBy(d => d.Id).OrderByDescending(g => g.Count()).Select(g => new[]
            {
                g.Key,
                I(g.Count()),
                string.Join(" ", g.Select(d => d.Location.SourceTree is { } t && areaOfTree.TryGetValue(t, out var a) ? a : "(none)").Distinct().Order().Take(12)),
                g.First().ToString(),
            }));
    }
}
