using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace AgentStudio.Tests.Architecture;

[Trait("Category", "Guard")]
public sealed class RuntimeAssetReadGuardTests
{
    // Also find indirect paths in the owners. A new open in one of these types
    // needs a registration even when the argument is just a local variable.
    private static readonly Dictionary<string, RuntimeAssetContract> Owners = new()
    {
        ["ProjectDefinitionReader"] = RuntimeAssetContracts.Project,
        ["AuthorCheckPlanResolver"] = RuntimeAssetContracts.Project,
        ["ReviewBaseChecks"] = RuntimeAssetContracts.Review,
        ["QualityAnalysisPolicy"] = RuntimeAssetContracts.Quality,
        ["PersonaCatalogue"] = RuntimeAssetContracts.Persona,
    };

    private static readonly Regex Reads = new(
        """\b(?:File\.(?:ReadAll(?:Text|Bytes|Lines)|ReadLines|Open(?:Read|Text)?|Copy)(?:Async)?|new\s+(?:FileStream|StreamReader)|(?:Get|Read)FileAtCommit(?:Async)?|GetManifestResourceStream|Process\.Start)\s*\(|"(?:show|cat-file)"\s*,""");

    // A new file in either policy directory is visible even before it has a
    // contract. Include split path segments and repository path constants.
    private static readonly Regex PathReference = new(
        """[":/](?:\.agent-studio|\.quality)(?:/|")|ProjectPreparationPaths\.Definition|ProjectDefinitionReader\.Parse|DefinitionPath\(|QualityAnalysisPolicyFiles\.RelativePath|ReviewBaseChecks\.InventoryPath|RuntimeAssetContracts\.(?:QualityPath|ReviewPath)|\.persona\.json|\b(?:ProjectDefinitionPath|scriptRoot)\b""");

    private static readonly MetadataReference CoreLibrary = MetadataReference.CreateFromFile(typeof(string).Assembly.Location);

    [Fact]
    public void Runtime_asset_reads_match_the_registered_source_and_reader()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var manifest = Path.Combine(root, "backend.Tests/Architecture/Fixtures/runtime-asset-reads.tsv");
        var registered = File.ReadAllLines(manifest).Where(row => !row.StartsWith('#')).ToArray();
        var sources = new[] { "backend", "runner", "contracts", "task-server", "orchestrator-engine",
            "operations-agent", "operations-server", "update-service", "setup", "studio-bff", "cli-hosting" };
        var files = sources.SelectMany(dir => CSharpSourceScanner.SourceFiles(root, dir)).ToDictionary(
            path => CSharpSourceScanner.Relative(root, path), CSharpSourceScanner.Read, StringComparer.Ordinal);
        var reads = Sites(files).ToList();
        // The quarantine policy predates this inventory and owns its format.
        // Exempt its existing read once so a second read still needs a contract.
        reads.Remove("unregistered path\tCheckout\tcontracts/TaskServer.Contracts/TestQuarantinePolicy.cs:Read\tFile.ReadAllText");
        // Compare multisets so a second raw read inside an approved method still fails.
        foreach (var site in registered)
        {
            var parts = site.Split('\t');
            var asset = Assert.Single(RuntimeAssetContracts.All, asset => asset.PathPattern == parts[0]);
            Assert.Contains(asset.Readers, reader => reader.Source.ToString() == parts[1]);
            Assert.True(reads.Remove(site), $"Obsolete runtime asset read registration: {site}");
        }
        Assert.True(reads.Count == 0, "Register the runtime contract, reader and source for these reads:\n" + string.Join("\n", reads));
    }

    [Theory]
    [InlineData("File.ReadAllText(Path.Combine(repo, \".quality\", name))", "Checkout")]
    [InlineData("git.GetFileAtCommit(repo, sha, ProjectPreparationPaths.Definition)", "GitBlob")]
    [InlineData("File.OpenRead(settings.ProjectDefinitionPath)", "HostCopy")]
    [InlineData("ProcessRunner.RunAsync(\"git\", [\"show\", $\"{sha}:.agent-studio/future.json\"], repo)", "GitBlob")]
    public void New_owners_and_split_or_configured_paths_need_registration(string expression, string source)
    {
        var sites = Sites("NewOwner.cs", $"class NewOwner\n{{\n    public object Read() => {expression};\n}}");
        Assert.Contains(sites, site => site.Contains($"\t{source}\tNewOwner.cs:Read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("=> File.ReadAllText(Path.Combine(repo, AssetPath));")]
    [InlineData("{ var path = Path.Combine(repo, AssetPath); return File.ReadAllText(path); }")]
    [InlineData("=> File.ReadAllText(Path.Combine(repo, PathAlias));")]
    [InlineData("{ var path = Path.Combine(repo, SecondAlias); return File.ReadAllText(path); }")]
    public void Class_level_path_constant_requires_registration_only_for_its_reader(string body)
    {
        var source = $$"""
            class NewOwner
            {
                private const string SecondAlias = PathAlias;
                private const string AssetPath = ".quality/agent-studio.json";
                private const string PathAlias = AssetPath;

                public string Read(string repo) {{body}}
                public string ReadNotes()
                {
                    var folder = Path.GetDirectoryName(AssetPath);
                    if (Directory.Exists(folder))
                        return File.ReadAllText("AssetPath");
                    return "";
                }
            }

            class OtherReader
            {
                private const string AssetPath = "notes.txt";
                private const string PathAlias = AssetPath;

                public string ReadNotes() => File.ReadAllText(PathAlias);
            }
            """;

        Assert.Equal(".quality/agent-studio.json\tCheckout\tNewOwner.cs:Read\tFile.ReadAllText",
            Assert.Single(Sites("NewOwner.cs", source)));
    }

    [Theory]
    [InlineData("Fixture.AssetPaths.RelativePath")]
    [InlineData("Paths.RelativePath")]
    [InlineData("PathAlias")]
    public void Path_constants_declared_in_another_file_require_registration(string reference)
    {
        var sources = new Dictionary<string, string>
        {
            ["AssetPaths.cs"] = """
                namespace Fixture;
                public static class AssetPaths
                {
                    public const string RelativePath = ".quality/agent-studio.json";
                }
                """,
            ["NewOwner.cs"] = $$"""
                using Paths = Fixture.AssetPaths;
                class NewOwner
                {
                    private const string PathAlias = Paths.RelativePath;
                    public string Read() => File.ReadAllText({{reference}});
                }

                class OtherReader
                {
                    private const string RelativePath = "notes.txt";
                    public string Read() => File.ReadAllText(RelativePath);
                }
                """,
        };

        Assert.Equal(".quality/agent-studio.json\tCheckout\tNewOwner.cs:Read\tFile.ReadAllText",
            Assert.Single(Sites(sources)));
    }

    [Theory]
    [InlineData("\".quality/agent-studio.json\"")]
    [InlineData("AssetPath")]
    public void Field_initializer_reads_require_registration(string path)
    {
        var source = $$"""
            class NewOwner
            {
                private const string AssetPath = ".quality/agent-studio.json";
                private static readonly string Data = File.ReadAllText({{path}});
                private readonly string Notes = File.ReadAllText("notes.txt");
            }
            """;

        Assert.Equal(".quality/agent-studio.json\tCheckout\tNewOwner.cs:Data\tFile.ReadAllText",
            Assert.Single(Sites("NewOwner.cs", source)));
    }

    private static IEnumerable<string> Sites(string path, string source) =>
        Sites(new Dictionary<string, string> { [path] = source });

    private static IEnumerable<string> Sites(IReadOnlyDictionary<string, string> sources)
    {
        // The compiler binds qualified names and folds constant aliases across
        // files without building or executing the scanned code.
        var compilation = CSharpCompilation.Create("RuntimeAssetReadScan",
            sources.Select(source => CSharpSyntaxTree.ParseText(source.Value, path: source.Key)),
            [CoreLibrary]);

        return compilation.SyntaxTrees.Where(tree => Reads.IsMatch(sources[tree.FilePath]))
            .SelectMany(tree => Sites(sources[tree.FilePath], compilation.GetSemanticModel(tree)));
    }

    private static IEnumerable<string> Sites(string source, SemanticModel model)
    {
        var root = model.SyntaxTree.GetRoot();
        var code = CSharpSourceScanner.MaskComments(source);
        var masked = CSharpSourceScanner.MaskCommentsAndLiterals(source);
        var types = CSharpSourceScanner.Types(masked).ToArray();
        // The scanner can recognize a primary constructor as a method spanning
        // its whole type. Inspect the methods inside that type individually.
        var methods = CSharpSourceScanner.Methods(masked)
            .Where(method => !types.Any(type => type.Name == method.Name && type.End == method.End));
        var fields = root.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .SelectMany(field => field.Declaration.Variables)
            .Where(variable => variable.Initializer is not null)
            .Select(variable => (Name: variable.Identifier.ValueText, Span: variable.Initializer!.Value.Span));
        var regions = methods.Select(method => (method.Name, Span: TextSpan.FromBounds(method.Start, method.End)))
            .Concat(fields);

        foreach (var region in regions)
        {
            var type = types.LastOrDefault(type => type.Start <= region.Span.Start && type.End >= region.Span.End);
            var owner = type is null ? null : Owners.GetValueOrDefault(type.Name);
            var body = code[region.Span.Start..region.Span.End];
            foreach (Match read in Reads.Matches(body))
            {
                var operation = read.Value.TrimEnd('(', ',', ' ');
                // Outside a raw-read owner, associate the call with its
                // statement, a local initializer or a constant reference.
                var statementStart = body.LastIndexOf(';', read.Index) + 1;
                var end = body.IndexOf(';', read.Index);
                var statement = body[statementStart..(end < 0 ? body.Length : end)];
                var reference = statement;
                if (operation == "Process.Start" && body.Contains("scriptRoot", StringComparison.Ordinal))
                    reference = "scriptRoot";
                if (owner is null && !PathReference.IsMatch(reference))
                {
                    var arguments = new TextSpan(region.Span.Start + statementStart, statement.Length);
                    if (read.Value.EndsWith('('))
                    {
                        var open = region.Span.Start + read.Index + read.Length - 1;
                        var close = CSharpSourceScanner.FindBalancedEnd(masked, open, '(', ')');
                        if (close < 0 || close >= region.Span.End) continue;
                        arguments = TextSpan.FromBounds(open + 1, close);
                    }
                    var argumentCode = masked[arguments.Start..arguments.End];
                    var initializers = Regex.Matches(body[..read.Index], @"\b(?:var|string)\s+(\w+)\s*=([^;]+);")
                        .Cast<Match>()
                        .Where(match => Regex.IsMatch(argumentCode, $@"\b{match.Groups[1].Value}\b"))
                        .Select(match => new TextSpan(region.Span.Start + match.Groups[2].Index, match.Groups[2].Length))
                        .ToArray();
                    var resolved = initializers.Select(span => code[span.Start..span.End])
                        .LastOrDefault(value => PathReference.IsMatch(value))
                        ?? FindPathConstant(model, root, initializers.Prepend(arguments));
                    if (resolved is null) continue;
                    reference = resolved;
                }
                var kind = operation switch
                {
                    "new StreamReader" when owner == RuntimeAssetContracts.Persona => RuntimeAssetSource.EmbeddedResource,
                    "GetManifestResourceStream" => RuntimeAssetSource.EmbeddedResource,
                    "\"show\"" or "\"cat-file\"" => RuntimeAssetSource.GitBlob,
                    _ when operation.Contains("FileAtCommit", StringComparison.Ordinal) => RuntimeAssetSource.GitBlob,
                    _ when type?.Name is "RunbookHostExecutor" or "AuthorCheckPlanResolver"
                        || reference.Contains("ProjectDefinitionPath", StringComparison.Ordinal)
                        || reference.Contains("scriptRoot", StringComparison.Ordinal) => RuntimeAssetSource.HostCopy,
                    _ => RuntimeAssetSource.Checkout,
                };
                // An installed script is consumed by starting its interpreter.
                // Other process launches are outside this read inventory.
                if (operation == "Process.Start" && kind != RuntimeAssetSource.HostCopy) continue;
                var pattern = owner?.PathPattern ?? ReferencedPattern(reference);
                yield return $"{pattern}\t{kind}\t{model.SyntaxTree.FilePath}:{region.Name}\t{operation}";
            }
        }
    }

    private static string? FindPathConstant(SemanticModel model, SyntaxNode root, IEnumerable<TextSpan> spans)
    {
        foreach (var span in spans)
        {
            var references = root.DescendantNodes(span).OfType<ExpressionSyntax>()
                .Where(expression => span.Contains(expression.Span)
                    && expression is IdentifierNameSyntax or MemberAccessExpressionSyntax);
            foreach (var reference in references)
            {
                if (model.GetConstantValue(reference).Value is not string value) continue;
                var literal = SymbolDisplay.FormatLiteral(value, quote: true);
                if (PathReference.IsMatch(literal)) return literal;
            }
        }
        return null;
    }

    private static string ReferencedPattern(string body)
    {
        if (body.Contains("project.yml", StringComparison.Ordinal) || body.Contains("ProjectDefinition", StringComparison.Ordinal) || body.Contains("DefinitionPath(", StringComparison.Ordinal)
            || body.Contains("ProjectPreparationPaths.Definition", StringComparison.Ordinal)) return RuntimeAssetContracts.Project.PathPattern;
        if (body.Contains("review-base.json", StringComparison.Ordinal) || body.Contains("ReviewBaseChecks.InventoryPath", StringComparison.Ordinal)
            || body.Contains("RuntimeAssetContracts.ReviewPath", StringComparison.Ordinal)) return RuntimeAssetContracts.ReviewPath;
        if (body.Contains("agent-studio.json", StringComparison.Ordinal) || body.Contains("QualityAnalysisPolicyFiles.RelativePath", StringComparison.Ordinal)
            || body.Contains("RuntimeAssetContracts.QualityPath", StringComparison.Ordinal)) return RuntimeAssetContracts.QualityPath;
        if (body.Contains(".persona.json", StringComparison.Ordinal)) return RuntimeAssetContracts.PersonaPattern;
        if (body.Contains("scriptRoot", StringComparison.Ordinal)) return RuntimeAssetContracts.Runbook.PathPattern;
        return "unregistered path";
    }
}
