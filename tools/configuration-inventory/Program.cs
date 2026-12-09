using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var root = Path.GetFullPath(args.Single());
var shared = ReadSources("contracts").Concat(ReadSources("orchestration-decisions")).ToArray();
var entries = new List<Entry>();
foreach (var area in new[] { "backend", "runner", "task-server" })
{
    var sources = ReadSources(area).Concat(ReadSources("cli-hosting")).ToArray();
    var scanner = new ConfigurationScanner(sources.Concat(shared));
    foreach (var source in sources)
        scanner.Scan(area, source, entries);
}
Console.WriteLine(JsonSerializer.Serialize(entries));

IEnumerable<SyntaxNode> ReadSources(string directory) =>
    Directory.EnumerateFiles(Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
        .Where(path => !path.Split('/').Any(part => part is "bin" or "obj"))
        .Order(StringComparer.Ordinal)
        .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, path)), path: path).GetRoot());

internal sealed record Entry(string Area, string Key, string? Default, string Source, int Rank = 0);

internal sealed class ConfigurationScanner
{
    private readonly ILookup<string, TypeDeclarationSyntax> _types;
    private readonly ILookup<string, VariableDeclaratorSyntax> _constants;
    private readonly Dictionary<SyntaxNode, Dictionary<string, ExpressionSyntax>> _locals = new();
    private readonly Dictionary<SyntaxNode, ILookup<string, InvocationExpressionSyntax>> _calls = new();

    public ConfigurationScanner(IEnumerable<SyntaxNode> files)
    {
        var declarations = files.SelectMany(file => file.DescendantNodes().OfType<TypeDeclarationSyntax>()).ToArray();
        _types = declarations.ToLookup(type => type.Identifier.ValueText);
        _constants = declarations.SelectMany(type => type.Members.OfType<FieldDeclarationSyntax>())
            .Where(field => field.Modifiers.Any(SyntaxKind.ConstKeyword) || field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))
            .SelectMany(field => field.Declaration.Variables)
            .ToLookup(variable => variable.Identifier.ValueText);
    }

    public void Scan(string area, SyntaxNode file, List<Entry> entries)
    {
        void Add(string? key, string? fallback, SyntaxNode node, int rank = 0)
        {
            if (string.IsNullOrEmpty(key) || key.StartsWith('{') && !key.Contains(':'))
                return;
            entries.Add(new(area, key, fallback, node.SyntaxTree.FilePath, rank));
        }

        foreach (var index in file.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
        {
            if (index.ArgumentList.Arguments is [var argument] && ConfigurationPath(index.Expression) is { } section)
                Add(Join(section, Key(argument.Expression)), CoalesceDefault(index) ?? "unset", index);
        }

        foreach (var call in file.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var member = call.Expression as MemberAccessExpressionSyntax;
            var name = (member?.Name ?? call.Expression as SimpleNameSyntax)?.Identifier.ValueText;
            var arguments = call.ArgumentList.Arguments.Select(argument => argument.Expression).ToArray();
            if (arguments.Length > 0 && name is "GetValue" or "GetSection" && member is not null)
            {
                var section = ConfigurationPath(member.Expression);
                if (section is null && name == "GetValue" && Key(arguments[0])?.Contains(':') == true)
                    section = "";
                if (section is null)
                    continue;
                var key = Join(section, Key(arguments[0]));
                var type = (member.Name as GenericNameSyntax)?.TypeArgumentList.Arguments.FirstOrDefault();
                var fallback = name == "GetSection" ? null
                    : arguments.Length == 2 ? Value(arguments[1])
                    : CoalesceDefault(call) ?? ImplicitDefault(type);
                if (key is null && name == "GetValue" && arguments[0] is IdentifierNameSyntax parameter
                    && call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is { } method)
                {
                    foreach (var invocation in CallsTo(method))
                    {
                        var forwardedKey = ArgumentFor(method, invocation, parameter.Identifier.ValueText);
                        var forwardedFallback = arguments.Length == 2 && arguments[1] is IdentifierNameSyntax defaultParameter
                            ? ArgumentFor(method, invocation, defaultParameter.Identifier.ValueText) : null;
                        if (forwardedKey is not null)
                            Add(Join(section, Key(forwardedKey)), forwardedFallback is null ? fallback : Value(forwardedFallback), call, 1);
                    }
                }
                else
                {
                    Add(key, fallback, call, fallback is null ? 0 : 1);
                }
            }
            else if (arguments.Length > 0 && (name == "GetEnvironmentVariable" && member?.Expression.ToString() == "Environment"
                || area == "runner" && name is "Env" or "EnvInt" or "EnvIntAllowingZero" or "EnvDouble" or "Variable" or "Val"))
            {
                var position = name == "Val" ? 1 : 0;
                if (arguments.Length <= position)
                    continue;
                var fallback = arguments.Length > position + 1 ? Value(arguments[position + 1])
                    : call.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax wrapper } &&
                        wrapper.Expression.ToString() is "OptIn" or "OptOut"
                        ? (wrapper.Expression.ToString() == "OptOut" ? "true" : "false")
                        : CoalesceDefault(call) ?? (name is "Val" or "Env" ? "\"\"" : "unset");
                Add(Key(arguments[position]), fallback, call, arguments.Length > position + 1 || fallback is "true" or "false" ? 1 : 0);
            }
            else if (area == "backend" && name == "For" && member?.Expression.ToString() == "MonolithTransitionSwitch"
                && arguments is [_, var transition] && Key(transition) is { } profile)
            {
                Add("Orchestration:Transitions:" + profile, null, call);
            }
            else if (arguments.Length == 5 && name == "ReadCredential" && ConfigurationPath(arguments[0]) is not null)
            {
                foreach (var key in arguments.Skip(1))
                    Add(Key(key), "unset", call);
            }

            // Discover bound options from the registration or the configuration section's Get<T>().
            if (member?.Name is GenericNameSyntax { TypeArgumentList.Arguments: [var optionType] })
            {
                var section = name switch
                {
                    "Get" => ConfigurationPath(member.Expression),
                    "Configure" when arguments.Length == 1 => ConfigurationPath(arguments[0]),
                    "BindConfiguration" when arguments.Length == 1 => Key(arguments[0]),
                    _ => null
                };
                if (!string.IsNullOrEmpty(section))
                    Options(optionType.ToString(), section, Add, []);
            }
            if (name == "Bind" && member?.Expression is InvocationExpressionSyntax
                    { Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax
                        { Identifier.ValueText: "AddOptions", TypeArgumentList.Arguments: [var boundType] } } }
                && arguments is [var boundSection] && ConfigurationPath(boundSection) is { Length: > 0 } path)
                Options(boundType.ToString(), path, Add, []);
        }
    }

    private void Options(string type, string section, Action<string?, string?, SyntaxNode, int> add, HashSet<string> parents)
    {
        if (!parents.Add(type))
            return;
        foreach (var declaration in _types[type.Split('.').Last()])
        foreach (var property in declaration.Members.OfType<PropertyDeclarationSyntax>()
                     .Where(property => property.Modifiers.Any(SyntaxKind.PublicKeyword)
                         && !property.Modifiers.Any(SyntaxKind.StaticKeyword)
                         && property.AccessorList?.Accessors.Any(accessor =>
                             accessor.IsKind(SyntaxKind.SetAccessorDeclaration) || accessor.IsKind(SyntaxKind.InitAccessorDeclaration)) == true))
        {
            var key = section + ":" + property.Identifier.ValueText;
            if (property.Initializer?.Value is ImplicitObjectCreationExpressionSyntax or ObjectCreationExpressionSyntax
                && _types.Contains(property.Type.ToString()))
                Options(property.Type.ToString(), key, add, parents);
            else
                add(key, property.Initializer is { Value: var initializer } ? Value(initializer)
                    : ImplicitDefault(property.Type), property, 2);
        }
        parents.Remove(type);
    }

    private string? ConfigurationPath(ExpressionSyntax expression, int depth = 0)
    {
        if (depth > 8)
            return null;
        switch (expression)
        {
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax
                { Name.Identifier.ValueText: "GetSection", Expression: var receiver }, ArgumentList.Arguments: [var section] }:
                return ConfigurationPath(receiver, depth + 1) is { } parent ? Join(parent, Key(section.Expression)) : null;
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Configuration" }:
                return "";
            case IdentifierNameSyntax id:
                var name = id.Identifier.ValueText;
                var local = Local(id, name);
                if (local is not null)
                    return ConfigurationPath(local, depth + 1);
                if (id.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is { } method
                    && method.ParameterList.Parameters.Any(p => p.Identifier.ValueText == name
                        && p.Type?.ToString() == "IConfigurationSection"))
                {
                    var paths = CallsTo(method).Select(call => ArgumentFor(method, call, name))
                        .OfType<ExpressionSyntax>().Select(argument => ConfigurationPath(argument, depth + 1))
                        .Where(path => path is not null).Distinct().Take(2).ToArray();
                    return paths.Length == 1 ? paths[0] : null;
                }
                if (name is "configuration" or "Configuration" or "_configuration" or "config" or "_config"
                    || id.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault()?.ParameterList.Parameters.Any(
                        p => p.Identifier.ValueText == name && p.Type?.ToString() == "IConfiguration") == true
                    || id.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Members.OfType<FieldDeclarationSyntax>()
                        .Any(field => field.Declaration.Type.ToString() == "IConfiguration"
                            && field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == name)) == true)
                    return "";
                return null;
            default:
                return null;
        }
    }

    private IEnumerable<InvocationExpressionSyntax> CallsTo(MethodDeclarationSyntax method)
    {
        if (method.Parent is not TypeDeclarationSyntax type)
            return [];
        if (!_calls.TryGetValue(type, out var calls))
        {
            calls = type.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(invocation => invocation.Expression is IdentifierNameSyntax)
                .ToLookup(invocation => ((IdentifierNameSyntax)invocation.Expression).Identifier.ValueText);
            _calls.Add(type, calls);
        }
        return calls[method.Identifier.ValueText].Where(call =>
            call.ArgumentList.Arguments.Count == method.ParameterList.Parameters.Count);
    }

    private static ExpressionSyntax? ArgumentFor(MethodDeclarationSyntax method, InvocationExpressionSyntax call, string name)
    {
        var named = call.ArgumentList.Arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == name);
        if (named is not null)
            return named.Expression;
        for (var index = 0; index < method.ParameterList.Parameters.Count; index++)
            if (method.ParameterList.Parameters[index].Identifier.ValueText == name
                && call.ArgumentList.Arguments[index].NameColon is null)
                return call.ArgumentList.Arguments[index].Expression;
        return null;
    }

    private ExpressionSyntax? Local(SyntaxNode node, string name)
    {
        var scope = node.Ancestors().FirstOrDefault(candidate =>
            candidate is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or CompilationUnitSyntax);
        if (scope is null)
            return null;
        if (!_locals.TryGetValue(scope, out var variables))
        {
            variables = scope.DescendantNodes(candidate => scope is not CompilationUnitSyntax || candidate is not TypeDeclarationSyntax)
                .OfType<VariableDeclaratorSyntax>().Where(variable => variable.Initializer is not null)
                .GroupBy(variable => variable.Identifier.ValueText)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Initializer!.Value);
            _locals.Add(scope, variables);
        }
        return variables.GetValueOrDefault(name);
    }

    private ExpressionSyntax? Resolve(ExpressionSyntax expression)
    {
        var (type, name) = expression switch
        {
            IdentifierNameSyntax id => (expression.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText,
                id.Identifier.ValueText),
            MemberAccessExpressionSyntax member => (member.Expression.ToString().Split('.').Last(), member.Name.Identifier.ValueText),
            _ => (null, null)
        };
        if (name is null)
            return null;
        var candidates = _constants[name].Where(variable =>
            variable.Ancestors().OfType<TypeDeclarationSyntax>().First().Identifier.ValueText == type).ToArray();
        return candidates.Length == 1 ? candidates[0].Initializer?.Value : expression is IdentifierNameSyntax
            ? Local(expression, name) : null;
    }

    private string? Key(ExpressionSyntax expression, int depth = 0)
    {
        if (depth > 8)
            return null;
        return expression switch
        {
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
            InterpolatedStringExpressionSyntax interpolated => string.Concat(interpolated.Contents.Select(content => content switch
            {
                InterpolatedStringTextSyntax item => item.TextToken.ValueText,
                InterpolationSyntax item => Key(item.Expression, depth + 1) ?? "{" + item.Expression + "}",
                _ => ""
            })),
            InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" },
                ArgumentList.Arguments: [var argument] } => argument.Expression.ToString().Split('.').Last(),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) =>
                (Key(binary.Left, depth + 1) ?? "{" + binary.Left + "}") + (Key(binary.Right, depth + 1) ?? "{" + binary.Right + "}"),
            _ => Resolve(expression) is { } resolved ? Key(resolved, depth + 1) : null
        };
    }

    private string Value(ExpressionSyntax expression, int depth = 0)
    {
        if (depth < 8 && Resolve(expression) is { } resolved)
            return Value(resolved, depth + 1);
        return expression switch
        {
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) =>
                JsonSerializer.Serialize(literal.Token.ValueText),
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.NullLiteralExpression) => "unset",
            LiteralExpressionSyntax literal when literal.Token.Value is IFormattable number =>
                number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => expression.ToString()
        };
    }

    private string? CoalesceDefault(ExpressionSyntax expression)
    {
        for (var parent = expression.Parent; parent is ExpressionSyntax; parent = parent.Parent)
        {
            if (parent is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.CoalesceExpression))
                return binary.Left.Span.Contains(expression.Span) ? Value(binary.Right) : null;
            if (parent is not (ConditionalAccessExpressionSyntax or MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax))
                return null;
        }
        return null;
    }

    private static string ImplicitDefault(TypeSyntax? type) => type?.ToString() switch
    {
        "bool" => "false",
        "int" or "long" or "double" or "float" or "decimal" or "byte" or "short" => "0",
        _ => "unset"
    };

    private static string? Join(string section, string? key) =>
        key is null ? null : section.Length == 0 ? key : section + ":" + key;
}
