using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AgentStudio.TestSupport;
using System.Text.Json;

namespace AgentStudio.Tests;

public sealed class ProjectPreparationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "project-preparation-" + Guid.NewGuid().ToString("N"));

    public ProjectPreparationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("  command: bash scripts/release.sh\n")]
    [InlineData("  branch: main\n")]
    [InlineData("  command: bash scripts/release.sh\n  branch: ../main\n")]
    public void Incomplete_or_invalid_release_command_is_rejected(string release)
    {
        var result = ProjectDefinitionReader.Parse("schemaVersion: 2\nproject:\n  id: example-project\nstack: [node]\ncommands:\n  prepare: echo ready\nrelease:\n" + release);
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Path.StartsWith("release", StringComparison.Ordinal));
    }

    [Fact]
    public void Release_command_and_branch_do_not_require_studio_identity_rules()
    {
        var result = ProjectDefinitionReader.Parse("schemaVersion: 2\nproject:\n  id: example-project\nstack: [node]\ncommands:\n  prepare: .agent-studio/prepare\nrelease:\n  command: bash scripts/release.sh\n  branch: main\n");
        Assert.True(result.IsValid, string.Join("; ", result.Issues.Select(issue => issue.Message)));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Minimal_schema_two_document_and_schema_required_fields_match_runtime()
    {
        const string minimal = "schemaVersion: 2\nproject:\n  id: example-project\nstack: [node]\ncommands:\n  prepare: .agent-studio/prepare\n";
        var accepted = ProjectDefinitionReader.Parse(minimal);
        Assert.True(accepted.IsValid, string.Join("; ", accepted.Issues.Select(issue => issue.Message)));
        Assert.Contains(ProjectDefinitionReader.Parse(minimal.Replace("  prepare: .agent-studio/prepare\n", "", StringComparison.Ordinal)).Issues,
            issue => issue.Path == "commands.prepare");
        Assert.Contains(ProjectDefinitionReader.Parse(minimal.Replace("project:\n  id: example-project\n", "", StringComparison.Ordinal)).Issues,
            issue => issue.Code == "v2-project-required");

        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot.Find(),
            "docs", "app", "schemas", "project-execution.schema.json")));
        Assert.Equal(new[] { "schemaVersion", "stack", "commands" },
            schema.RootElement.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(new[] { "prepare" }, schema.RootElement.GetProperty("properties").GetProperty("commands")
            .GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains("project", schema.RootElement.GetProperty("allOf")[0].GetProperty("else")
            .GetProperty("required").EnumerateArray().Select(item => item.GetString()));
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("MODE", true)]
    [InlineData("npm_token", false)]
    [InlineData("NPM_TOKEN", false)]
    [InlineData("api_Key", false)]
    [InlineData("safePassword", false)]
    [InlineData("TOKEN_HINT", true)]
    public void Environment_secret_names_agree_between_schema_and_runtime(string name, bool accepted)
    {
        var yaml = $"schemaVersion: 2\nproject:\n  id: example-project\nstack: [node]\ncommands:\n  prepare: .agent-studio/prepare\nenvironment:\n  {name}: value\n";
        var runtime = ProjectDefinitionReader.Parse(yaml).IsValid;
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot.Find(),
            "docs", "app", "schemas", "project-execution.schema.json")));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            project = new { id = "example-project" },
            stack = new[] { "node" },
            commands = new { prepare = ".agent-studio/prepare" },
            environment = new Dictionary<string, string> { [name] = "value" },
        }));
        var schemaAccepted = JsonSchemaSubsetValidator.Validate(
            schema.RootElement.GetProperty("properties").GetProperty("environment"),
            document.RootElement.GetProperty("environment")).Count == 0;
        Assert.Equal(accepted, runtime);
        Assert.Equal(runtime, schemaAccepted);
    }

    [Fact]
    public void Generated_custom_stack_omits_empty_optional_sections()
    {
        var proposal = ProjectDefinitionGenerator.Generate(_root);
        Assert.StartsWith("schemaVersion: 2\nproject:\n", proposal.Definition);
        Assert.DoesNotContain("toolVersions:\n", proposal.Definition);
        Assert.DoesNotContain("testSuites:\n", proposal.Definition);
        Assert.DoesNotContain("cachePaths:\n", proposal.Definition);
        Assert.Contains("  lint: []", proposal.Definition);
        Assert.True(ProjectDefinitionReader.Parse(proposal.Definition).IsValid);
    }

    [Fact]
    public void Repository_definition_accepts_shell_operators_and_rejects_yaml_aliases()
    {
        var valid = ProjectDefinitionReader.Parse(Definition("test -f package.json && npm ci"));
        Assert.True(valid.IsValid, string.Join(Environment.NewLine, valid.Issues.Select(issue => issue.Message)));

        var invalid = ProjectDefinitionReader.Parse(Definition("*shared"));
        Assert.Contains(invalid.Issues, issue => issue.Code == "yaml-feature-unsupported");

        var unknown = ProjectDefinitionReader.Parse(Definition(".agent-studio/prepare")
            .Replace("schemaVersion: 1", "schemaVersion: 1\nmystery: true", StringComparison.Ordinal));
        Assert.Contains(unknown.Issues, issue => issue.Code == "unknown-field");
    }

    [Fact]
    public void V1_compatibility_existing_definitions_remain_valid()
    {
        var v1Minimal = Definition(".agent-studio/prepare");
        var parsed = ProjectDefinitionReader.Parse(v1Minimal);

        Assert.True(parsed.IsValid, string.Join(Environment.NewLine, parsed.Issues.Select(issue => issue.Message)));
        Assert.Equal(1, parsed.Definition!.SchemaVersion);
        Assert.Null(parsed.Definition.Project);
        Assert.Null(parsed.Definition.Quality);
    }

    [Fact]
    public void V1_definition_rejects_v2_keys()
    {
        var v1WithV2Keys = Definition(".agent-studio/prepare") + """

            project:
              id: test-project
              components:
                - id: component1
                  path: .
            """;
        var parsed = ProjectDefinitionReader.Parse(v1WithV2Keys);

        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Issues, issue => issue.Code == "v1-does-not-support-project");
    }

    [Fact]
    public void V2_schema_requires_project_section()
    {
        var v2WithoutProject = """
            schemaVersion: 2
            stack: [node]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
              test:
              lint:
            testSuites:
            cachePaths: [node_modules]
            capabilities: [linux]
            environment:
              CI: "true"
            """;
        var parsed = ProjectDefinitionReader.Parse(v2WithoutProject);

        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Issues, issue => issue.Code == "v2-project-required");
    }

    [Fact]
    public void V2_schema_with_project_section_is_valid()
    {
        var v2Valid = """
            schemaVersion: 2
            stack: [node]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
              test:
              lint:
            testSuites:
            cachePaths: [node_modules]
            capabilities: [linux]
            environment:
              CI: "true"
            project:
              id: test-project
              components:
                - id: frontend
                  path: frontend
            """;
        var parsed = ProjectDefinitionReader.Parse(v2Valid);

        Assert.True(parsed.IsValid, string.Join(Environment.NewLine, parsed.Issues.Select(issue => issue.Message)));
        Assert.Equal(2, parsed.Definition!.SchemaVersion);
        Assert.NotNull(parsed.Definition.Project);
        Assert.Equal("test-project", parsed.Definition.Project!.Id);
    }

    [Fact]
    public void V2_product_properties_preserve_unknown_state()
    {
        var v2WithProperties = """
            schemaVersion: 2
            stack: [node]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
              test:
              lint:
            testSuites:
            cachePaths: [node_modules]
            capabilities: [linux]
            environment:
              CI: "true"
            project:
              id: test-project
              properties:
                public-facing: true
              components:
                - id: api
                  path: api
                - id: frontend
                  path: frontend
            """;
        var parsed = ProjectDefinitionReader.Parse(v2WithProperties);

        Assert.True(parsed.IsValid, string.Join(Environment.NewLine, parsed.Issues.Select(issue => issue.Message)));
        Assert.Equal(2, parsed.Definition!.SchemaVersion);
        Assert.NotNull(parsed.Definition.Project);
        Assert.True(parsed.Definition.Project!.Properties?.PublicFacing);
        Assert.Null(parsed.Definition.Project.Properties?.HtmlUi);
        var apiComponent = parsed.Definition.Project.Components.First(c => c.Id == "api");
        Assert.Equal("api", apiComponent.Id);
        Assert.Equal("api", apiComponent.Path);
    }

    [Fact]
    public void Newer_schema_requires_a_platform_that_supports_it()
    {
        var v3Definition = Definition(".agent-studio/prepare")
            .Replace("schemaVersion: 1", "schemaVersion: 3", StringComparison.Ordinal)
            + "\nfutureStageResources: []\n";
        var parsed = ProjectDefinitionReader.Parse(v3Definition);

        Assert.False(parsed.IsValid);
        var issue = Assert.Single(parsed.Issues);
        Assert.Equal("schemaVersion", issue.Path);
        Assert.Equal(1, issue.Line);
        Assert.Equal("requires-platform", issue.Code);
        Assert.Contains("supports project schema 3", issue.Message);
        Assert.Null(parsed.Parsed);
    }

    [Fact]
    public void V2_quality_applicability_is_parsed_when_present()
    {
        var v2WithQuality = """
            schemaVersion: 2
            stack: [node]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
              test:
              lint:
            testSuites:
            cachePaths: [node_modules]
            capabilities: [linux]
            environment:
              CI: "true"
            project:
              id: test-project
              components:
                - id: frontend
                  path: frontend
            quality:
              applicability:
                - id: frontend-seo
                  componentScope: [frontend]
                  selector:
                    allOf: [public-facing, html-ui]
                  domains: [seo]
            """;
        var parsed = ProjectDefinitionReader.Parse(v2WithQuality);

        Assert.True(parsed.IsValid, string.Join(Environment.NewLine, parsed.Issues.Select(issue => issue.Message)));
        Assert.NotNull(parsed.Definition!.Quality);
        Assert.Single(parsed.Definition.Quality!.Applicability);
        Assert.Equal("frontend-seo", parsed.Definition.Quality.Applicability[0].Id);
    }

    [Fact]
    public void Repository_definition_validates_both_release_identity_rule_kinds()
    {
        var lockRule = ProjectDefinitionReader.Parse(Definition(".agent-studio/prepare") + """

            release:
              identity:
                - package: CodingAgentRunner
                  ecosystem: nuget
                  source: backend/packages.lock.json
              restore:
                - dotnet restore backend/OrchestratorApi.csproj --locked-mode
            """);
        Assert.True(lockRule.IsValid, string.Join(Environment.NewLine, lockRule.Issues.Select(issue => issue.Message)));

        var exactRule = ProjectDefinitionReader.Parse(Definition(".agent-studio/prepare") + """

            release:
              identity:
                - package: CodingAgentRunner
                  ecosystem: nuget
                  version: 0.7.0
                  integrity: sha512-packagehash
              restore:
                - restore exact registry package
            """);
        Assert.True(exactRule.IsValid, string.Join(Environment.NewLine, exactRule.Issues.Select(issue => issue.Message)));

        var ambiguous = ProjectDefinitionReader.Parse(Definition(".agent-studio/prepare") + """

            release:
              identity:
                - package: CodingAgentRunner
                  ecosystem: nuget
                  source: backend/packages.lock.json
                  version: 0.7.0
                  integrity: sha512-packagehash
              restore:
                - dotnet restore
            """);
        Assert.Contains(ambiguous.Issues, issue => issue.Code == "release-rule-kind-invalid");
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Agent_studio_project_definition_resolves_its_release_identity_sources()
    {
        var read = ProjectDefinitionReader.ReadWorkspace(FindRepositoryRoot());

        Assert.True(read.IsValid, string.Join(Environment.NewLine, read.Issues.Select(issue => issue.Message)));
        Assert.NotNull(read.Definition?.Release);
        Assert.Contains(read.Definition!.Release!.Identity,
            identity => identity.Package == "CodingAgentRunner"
                        && identity.Source == "backend/packages.lock.json");
    }

    [Fact]
    public async Task Successful_prepare_publishes_immutable_cache_and_second_run_hits_it()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", """
            #!/bin/sh
            set -eu
            if [ -f "$NPM_CONFIG_CACHE/marker" ]; then printf hit > observed; else printf miss > observed; fi
            printf cache > "$NPM_CONFIG_CACHE/marker"
            """);
        var cache = Path.Combine(_root, "product-cache");

        var first = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "first.json"), "subject-1", null, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(first.Succeeded, first.Output);
        Assert.Equal("miss", File.ReadAllText(Path.Combine(_root, "observed")));
        Assert.All(first.Manifest!.Caches, entry => Assert.Equal("published", entry.State));

        var second = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "second.json"), "subject-1", null, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(second.CacheHit);
        Assert.Equal("hit", File.ReadAllText(Path.Combine(_root, "observed")));
        Assert.All(second.Manifest!.Caches, entry => Assert.Equal("hit", entry.State));
    }

    [Fact]
    public async Task Prepare_runs_with_the_build_server_fence_even_when_the_definition_disables_it()
    {
        // AGT-3005: the prepare environment is cleared, so the worker fence must be
        // re-applied, and it must win over a repository-defined value.
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare")
            .Replace("CI: \"true\"", "CI: \"true\"\n  MSBUILDDISABLENODEREUSE: \"0\""));
        Write(".agent-studio/prepare", """
            #!/bin/sh
            set -eu
            printf '%s %s' "$MSBUILDDISABLENODEREUSE" "$DOTNET_CLI_USE_MSBUILD_SERVER" > observed
            """);

        var result = await ProjectPreparationExecutor.RunAsync(
            _root, Path.Combine(_root, "product-cache"), Path.Combine(_root, "fence.json"), "subject-f", null,
            TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.True(result.Succeeded, result.Output);
        Assert.Equal("1 0", File.ReadAllText(Path.Combine(_root, "observed")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Prepare_past_half_its_budget_logs_the_restore_phase()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", """
            #!/bin/sh
            echo "  Determining projects to restore..."
            sleep 3
            """);
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var result = await ProjectPreparationExecutor.RunAsync(
            _root, Path.Combine(_root, "product-cache"), Path.Combine(_root, "slow.json"), "subject-s", log.Enqueue,
            TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.Equal(PreparationFailureKind.Timeout, result.FailureKind);
        Assert.Contains(log, line => line.StartsWith("project-prepare slow", StringComparison.Ordinal)
                                     && line.Contains("phase=determining-projects", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("  Determining projects to restore...", PreparationPhaseTracker.DeterminingProjects)]
    [InlineData("  GET https://api.nuget.org/v3-flatcontainer/xunit/index.json", PreparationPhaseTracker.PackageDownload)]
    [InlineData("  OK https://api.nuget.org/v3-flatcontainer/xunit/index.json 120ms", PreparationPhaseTracker.PackageDownload)]
    [InlineData("  Restored /repo/backend/OrchestratorApi.csproj (in 4 sec).", PreparationPhaseTracker.Restored)]
    [InlineData("npm warn deprecated", null)]
    public void Prepare_output_lines_map_to_restore_phases(string line, string? expected)
        => Assert.Equal(expected, PreparationPhaseTracker.Classify(line.Trim()));

    [Fact]
    public async Task Failed_prepare_discards_cache_staging_and_records_failure_signature()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", "mkdir -p \"$NPM_CONFIG_CACHE\"; printf poison > \"$NPM_CONFIG_CACHE/marker\"; exit 7");
        var cache = Path.Combine(_root, "product-cache");

        var result = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "failed.json"), "subject-2", null, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(PreparationFailureKind.Command, result.FailureKind);
        Assert.StartsWith("command:7:", result.FailureSignature);
        Assert.All(result.Manifest!.Caches, entry => Assert.Equal("discarded", entry.State));
        Assert.Empty(Directory.Exists(Path.Combine(cache, "entries"))
            ? Directory.EnumerateFiles(Path.Combine(cache, "entries"), "manifest.json", SearchOption.AllDirectories)
            : []);
    }

    [Fact]
    public async Task Truncated_entry_is_quarantined_and_the_preparation_continues_as_a_miss()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", "printf cache > \"$NPM_CONFIG_CACHE/marker\"");
        var cache = Path.Combine(_root, "product-cache");
        var first = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "first.json"), "subject-1", null, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(first.Succeeded);
        var content = Directory.EnumerateDirectories(Path.Combine(cache, "entries", "npm"), "content", SearchOption.AllDirectories).Single();
        Directory.Delete(content, recursive: true);
        Directory.CreateDirectory(content);

        var logs = new List<string>();
        var second = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "second.json"), "subject-1", logs.Add, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.True(second.Succeeded, second.Output);
        Assert.Equal(PreparationFailureKind.None, second.FailureKind);
        Assert.Contains(logs, line => line.Contains("state=evicted-incomplete", StringComparison.Ordinal));
        Assert.Equal("evicted-incomplete", Assert.Single(second.Manifest!.Caches).Recovery);
        Assert.True(File.Exists(Path.Combine(
            Assert.Single(second.Manifest.Caches).EntryPath, "content", "marker")));
    }

    [Fact]
    public async Task Torn_nuget_entry_without_extraction_metadata_is_evicted_and_rebuilt()
    {
        WriteRestoringDotNetRepository();
        var cache = Path.Combine(_root, "product-cache");
        var first = await PrepareAsync(cache, "nuget-first.json");
        var nuget = Assert.Single(first.Manifest!.Caches, item => item.Block == "nuget");
        var metadata = Path.Combine(
            nuget.EntryPath, "content", "xunit.analyzers", "1.4.0", ".nupkg.metadata");
        File.Delete(metadata);
        var logs = new List<string>();

        var second = await ProjectPreparationExecutor.RunAsync(
            _root,
            cache,
            Path.Combine(_root, "nuget-second.json"),
            "subject-1",
            logs.Add,
            TimeSpan.FromSeconds(60),
            CancellationToken.None);

        Assert.True(second.Succeeded, second.Output);
        Assert.Equal("published", Assert.Single(second.Manifest!.Caches).State);
        Assert.True(File.Exists(metadata));
        Assert.Contains(logs, line =>
            line.Contains($"block=nuget key={nuget.Key} state=evicted-incomplete", StringComparison.Ordinal));
        Assert.Contains(logs, line =>
            line.Contains($"block=nuget key={nuget.Key} state=miss", StringComparison.Ordinal));
    }

    [Fact]
    public void Nuget_block_validation_requires_extraction_metadata_for_every_package_version()
    {
        var content = Path.Combine(_root, "nuget-validation");
        var first = Path.Combine(content, "example.package", "1.0.0");
        var second = Path.Combine(content, "other.package", "2.0.0");
        Directory.CreateDirectory(Path.Combine(first, "lib"));
        Directory.CreateDirectory(Path.Combine(second, "analyzers"));
        File.WriteAllText(Path.Combine(first, "lib", "example.dll"), "assembly");
        File.WriteAllText(Path.Combine(second, "analyzers", "other.dll"), "assembly");
        File.WriteAllText(Path.Combine(first, ".nupkg.metadata"), "metadata");

        var torn = ProjectPreparationExecutor.ValidateCacheBlock("nuget", content);
        File.WriteAllText(Path.Combine(second, ".nupkg.metadata"), "metadata");
        var complete = ProjectPreparationExecutor.ValidateCacheBlock("nuget", content);

        Assert.False(torn.Valid);
        Assert.Contains("nuget-metadata-missing", torn.Reason);
        Assert.True(complete.Valid, complete.Reason);
    }

    [Fact]
    public async Task Empty_block_is_not_published_and_warns_after_three_consecutive_runs()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", "#!/bin/sh\nset -eu\n# This repository intentionally writes nothing to NPM_CONFIG_CACHE.\n");
        var cache = Path.Combine(_root, "product-cache");
        var manifest = Path.Combine(_root, "latest.json");

        ProjectPreparationResult? result = null;
        for (var run = 0; run < ProjectPreparationExecutor.UnusedCacheWarningThreshold; run++)
        {
            result = await ProjectPreparationExecutor.RunAsync(
                _root, cache, manifest, "subject-1", null, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.True(result.Succeeded, result.Output);
        }

        var block = Assert.Single(result!.Manifest!.Caches);
        Assert.Equal("unused", block.State);
        Assert.Equal(ProjectPreparationExecutor.UnusedCacheWarningThreshold, block.UnusedRunCount);
        Assert.Contains("NPM_CONFIG_CACHE", block.Warning);
        Assert.False(Directory.Exists(block.EntryPath));
    }

    [Fact]
    public async Task Legacy_empty_entry_is_a_miss_and_is_replaced_by_non_empty_content()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", "#!/bin/sh\nset -eu\n");
        var cache = Path.Combine(_root, "product-cache");
        var empty = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "legacy-seed.json"), "subject-1", null,
            TimeSpan.FromSeconds(10), CancellationToken.None);
        var block = Assert.Single(empty.Manifest!.Caches);
        Directory.CreateDirectory(Path.Combine(block.EntryPath, "content"));
        File.WriteAllText(
            Path.Combine(block.EntryPath, "manifest.json"),
            $$"""{"schemaVersion":2,"block":"{{block.Block}}","key":"{{block.Key}}","writeOnce":true,"sizeBytes":0}""");
        Write(".agent-studio/prepare", "printf cache > \"$NPM_CONFIG_CACHE/marker\"");

        var replacement = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "legacy-replaced.json"), "subject-1", null,
            TimeSpan.FromSeconds(10), CancellationToken.None);

        var replaced = Assert.Single(replacement.Manifest!.Caches);
        Assert.True(replacement.Succeeded, replacement.Output);
        Assert.Equal("published", replaced.State);
        Assert.Equal("legacy-empty-miss", replaced.Recovery);
        Assert.True(File.Exists(Path.Combine(replaced.EntryPath, "content", "marker")));
    }

    [Fact]
    public async Task Two_concurrent_runs_that_find_one_broken_entry_both_continue()
    {
        WriteRestoringDotNetRepository();
        // Keep the shared cache outside the scanned repository: concurrent staging
        // cleanup must not appear as a disappearing repository input directory.
        var cache = Path.Combine(Path.GetTempPath(), "project-preparation-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = await PrepareAsync(cache, "broken-seed.json");
            var entry = Assert.Single(first.Manifest!.Caches).EntryPath;
            var manifest = Path.Combine(entry, "manifest.json");
            File.WriteAllText(
                manifest,
                File.ReadAllText(manifest).Replace(
                    $"\"sizeBytes\": {Assert.Single(first.Manifest.Caches).ContentBytes}",
                    "\"sizeBytes\": 5000", StringComparison.Ordinal));

            var runs = await Task.WhenAll(
                PrepareAsync(cache, "broken-concurrent-a.json"),
                PrepareAsync(cache, "broken-concurrent-b.json"));

            Assert.All(runs, run => Assert.True(run.Succeeded, run.Output));
            Assert.Contains(runs.SelectMany(run => run.Manifest!.Caches), cacheEntry =>
                cacheEntry.Recovery == "evicted-incomplete");
            var after = await PrepareAsync(cache, "broken-concurrent-hit.json");
            Assert.True(after.CacheHit);
        }
        finally
        {
            try { Directory.Delete(cache, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Contended_entry_lock_times_out_and_preparation_continues_with_a_private_miss()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", "printf cache > \"$NPM_CONFIG_CACHE/marker\"");
        var cache = Path.Combine(_root, "product-cache");
        var seed = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "lock-seed.json"), "subject-1", null,
            TimeSpan.FromSeconds(10), CancellationToken.None);
        var block = Assert.Single(seed.Manifest!.Caches);
        var lockPath = Path.Combine(cache, ".locks", block.Block, block.Key + ".lock");
        using var heldLock = new FileStream(
            lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var logs = new List<string>();

        var result = await Task.Run(() => ProjectPreparationExecutor.RunAsync(
                _root, cache, Path.Combine(_root, "lock-timeout.json"), "subject-1", logs.Add,
                TimeSpan.FromMilliseconds(150), CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Succeeded, result.Output);
        Assert.Equal("lock-timeout-miss", Assert.Single(result.Manifest!.Caches).Recovery);
        Assert.Equal("publish-skipped", Assert.Single(result.Manifest.Caches).State);
        Assert.Contains(logs, line => line.Contains("state=lock-timeout action=miss", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("state=lock-timeout action=publish-skipped", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Contended_entry_lock_observes_preparation_cancellation()
    {
        Write("package-lock.json", "{\"lockfileVersion\":3}");
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", "printf cache > \"$NPM_CONFIG_CACHE/marker\"");
        var cache = Path.Combine(_root, "product-cache");
        var seed = await ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "cancel-seed.json"), "subject-1", null,
            TimeSpan.FromSeconds(10), CancellationToken.None);
        var block = Assert.Single(seed.Manifest!.Caches);
        var lockPath = Path.Combine(cache, ".locks", block.Block, block.Key + ".lock");
        using var heldLock = new FileStream(
            lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var run = Task.Run(() => ProjectPreparationExecutor.RunAsync(
            _root, cache, Path.Combine(_root, "lock-cancelled.json"), "subject-1", null,
            TimeSpan.FromSeconds(10), cancellation.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await run.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Preparation_binds_its_restored_packages_for_later_commands_on_a_miss_and_on_a_hit()
    {
        // TE-52: a green preparation is worthless to the gate when the packages it
        // restored are no longer where the run's own project.assets.json points.
        WriteRestoringDotNetRepository();
        var cache = Path.Combine(_root, "product-cache");

        var miss = await PrepareAsync(cache, "miss.json");
        Assert.True(miss.Succeeded, miss.Output);
        var missPackages = miss.Environment["NUGET_PACKAGES"];
        Assert.True(File.Exists(RestoredPackage(missPackages)),
            "After a cache miss `dotnet build --no-restore` must still find the restored package.");
        Assert.StartsWith(miss.RunRoot!, missPackages, StringComparison.Ordinal);

        var hit = await PrepareAsync(cache, "hit.json");
        Assert.True(hit.CacheHit);
        var hitPackages = hit.Environment["NUGET_PACKAGES"];
        Assert.True(File.Exists(RestoredPackage(hitPackages)),
            "After a cache hit `dotnet build --no-restore` must find the same restored package.");
        Assert.NotEqual(missPackages, hitPackages);
        // The published entry is shared and immutable: a hit works on its own copy.
        var entry = hit.Manifest!.Caches.Single(cacheEntry => cacheEntry.Block == "nuget").EntryPath;
        Assert.False(hitPackages.StartsWith(entry, StringComparison.Ordinal));
        Assert.True(File.Exists(RestoredPackage(Path.Combine(entry, "content"))));
    }

    [Fact]
    public async Task Failed_prepare_on_a_cache_hit_leaves_the_published_entry_byte_identical()
    {
        WriteRestoringDotNetRepository();
        var cache = Path.Combine(_root, "product-cache");
        var published = await PrepareAsync(cache, "published.json");
        Assert.True(published.Succeeded, published.Output);
        var entry = published.Manifest!.Caches.Single(entry => entry.Block == "nuget").EntryPath;
        var before = Fingerprint(entry);

        // A hit whose prepare wrecks its own cache folder and then fails. The
        // shared entry may not be touched by it, and deleting the run root must
        // be enough to roll the whole attempt back.
        Write(".agent-studio/prepare", """
            #!/bin/sh
            rm -rf "$NUGET_PACKAGES"/*
            printf poison > "$NUGET_PACKAGES/poisoned"
            exit 9
            """);
        var failed = await PrepareAsync(cache, "failed.json");

        Assert.False(failed.Succeeded);
        Assert.Empty(failed.Environment);
        Assert.Null(failed.RunRoot);
        Assert.Equal(before, Fingerprint(entry));
        Assert.All(failed.Manifest!.Caches, cacheEntry => Assert.Equal("hit", cacheEntry.State));
    }

    [Fact]
    public async Task Concurrent_prepares_on_one_entry_each_keep_their_own_copy()
    {
        WriteRestoringDotNetRepository();
        var cache = Path.Combine(_root, "product-cache");
        var first = PrepareAsync(cache, "concurrent-a.json");
        var second = PrepareAsync(cache, "concurrent-b.json");
        var results = await Task.WhenAll(first, second);

        Assert.All(results, result => Assert.True(result.Succeeded, result.Output));
        Assert.All(results, result => Assert.True(
            File.Exists(RestoredPackage(result.Environment["NUGET_PACKAGES"])),
            "Losing the publication race must not take the loser's own packages away."));
        Assert.NotEqual(results[0].Environment["NUGET_PACKAGES"], results[1].Environment["NUGET_PACKAGES"]);
        // Exactly one immutable entry, complete, and no abandoned staging folder.
        var entries = Directory.GetDirectories(Path.Combine(cache, "entries", "nuget"));
        Assert.Single(entries);
        Assert.True(File.Exists(Path.Combine(entries[0], "manifest.json")));
        Assert.True(File.Exists(RestoredPackage(Path.Combine(entries[0], "content"))));

        var third = await PrepareAsync(cache, "concurrent-c.json");
        Assert.True(third.CacheHit);
    }

    [Fact]
    public async Task Cache_staging_files_inside_workspace_are_never_dependency_inputs()
    {
        WriteRestoringDotNetRepository();
        var cache = Path.Combine(_root, "product-cache");
        var staging = Path.Combine(cache, "entries", "nuget", "unpublished.staging-test", "content");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "packages.lock.json"), "foreign lockfile");
        File.WriteAllText(Path.Combine(staging, "foreign.csproj"), "<Project />");

        var result = await PrepareAsync(cache, "staging-inputs.json");

        Assert.True(result.Succeeded, result.Output);
        var binding = Assert.Single(result.Manifest!.Caches);
        Assert.Equal("nuget", binding.Block);
        Assert.Equal("packages.lock.json", Assert.Single(binding.Inputs));
        Assert.True(File.Exists(Path.Combine(staging, "packages.lock.json")));
    }

    [Theory]
    [InlineData("product-cache")]
    [InlineData("nested cache/product-cache")]
    public async Task Many_concurrent_prepares_share_one_published_entry_and_keep_private_copies(string relativeCache)
    {
        WriteRestoringDotNetRepository();
        // Path.Combine uses native separators on Linux and Windows. Keep the cache
        // inside the scanned workspace, including a nested path with spaces.
        var cache = Path.Combine(_root, relativeCache.Replace('/', Path.DirectorySeparatorChar));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepares = Enumerable.Range(0, 16).Select(index => Task.Run(async () =>
        {
            await start.Task;
            return await PrepareAsync(cache, $"stress-{index}.json");
        })).ToArray();
        start.SetResult();

        var results = await Task.WhenAll(prepares);

        Assert.All(results, result => Assert.True(result.Succeeded, result.Output));
        Assert.All(results, result => Assert.True(
            File.Exists(RestoredPackage(result.Environment["NUGET_PACKAGES"]))));
        Assert.Equal(results.Length, results.Select(result => result.Environment["NUGET_PACKAGES"]).Distinct().Count());
        var caches = results.Select(result => Assert.Single(result.Manifest!.Caches)).ToArray();
        Assert.Single(caches.Select(binding => binding.Key).Distinct());
        Assert.All(caches, binding => Assert.Equal("packages.lock.json", Assert.Single(binding.Inputs)));
        var entry = Assert.Single(Directory.GetDirectories(Path.Combine(cache, "entries", "nuget")));
        Assert.True(File.Exists(Path.Combine(entry, "manifest.json")));
        Assert.True(File.Exists(RestoredPackage(Path.Combine(entry, "content"))));

        var hit = await PrepareAsync(cache, "stress-hit.json");
        Assert.True(hit.CacheHit);
    }

    [Fact]
    public async Task Releasing_the_run_root_drops_the_per_run_copy_and_keeps_the_published_entry()
    {
        WriteRestoringDotNetRepository();
        var cache = Path.Combine(_root, "product-cache");
        var prepared = await PrepareAsync(cache, "released.json");
        var entry = prepared.Manifest!.Caches.Single(cacheEntry => cacheEntry.Block == "nuget").EntryPath;

        ProjectPreparationExecutor.ReleaseRunRoot(prepared);

        Assert.False(Directory.Exists(prepared.RunRoot));
        Assert.True(File.Exists(RestoredPackage(Path.Combine(entry, "content"))));
    }

    [Fact]
    public async Task Coding_run_launch_environment_carries_the_preparation_cache_binding()
    {
        // The coding run's agent runs build, test and lint itself, so the binding
        // travels as the launch environment overlay (backend CAR + legacy spawn,
        // runner worker specification) instead of as a gate process variable.
        WriteRestoringDotNetRepository();
        var prepared = await PrepareAsync(Path.Combine(_root, "product-cache"), "coding-run.json");
        var launch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["JOB_RESULTS_DIR"] = Path.Combine(_root, "results"),
            ["NUGET_PACKAGES"] = Path.Combine(_root, "host-owned-packages"),
        };

        PreparationCacheEnvironment.Apply(launch, prepared.Environment);

        Assert.Equal(prepared.Environment["NUGET_PACKAGES"], launch["NUGET_PACKAGES"]);
        Assert.Equal(Path.Combine(_root, "results"), launch["JOB_RESULTS_DIR"]);
        Assert.True(File.Exists(RestoredPackage(launch["NUGET_PACKAGES"])));
    }

    [Fact]
    public void Generator_proposes_both_repository_files_for_detected_stack()
    {
        Write("Sample.slnx", "<Solution />");
        Write("global.json", "{\"sdk\":{\"version\":\"10.0.301\"}}");
        Write("web/package.json", "{\"scripts\":{\"build\":\"ng build\",\"test\":\"ng test\"}}");
        Write("web/package-lock.json", "{\"lockfileVersion\":3}");

        var proposal = ProjectDefinitionGenerator.Generate(_root);

        Assert.StartsWith("schemaVersion: 2\nproject:\n", proposal.Definition);
        Assert.Contains("stack: [dotnet, node]", proposal.Definition);
        Assert.Contains("dotnetSdk: global.json", proposal.Definition);
        Assert.Contains("npm --prefix 'web' ci --prefer-offline", proposal.PrepareScript);
        Assert.True(ProjectDefinitionReader.Parse(proposal.Definition).IsValid);
        var failureCard = ProjectDefinitionProposalService.BuildPrompt(proposal, "tool:node:version-mismatch");
        Assert.Contains("tool:node:version-mismatch", failureCard);
        Assert.Contains("## Reasoning", failureCard);
    }

    [Fact]
    public void Execution_override_requires_justification_and_valid_definition()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);

        Assert.Throws<ArgumentException>(() => settings.SetExecutionDefinitionOverride("Pilot", Definition(".agent-studio/prepare"), ""));
        var saved = settings.SetExecutionDefinitionOverride("Pilot", Definition(".agent-studio/prepare"), "Temporary executor exception");

        Assert.Equal("Temporary executor exception", saved.Justification);
        Assert.NotNull(settings.Get("Pilot").ExecutionDefinitionOverride);
        settings.ClearExecutionDefinitionOverride("Pilot");
        Assert.Null(settings.Get("Pilot").ExecutionDefinitionOverride);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Agent_studio_pilot_reuses_non_empty_blocks_and_leaves_empty_blocks_unpublished()
    {
        var repository = FindRepositoryRoot();
        var results = Environment.GetEnvironmentVariable("JOB_RESULTS_DIR")
                      ?? Path.Combine(_root, "pilot-results");
        // AGT-2858: the pilot cache is product-owned, not a temp directory. In
        // the shared /tmp it had no owner, no bound and no supported reset, grew
        // to 36 GB, and collected two hand-made "-before-*" operator copies.
        var cache = ProjectPreparationPaths.ProjectCacheRoot("agent-studio-m1-pilot");
        var subjectSha = await RunGitAsync(repository, "rev-parse", "HEAD");

        var first = await ProjectPreparationExecutor.RunAsync(
            repository, cache, Path.Combine(results, "agent-studio-preparation-first.json"),
            subjectSha, null, TimeSpan.FromMinutes(20), CancellationToken.None);
        Assert.True(first.Succeeded, first.Output);
        var second = await ProjectPreparationExecutor.RunAsync(
            repository, cache, Path.Combine(results, "agent-studio-preparation-second.json"),
            subjectSha, null, TimeSpan.FromMinutes(20), CancellationToken.None);

        Assert.True(second.Succeeded, second.Output);
        foreach (var cacheBlock in second.Manifest!.Caches)
        {
            var firstBlock = Assert.Single(first.Manifest!.Caches, candidate => candidate.Block == cacheBlock.Block);
            if (firstBlock.State == "unused")
            {
                Assert.Equal("unused", cacheBlock.State);
                Assert.False(Directory.Exists(cacheBlock.EntryPath));
            }
            else
            {
                Assert.Equal("hit", cacheBlock.State);
            }
        }
    }

    [Theory]
    // POSIX hosts never consult a PowerShell entry point.
    [InlineData(false, true, true, "/bin/sh", null)]
    [InlineData(false, false, false, "/bin/sh", null)]
    // Windows prefers a repository-owned prepare.ps1 when the repository ships one.
    [InlineData(true, true, true, "powershell.exe", null)]
    [InlineData(true, true, false, "powershell.exe", null)]
    // AGT-2822: without it the extensionless POSIX script still runs, through Git
    // Bash, because `powershell -File` refuses a file without a PowerShell extension.
    [InlineData(true, false, true, GitBash, null)]
    // Neither entry point: a named reason instead of an opaque exit code.
    [InlineData(true, false, false, "", PreparationEntryPointPolicy.WindowsEntryMissing)]
    public void Prepare_entry_point_follows_host_and_available_entry(
        bool windows,
        bool powerShellEntry,
        bool gitBashInstalled,
        string expectedFileName,
        string? expectedSignature)
    {
        var script = windows ? @"C:\repo\.agent-studio\prepare" : "/repo/.agent-studio/prepare";

        var entry = PreparationEntryPointPolicy.Resolve(
            script,
            windows,
            candidate => powerShellEntry && candidate.EndsWith(".ps1", StringComparison.Ordinal),
            () => gitBashInstalled ? GitBash : null);

        Assert.Equal(expectedFileName, entry.FileName);
        Assert.Equal(expectedSignature, entry.FailureSignature);
        Assert.Equal(expectedSignature is null, entry.Resolved);
        if (!entry.Resolved)
        {
            Assert.Contains("prepare.ps1", entry.FailureReason);
            Assert.Contains("bash.exe", entry.FailureReason);
            return;
        }
        if (entry.FileName == "powershell.exe")
        {
            Assert.Contains("-File", entry.Arguments);
            Assert.Equal(script + ".ps1", entry.Arguments[^1]);
        }
        else if (entry.FileName == GitBash)
        {
            // Git Bash needs a POSIX-style path, and -e keeps a failing step fatal.
            Assert.Equal(["-e", "C:/repo/.agent-studio/prepare"], entry.Arguments);
        }
        else
        {
            Assert.Equal([script], entry.Arguments);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Safe_host_environment_adds_the_windows_base_variables_only_on_windows(bool windows)
    {
        var keys = PreparationHostEnvironment.KeysFor(windows);

        Assert.Equal(keys.Distinct(StringComparer.Ordinal).Count(), keys.Count);
        Assert.All(PreparationHostEnvironment.PortableKeys, key => Assert.Contains(key, keys));
        // AGT-2822: NuGet.targets fails with "Value cannot be null. (Parameter path1)"
        // when the Windows base variables are missing from the prepare environment.
        foreach (var windowsKey in PreparationHostEnvironment.WindowsKeys)
            Assert.Equal(windows, keys.Contains(windowsKey, StringComparer.Ordinal));
        Assert.DoesNotContain(keys, key => key.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
                                           || key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
                                           || key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("stdout only", "", "stdout only")]
    [InlineData("noise", "the real error", "the real error")]
    [InlineData("", "   ", null)]
    public void Failed_prepare_output_tail_prefers_stderr(string stdout, string stderr, string? expected)
        => Assert.Equal(expected, ProjectPreparationExecutor.OutputTail(stdout, stderr));

    [Fact]
    public void Failed_prepare_output_tail_is_bounded_from_the_end()
    {
        var tail = ProjectPreparationExecutor.OutputTail(string.Empty, new string('a', 50) + "LAST", limit: 4);

        Assert.Equal("LAST", tail);
        Assert.EndsWith("LAST", ProjectPreparationExecutor.ReasonWithOutputTail("Prepare failed.", tail));
        Assert.StartsWith("Prepare failed. Output tail: ", ProjectPreparationExecutor.ReasonWithOutputTail("Prepare failed.", tail));
        Assert.Equal("Prepare failed.", ProjectPreparationExecutor.ReasonWithOutputTail("Prepare failed.", null));
    }

    [Fact]
    public async Task Failing_prepare_records_its_stderr_tail_in_the_manifest_and_reason()
    {
        const string marker = "AGT-2822-restore-refused";
        WritePreparedRepository($"""
            echo 'restoring dependencies'
            echo '{marker}: the dependency source rejected the restore' 1>&2
            exit 9
            """);
        var manifestPath = Path.Combine(_root, "manifests", ProjectPreparationPaths.ManifestFileName);

        var result = await ProjectPreparationExecutor.RunAsync(
            _root, Path.Combine(_root, "cache"), manifestPath, "0f0f0f0", null,
            TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.False(result.Succeeded, result.Output);
        Assert.Equal(PreparationFailureKind.Command, result.FailureKind);
        Assert.Equal(9, result.ExitCode);
        // The manifest keeps the readable tail, the reason repeats a bounded
        // excerpt so the card's integration detail names the real error instead
        // of only "Prepare command failed with exit code 9".
        Assert.Contains(marker, result.Manifest!.FailureOutputTail);
        Assert.Contains(marker, File.ReadAllText(manifestPath));
        Assert.Contains("failureOutputTail", File.ReadAllText(manifestPath));
        Assert.Contains("Output tail:", result.FailureReason);
        Assert.Contains(marker, result.FailureReason);
    }

    [Fact]
    public async Task Green_prepare_keeps_no_output_tail_in_the_manifest()
    {
        WritePreparedRepository("exit 0");
        var manifestPath = Path.Combine(_root, "manifests", ProjectPreparationPaths.ManifestFileName);

        var result = await ProjectPreparationExecutor.RunAsync(
            _root, Path.Combine(_root, "cache"), manifestPath, "0f0f0f0", null,
            TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.True(result.Succeeded, result.Output);
        Assert.Null(result.Manifest!.FailureOutputTail);
        Assert.Null(result.Manifest.FailureReason);
    }

    [Theory]
    // AGT-2833: named Windows signatures instead of an opaque exit code.
    [InlineData("Loading managed Windows PowerShell failed.", PreparationFailureKind.Environment, "prepare:powershell-environment")]
    [InlineData(
        "C:\\repo\\obj\\Sample.csproj.nuget.g.targets(1,1): error MSB4018: "
            + "System.ArgumentNullException: Value cannot be null. (Parameter 'path1')",
        PreparationFailureKind.Environment,
        "prepare:windows-environment")]
    // Already matched before AGT-2833 via the broader "not recognized as an
    // internal" phrase; pinned here so the exact card wording stays covered.
    [InlineData(
        "'dotnet' is not recognized as an internal or external command, operable program or batch file.",
        PreparationFailureKind.ToolMissing,
        "tool:missing")]
    public void Classify_names_known_windows_prepare_signatures(
        string evidence, PreparationFailureKind expectedKind, string expectedSignature)
    {
        var (kind, signature, reason) = ProjectPreparationExecutor.Classify(evidence, exitCode: 1);

        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedSignature, signature);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public async Task Failing_prepare_with_the_nuget_path1_signature_is_classified_as_windows_environment()
    {
        WritePreparedRepository($"""
            echo 'restoring dependencies'
            echo "NuGet.targets(203,5): error MSB4018: Value cannot be null. (Parameter 'path1')" 1>&2
            exit 1
            """);
        var manifestPath = Path.Combine(_root, "manifests", ProjectPreparationPaths.ManifestFileName);

        var result = await ProjectPreparationExecutor.RunAsync(
            _root, Path.Combine(_root, "cache"), manifestPath, "0f0f0f0", null,
            TimeSpan.FromMinutes(2), CancellationToken.None);

        Assert.False(result.Succeeded, result.Output);
        Assert.Equal(PreparationFailureKind.Environment, result.FailureKind);
        Assert.Equal("prepare:windows-environment", result.FailureSignature);
        // The named reason, not just the exit code, reaches the card's
        // integration detail alongside the bounded stderr tail.
        Assert.Contains("Windows base variable NuGet needs", result.FailureReason);
        Assert.Contains("Parameter 'path1'", result.FailureReason);
    }

    // AGT-2822: proves on a real Windows host that a repository without
    // prepare.ps1 runs its POSIX prepare through Git Bash and that the copied
    // Windows base variables let the .NET SDK resolve its user paths.
    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Windows_runs_a_posix_prepare_without_a_powershell_entry_point()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows preparation entry point.");
        WritePreparedRepository("dotnet --info");
        Assert.False(File.Exists(Path.Combine(_root, ".agent-studio", "prepare.ps1")));
        var manifestPath = Path.Combine(_root, "manifests", ProjectPreparationPaths.ManifestFileName);

        var result = await ProjectPreparationExecutor.RunAsync(
            _root, Path.Combine(_root, "cache"), manifestPath, "0f0f0f0", null,
            TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason + " | " + result.Output);
        Assert.Contains(".NET SDK", result.Output);
    }

    /// <summary>
    /// A fake pilot repository: the v1 definition plus a POSIX prepare script
    /// carrying <paramref name="body"/>. No prepare.ps1 is written, so Windows
    /// exercises the Git Bash entry point.
    /// </summary>
    private void WritePreparedRepository(string body)
    {
        Write(".agent-studio/project.yml", Definition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", "#!/bin/sh\nset -e\n" + body + "\n");
    }

    private const string GitBash = @"C:\Program Files\Git\bin\bash.exe";

    private static string Definition(string prepare) => $$"""
        schemaVersion: 1
        stack: [node]
        toolVersions:
        commands:
          prepare: {{prepare}}
          build:
          test:
          lint:
        testSuites:
        cachePaths: [node_modules]
        capabilities: [linux]
        environment:
          CI: "true"
        """;

    /// <summary>
    /// A .NET repository whose prepare performs the one thing the binding has to
    /// survive: it restores a package into the executor-owned NuGet folder.
    /// </summary>
    private void WriteRestoringDotNetRepository()
    {
        Write("packages.lock.json", "{\"version\":1,\"dependencies\":{}}");
        Write(".agent-studio/project.yml", DotNetDefinition(".agent-studio/prepare"));
        Write(".agent-studio/prepare", """
            #!/bin/sh
            set -eu
            mkdir -p "$NUGET_PACKAGES/xunit.analyzers/1.4.0"
            printf nupkg > "$NUGET_PACKAGES/xunit.analyzers/1.4.0/xunit.analyzers.nupkg"
            printf metadata > "$NUGET_PACKAGES/xunit.analyzers/1.4.0/.nupkg.metadata"
            """);
    }

    private static string RestoredPackage(string packagesFolder)
        => Path.Combine(packagesFolder, "xunit.analyzers", "1.4.0", "xunit.analyzers.nupkg");

    private Task<ProjectPreparationResult> PrepareAsync(string cacheRoot, string manifestName)
        => ProjectPreparationExecutor.RunAsync(
            _root,
            cacheRoot,
            Path.Combine(_root, "manifests", manifestName),
            "subject-1",
            null,
            TimeSpan.FromSeconds(60),
            CancellationToken.None);

    /// <summary>Content fingerprint of a published cache entry, path by path.</summary>
    private static string Fingerprint(string root)
        => string.Join("\n", Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')
                            + ":"
                            + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                                File.ReadAllBytes(path)))));

    private static string DotNetDefinition(string prepare) => $$"""
        schemaVersion: 1
        stack: [dotnet]
        toolVersions:
        commands:
          prepare: {{prepare}}
          build:
          test:
          lint:
        testSuites:
        cachePaths: [bin]
        capabilities: [linux]
        environment:
          CI: "true"
        """;

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string FindRepositoryRoot()
        => RepositoryRoot.Find();

    private static async Task<string> RunGitAsync(string workingDirectory, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException("Git did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = (await stdout).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(await stderr);
        return output;
    }
}
