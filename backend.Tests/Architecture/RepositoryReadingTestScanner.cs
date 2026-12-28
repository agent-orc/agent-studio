using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// Finds the test methods of one test project that read tracked repository
/// files. A test qualifies when it, or a helper, field or fixture class it uses,
/// takes the repository root and builds something other than a fixture path from
/// it. The scan is syntactic: it resolves names inside the test type, its base
/// and containing types and the types it names, without compiling the project.
/// </summary>
internal static class RepositoryReadingTestScanner
{
    /// <summary>One test method, whether it reads repository files, and its effective category traits.</summary>
    internal sealed record TestMethod(string Name, bool ReadsRepository, bool HasGuard, bool IsMachineBound);

    private enum Reach { None, Root, Reads }

    /// <summary>Shared helpers outside the scanned project that return the repository root.</summary>
    private static readonly HashSet<string> SharedRootHelpers = new(StringComparer.Ordinal)
    {
        "RepositoryRoot.Find", "RepositoryRoot.TryFind", "DriftRepoRootLocator.Resolve",
    };

    /// <summary>Shared helpers that take the root but only reach build output or the shared CLI captures.</summary>
    private static readonly HashSet<string> NonReadingConsumers = new(StringComparer.Ordinal)
    {
        "BuiltProcessLauncher", "CliCaptureFixtureLocator",
    };

    /// <summary>Checks on the root itself; they open no file.</summary>
    private static readonly HashSet<string> RootChecks = new(StringComparer.Ordinal)
    {
        "Assert.NotNull", "Assert.Null", "Directory.Exists", "string.IsNullOrEmpty", "Assert.SkipWhen", "Skip.If",
    };

    public static IReadOnlyList<TestMethod> Scan(IEnumerable<string> sources)
    {
        var project = new Project(sources.AsParallel().AsOrdered()
            .Select(source => (SyntaxNode)CSharpSyntaxTree.ParseText(source).GetRoot()).ToArray());
        project.Propagate();
        return project.Tests().ToArray();
    }

    private sealed class TypeInfo(string name, TypeInfo? container)
    {
        public string Name { get; } = name;
        public TypeInfo? Container { get; } = container;
        public Dictionary<string, TypeInfo> Nested { get; } = new(StringComparer.Ordinal);
        public List<TypeDeclarationSyntax> Parts { get; } = [];
        public ILookup<string, Member> Members { get; set; } = Array.Empty<Member>().ToLookup(member => member.Name);
        public List<TypeInfo> Bases { get; } = [];
        /// <summary>Types an instance is set up with: base type arguments, constructor parameters and fields.</summary>
        public List<TypeInfo> Collaborators { get; } = [];
        public Reach Setup => Members[ConstructorName].Concat(Members["InitializeAsync"])
            .Any(member => member.Reach == Reach.Reads) ? Reach.Reads : Reach.None;
    }

    private const string ConstructorName = ".ctor";

    private sealed class Member(TypeInfo type, string name, MemberDeclarationSyntax syntax, SyntaxNode body)
    {
        public TypeInfo Type { get; } = type;
        public string Name { get; } = name;
        public MemberDeclarationSyntax Syntax { get; } = syntax;
        public SyntaxNode Body { get; } = body;
        public Reach Reach { get; set; }
        public SimpleNameSyntax[] Names { get; } = body.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().ToArray();
        public HashSet<string> Declared { get; } = body.DescendantNodesAndSelf()
            .Select(node => node switch
            {
                VariableDeclaratorSyntax variable => variable.Identifier.ValueText,
                ParameterSyntax parameter => parameter.Identifier.ValueText,
                SingleVariableDesignationSyntax designation => designation.Identifier.ValueText,
                ForEachStatementSyntax loop => loop.Identifier.ValueText,
                _ => null,
            })
            .Concat(syntax is BaseMethodDeclarationSyntax method
                ? method.ParameterList.Parameters.Select(parameter => parameter.Identifier.ValueText) : [])
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    private sealed class Project
    {
        private readonly Dictionary<string, TypeInfo> _types = new(StringComparer.Ordinal);
        private readonly List<TypeInfo> _all = [];
        private readonly List<Member> _members = [];

        public Project(IReadOnlyList<SyntaxNode> roots)
        {
            foreach (var declaration in roots.SelectMany(root => root.DescendantNodes(node => node is not BaseMethodDeclarationSyntax)
                         .OfType<TypeDeclarationSyntax>()).Where(type => type.Parent is not TypeDeclarationSyntax))
                Add(declaration, null);
            foreach (var type in _all)
            {
                var members = type.Parts.SelectMany(part => part.Members).SelectMany(member => MembersOf(type, member)).ToArray();
                type.Members = members.ToLookup(member => member.Name, StringComparer.Ordinal);
                _members.AddRange(members);
            }
            foreach (var type in _all) Link(type);
        }

        private void Add(TypeDeclarationSyntax declaration, TypeInfo? container)
        {
            var scope = container?.Nested ?? _types;
            var name = declaration.Identifier.ValueText;
            if (!scope.TryGetValue(name, out var type))
            {
                scope[name] = type = new TypeInfo(name, container);
                _all.Add(type);
            }
            type.Parts.Add(declaration);
            foreach (var nested in declaration.Members.OfType<TypeDeclarationSyntax>()) Add(nested, type);
        }

        private static IEnumerable<Member> MembersOf(TypeInfo type, MemberDeclarationSyntax syntax) => syntax switch
        {
            MethodDeclarationSyntax method => [new Member(type, method.Identifier.ValueText, method, method)],
            ConstructorDeclarationSyntax constructor => [new Member(type, ConstructorName, constructor, constructor)],
            PropertyDeclarationSyntax property => [new Member(type, property.Identifier.ValueText, property, property)],
            BaseFieldDeclarationSyntax field => field.Declaration.Variables
                .Select(variable => new Member(type, variable.Identifier.ValueText, field, variable)),
            _ => [],
        };

        private void Link(TypeInfo type)
        {
            foreach (var part in type.Parts)
            {
                foreach (var entry in part.BaseList?.Types ?? [])
                {
                    if (entry.Type is SimpleNameSyntax name && Resolve(type, name.Identifier.ValueText) is { } parent && parent != type)
                        type.Bases.Add(parent);
                    type.Collaborators.AddRange(NamedTypes(type, entry.Type.DescendantNodes()));
                }
                type.Collaborators.AddRange(NamedTypes(type, part.ParameterList?.DescendantNodes() ?? []));
            }
            foreach (var member in type.Members.SelectMany(group => group))
            {
                if (member.Syntax is BaseFieldDeclarationSyntax field)
                    type.Collaborators.AddRange(NamedTypes(type, field.Declaration.Type.DescendantNodesAndSelf()));
                if (member.Syntax is ConstructorDeclarationSyntax constructor)
                    type.Collaborators.AddRange(NamedTypes(type, constructor.ParameterList.DescendantNodes()));
            }
        }

        private IEnumerable<TypeInfo> NamedTypes(TypeInfo scope, IEnumerable<SyntaxNode> nodes)
            => nodes.OfType<SimpleNameSyntax>().Select(name => Resolve(scope, name.Identifier.ValueText)).OfType<TypeInfo>();

        private TypeInfo? Resolve(TypeInfo? scope, string name)
        {
            for (; scope is not null; scope = scope.Container)
            {
                if (scope.Name == name) return scope;
                if (scope.Nested.TryGetValue(name, out var nested)) return nested;
            }
            return _types.GetValueOrDefault(name);
        }

        /// <summary>Raises the reach of each member until no member changes.</summary>
        public void Propagate()
        {
            var users = _members.SelectMany(member => member.Names.Select(name => name.Identifier.ValueText)
                    .Concat(member.Declared).Distinct(StringComparer.Ordinal).Select(name => (name, member)))
                .ToLookup(pair => pair.name, pair => pair.member, StringComparer.Ordinal);
            var pending = new Queue<Member>(_members);
            var queued = _members.ToHashSet();
            while (pending.TryDequeue(out var member))
            {
                queued.Remove(member);
                foreach (var (target, reach) in Evaluate(member))
                {
                    if (reach <= target.Reach) continue;
                    target.Reach = reach;
                    // A constructor is used through the name of its type.
                    foreach (var user in users[target.Name == ConstructorName ? target.Type.Name : target.Name])
                        if (queued.Add(user)) pending.Enqueue(user);
                }
            }
        }

        public IEnumerable<TestMethod> Tests()
        {
            foreach (var member in _members)
            {
                if (member.Syntax is not MethodDeclarationSyntax method) continue;
                var attributes = Attributes(method);
                if (!attributes.Any(attribute => ArchitectureTestSelectionGuardTests.IsTestAttribute(attribute))) continue;
                var inherited = member.Type.Parts.SelectMany(Attributes).Concat(attributes).ToArray();
                yield return new TestMethod($"{member.Type.Name}.{member.Name}",
                    member.Reach == Reach.Reads || SetupReads(member.Type),
                    ArchitectureTestSelectionGuardTests.HasCategoryTrait(inherited, "Guard"),
                    ArchitectureTestSelectionGuardTests.HasCategoryTrait(inherited, "MachineBound"));
            }
        }

        /// <summary>xUnit runs the constructor of the class, its bases and its fixtures for every test.</summary>
        private static bool SetupReads(TypeInfo type) => type.Setup == Reach.Reads
            || type.Bases.Any(parent => parent != type && SetupReads(parent))
            || type.Collaborators.Any(fixture => fixture.Setup == Reach.Reads);

        private static AttributeSyntax[] Attributes(MemberDeclarationSyntax member)
            => member.AttributeLists.SelectMany(list => list.Attributes).ToArray();

        private IEnumerable<(Member Target, Reach Reach)> Evaluate(Member member)
        {
            if (WalksUpToTheRoot(member))
                return [(member, ReturnsAValue(member) ? Reach.Root : Reach.Reads)];

            var changes = new List<(Member, Reach)>();
            var rootLocals = new HashSet<string>(StringComparer.Ordinal);
            var named = new Lazy<TypeInfo[]>(() => NamedTypes(member.Type, member.Names)
                .Concat(member.Type.Collaborators).Distinct().ToArray());
            foreach (var name in member.Names)
            {
                var reach = ReachOf(member, name, rootLocals, named);
                if (reach == Reach.None) continue;
                var value = Outermost(name);
                // Storing into a field or local is not a use of it.
                if (value.Parent is AssignmentExpressionSyntax store && store.Left == value) continue;
                var (target, result) = reach == Reach.Root ? Follow(member, value, rootLocals) : (AssignedMember(member, value) ?? member, Reach.Reads);
                if (target is not null && result != Reach.None) changes.Add((target, result));
            }
            return changes;
        }

        private Reach ReachOf(Member member, SimpleNameSyntax name, HashSet<string> rootLocals, Lazy<TypeInfo[]> named)
        {
            var text = name.Identifier.ValueText;
            if (name.Parent is MemberAccessExpressionSyntax access && access.Name == name)
            {
                if (access.Expression is ThisExpressionSyntax or BaseExpressionSyntax) return Strongest(Lookup(member.Type, text));
                var owner = access.Expression switch
                {
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    MemberAccessExpressionSyntax qualified => qualified.Name.Identifier.ValueText,
                    _ => "",
                };
                if (SharedRootHelpers.Contains($"{owner}.{text}")) return Reach.Root;
                if (!member.Declared.Contains(owner) && Resolve(member.Type, owner) is { } type) return Strongest(Lookup(type, text));
                // An instance of a type this member or its fields name.
                return named.Value.Where(candidate => candidate != member.Type)
                    .SelectMany(candidate => Lookup(candidate, text)).Any(found => found.Reach == Reach.Reads) ? Reach.Reads : Reach.None;
            }
            if (name.Parent is ObjectCreationExpressionSyntax creation && creation.Type == name)
                return Resolve(member.Type, text)?.Setup ?? Reach.None;
            if (name.Parent is NameColonSyntax or NameEqualsSyntax or AttributeSyntax or QualifiedNameSyntax) return Reach.None;
            if (rootLocals.Contains(text)) return Reach.Root;
            if (member.Declared.Contains(text)) return Reach.None;
            for (var scope = member.Type; scope is not null; scope = scope.Container)
                if (Lookup(scope, text).ToArray() is { Length: > 0 } found)
                    return Strongest(found.Where(candidate => candidate != member));
            return Reach.None;
        }

        private static Reach Strongest(IEnumerable<Member> members)
            => members.Select(member => member.Reach).DefaultIfEmpty(Reach.None).Max();

        private static IEnumerable<Member> Lookup(TypeInfo type, string name)
            => type.Members[name].Concat(type.Bases.Where(parent => parent != type).SelectMany(parent => Lookup(parent, name)));

        /// <summary>Follows one root value to its consumer: an alias of the root, a fixture path, or a read.</summary>
        private static (Member? Target, Reach Reach) Follow(Member member, ExpressionSyntax value, HashSet<string> rootLocals)
        {
            switch (value.Parent)
            {
                case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } arguments } argument:
                    var consumer = call.Expression.ToString();
                    if (consumer.EndsWith("Path.Combine", StringComparison.Ordinal) || consumer.EndsWith("Path.Join", StringComparison.Ordinal))
                    {
                        var literals = arguments.Arguments.Skip(arguments.Arguments.IndexOf(argument) + 1)
                            .Select(next => next.Expression).TakeWhile(next => next is LiteralExpressionSyntax)
                            .Cast<LiteralExpressionSyntax>().Select(literal => literal.Token.ValueText);
                        return IsFixturePath(string.Join('/', literals)) ? (null, Reach.None) : (AssignedMember(member, call) ?? member, Reach.Reads);
                    }
                    return RootChecks.Contains(consumer) || NonReadingConsumers.Any(type => consumer.Split('.').Contains(type))
                        ? (null, Reach.None) : (AssignedMember(member, value) ?? member, Reach.Reads);
                case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable }:
                    if (variable == member.Body) return (member, Reach.Root);
                    rootLocals.Add(variable.Identifier.ValueText);
                    return (null, Reach.None);
                case EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax }:
                    return (member, Reach.Root);
                case AssignmentExpressionSyntax assignment when assignment.Right == value && assignment.Left is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }:
                    if (AssignedMember(member, value) is { } field) return (field, Reach.Root);
                    rootLocals.Add(((AssignmentExpressionSyntax)value.Parent).Left.ToString());
                    return (null, Reach.None);
                case IsPatternExpressionSyntax:
                    return (null, Reach.None);
                case BinaryExpressionSyntax comparison when comparison.IsKind(SyntaxKind.EqualsExpression) || comparison.IsKind(SyntaxKind.NotEqualsExpression):
                    return (null, Reach.None);
                case ReturnStatementSyntax or ArrowExpressionClauseSyntax when ReturnsAValue(member) && !IsTest(member)
                        && !value.Ancestors().TakeWhile(node => node != member.Body).Any(node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax):
                    return (member, Reach.Root);
                default:
                    return (AssignedMember(member, value) ?? member, Reach.Reads);
            }
        }

        /// <summary>
        /// The field or property a constructor or initializer stores the value in.
        /// Only tests that use that field reach the repository, not the whole class.
        /// </summary>
        private static Member? AssignedMember(Member member, SyntaxNode value)
        {
            if (member.Name != ConstructorName) return null;
            var assignment = value.Ancestors().TakeWhile(node => node is not StatementSyntax).OfType<AssignmentExpressionSyntax>()
                .FirstOrDefault(candidate => candidate.Right.Span.Contains(value.Span));
            var name = assignment?.Left switch
            {
                IdentifierNameSyntax identifier when !member.Declared.Contains(identifier.Identifier.ValueText) => identifier.Identifier.ValueText,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } access => access.Name.Identifier.ValueText,
                _ => null,
            };
            return name is null ? null : member.Type.Members[name].FirstOrDefault();
        }

        private static bool IsTest(Member member)
            => Attributes(member.Syntax).Any(attribute => ArchitectureTestSelectionGuardTests.IsTestAttribute(attribute));

        private static bool ReturnsAValue(Member member) => member.Syntax switch
        {
            MethodDeclarationSyntax method => method.ReturnType.ToString() is not ("void" or "Task" or "ValueTask"),
            ConstructorDeclarationSyntax => false,
            _ => true,
        };

        /// <summary>The whole value expression a name belongs to, through its call, its qualifier and its null handling.</summary>
        private static ExpressionSyntax Outermost(SimpleNameSyntax name)
        {
            ExpressionSyntax value = name;
            while (true)
            {
                switch (value.Parent)
                {
                    case MemberAccessExpressionSyntax access when access.Name == value: value = access; continue;
                    case InvocationExpressionSyntax call when call.Expression == value: value = call; continue;
                    case ParenthesizedExpressionSyntax parenthesized: value = parenthesized; continue;
                    case CastExpressionSyntax cast: value = cast; continue;
                    case PostfixUnaryExpressionSyntax suppressed: value = suppressed; continue;
                    case BinaryExpressionSyntax coalesce when coalesce.IsKind(SyntaxKind.CoalesceExpression): value = coalesce; continue;
                    default: return value;
                }
            }
        }

        /// <summary>
        /// A private copy of the root helper: it starts at its source file, the test
        /// output or the working directory and climbs parent directories.
        /// </summary>
        private static bool WalksUpToTheRoot(Member member)
        {
            var identifiers = member.Names.Select(name => name.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            var starts = identifiers.Contains("BaseDirectory") || identifiers.Contains("GetCurrentDirectory") || identifiers.Contains("CallerFilePath");
            var literals = member.Body.DescendantTokens().Where(token => token.IsKind(SyntaxKind.StringLiteralToken))
                .Select(token => token.ValueText).ToArray();
            // A climb that names a bin folder looks for build output, not for tracked files.
            if (!starts || literals.Contains("bin")) return false;
            var loops = member.Body.DescendantNodes().Any(node => node is WhileStatementSyntax or ForStatementSyntax or DoStatementSyntax);
            var climbs = identifiers.Contains("Parent") || identifiers.Contains("GetParent") || identifiers.Contains("GetDirectoryName");
            return loops && climbs || literals.Any(IsParentPath);
        }
    }

    private static bool IsParentPath(string literal) => literal.Length > 0 && literal.Split('/', '\\').All(segment => segment == "..");

    /// <summary>Fixture data that only tests read: a test project's Fixtures or Golden folder, or testdata.</summary>
    private static bool IsFixturePath(string path)
    {
        var segments = path.Split('/', '\\', StringSplitOptions.RemoveEmptyEntries);
        return segments is ["testdata", ..]
            || segments.Length > 1 && segments[0].EndsWith(".Tests", StringComparison.Ordinal) && segments.Skip(1).Any(segment => segment is "Fixtures" or "Golden");
    }
}
