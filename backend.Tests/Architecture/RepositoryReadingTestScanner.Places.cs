using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// The second question of the scan: which places a repository reader reads. Each
/// use of the repository root is resolved to the path it builds, through string
/// literals, constants, collections, loops, InlineData and helper parameters.
/// Whatever does not resolve is <see cref="Places.Undetermined"/>, never nothing.
/// </summary>
internal static partial class RepositoryReadingTestScanner
{
    [Flags]
    internal enum Places { None = 0, Frontend = 1, Docs = 2, Root = 4, Undetermined = 8 }

    /// <summary>The places one expression leads to, and the parameters of its member that name further ones.</summary>
    private readonly record struct Trace(Places Places, IReadOnlyCollection<string> Parameters)
    {
        public static readonly Trace Nothing = new(Places.None, []);
        public static readonly Trace Unknown = new(Places.Undetermined, []);

        public static Trace operator |(Trace left, Trace right) => new(left.Places | right.Places,
            right.Parameters.Count == 0 ? left.Parameters
            : left.Parameters.Count == 0 ? right.Parameters
            : left.Parameters.Union(right.Parameters, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Uses of a root value that open no file, besides <see cref="RootChecks"/>.</summary>
    private static readonly HashSet<string> PathArithmetic = new(StringComparer.Ordinal)
    {
        "GetRelativePath", "StartsWith", "Replace", "Contains", "DoesNotContain", "Equal", "NotEqual",
    };

    /// <summary>Calls that return a selection of the values of their receiver.</summary>
    private static readonly HashSet<string> Selections = new(StringComparer.Ordinal)
    {
        "Where", "Distinct", "Order", "OrderBy", "OrderByDescending", "ToArray", "ToList", "ToHashSet", "AsEnumerable",
        "Skip", "Take", "Reverse", "First", "Last", "Single", "AsSpan",
    };

    /// <summary>The place a path relative to the repository root starts in.</summary>
    private static Places PlaceOf(string path, bool continues)
    {
        var segments = path.Split('/', '\\').SkipWhile(segment => segment.Length == 0 || segment == ".").ToArray();
        if (segments.Length == 0 || segments.Contains("..")) return Places.Undetermined;
        if (segments[0].IndexOfAny(['*', '?']) >= 0) return Places.Undetermined;
        return segments[0] switch
        {
            "frontend" => Places.Frontend,
            "docs" => Places.Docs,
            // A name with an extension is a file of the root; "backend", ".agents" and "runner.Tests" are folders.
            _ when !continues && segments.Length == 1 && Path.GetExtension(segments[0]) is { Length: > 1 } extension
                && extension != segments[0] && extension != ".Tests" => Places.Root,
            _ => Places.None,
        };
    }

    private sealed partial class Project
    {
        /// <summary>
        /// Where a value that holds the repository root is read, from its consumer. The
        /// open set holds only the uses on the way here, because every call of a shared
        /// helper fills its parameters anew. A use that leads back to itself cannot be followed.
        /// </summary>
        private Trace RootUse(Member member, ExpressionSyntax value, HashSet<SyntaxNode> open)
        {
            if (!open.Add(value)) return Trace.Unknown;
            var trace = ConsumerOf(member, value, open);
            open.Remove(value);
            return trace;
        }

        private Trace ConsumerOf(Member member, ExpressionSyntax value, HashSet<SyntaxNode> open)
        {
            switch (value.Parent)
            {
                case ArgumentSyntax { Parent: BaseArgumentListSyntax { Parent: InvocationExpressionSyntax call } arguments } argument:
                    var method = MethodName(call);
                    if (IsPathJoin(call))
                        return Continuation(member, arguments.Arguments.Skip(arguments.Arguments.IndexOf(argument) + 1)
                            .Select(next => (SyntaxNode)next.Expression).ToArray());
                    if (method == "GetFullPath") return RootUse(member, call, open);
                    if (RootChecks.Contains(call.Expression.ToString()) || PathArithmetic.Contains(method) && !Callees(member, call).Any()
                        || NonReadingConsumers.Any(type => call.Expression.ToString().Split('.').Contains(type)))
                        return Trace.Nothing;
                    return ListsOnlyDotNet(call) || ListsFoldersForDotNetFiles(call) ? Trace.Nothing : PassedTo(member, call, argument, open);
                case ExpressionElementSyntax { Parent: CollectionExpressionSyntax { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } } list } element
                    when IsPathJoin(call):
                    return Continuation(member, list.Elements.SkipWhile(next => next != element).Skip(1).Select(ElementValue).ToArray());
                case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } when variable != member.Body:
                    return UsesOf(member, variable.Identifier.ValueText, open);
                case InterpolationSyntax { Parent: InterpolatedStringExpressionSyntax text } hole:
                    var index = text.Contents.IndexOf(hole);
                    return index + 1 < text.Contents.Count && text.Contents[index + 1] is InterpolatedStringTextSyntax after
                        && after.TextToken.ValueText is ['/' or '\\', _, ..] suffix
                        ? new Trace(PlaceOf(suffix, index + 2 < text.Contents.Count && suffix.LastIndexOfAny(['/', '\\']) == 0), []) : Trace.Unknown;
                case BinaryExpressionSyntax comparison when comparison.IsKind(SyntaxKind.EqualsExpression) || comparison.IsKind(SyntaxKind.NotEqualsExpression):
                case IsPatternExpressionSyntax:
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Length" }:
                    return Trace.Nothing;
                default:
                    return Trace.Unknown;
            }
        }

        private Trace UsesOf(Member member, string name, HashSet<SyntaxNode> open)
            => Union(member.Names.Where(use => use.Identifier.ValueText == name && IsPlainName(use))
                .Select(use => (ExpressionSyntax)use)
                .Where(use => use.Parent is not AssignmentExpressionSyntax assignment || assignment.Left != use)
                .Select(use => RootUse(member, Outermost((SimpleNameSyntax)use), open)));

        /// <summary>The root goes into a helper of the project: the helper's own uses of that parameter.</summary>
        private Trace PassedTo(Member member, InvocationExpressionSyntax call, ArgumentSyntax argument, HashSet<SyntaxNode> open)
        {
            var targets = Callees(member, call).Where(target => target.Syntax is MethodDeclarationSyntax method && Accepts(method, call)).ToArray();
            if (targets.Length == 0) return Trace.Unknown;
            var result = Trace.Nothing;
            foreach (var target in targets)
            {
                var method = (MethodDeclarationSyntax)target.Syntax;
                // An heir or another part of the class holds the body that runs.
                if (method.Body is null && method.ExpressionBody is null || method.Modifiers.Any(SyntaxKind.VirtualKeyword)) return Trace.Unknown;
                var parameters = method.ParameterList.Parameters;
                var parameter = parameters.FirstOrDefault(candidate => ArgumentsFor(call, parameters, candidate.Identifier.ValueText).Contains(argument.Expression));
                if (parameter is null) return Trace.Unknown;
                result |= Substitute(member, call, target, UsesOf(target, parameter.Identifier.ValueText, open));
            }
            return result;
        }

        /// <summary>The places of a helper as one of its callers sees them: the caller's arguments fill the parameters.</summary>
        private Trace CalledFrom(Member member, SimpleNameSyntax name, Member target)
        {
            var trace = new Trace(target.Places, target.PathParameters.ToArray());
            if (trace.Parameters.Count == 0) return trace;
            ExpressionSyntax callee = name.Parent is MemberAccessExpressionSyntax access && access.Name == name ? access : name;
            return callee.Parent is InvocationExpressionSyntax call && call.Expression == callee
                ? Substitute(member, call, target, trace) : trace with { Places = trace.Places | Places.Undetermined, Parameters = [] };
        }

        private Trace Substitute(Member member, InvocationExpressionSyntax call, Member target, Trace trace)
        {
            var result = trace with { Parameters = [] };
            if (trace.Parameters.Count == 0) return result;
            if (target.Syntax is not MethodDeclarationSyntax method) return result | Trace.Unknown;
            foreach (var parameter in trace.Parameters)
            {
                var values = ArgumentsFor(call, method.ParameterList.Parameters, parameter);
                result |= values.Count > 0 ? Continuation(member, values)
                    : method.ParameterList.Parameters.First(candidate => candidate.Identifier.ValueText == parameter).Default is { } fallback
                        ? PathStart(target, fallback.Value, continues: false, []) : Trace.Unknown;
            }
            return result;
        }

        /// <summary>Whether an overload takes as many arguments as this call passes.</summary>
        private static bool Accepts(MethodDeclarationSyntax method, InvocationExpressionSyntax call)
        {
            var parameters = method.ParameterList.Parameters;
            var passed = call.ArgumentList.Arguments.Count + (parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) == true ? 1 : 0);
            var open = parameters.LastOrDefault()?.Modifiers.Any(SyntaxKind.ParamsKeyword) == true;
            return (passed <= parameters.Count || open)
                && passed >= parameters.Count(parameter => parameter.Default is null && !parameter.Modifiers.Any(SyntaxKind.ParamsKeyword));
        }

        private static IReadOnlyList<ExpressionSyntax> ArgumentsFor(InvocationExpressionSyntax call, SeparatedSyntaxList<ParameterSyntax> parameters, string name)
        {
            var named = call.ArgumentList.Arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == name);
            if (named is not null) return [named.Expression];
            var position = parameters.IndexOf(parameter => parameter.Identifier.ValueText == name);
            var extension = parameters.Count > 0 && parameters[0].Modifiers.Any(SyntaxKind.ThisKeyword)
                && call.Expression is MemberAccessExpressionSyntax { Expression: var receiver } && call.ArgumentList.Arguments.Count < parameters.Count;
            if (extension && position == 0) return [((MemberAccessExpressionSyntax)call.Expression).Expression];
            var rest = call.ArgumentList.Arguments.Skip(extension ? position - 1 : position).Where(argument => argument.NameColon is null)
                .Select(argument => argument.Expression);
            return (parameters[position].Modifiers.Any(SyntaxKind.ParamsKeyword) ? rest : rest.Take(1)).ToArray();
        }

        /// <summary>The members a call may run, by the same name rules as the reach of the scan.</summary>
        private IEnumerable<Member> Callees(Member member, InvocationExpressionSyntax call)
        {
            var name = MethodName(call);
            if (call.Expression is MemberAccessExpressionSyntax { Expression: not (ThisExpressionSyntax or BaseExpressionSyntax) } access)
            {
                var owner = access.Expression switch
                {
                    SimpleNameSyntax simple => simple,
                    MemberAccessExpressionSyntax qualified => qualified.Name,
                    _ => null,
                };
                return owner is not null && Resolve(member.Type, owner.Identifier.ValueText) is { } type ? Lookup(type, name) : [];
            }
            // A local function or delegate hides the members of the same name.
            if (LocalFunctions(member, name).Any() || member.Declared.Contains(name)) return [];
            for (var scope = member.Type; scope is not null; scope = scope.Container)
                if (Lookup(scope, name).ToArray() is { Length: > 0 } found) return found;
            return [];
        }

        /// <summary>The path segments that follow the root.</summary>
        private Trace Continuation(Member member, IReadOnlyList<SyntaxNode> segments)
            => segments.Count == 0 || segments.Any(segment => segment is LiteralExpressionSyntax { Token.ValueText: ".." }) ? Trace.Unknown
                : PathStart(member, segments[0], segments.Count > 1, []);

        /// <summary>The places a relative path expression can start in.</summary>
        private Trace PathStart(Member member, SyntaxNode? path, bool continues, HashSet<SyntaxNode> visited)
        {
            // A value that leads back to itself adds nothing new.
            if (path is null) return Trace.Unknown;
            if (!visited.Add(path)) return Trace.Nothing;
            Trace Start(SyntaxNode? next, bool more) => PathStart(member, next, more, visited);
            switch (path)
            {
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                    return new Trace(PlaceOf(literal.Token.ValueText, continues), []);
                case LiteralExpressionSyntax:
                    return Trace.Nothing;
                case InterpolatedStringExpressionSyntax { Contents: [InterpolatedStringTextSyntax text, ..] contents }:
                    var start = text.TextToken.ValueText;
                    return contents.Count == 1 ? new Trace(PlaceOf(start, continues), [])
                        : start.IndexOfAny(['/', '\\']) > 0 ? new Trace(PlaceOf(start, continues: true), []) : Trace.Unknown;
                case InterpolatedStringExpressionSyntax { Contents: [InterpolationSyntax hole, InterpolatedStringTextSyntax text, ..] }
                    when text.TextToken.ValueText is ['/' or '\\', ..]:
                    return Start(hole.Expression, true);
                case BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression):
                    if (sum.Left is not LiteralExpressionSyntax prefix) return Start(sum.Left, true);
                    return prefix.Token.ValueText.IndexOfAny(['/', '\\']) > 0 ? new Trace(PlaceOf(prefix.Token.ValueText, continues: true), []) : Trace.Unknown;
                case ParenthesizedExpressionSyntax inner: return Start(inner.Expression, continues);
                case CastExpressionSyntax cast: return Start(cast.Expression, continues);
                case PostfixUnaryExpressionSyntax suppressed: return Start(suppressed.Operand, continues);
                case ConditionalExpressionSyntax choice: return Start(choice.WhenTrue, continues) | Start(choice.WhenFalse, continues);
                case SwitchExpressionSyntax choice:
                    return Union(choice.Arms.Where(arm => arm.Expression is not ThrowExpressionSyntax).Select(arm => Start(arm.Expression, continues)));
                case CollectionExpressionSyntax list: return Union(list.Elements.Select(element => Start(ElementValue(element), continues)));
                case ArrayCreationExpressionSyntax { Initializer: { } items }: return Start(items, continues);
                case ImplicitArrayCreationExpressionSyntax array: return Start(array.Initializer, continues);
                case InitializerExpressionSyntax items: return Union(items.Expressions.Select(item => Start(item, continues)));
                case AssignmentExpressionSyntax entry: return Start(entry.Right, continues) | (entry.Left is ImplicitElementAccessSyntax key
                    ? Union(key.ArgumentList.Arguments.Select(argument => Start(argument.Expression, continues))) : Trace.Nothing);
                case TupleExpressionSyntax tuple: return Union(tuple.Arguments.Select(part => Start(part.Expression, continues)));
                case BaseObjectCreationExpressionSyntax creation when creation.Initializer is not null || creation.ArgumentList?.Arguments.Count > 0:
                    return (creation.Initializer is null ? Trace.Nothing : Start(creation.Initializer, continues))
                        | Union((creation.ArgumentList?.Arguments ?? []).Where(argument => !argument.Expression.ToString().StartsWith("StringComparer.", StringComparison.Ordinal))
                            .Select(argument => Start(argument.Expression, continues)));
                case InvocationExpressionSyntax call: return CallStart(member, call, continues, visited);
                case ElementAccessExpressionSyntax element: return Start(element.Expression, continues);
                case MemberAccessExpressionSyntax access:
                    if (access.Expression is SimpleNameSyntax owner && !member.Declared.Contains(owner.Identifier.ValueText)
                        && Resolve(member.Type, owner.Identifier.ValueText) is { } type)
                        return Stored(Lookup(type, access.Name.Identifier.ValueText), continues, visited);
                    // A part of a tuple, record or pair: any of the values it was built from.
                    return access.Expression is ThisExpressionSyntax ? Stored(Lookup(member.Type, access.Name.Identifier.ValueText), continues, visited)
                        : access.Expression is SimpleNameSyntax part && member.Declared.Contains(part.Identifier.ValueText) ? Start(part, continues) : Trace.Unknown;
                case SimpleNameSyntax name: return NameStart(member, name, continues, visited);
                default: return Trace.Unknown;
            }
        }

        private Trace CallStart(Member member, InvocationExpressionSyntax call, bool continues, HashSet<SyntaxNode> visited)
        {
            var arguments = call.ArgumentList.Arguments.Select(argument => argument.Expression).ToArray();
            if (IsPathJoin(call) && arguments.Length > 0)
                return PathStart(member, arguments[0], continues || arguments.Length > 1, visited);
            if (ListsOnlyDotNet(call)) return Trace.Nothing;
            if (call.Expression is not MemberAccessExpressionSyntax access) return Trace.Unknown;
            var receiver = access.Expression;
            // The name of a listed .NET file or test folder; a name cut from any other path could belong to any place.
            if (call.Expression.ToString() is "Path.GetFileName" or "Path.GetRelativePath" && arguments.Length > 0)
                return NothingOrUnknown(PathStart(member, arguments[^1], continues, visited));
            if (arguments is [MemberAccessExpressionSyntax group] && group.ToString() == "Path.GetFileName" && access.Name.Identifier.ValueText == "Select")
                return NothingOrUnknown(PathStart(member, receiver, continues, visited));
            return access.Name.Identifier.ValueText switch
            {
                var name when Selections.Contains(name) => PathStart(member, receiver, continues, visited),
                "Concat" or "Append" or "Prepend" or "Union" => PathStart(member, receiver, continues, visited)
                    | Union(arguments.Select(argument => PathStart(member, argument, continues, visited))),
                // Only the separator changes, or the first segment stays first.
                "Replace" when arguments.All(argument => argument.IsKind(SyntaxKind.CharacterLiteralExpression)
                    || argument.ToString().StartsWith("Path.", StringComparison.Ordinal)) => PathStart(member, receiver, continues, visited),
                "Split" when arguments.All(argument => argument.ToString() is "'/'" or "'\\\\'") => PathStart(member, receiver, continues: true, visited),
                "Select" or "SelectMany" when arguments is [LambdaExpressionSyntax { ExpressionBody: { } body }] => PathStart(member, body, continues, visited),
                _ => Trace.Unknown,
            };
        }

        private Trace NameStart(Member member, SimpleNameSyntax name, bool continues, HashSet<SyntaxNode> visited)
        {
            var text = name.Identifier.ValueText;
            Trace Start(SyntaxNode? next) => PathStart(member, next, continues, visited);
            foreach (var scope in name.Ancestors().TakeWhile(node => node != member.Body.Parent))
            {
                switch (scope)
                {
                    case LambdaExpressionSyntax lambda when LambdaParameters(lambda).Any(parameter => parameter.Identifier.ValueText == text):
                        return lambda.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } }
                            ? Start(access.Expression) : Trace.Unknown;
                    case LocalFunctionStatementSyntax local when local.ParameterList.Parameters.Any(parameter => parameter.Identifier.ValueText == text):
                        var uses = member.Names.Where(use => use.Identifier.ValueText == local.Identifier.ValueText).ToArray();
                        return Union(uses.Select(use => use.Parent is InvocationExpressionSyntax call && call.Expression == use
                            && ArgumentsFor(call, local.ParameterList.Parameters, text) is { Count: > 0 } values ? Start(values[0]) : Trace.Unknown));
                    case ForEachStatementSyntax loop when loop.Identifier.ValueText == text: return Start(loop.Expression);
                    case ForEachVariableStatementSyntax loop when loop.Variable.DescendantNodes().OfType<SingleVariableDesignationSyntax>()
                        .Any(part => part.Identifier.ValueText == text): return Start(loop.Expression);
                }
            }

            var declared = member.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(variable => variable.Identifier.ValueText == text).ToArray();
            if (declared.Length > 0)
            {
                var assigned = member.Body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(store => store.Left is IdentifierNameSyntax target
                    && target.Identifier.ValueText == text).Select(store => store.Right);
                var values = declared.Select(variable => variable.Initializer?.Value).OfType<ExpressionSyntax>().Concat(assigned).ToArray();
                return values.Length == 0 ? Trace.Unknown : Union(values.Select(Start));
            }
            if (member.Syntax is MethodDeclarationSyntax method && method.ParameterList.Parameters.IndexOf(parameter => parameter.Identifier.ValueText == text) is >= 0 and var position)
                return IsTest(member) ? InlineValues(method, position, continues) : new Trace(Places.None, [text]);
            if (member.Declared.Contains(text)) return Trace.Unknown;
            for (var type = member.Type; type is not null; type = type.Container)
                if (Lookup(type, text).ToArray() is { Length: > 0 } found) return Stored(found, continues, visited);
            return Trace.Unknown;
        }

        /// <summary>The value of a constant, or of a field or property that only its initializer sets.</summary>
        private Trace Stored(IEnumerable<Member> members, bool continues, HashSet<SyntaxNode> visited)
        {
            var found = members.ToArray();
            return found.Length == 0 ? Trace.Unknown : Union(found.Select(stored => stored switch
            {
                { Syntax: FieldDeclarationSyntax field, Body: VariableDeclaratorSyntax { Initializer.Value: var value } }
                    when field.Modifiers.Any(SyntaxKind.ConstKeyword) || field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) => PathStart(stored, value, continues, visited),
                { Syntax: PropertyDeclarationSyntax { ExpressionBody.Expression: var value } } => PathStart(stored, value, continues, visited),
                _ => Trace.Unknown,
            }));
        }

        private static Trace InlineValues(MethodDeclarationSyntax method, int position, bool continues)
        {
            var data = Attributes(method).Where(attribute => !ArchitectureTestSelectionGuardTests.IsTestAttribute(attribute)
                && attribute.Name.ToString() is not "Trait").ToArray();
            return data.Length == 0 ? Trace.Unknown : Union(data.Select(row => row.Name.ToString() == "InlineData"
                && row.ArgumentList?.Arguments.ElementAtOrDefault(position)?.Expression is LiteralExpressionSyntax value && value.IsKind(SyntaxKind.StringLiteralExpression)
                ? new Trace(PlaceOf(value.Token.ValueText, continues), []) : Trace.Unknown));
        }

        /// <summary>The root document a climbing helper recognizes the root by, if it uses one.</summary>
        private static Trace RootMarker(Member member)
            => member.Body.DescendantTokens().Any(token => token.IsKind(SyntaxKind.StringLiteralToken)
                && token.ValueText.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) ? new Trace(Places.Root, []) : Trace.Nothing;

        /// <summary>Whether a climbing helper returns the root itself, not a file or folder it found below it.</summary>
        private static bool ReturnsThePlainRoot(Member member)
            => !member.Names.Any(name => name.Identifier.ValueText is var used && (used.StartsWith("Read", StringComparison.Ordinal)
                    || used.StartsWith("Open", StringComparison.Ordinal) || used.StartsWith("Parse", StringComparison.Ordinal)
                    || used.StartsWith("Load", StringComparison.Ordinal)))
                && !member.Body.DescendantNodes().Where(node => node is ReturnStatementSyntax or ArrowExpressionClauseSyntax)
                .SelectMany(node => node.DescendantNodes()).Any(node => node is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression)
                    && !IsParentPath(literal.Token.ValueText) && !literal.Ancestors().Any(ancestor => ancestor is ThrowExpressionSyntax or ThrowStatementSyntax))
                && (member.Syntax as BaseMethodDeclarationSyntax)?.ParameterList.Parameters.Any(parameter => parameter.AttributeLists.Count == 0) != true;

        private static Trace Union(IEnumerable<Trace> traces) => traces.Aggregate(Trace.Nothing, (left, right) => left | right);

        private static IEnumerable<LocalFunctionStatementSyntax> LocalFunctions(Member member, string name)
            => member.Body.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Where(local => local.Identifier.ValueText == name);

        private static IEnumerable<ParameterSyntax> LambdaParameters(LambdaExpressionSyntax lambda) => lambda switch
        {
            SimpleLambdaExpressionSyntax simple => [simple.Parameter],
            ParenthesizedLambdaExpressionSyntax list => list.ParameterList.Parameters,
            _ => [],
        };

        private static SyntaxNode ElementValue(CollectionElementSyntax element) => element switch
        {
            ExpressionElementSyntax value => value.Expression,
            SpreadElementSyntax spread => spread.Expression,
            _ => element,
        };

        private static bool IsPlainName(SimpleNameSyntax name)
            => name.Parent is not (NameColonSyntax or NameEqualsSyntax) && (name.Parent is not MemberAccessExpressionSyntax access || access.Name != name);

        private static Trace NothingOrUnknown(Trace trace)
            => trace.Places == Places.None && trace.Parameters.Count == 0 ? Trace.Nothing : Trace.Unknown;

        /// <summary>
        /// A listing of test folders or .NET sources and projects. Those files never
        /// belong to the three places: the author check runs every guard for them.
        /// </summary>
        private static bool ListsOnlyDotNet(InvocationExpressionSyntax call)
            => call.Expression.ToString() is var lister && call.ArgumentList.Arguments is [_, { Expression: LiteralExpressionSyntax { Token.ValueText: var pattern } }, ..] arguments
                && (lister is "Directory.EnumerateFiles" or "Directory.GetFiles" && Path.GetExtension(pattern) is ".cs" or ".csproj"
                    || lister is "Directory.EnumerateDirectories" or "Directory.GetDirectories" && pattern == "*.Tests" && arguments.Count == 2);

        /// <summary>A listing of folders that only looks for .NET files in each of them.</summary>
        private static bool ListsFoldersForDotNetFiles(InvocationExpressionSyntax call)
            => call.Expression.ToString() is "Directory.EnumerateDirectories" or "Directory.GetDirectories" && call.ArgumentList.Arguments.Count == 1
                && call.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SelectMany", Parent: InvocationExpressionSyntax
                    { ArgumentList.Arguments: [{ Expression: LambdaExpressionSyntax { ExpressionBody: InvocationExpressionSyntax body } lambda }] } }
                && LambdaParameters(lambda).ToArray() is [var folder] && ListsOnlyDotNet(body)
                && body.DescendantNodes().OfType<IdentifierNameSyntax>().Where(use => use.Identifier.ValueText == folder.Identifier.ValueText)
                    .All(use => use.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax user } && (user == body || user.Expression.ToString() == "Path.GetFileName"));

        private static bool IsPathJoin(InvocationExpressionSyntax call)
            => call.Expression.ToString() is var consumer && (consumer.EndsWith("Path.Combine", StringComparison.Ordinal) || consumer.EndsWith("Path.Join", StringComparison.Ordinal));

        private static string MethodName(InvocationExpressionSyntax call) => call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => "",
        };
    }
}
