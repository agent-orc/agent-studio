using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.DependencyMap;

/// <summary>
/// Reads the semantic model of each source file and records which production
/// areas and which other test files it names. Every resolved simple name
/// counts once: a member counts for its containing type, an extension method
/// for its static class, a constructor (also <c>new()</c>) for its type.
/// Types without source (BCL, NuGet packages) do not count.
/// </summary>
internal sealed class FactCollector(string repoRoot, SplitConfig config)
{
    private readonly AreaClassifier _areas = new(config);
    private static readonly ConcurrentDictionary<string, bool> Exists = new(StringComparer.Ordinal);

    public string Relative(string path)
        => Path.GetRelativePath(repoRoot, path).Replace('\\', '/');

    /// <summary>True for a C# source under the tests root outside build output.</summary>
    public bool IsTestSource(string? fullPath)
        => fullPath is not null && fullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsUnderTestsRoot(fullPath);

    /// <summary>True for a file under the tests root outside build output.</summary>
    public bool IsUnderTestsRoot(string? fullPath)
    {
        if (fullPath is null) return false;
        var path = Relative(fullPath);
        return _areas.IsTestPath(path) && !IsBuildOutput(path);
    }

    internal static bool IsBuildOutput(string path)
        => path.Split('/').Any(segment => segment is "obj" or "bin");

    /// <summary>
    /// Facts for every test source of <paramref name="testProjects"/>. A file
    /// that two projects compile is an error, because no plan can place it,
    /// unless the cut lists it as shared: after the split every project compiles those.
    /// </summary>
    public async Task<IReadOnlyList<FileFacts>> CollectTestsAsync(IReadOnlyList<Project> testProjects,
        IReadOnlySet<string> orphans, CancellationToken ct)
    {
        var subjects = await SubjectIndexAsync(testProjects, ct);
        var documents = new Dictionary<string, Document>(StringComparer.Ordinal);
        foreach (var project in testProjects)
        {
            foreach (var document in project.Documents.Where(document => IsTestSource(document.FilePath)))
            {
                var path = Relative(document.FilePath!);
                if (!documents.TryAdd(path, document) && !config.Shared.Contains(path, StringComparer.Ordinal))
                    throw new InvalidOperationException(
                        $"{path} is compiled by {documents[path].Project.Name} and {project.Name}");
            }
        }
        var results = new ConcurrentBag<FileFacts>();
        await Parallel.ForEachAsync(documents.Values, ct, async (document, token) =>
            results.Add(await AnalyzeTestAsync(document, subjects, orphans, token)));
        return results.OrderBy(facts => facts.Path, StringComparer.Ordinal).ToList();
    }

    /// <summary>Area-to-area reference counts for every source of <paramref name="projects"/>.</summary>
    public async Task<IReadOnlyList<AreaEdge>> CollectEdgesAsync(IReadOnlyList<Project> projects,
        Func<string, string?> sourceArea, CancellationToken ct)
    {
        var counts = new ConcurrentBag<(string Source, string Target, int References, IReadOnlySet<string> Types)>();
        var documents = projects.SelectMany(project => project.Documents)
            .Where(document => document.FilePath is { } path && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && !IsBuildOutput(Relative(path)))
            .DistinctBy(document => document.FilePath, StringComparer.Ordinal)
            .ToList();
        await Parallel.ForEachAsync(documents, ct, async (document, token) =>
        {
            var path = Relative(document.FilePath!);
            if (sourceArea(path) is not { } source) return;
            var references = await CountAsync(document, token);
            foreach (var (area, use) in references.Areas)
                counts.Add((source, area, use.References, use.TypeNames));
        });
        return counts.GroupBy(count => (count.Source, count.Target))
            .Select(group => new AreaEdge(group.Key.Source, group.Key.Target,
                group.Sum(count => count.References),
                group.SelectMany(count => count.Types).Distinct(StringComparer.Ordinal).Count(),
                group.Count()))
            .OrderBy(edge => edge.Source, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<FileFacts> AnalyzeTestAsync(Document document,
        IReadOnlyDictionary<string, IReadOnlyList<(string Name, string Area)>> subjects,
        IReadOnlySet<string> orphans, CancellationToken ct)
    {
        var path = Relative(document.FilePath!);
        var model = await document.GetSemanticModelAsync(ct)
            ?? throw new InvalidOperationException($"No semantic model for {path}");
        var root = (CompilationUnitSyntax)await model.SyntaxTree.GetRootAsync(ct);
        var counted = await CountAsync(document, ct);

        var declared = new List<string>();
        var partial = new List<string>();
        var definitions = new List<string>();
        var members = new List<string>();
        foreach (var declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol type) continue;
            declared.Add(type.ToDisplayString());
            if (type.DeclaringSyntaxReferences.Select(reference => reference.SyntaxTree.FilePath)
                    .Distinct(StringComparer.Ordinal).Count() > 1)
                partial.Add(type.ToDisplayString());
            foreach (var attribute in declaration.AttributeLists.SelectMany(list => list.Attributes))
            {
                var name = AttributeType(model, attribute, ct);
                if (name is not ("Xunit.CollectionAttribute" or "Xunit.CollectionDefinitionAttribute")) continue;
                if (attribute.ArgumentList?.Arguments.FirstOrDefault() is not { } argument
                    || model.GetConstantValue(argument.Expression, ct).Value is not string collection)
                    continue;
                (name == "Xunit.CollectionAttribute" ? members : definitions).Add(collection);
            }
        }
        foreach (var declaration in root.DescendantNodes().OfType<DelegateDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(declaration, ct) is { } symbol) declared.Add(symbol.ToDisplayString());
        }

        var tests = 0;
        var guards = 0;
        var testClasses = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(method, ct) is not { } symbol
                || !symbol.GetAttributes().Any(attribute => IsTestAttribute(attribute.AttributeClass)))
                continue;
            tests++;
            if (symbol.GetAttributes().Concat(symbol.ContainingType.GetAttributes()).Any(IsGuardTrait)) guards++;
            testClasses.Add(symbol.ContainingType.Name);
        }

        var architecture = path.Contains("/Architecture/", StringComparison.Ordinal)
            || root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()
                .Any(ns => ns.Name.ToString().Split('.').Contains("Architecture", StringComparer.Ordinal));

        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var testClass in testClasses)
        {
            var subject = SubjectName(testClass);
            if (subject is null || !subjects.TryGetValue(subject, out var candidates)) continue;
            var referenced = candidates.Where(candidate => counted.ReferencedTypes.Contains(candidate.Name)).ToList();
            var pick = candidates.Count == 1 ? candidates : referenced;
            if (pick.Select(candidate => candidate.Area).Distinct(StringComparer.Ordinal).Count() == 1)
                found[pick[0].Name] = pick[0].Area;
        }

        return new FileFacts
        {
            Path = path,
            Lines = (await document.GetTextAsync(ct)).Lines.Count,
            DeclaredTypes = declared.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            PartialTypes = partial.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            TestClasses = testClasses.ToList(),
            Tests = tests,
            GuardTests = guards,
            Architecture = architecture,
            CollectionDefinitions = definitions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            CollectionMembers = members.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            Areas = counted.Areas.ToDictionary(entry => entry.Key,
                entry => new AreaUse(entry.Value.References, entry.Value.TypeNames.Count), StringComparer.Ordinal),
            TestDependencies = counted.TestFiles,
            Subjects = found,
            ExternAliases = root.Externs.Select(alias => alias.Identifier.ValueText).Order(StringComparer.Ordinal).ToList(),
            GlobalUsings = root.Usings.Count(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)),
            Errors = model.GetDiagnostics(cancellationToken: ct).Count(d => d.Severity == DiagnosticSeverity.Error),
            Orphan = orphans.Contains(path),
        };
    }

    private sealed record Counted(
        IReadOnlyDictionary<string, (int References, IReadOnlySet<string> TypeNames)> Areas,
        IReadOnlyDictionary<string, int> TestFiles,
        IReadOnlySet<string> ReferencedTypes);

    private async Task<Counted> CountAsync(Document document, CancellationToken ct)
    {
        var path = Relative(document.FilePath!);
        var model = await document.GetSemanticModelAsync(ct)
            ?? throw new InvalidOperationException($"No semantic model for {path}");
        var root = await model.SyntaxTree.GetRootAsync(ct);
        var areas = new Dictionary<string, (int References, HashSet<string> Types)>(StringComparer.Ordinal);
        var testFiles = new Dictionary<string, int>(StringComparer.Ordinal);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var origins = new Dictionary<ISymbol, (string? Area, IReadOnlyList<string> Files)>(SymbolEqualityComparer.Default);
        foreach (var node in root.DescendantNodes(child => child is not UsingDirectiveSyntax and not ExternAliasDirectiveSyntax))
        {
            // `var` binds to the inferred type; only names written in the source count.
            if (node is not (SimpleNameSyntax or ImplicitObjectCreationExpressionSyntax)
                || node is IdentifierNameSyntax { IsVar: true }) continue;
            var info = model.GetSymbolInfo(node, ct);
            if (TargetType(info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not { } type) continue;
            if (!origins.TryGetValue(type, out var origin))
            {
                origin = Origin(type);
                origins[type] = origin;
            }
            if (origin.Files.Count == 0 || origin.Files.Contains(path)) continue;
            var name = type.ToDisplayString();
            if (origin.Area is { } area)
            {
                if (!areas.TryGetValue(area, out var entry)) entry = (0, new HashSet<string>(StringComparer.Ordinal));
                entry.Types.Add(name);
                areas[area] = (entry.References + 1, entry.Types);
                referenced.Add(name);
            }
            else
            {
                foreach (var file in origin.Files) testFiles[file] = testFiles.GetValueOrDefault(file) + 1;
            }
        }
        return new Counted(
            areas.ToDictionary(entry => entry.Key,
                entry => (entry.Value.References, (IReadOnlySet<string>)entry.Value.Types), StringComparer.Ordinal),
            testFiles, referenced);
    }

    /// <summary>
    /// The area of a type declared in production source, or the test files
    /// that declare it. A type without a usable source location has no files.
    /// </summary>
    private (string? Area, IReadOnlyList<string> Files) Origin(INamedTypeSymbol type)
    {
        // Generated sources have virtual or build-output paths; only files on disk name an origin.
        var files = type.Locations
            .Where(location => location.IsInSource && location.SourceTree?.FilePath is { Length: > 0 } file
                && Path.IsPathRooted(file) && Exists.GetOrAdd(file, File.Exists))
            .Select(location => Relative(location.SourceTree!.FilePath))
            .Where(file => !file.StartsWith("../", StringComparison.Ordinal) && !IsBuildOutput(file))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0) return (null, []);
        if (files.All(_areas.IsTestPath)) return (null, files);
        var area = files.Select(_areas.Classify).FirstOrDefault(value => value is not null);
        return area is null ? (null, []) : (area, files);
    }

    private static INamedTypeSymbol? TargetType(ISymbol? symbol)
        => symbol switch
        {
            IAliasSymbol alias => TargetType(alias.Target),
            INamedTypeSymbol type => type.OriginalDefinition,
            IArrayTypeSymbol array => TargetType(array.ElementType),
            IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction } => null,
            IMethodSymbol { ReducedFrom: { } extension } => extension.ContainingType?.OriginalDefinition,
            IMethodSymbol method => method.ContainingType?.OriginalDefinition,
            IPropertySymbol or IFieldSymbol or IEventSymbol => symbol.ContainingType?.OriginalDefinition,
            _ => null,
        };

    private static string? AttributeType(SemanticModel model, AttributeSyntax attribute, CancellationToken ct)
        => model.GetSymbolInfo(attribute, ct).Symbol is IMethodSymbol constructor
            ? constructor.ContainingType.ToDisplayString()
            : null;

    private static bool IsTestAttribute(INamedTypeSymbol? attribute)
    {
        for (var type = attribute; type is not null; type = type.BaseType)
        {
            if (type.ToDisplayString() == "Xunit.FactAttribute") return true;
        }
        return false;
    }

    private static bool IsGuardTrait(AttributeData attribute)
        => attribute.AttributeClass?.ToDisplayString() == "Xunit.TraitAttribute"
            && attribute.ConstructorArguments is [{ Value: "Category" }, { Value: "Guard" }];

    /// <summary><c>FooTests</c> and <c>FooTest</c> test <c>Foo</c>.</summary>
    internal static string? SubjectName(string testClass)
    {
        foreach (var suffix in new[] { "Tests", "Test" })
        {
            if (testClass.Length > suffix.Length && testClass.EndsWith(suffix, StringComparison.Ordinal))
                return testClass[..^suffix.Length];
        }
        return null;
    }

    /// <summary>Production types by simple name, from the source projects the test projects reference.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<(string Name, string Area)>>> SubjectIndexAsync(
        IReadOnlyList<Project> testProjects, CancellationToken ct)
    {
        var solution = testProjects[0].Solution;
        var seen = new HashSet<ProjectId>(testProjects.Select(project => project.Id));
        var pending = new Queue<Project>(testProjects);
        var production = new List<Project>();
        while (pending.TryDequeue(out var current))
        {
            foreach (var reference in current.ProjectReferences)
            {
                if (!seen.Add(reference.ProjectId) || solution.GetProject(reference.ProjectId) is not { } project) continue;
                pending.Enqueue(project);
                if (project.FilePath is { } file && !_areas.IsTestPath(Relative(file))) production.Add(project);
            }
        }
        var index = new Dictionary<string, List<(string Name, string Area)>>(StringComparer.Ordinal);
        foreach (var project in production)
        {
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null) continue;
            foreach (var type in Types(compilation.Assembly.GlobalNamespace))
            {
                if (Origin(type) is not { Area: { } area }) continue;
                if (!index.TryGetValue(type.Name, out var list)) index[type.Name] = list = [];
                var name = type.OriginalDefinition.ToDisplayString();
                if (!list.Contains((name, area))) list.Add((name, area));
            }
        }
        return index.ToDictionary(entry => entry.Key,
            entry => (IReadOnlyList<(string Name, string Area)>)entry.Value, StringComparer.Ordinal);
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceSymbol ns)
            {
                foreach (var type in Types(ns)) yield return type;
            }
            else if (member is INamedTypeSymbol type)
            {
                yield return type;
                foreach (var nested in Types(type)) yield return nested;
            }
        }
    }
}
