using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// Finds test methods that reach a known real process or listener boundary.
/// Uses syntax to recognize boundaries and symbols to resolve types in test source.
/// The member graph covers local calls, named test helpers and fixture initialization.
/// Each member is scanned once; one backward walk from the boundaries answers for every test.
/// </summary>
internal static class MachineBoundProcessGuard
{
    // Binding member bodies dominates the run. The cap leaves cores for tests that run beside this one.
    private static readonly int ScanParallelism = Math.Min(4, Environment.ProcessorCount);

    internal static string[] FindRoutineProcessTests(IReadOnlyList<(string Path, string Text)> sources)
    {
        var trees = sources.AsParallel().AsOrdered().WithDegreeOfParallelism(ScanParallelism)
            .Select(source => CSharpSyntaxTree.ParseText(source.Text, path: source.Path)).ToArray();
        var assembly = typeof(MachineBoundProcessGuard).Assembly;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path != assembly.Location)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(assembly.GetName().Name, trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var models = trees.ToDictionary(tree => tree, tree => compilation.GetSemanticModel(tree));
        var types = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            .ToArray();
        var byName = types.ToLookup(type => type.Identifier.ValueText, StringComparer.Ordinal);
        var names = types.ToDictionary(type => type, TypeName);
        var propertyNames = types.SelectMany(type => type.Members.OfType<PropertyDeclarationSyntax>())
            .Select(property => property.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        var hierarchies = types.ToDictionary(type => type, type => Hierarchy(type).ToArray());
        var initializers = types.ToDictionary(type => type, type => Initializers(type).ToArray());
        var methods = types.ToDictionary(type => type, type => type.Members.OfType<MethodDeclarationSyntax>()
            .ToLookup(method => method.Identifier.ValueText, StringComparer.Ordinal));
        var fields = types.ToDictionary(type => type, type => type.Members.OfType<FieldDeclarationSyntax>()
            .SelectMany(field => field.Declaration.Variables.Select(variable => (variable.Identifier.ValueText, Type: Name(field.Declaration.Type))))
            .Concat(type.Members.OfType<PropertyDeclarationSyntax>()
                .Select(property => (property.Identifier.ValueText, Type: Name(property.Type))))
            .ToLookup(field => field.ValueText, field => field.Type, StringComparer.Ordinal));
        var tests = types.SelectMany(type => type.Members.OfType<MethodDeclarationSyntax>()
                .Where(method => IsTest(method) && !IsMachineBound(type, method))
                .Select(method => (Type: type, Method: method)))
            .ToArray();
        var reaching = MembersReachingBoundary(tests.Select(test => test.Method)
            .Concat(tests.Select(test => test.Type).Distinct().SelectMany(FixtureInitializers)));
        // Fixture initializers belong to the running test, not to a method that another test calls.
        var reachingFixtures = tests.Select(test => test.Type).Distinct()
            .Where(type => FixtureInitializers(type).Any(reaching.Contains)).ToHashSet();
        return tests.Where(test => reaching.Contains(test.Method) || reachingFixtures.Contains(test.Type))
            .Select(test => $"{names[test.Type]}.{test.Method.Identifier.ValueText}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        bool IsMachineBound(TypeDeclarationSyntax type, MethodDeclarationSyntax method)
            => HasMachineBound(method.AttributeLists)
                || hierarchies[type].Any(part => part is not InterfaceDeclarationSyntax && HasMachineBound(part.AttributeLists));

        IEnumerable<MemberDeclarationSyntax> FixtureInitializers(TypeDeclarationSyntax type)
            => hierarchies[type].SelectMany(part => initializers[part]);

        HashSet<MemberDeclarationSyntax> MembersReachingBoundary(IEnumerable<MemberDeclarationSyntax> roots)
        {
            var scanned = new HashSet<MemberDeclarationSyntax>();
            var callers = new Dictionary<MemberDeclarationSyntax, List<MemberDeclarationSyntax>>();
            var boundaries = new Stack<MemberDeclarationSyntax>();
            var pending = roots.Where(scanned.Add).ToArray();
            while (pending.Length > 0)
            {
                // Scans only read the compilation, so the members of one round are independent.
                var round = pending.AsParallel().WithDegreeOfParallelism(ScanParallelism)
                    .Select(member => (Member: member, Targets: Targets(member))).ToArray();
                foreach (var (member, targets) in round)
                {
                    if (targets is null)
                    {
                        boundaries.Push(member);
                        continue;
                    }
                    foreach (var target in targets)
                    {
                        if (!callers.TryGetValue(target, out var sources)) callers[target] = sources = [];
                        sources.Add(member);
                    }
                }
                pending = round.SelectMany(scan => scan.Targets ?? []).Where(scanned.Add).ToArray();
            }

            var reaching = new HashSet<MemberDeclarationSyntax>();
            while (boundaries.TryPop(out var member))
            {
                if (!reaching.Add(member) || !callers.TryGetValue(member, out var sources)) continue;
                foreach (var source in sources) boundaries.Push(source);
            }
            return reaching;
        }

        // The members that one member leads to, or null when it holds a boundary itself.
        HashSet<MemberDeclarationSyntax>? Targets(MemberDeclarationSyntax member)
        {
            var targets = new HashSet<MemberDeclarationSyntax>();
            if (member.Parent is not TypeDeclarationSyntax owner) return targets;
            var containingTypes = owner.AncestorsAndSelf().OfType<TypeDeclarationSyntax>()
                .SelectMany(part => hierarchies[part]).Distinct().ToArray();
            var nodes = member.DescendantNodes().ToArray();
            var invocations = nodes.OfType<InvocationExpressionSyntax>().ToArray();
            if (invocations.Any(IsBoundaryCall)) return null;

            var model = models[member.SyntaxTree];
            var createdTypes = nodes.OfType<BaseObjectCreationExpressionSyntax>()
                .Select(creation => creation is ObjectCreationExpressionSyntax explicitCreation
                    ? Name(explicitCreation.Type)
                    : model.GetTypeInfo(creation).Type is { TypeKind: not TypeKind.Error } implicitType ? implicitType.Name : "")
                .ToArray();
            if (createdTypes.Any(name => name is "Process" or "TcpListener" or "HttpListener")) return null;
            foreach (var created in createdTypes.SelectMany(name => byName[name]))
            {
                foreach (var initializer in hierarchies[created].SelectMany(part => initializers[part])) targets.Add(initializer);
            }

            var localTypes = nodes.OfType<VariableDeclarationSyntax>()
                .SelectMany(declaration => declaration.Variables.Select(variable => (
                    variable.Identifier.ValueText,
                    Type: variable.Initializer?.Value is ObjectCreationExpressionSyntax creation
                        ? Name(creation.Type) : Name(declaration.Type))))
                .Concat(nodes.OfType<ParameterSyntax>().Where(parameter => parameter.Type is not null)
                    .Select(parameter => (parameter.Identifier.ValueText, Type: Name(parameter.Type!))))
                .ToLookup(local => local.ValueText, local => local.Type, StringComparer.Ordinal);
            foreach (var reference in nodes.OfType<IdentifierNameSyntax>()
                .Where(reference => propertyNames.Contains(reference.Identifier.ValueText)))
            {
                if (model.GetSymbolInfo(reference).Symbol?.OriginalDefinition is not IPropertySymbol property) continue;
                foreach (var declaration in property.DeclaringSyntaxReferences
                    .Select(syntax => syntax.GetSyntax().AncestorsAndSelf().OfType<PropertyDeclarationSyntax>().FirstOrDefault())
                    .OfType<PropertyDeclarationSyntax>())
                    targets.Add(declaration);
            }

            foreach (var invocation in invocations)
            {
                // The bound overload is exact and also covers helpers imported by using static.
                // A bound local function is already scanned with its containing member.
                var symbolInfo = model.GetSymbolInfo(invocation);
                var bound = (symbolInfo.Symbol is { } symbol ? [symbol] : symbolInfo.CandidateSymbols)
                    .OfType<IMethodSymbol>()
                    .Where(method => !method.IsAbstract)
                    .SelectMany(method => method.OriginalDefinition.DeclaringSyntaxReferences)
                    .Select(reference => reference.GetSyntax())
                    .OfType<MethodDeclarationSyntax>()
                    .ToArray();
                foreach (var helper in bound) targets.Add(helper);
                if (symbolInfo.Symbol is IMethodSymbol { IsAbstract: false } || bound.Length > 0) continue;

                var expression = invocation.Expression;
                var receiver = expression switch
                {
                    MemberAccessExpressionSyntax { Expression: not (ThisExpressionSyntax or BaseExpressionSyntax) } access
                        => access.Expression,
                    MemberBindingExpressionSyntax => invocation.Ancestors().OfType<ConditionalAccessExpressionSyntax>()
                        .FirstOrDefault(conditional => conditional.WhenNotNull.Span.Contains(invocation.Span))?.Expression,
                    _ => null,
                };
                var candidates = receiver is null
                    ? containingTypes
                    : ReceiverTypes(receiver).SelectMany(part => hierarchies[part]);
                var name = Name(expression);
                foreach (var candidate in candidates.Distinct())
                foreach (var helper in methods[candidate][name])
                    targets.Add(helper);
            }
            return targets;

            IEnumerable<TypeDeclarationSyntax> ReceiverTypes(ExpressionSyntax receiver)
            {
                if (receiver is ObjectCreationExpressionSyntax creation)
                    return byName[Name(creation.Type)];
                if (model.GetTypeInfo(receiver).Type is INamedTypeSymbol { TypeKind: not TypeKind.Error } receiverType
                    && receiverType.DeclaringSyntaxReferences.Length > 0)
                    return Declarations(receiverType);
                if (receiver is InvocationExpressionSyntax
                    && models[receiver.SyntaxTree].GetTypeInfo(receiver).Type is INamedTypeSymbol
                        { TypeKind: not TypeKind.Error } resultType)
                    return Declarations(resultType);
                var name = Name(receiver);
                if (localTypes[name].Contains("var", StringComparer.Ordinal)
                    && models[receiver.SyntaxTree].GetSymbolInfo(receiver).Symbol is ILocalSymbol
                        { Type: INamedTypeSymbol { TypeKind: not TypeKind.Error } inferred })
                    return Declarations(inferred);
                return localTypes[name].Concat(containingTypes.SelectMany(part => fields[part][name])).Append(name)
                    .SelectMany(receiverType => byName[receiverType]);
            }
        }

        IEnumerable<TypeDeclarationSyntax> Hierarchy(TypeDeclarationSyntax type)
        {
            var symbol = models[type.SyntaxTree].GetDeclaredSymbol(type);
            if (symbol is null)
            {
                yield return type;
                yield break;
            }

            for (var current = symbol; current is not null; current = current.BaseType)
            {
                foreach (var part in Declarations(current)) yield return part;
            }

            foreach (var part in symbol.AllInterfaces.SelectMany(Declarations)) yield return part;
        }
    }

    private static IEnumerable<TypeDeclarationSyntax> Declarations(INamedTypeSymbol symbol)
        => symbol.OriginalDefinition.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax())
            .OfType<TypeDeclarationSyntax>();

    private static IEnumerable<MemberDeclarationSyntax> Initializers(TypeDeclarationSyntax type)
        => type.Members.Where(member => member is ConstructorDeclarationSyntax
            || member is FieldDeclarationSyntax field && field.Declaration.Variables.Any(variable => variable.Initializer is not null)
            || member is PropertyDeclarationSyntax { Initializer: not null });

    private static bool IsTest(MethodDeclarationSyntax method)
        => method.AttributeLists.SelectMany(list => list.Attributes)
            .Any(attribute => Name(attribute.Name) is "Fact" or "Theory" or "SkippableFact" or "SkippableTheory"
                or "FactAttribute" or "TheoryAttribute" or "SkippableFactAttribute" or "SkippableTheoryAttribute");

    private static bool HasMachineBound(SyntaxList<AttributeListSyntax> attributes)
        => DotNetReviewSource.Categories(attributes).Contains("MachineBound", StringComparer.Ordinal);

    private static bool IsBoundaryCall(InvocationExpressionSyntax call)
    {
        var method = Name(call.Expression);
        if (method == "UseKestrel" || ProcessReferenceTraitGuard.LauncherCalls.Contains(method, StringComparer.Ordinal))
            return true;
        if (call.Expression is not MemberAccessExpressionSyntax access) return false;
        return (Name(access.Expression), method) switch
        {
            ("Process", "Start") => true,
            ("BuiltProcessLauncher", "StartProcess" or "RunAsync" or "FreePort") => true,
            ("GitProcessBoundary" or "GitNetworkProcessRunner", "Run" or "RunAsync" or "RunBinary") => true,
            ("GitProcessLockOwnerProbe", "ReadProcessOutput") => true,
            _ => false,
        };
    }

    private static string TypeName(TypeDeclarationSyntax type)
        => string.Join('.', type.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
            TypeDeclarationSyntax declaration => declaration.Identifier.ValueText,
            _ => null,
        }).OfType<string>());

    private static string Name(SyntaxNode node) => node switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => Name(qualified.Right),
        AliasQualifiedNameSyntax qualified => Name(qualified.Name),
        MemberAccessExpressionSyntax member => Name(member.Name),
        MemberBindingExpressionSyntax binding => Name(binding.Name),
        _ => "",
    };
}
