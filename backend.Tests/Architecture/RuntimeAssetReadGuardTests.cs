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
        ["PostMergeRunPlan"] = RuntimeAssetContracts.MergeWindowChecks,
        ["QualityAnalysisPolicy"] = RuntimeAssetContracts.Quality,
        ["TeamMemberCatalogue"] = RuntimeAssetContracts.TeamMember,
        ["BenchKitReader"] = RuntimeAssetContracts.BenchKitManifest,
        ["BenchProbe"] = RuntimeAssetContracts.BenchReviewedFile,
    };

    private static readonly Regex Reads = new(
        """\b(?:File\.(?:ReadAll(?:Text|Bytes|Lines)|ReadLines|Open(?:Read|Text)?|Copy)(?:Async)?|new\s+(?:FileStream|StreamReader)|(?:Get|Read)FileAtCommit(?:Async)?|(?<=\.)ReadFile(?:Digests|Bytes)AtRevision|GetManifestResourceStream|Process\.Start)\s*\(|"(?:show|cat-file)"\s*,""");

    // A new file in either policy directory is visible even before it has a
    // contract. Include split path segments and repository path constants.
    private static readonly Regex PathReference = new(
        """[":/](?:\.agent-studio|\.quality)(?:/|")|ProjectPreparationPaths\.Definition|ProjectDefinitionReader\.Parse|DefinitionPath\(|QualityAnalysisPolicyFiles\.RelativePath|ReviewBaseChecks\.InventoryPath|RuntimeAssetContracts\.(?:QualityPath|ReviewPath|PromptRuleFolder)|backend/Policies/prompt-rules/|\.team-member\.json|deploy/runbooks/|ReadFile(?:Digests|Bytes)AtRevision|\b(?:ProjectDefinitionPath|scriptRoot)\b""");

    private static readonly Regex StringConstant = new(@"\b(?:const|static\s+readonly)\s+string\s+(?<name>\w+)\s*=(?<value>[^;]+);");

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

    [Theory]
    [InlineData("private readonly string text = File.ReadAllText(\".quality/agent-studio.json\");", "text")]
    [InlineData("private static readonly string Text = File.ReadAllText(Path.Combine(Root, AssetPath));", "Text")]
    [InlineData("public string Text => File.ReadAllText(Path.Combine(Root, AssetPath));", "Text")]
    [InlineData("public string Text { get => File.ReadAllText(Path.Combine(Root, AssetPath)); }", "Text")]
    public void Reads_in_field_and_property_initializers_need_registration(string member, string name)
    {
        var source = $$"""
            class NewOwner
            {
                private const string Root = "/repo";
                private const string AssetPath = ".quality/agent-studio.json";
                {{member}}
            }
            """;

        Assert.Equal($".quality/agent-studio.json\tCheckout\tNewOwner.cs:{name}\tFile.ReadAllText",
            Assert.Single(Sites("NewOwner.cs", source)));
    }

    [Theory]
    [InlineData("private const string Alias = NewOwner.AssetPath;")]
    [InlineData("private const string Alias = Folder + \"/agent-studio.json\";")]
    [InlineData("private const string Alias = Paths.AssetPath;")]
    [InlineData("private static readonly string Alias = AssetPath;")]
    public void Constant_alias_naming_another_constant_requires_registration(string alias)
    {
        var source = $$"""
            static class Paths
            {
                public const string AssetPath = ".quality/agent-studio.json";
            }

            class NewOwner
            {
                private const string Folder = ".quality";
                private const string AssetPath = Paths.AssetPath;
                {{alias}}

                public string Read(string repo) => File.ReadAllText(Path.Combine(repo, Alias));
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
        // Field and property initializers sit outside every method span.
        // Inspect each read there as its own member so it cannot pass unseen.
        methods = methods.Concat(MemberInitializers(code, masked, methods, types)).ToArray();
        var declarations = StringConstant.Matches(masked).Cast<Match>()
            .Where(match => !methods.Any(method => method.Start <= match.Index && method.End >= match.Index + match.Length))
            .Select(match => (Type: types.LastOrDefault(type =>
                    type.Start <= match.Index && type.End >= match.Index + match.Length),
                Name: match.Groups["name"].Value,
                Value: code[match.Groups["value"].Index..(match.Index + match.Length - 1)]))
            .Where(binding => binding.Type is not null)
            .ToArray();
        var pathConstants = declarations
            .Select(binding => (binding.Type, binding.Name, Value: ResolvePathReference(binding.Type!, binding.Name, declarations, [])))
            .Where(binding => binding.Value is not null)
            .Select(binding => (binding.Type, binding.Name, Value: binding.Value!))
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
                    "new StreamReader" when owner == RuntimeAssetContracts.TeamMember => RuntimeAssetSource.EmbeddedResource,
                    "GetManifestResourceStream" => RuntimeAssetSource.EmbeddedResource,
                    "\"show\"" or "\"cat-file\"" or "ReadFileDigestsAtRevision" or "ReadFileBytesAtRevision" => RuntimeAssetSource.GitBlob,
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

    // Resolve an alias through every constant its initializer names, in its own
    // type first and then in any type of the file, also when qualified or concatenated.
    private static string? ResolvePathReference(CSharpSourceScanner.TypeSpan type, string name,
        (CSharpSourceScanner.TypeSpan? Type, string Name, string Value)[] declarations, HashSet<string> visited,
        string? qualifier = null)
    {
        // C# binds an unqualified name to the declaring type first; a qualified
        // name binds to the named type. Fall back to the file only when neither applies.
        var named = declarations.Where(item => item.Name == name).ToArray();
        var candidates = named.Where(item => qualifier is null ? item.Type == type : item.Type!.Name == qualifier).ToArray();
        if (candidates.Length == 0) candidates = named;
        foreach (var declaration in candidates)
        {
            if (!visited.Add($"{declaration.Type!.Start}:{name}")) continue;
            var initializer = declaration.Value.Trim();
            if (PathReference.IsMatch(initializer)) return initializer;
            var identifiers = Regex.Matches(CSharpSourceScanner.MaskCommentsAndLiterals(initializer), @"(?<![\w.])[A-Za-z_][\w.]*")
                .Select(match => match.Value.Split('.'));
            foreach (var identifier in identifiers)
            {
                var reference = ResolvePathReference(declaration.Type, identifier[^1], declarations, visited,
                    identifier.Length > 1 ? identifier[^2] : null);
                if (reference is not null) return $"{initializer} {reference}";
            }
        }
        return null;
    }

    private static IEnumerable<CSharpSourceScanner.MethodSpan> MemberInitializers(string code, string masked,
        CSharpSourceScanner.MethodSpan[] methods, CSharpSourceScanner.TypeSpan[] types)
    {
        var seen = new HashSet<int>();
        foreach (Match read in Reads.Matches(code))
        {
            if (methods.Any(method => method.Start <= read.Index && method.End > read.Index)) continue;
            var type = types.LastOrDefault(type => type.Start < read.Index && type.End > read.Index);
            if (type is null) continue;
            var start = masked.LastIndexOfAny([';', '{', '}'], read.Index) + 1;
            // A property accessor body starts after its own brace; keep the member header.
            var header = masked[start..read.Index];
            if (Regex.IsMatch(header, @"^\s*(?:get|init|set)\b") && start > type.Start + 1)
                start = masked.LastIndexOfAny([';', '{', '}'], start - 2) + 1;
            if (!seen.Add(start)) continue;
            var end = start;
            for (var depth = 0; end < type.End; end++)
            {
                var c = masked[end];
                if (c is '(' or '{' or '[') depth++;
                else if (c is ')' or '}' or ']') { if (--depth < 0) break; }
                else if (c == ';' && depth == 0) break;
            }
            var name = Regex.Match(masked[start..end], @"(\w+)\s*(?:=>|=|\{)");
            yield return new CSharpSourceScanner.MethodSpan(name.Success ? name.Groups[1].Value : "<initializer>",
                CSharpSourceScanner.LineAt(code, start), start, end);
        }
    }

    private static string ReferencedPattern(string body)
    {
        if (body.Contains("RuntimeAssetContracts.PromptRuleFolder", StringComparison.Ordinal))
            return RuntimeAssetContracts.ProjectPromptRule.PathPattern;
        if (body.Contains("backend/Policies/prompt-rules/", StringComparison.Ordinal))
            return RuntimeAssetContracts.PlatformPromptRule.PathPattern;
        if (body.Contains("project.yml", StringComparison.Ordinal) || body.Contains("ProjectDefinition", StringComparison.Ordinal) || body.Contains("DefinitionPath(", StringComparison.Ordinal)
            || body.Contains("ProjectPreparationPaths.Definition", StringComparison.Ordinal)) return RuntimeAssetContracts.Project.PathPattern;
        if (body.Contains("review-base.json", StringComparison.Ordinal) || body.Contains("ReviewBaseChecks.InventoryPath", StringComparison.Ordinal)
            || body.Contains("RuntimeAssetContracts.ReviewPath", StringComparison.Ordinal)) return RuntimeAssetContracts.ReviewPath;
        if (body.Contains("agent-studio.json", StringComparison.Ordinal) || body.Contains("QualityAnalysisPolicyFiles.RelativePath", StringComparison.Ordinal)
            || body.Contains("RuntimeAssetContracts.QualityPath", StringComparison.Ordinal)) return RuntimeAssetContracts.QualityPath;
        if (body.Contains(".team-member.json", StringComparison.Ordinal)) return RuntimeAssetContracts.TeamMemberPattern;
        if (body.Contains("ReadFileDigestsAtRevision", StringComparison.Ordinal)
            || body.Contains("deploy/runbooks/", StringComparison.Ordinal)) return RuntimeAssetContracts.RunbookSource.PathPattern;
        if (body.Contains("scriptRoot", StringComparison.Ordinal)) return RuntimeAssetContracts.Runbook.PathPattern;
        return "unregistered path";
    }
}
