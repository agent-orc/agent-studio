using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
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
        """\b(?:File\.(?:ReadAll(?:Text|Bytes|Lines)|ReadLines|Open(?:Read|Text)?|Copy)(?:Async)?|new\s+(?:FileStream|StreamReader)|(?:Get|Read)FileAtCommit(?:Async)?|(?<=\.)ReadFileDigestsAtRevision|GetManifestResourceStream|Process\.Start)\s*\(|"(?:show|cat-file)"\s*,""");

    // A new file in either policy directory is visible even before it has a
    // contract. Include split path segments and repository path constants.
    private static readonly Regex PathReference = new(
        """[":/](?:\.agent-studio|\.quality)(?:/|")|ProjectPreparationPaths\.Definition|ProjectDefinitionReader\.Parse|DefinitionPath\(|QualityAnalysisPolicyFiles\.RelativePath|ReviewBaseChecks\.InventoryPath|RuntimeAssetContracts\.(?:QualityPath|ReviewPath)|\.persona\.json|deploy/runbooks/|ReadFileDigestsAtRevision|SnapshotPath\(|\b(?:ProjectDefinitionPath|scriptRoot)\b""");

    private static readonly Regex StringConstant = new(@"\bconst\s+string\s+(?<name>\w+)\s*=(?<value>[^;]+);");

    [Fact]
    public void Runtime_asset_reads_match_the_registered_source_and_reader()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var manifest = Path.Combine(root, "backend.Tests/Architecture/Fixtures/runtime-asset-reads.tsv");
        var registered = File.ReadAllLines(manifest).Where(row => !row.StartsWith('#')).ToArray();
        var sources = new[] { "backend", "runner", "contracts", "task-server", "orchestrator-engine",
            "operations-agent", "operations-server", "update-service", "setup", "studio-bff", "cli-hosting" };
        var reads = sources.SelectMany(dir => CSharpSourceScanner.SourceFiles(root, dir)).SelectMany(path =>
            Sites(CSharpSourceScanner.Relative(root, path), CSharpSourceScanner.Read(path))).ToList();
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

    private static IEnumerable<string> Sites(string path, string source)
    {
        if ((!PathReference.IsMatch(source) && !Owners.Keys.Any(owner => source.Contains($"class {owner}", StringComparison.Ordinal)))
            || !Reads.IsMatch(source))
            yield break;
        var code = CSharpSourceScanner.MaskComments(source);
        var masked = CSharpSourceScanner.MaskCommentsAndLiterals(source);
        var types = CSharpSourceScanner.Types(masked).ToArray();
        // The scanner can recognize a primary constructor as a method spanning
        // its whole type. Inspect the methods inside that type individually.
        var methods = CSharpSourceScanner.Methods(masked)
            .Where(method => !types.Any(type => type.Name == method.Name && type.End == method.End))
            .ToArray();
        var pathConstants = StringConstant.Matches(masked).Cast<Match>()
            .Where(match => !methods.Any(method => method.Start <= match.Index && method.End >= match.Index + match.Length))
            .Select(match => (Match: match, Name: match.Groups["name"].Value,
                Value: code[match.Groups["value"].Index..(match.Index + match.Length - 1)]))
            .GroupBy(binding => types.LastOrDefault(type =>
                type.Start <= binding.Match.Index && type.End >= binding.Match.Index + binding.Match.Length))
            .Where(group => group.Key is not null)
            .SelectMany(group => ResolvePathConstants(group.Select(binding => (binding.Name, binding.Value)))
                .Select(binding => (Type: group.Key, binding.Name, binding.Value)))
            .ToLookup(binding => binding.Type);
        foreach (var method in methods)
        {
            var type = types.LastOrDefault(type => type.Start <= method.Start && type.End >= method.End);
            var owner = type is null ? null : Owners.GetValueOrDefault(type.Name);
            var body = code[method.Start..method.End];
            var constants = pathConstants[type];
            if (owner is null && !PathReference.IsMatch(body) && !constants.Any()) continue;
            foreach (Match read in Reads.Matches(body))
            {
                var operation = read.Value.TrimEnd('(', ',', ' ');
                // Outside a raw-read owner, associate the call with the path in
                // its statement, a local initializer or a class path constant.
                var statementStart = body.LastIndexOf(';', read.Index) + 1;
                var end = body.IndexOf(';', read.Index);
                var statement = body[statementStart..(end < 0 ? body.Length : end)];
                var reference = statement;
                if (operation == "Process.Start" && type?.Name == "RunbookHostExecutor"
                    && body.Contains("SnapshotPath(", StringComparison.Ordinal))
                    reference = "scriptRoot";
                if (owner is null && !PathReference.IsMatch(reference))
                {
                    var bindings = Regex.Matches(body[..read.Index], @"\b(?:var|string)\s+(\w+)\s*=([^;]+);")
                        .Cast<Match>()
                        .Where(match => Regex.IsMatch(statement, $@"\b{match.Groups[1].Value}\b"))
                        .ToArray();
                    var binding = bindings.LastOrDefault(match => PathReference.IsMatch(match.Groups[2].Value));
                    if (binding is not null)
                    {
                        reference = binding.Value;
                    }
                    else
                    {
                        if (!constants.Any()) continue;
                        var arguments = masked[(method.Start + statementStart)..(method.Start + statementStart + statement.Length)];
                        if (read.Value.EndsWith('('))
                        {
                            var open = method.Start + read.Index + read.Length - 1;
                            var close = CSharpSourceScanner.FindBalancedEnd(masked, open, '(', ')');
                            if (close < 0 || close >= method.End) continue;
                            arguments = masked[(open + 1)..close];
                        }
                        var initializers = bindings.Where(match =>
                                Regex.IsMatch(arguments, $@"\b{match.Groups[1].Value}\b"))
                            .Select(match => CSharpSourceScanner.MaskCommentsAndLiterals(match.Groups[2].Value));
                        var constant = constants.FirstOrDefault(item =>
                        {
                            var identifier = $@"\b{item.Name}\b";
                            return Regex.IsMatch(arguments, identifier) ||
                                initializers.Any(value => Regex.IsMatch(value, identifier));
                        });
                        if (constant.Value is null) continue;
                        reference = constant.Value;
                    }
                }
                var kind = operation switch
                {
                    "new StreamReader" when owner == RuntimeAssetContracts.Persona => RuntimeAssetSource.EmbeddedResource,
                    "GetManifestResourceStream" => RuntimeAssetSource.EmbeddedResource,
                    "\"show\"" or "\"cat-file\"" or "ReadFileDigestsAtRevision" => RuntimeAssetSource.GitBlob,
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
                yield return $"{pattern}\t{kind}\t{path}:{method.Name}\t{operation}";
            }
        }
    }

    private static IEnumerable<(string Name, string Value)> ResolvePathConstants(
        IEnumerable<(string Name, string Value)> declarations)
    {
        var constants = declarations.ToLookup(binding => binding.Name, binding => binding.Value.Trim(), StringComparer.Ordinal);
        foreach (var constant in constants)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var reference = ResolvePathReference(constant.Key, constants, visited);
            if (reference is not null)
                yield return (constant.Key, reference);
        }
    }

    private static string? ResolvePathReference(string name, ILookup<string, string> constants, HashSet<string> visited)
    {
        if (!visited.Add(name)) return null;

        foreach (var initializer in constants[name])
        {
            if (PathReference.IsMatch(initializer)) return initializer;
            var reference = ResolvePathReference(initializer, constants, visited);
            if (reference is not null) return reference;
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
        if (body.Contains("ReadFileDigestsAtRevision", StringComparison.Ordinal)
            || body.Contains("deploy/runbooks/", StringComparison.Ordinal)) return RuntimeAssetContracts.RunbookSource.PathPattern;
        if (body.Contains("scriptRoot", StringComparison.Ordinal)) return RuntimeAssetContracts.Runbook.PathPattern;
        return "unregistered path";
    }
}
