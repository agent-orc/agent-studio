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
        """\b(?:File\.(?:ReadAll(?:Text|Bytes|Lines)|ReadLines|Open(?:Read|Text)?|Copy)(?:Async)?|new\s+(?:FileStream|StreamReader)|(?:Get|Read)FileAtCommit(?:Async)?|GetManifestResourceStream|Process\.Start)\s*\(|"(?:show|cat-file)"\s*,""");

    // A new file in either policy directory is visible even before it has a
    // contract. Include split path segments and repository path constants.
    private static readonly Regex PathReference = new(
        """[":/](?:\.agent-studio|\.quality)(?:/|")|ProjectPreparationPaths\.Definition|ProjectDefinitionReader\.Parse|DefinitionPath\(|QualityAnalysisPolicyFiles\.RelativePath|ReviewBaseChecks\.InventoryPath|RuntimeAssetContracts\.(?:QualityPath|ReviewPath)|\.persona\.json|\b(?:ProjectDefinitionPath|scriptRoot)\b""");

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

    private static IEnumerable<string> Sites(string path, string source)
    {
        if ((!PathReference.IsMatch(source) && !Owners.Keys.Any(owner => source.Contains($"class {owner}", StringComparison.Ordinal)))
            || !Reads.IsMatch(source))
            yield break;
        var code = CSharpSourceScanner.MaskComments(source);
        var masked = CSharpSourceScanner.MaskCommentsAndLiterals(source);
        var types = CSharpSourceScanner.Types(masked).ToArray();
        foreach (var method in CSharpSourceScanner.Methods(masked))
        {
            var type = types.LastOrDefault(type => type.Start <= method.Start && type.End >= method.End);
            // The source scanner can also recognize a primary constructor as a
            // method spanning its whole type. Its methods are inspected below.
            if (types.Any(item => item.Name == method.Name && item.End == method.End)) continue;
            var owner = type is null ? null : Owners.GetValueOrDefault(type.Name);
            var body = code[method.Start..method.End];
            if (owner is null && !PathReference.IsMatch(body)) continue;
            foreach (Match read in Reads.Matches(body))
            {
                var operation = read.Value.TrimEnd('(', ',', ' ');
                // Outside a raw-read owner, associate the call with the path in
                // its statement or with a local initialized from an asset path.
                var statementStart = body.LastIndexOf(';', read.Index) + 1;
                var end = body.IndexOf(';', read.Index);
                var statement = body[statementStart..(end < 0 ? body.Length : end)];
                var reference = statement;
                if (operation == "Process.Start" && body.Contains("scriptRoot", StringComparison.Ordinal))
                    reference = "scriptRoot";
                if (owner is null && !PathReference.IsMatch(reference))
                {
                    var bindings = Regex.Matches(body[..read.Index], @"\b(?:var|string)\s+(\w+)\s*=([^;]+);");
                    var binding = bindings.Cast<Match>().LastOrDefault(match =>
                        PathReference.IsMatch(match.Groups[2].Value)
                        && Regex.IsMatch(statement, $@"\b{match.Groups[1].Value}\b"));
                    if (binding is null) continue;
                    reference = binding.Value;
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
                yield return $"{pattern}\t{kind}\t{path}:{method.Name}\t{operation}";
            }
        }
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
