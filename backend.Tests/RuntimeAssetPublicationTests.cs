using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Git;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class RuntimeAssetPublicationTests : IDisposable
{
    private readonly TempWorkspace _work = new("runtime-asset-publication");
    private const string Revision = "f2b1d3e8757e62c190c15a1eedbd812782ff2de8";

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Single_and_batch_publication_preserve_target_on_unavailable_evidence()
    {
        var (repo, origin, baseline, candidate) = Seed();
        var git = CreateGit();
        var single = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        var batch = git.PublishBatchCandidate(repo, "develop", baseline, candidate, default);

        Assert.Equal("runtime-compatibility-unavailable", single.Status);
        Assert.Equal(single.Status, batch.Status);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
        Assert.Equal(candidate, Run(repo, "rev-parse", "develop"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Receipt_reuse_binds_the_cohort_and_exact_remote_tip()
    {
        if (OperatingSystem.IsWindows()) return; // The release fixture is a portable sh executable.
        var (repo, origin, baseline, candidate) = Seed();
        var artifacts = _work.Directory("artifacts");
        var receipts = _work.Directory("receipts");
        var probeLog = Path.Combine(_work.Path, "probe-count");
        var artifact = Path.Combine(artifacts, "studio.zip");
        using (var archive = ZipFile.Open(artifact, ZipArchiveMode.Create))
        using (var script = new StreamWriter(archive.CreateEntry("probe").Open()))
        {
            script.WriteLine("#!/bin/sh");
            script.WriteLine($"echo probed >> '{probeLog.Replace("'", "'\"'\"'")}'");
            script.WriteLine("echo '{\"Compatible\":true,\"Detail\":null}'");
        }
        File.WriteAllText(Path.Combine(artifacts, "catalog.json"), JsonSerializer.Serialize(new[]
        {
            new { role = "studio", release = "studio-test", revision = Revision, integrity = "verified",
                archive = "studio.zip", sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(artifact))),
                entryPoint = "probe" },
        }));

        var calls = 0;
        var intermediate = Run(repo, "rev-parse", candidate + "^");
        var publication = new RuntimeAssetPublication(artifacts, receipts, _ =>
        {
            calls++;
            if (calls == 4)
                Run(repo, "push", "origin", $"{intermediate}:refs/heads/develop");
            return Task.FromResult(new RuntimeReaderCohort([new("studio", "live", "studio-test", Revision,
                "verified", [calls == 2 ? "changed-capability" : "capability"])]));
        }, typeof(GitService).Assembly);
        var git = CreateGit(publication);

        var stale = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        Assert.Equal("runtime-compatibility-changed", stale.Status);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));

        var moved = git.PublishBatchCandidate(repo, "develop", baseline, candidate, default);
        Assert.Equal("stale-base", moved.Status);
        Assert.Equal(intermediate, Run(origin, "rev-parse", "develop"));
        Assert.Single(Directory.GetFiles(receipts, "*.json"));
        Assert.Single(File.ReadAllLines(probeLog));

        Run(repo, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/observed/*");
        var published = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        Assert.True(published.Success, published.Error);
        Assert.Equal(candidate, Run(origin, "rev-parse", "develop"));
        Assert.NotNull(published.RuntimeCompatibilityReceipt);
        Assert.Equal(2, Directory.GetFiles(receipts, "*.json").Length);
        Assert.Equal(2, File.ReadAllLines(probeLog).Length);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Extensionless_helper_invoked_by_a_declared_script_requires_a_receipt()
    {
        var repo = _work.Directory("helper-source");
        var origin = _work.Directory("helper-origin.git");
        Run(origin, "init", "--bare");
        Run(repo, "init", "-b", "develop");
        Run(repo, "config", "user.name", "Test");
        Run(repo, "config", "user.email", "test@example.invalid");
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        File.Copy(Path.Combine(RepositoryRoot.Find(), "backend.Tests/Fixtures/runtime-assets/project.yml"),
            Path.Combine(repo, ".agent-studio", "project.yml"));
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "prepare"), "#!/bin/sh\n./scripts/runtime-helper\n");
        File.WriteAllText(Path.Combine(repo, "scripts", "runtime-helper"), "#!/bin/sh\ntrue\n");
        Run(repo, "add", ".");
        Run(repo, "commit", "-m", "baseline");
        var baseline = Run(repo, "rev-parse", "HEAD");
        Run(repo, "remote", "add", "origin", origin);
        Run(repo, "push", "origin", "develop");
        File.WriteAllText(Path.Combine(repo, "scripts", "runtime-helper"), "#!/bin/sh\nfalse\n");
        Run(repo, "commit", "-am", "helper only");
        var candidate = Run(repo, "rev-parse", "HEAD");

        var result = await CreateGit().PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);

        Assert.Equal("runtime-compatibility-unavailable", result.Status);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Null_catalog_row_is_unavailable_evidence()
    {
        var (repo, origin, baseline, candidate) = Seed();
        var artifacts = _work.Directory("null-artifacts");
        File.WriteAllText(Path.Combine(artifacts, "catalog.json"), "[null]");
        var publication = new RuntimeAssetPublication(artifacts, _work.Directory("null-receipts"),
            _ => Task.FromResult(new RuntimeReaderCohort([new("studio", "live", "studio-test", Revision,
                "verified", ["capability"])])), typeof(GitService).Assembly);

        var result = await CreateGit(publication).PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);

        Assert.Equal("runtime-compatibility-unavailable", result.Status);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
    }

    [Fact]
    public void Candidate_reader_accepts_the_real_AGT4483_policy_with_mandatory_receipts()
    {
        var fixtures = Path.Combine(RepositoryRoot.Find(), "backend.Tests/Fixtures/runtime-assets");
        var settings = _work.Directory(".agent-studio");
        File.Copy(Path.Combine(fixtures, "project.yml"), Path.Combine(settings, "project.yml"));
        File.WriteAllText(Path.Combine(settings, "prepare"), "true");
        File.Copy(Path.Combine(fixtures, "review-required.json"), Path.Combine(settings, "review-base.json"));

        var verdict = RuntimeAssetProbe.Check(new(_work.Path, true, true, false), typeof(GitService).Assembly);

        Assert.True(verdict.Compatible, verdict.Detail);
    }

    [Theory]
    [InlineData(RuntimeReaderRoles.Runner, false, false, "[unknown-field]")]
    [InlineData(RuntimeReaderRoles.Gate, true, false, "[requires-platform]")]
    [InlineData(RuntimeReaderRoles.Gate, false, true, "stages: Top-level field")]
    [Trait("Category", "MachineBound")]
    public async Task Deployed_reader_refuses_incompatible_definition_before_single_and_batch_publication(
        string role, bool newerSchema, bool legacyProbe, string expectedFinding)
    {
        if (OperatingSystem.IsWindows()) return;
        var (repo, origin, _, _) = Seed();
        Run(repo, "rm", RuntimeAssetContracts.ReviewPath);
        var definition = Path.Combine(repo, ProjectPreparationPaths.Definition);
        Directory.CreateDirectory(Path.GetDirectoryName(definition)!);
        File.WriteAllText(definition, "schemaVersion: 1\nstack: [shell]\ncommands:\n  prepare: .agent-studio/prepare\n");
        File.WriteAllText(Path.Combine(repo, ProjectPreparationPaths.Script), "#!/bin/sh\nexit 99\n");
        Run(repo, "add", ".");
        Run(repo, "commit", "-m", "supported project definition");
        Run(repo, "push", "origin", "develop");
        var baseline = Run(repo, "rev-parse", "HEAD");
        var yaml = File.ReadAllText(definition);
        var candidateYaml = (newerSchema ? yaml.Replace("schemaVersion: 1", "schemaVersion: 3") : yaml)
            + (legacyProbe ? "stages: []\n" : "futureStageResources: []\n");
        if (legacyProbe) Assert.True(ProjectDefinitionReader.Parse(candidateYaml, repo).IsValid);
        File.WriteAllText(definition, candidateYaml);
        Run(repo, "commit", "-am", "definition needs a newer reader");
        var candidate = Run(repo, "rev-parse", "HEAD");
        File.WriteAllText(definition, yaml); // Only the candidate Git object carries the incompatibility.

        var artifacts = _work.Directory("definition-artifacts");
        var receipts = _work.Directory("definition-receipts");
        var zip = Path.Combine(artifacts, "reader.zip");
        var verifier = Path.Combine(RepositoryRoot.Find(), "backend/bin/Debug/net10.0/OrchestratorApi.dll");
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var library = typeof(ProjectDefinitionReader).Assembly.Location;
        var libraryName = Path.GetFileName(library);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(library, libraryName);
            using var script = new StreamWriter(archive.CreateEntry("probe").Open());
            script.WriteLine("#!/bin/sh");
            if (legacyProbe)
            {
                var legacyResponse = JsonSerializer.Serialize(new
                {
                    Compatible = false,
                    Detail = ".agent-studio/project.yml: stages: Top-level field 'stages' is not supported.",
                });
                script.WriteLine($"echo {Quote(legacyResponse)}");
            }
            else
                script.WriteLine($"exec {Quote(dotnet)} {Quote(verifier)} --runtime-asset-assembly-probe \"$2\" \"${{0%/*}}/{libraryName}\"");
        }
        var roles = new[] { RuntimeReaderRoles.Studio, role };
        File.WriteAllText(Path.Combine(artifacts, "catalog.json"), JsonSerializer.Serialize(roles.Select(readerRole =>
            new { role = readerRole, release = "installed", revision = Revision, archive = "reader.zip",
                sha256 = Hash(zip), entryPoint = "probe" })));
        var publication = new RuntimeAssetPublication(artifacts, receipts,
            _ => Task.FromResult(new RuntimeReaderCohort(roles.Select(readerRole =>
                new RuntimeReaderIdentity(readerRole, readerRole, "installed", Revision, null, [])).ToArray())),
            typeof(GitService).Assembly);
        var git = CreateGit(publication);

        var single = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        var batch = git.PublishBatchCandidate(repo, "develop", baseline, candidate, default);

        Assert.False(single.Success);
        Assert.False(batch.Success);
        Assert.Equal(ProjectDefinitionIssueText.Incompatibility, single.Status);
        Assert.Equal(single.Status, batch.Status);
        Assert.Equal(single.Error, batch.Error);
        Assert.StartsWith(role + " installed", single.Error);
        Assert.Contains(expectedFinding, single.Error);
        Assert.Contains(ProjectDefinitionIssueText.CompatibilityRecovery, single.Error);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
        Assert.Empty(Directory.GetFiles(receipts));
    }

    /// <summary>
    /// AGT-5045, the TE-100 shape: the project's check script names more than 2 MiB of
    /// website data. The readers only check those files for existence, so the fixture holds
    /// them empty and they do not count against the input limit; their blob ids still key
    /// the receipt.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Data_files_named_by_a_check_script_do_not_count_against_the_input_limit()
    {
        if (OperatingSystem.IsWindows()) return; // The release fixture is a portable sh executable.
        var (repo, origin) = Repository("website");
        var data = Enumerable.Range(0, 3).Select(index => $"website/data/matrix-{index}.json").ToArray();
        var files = new Dictionary<string, string>
        {
            [ProjectPreparationPaths.Definition] = WebsiteDefinition("node scripts/check-website.mjs"),
            [ProjectPreparationPaths.Script] = "#!/bin/sh\ntrue\n",
            ["scripts/check-website.mjs"] = string.Concat(data.Select(path => $"await checkJson('{path}');\n")),
        };
        foreach (var path in data) files[path] = "[\"" + new string('x', 1024 * 1024) + "\"]";
        Commit(repo, files, "website");
        Run(repo, "push", "origin", "develop");
        var candidate = Commit(repo, new() { [data[0]] = "[]" }, "smaller matrix");

        var artifacts = _work.Directory("website-artifacts");
        var receipts = _work.Directory("website-receipts");
        var probeLog = Path.Combine(_work.Path, "website-probes");
        var artifact = Path.Combine(artifacts, "studio.zip");
        using (var archive = ZipFile.Open(artifact, ZipArchiveMode.Create))
        using (var script = new StreamWriter(archive.CreateEntry("probe").Open()))
        {
            script.WriteLine("#!/bin/sh");
            script.WriteLine($"echo probed >> {Quote(probeLog)}");
            script.WriteLine("refuse() { echo \"{\\\"Compatible\\\":false,\\\"Detail\\\":\\\"$1\\\"}\"; exit 0; }");
            foreach (var path in data)
                script.WriteLine($"[ -f {path} ] && [ ! -s {path} ] || refuse 'unexpected {path}'");
            script.WriteLine($"[ -s {ProjectPreparationPaths.Definition} ] && [ -s scripts/check-website.mjs ] || refuse 'content missing'");
            script.WriteLine("""echo '{"Compatible":true,"Detail":null,"ProjectCheckedStrictly":true}'""");
        }
        File.WriteAllText(Path.Combine(artifacts, "catalog.json"), JsonSerializer.Serialize(new[]
        {
            new { role = "studio", release = "studio-test", revision = Revision, archive = "studio.zip",
                sha256 = Hash(artifact), entryPoint = "probe" },
        }));
        var publication = new RuntimeAssetPublication(artifacts, receipts, _ => Task.FromResult(
            new RuntimeReaderCohort([new("studio", "live", "studio-test", Revision, null, [])])),
            typeof(GitService).Assembly);
        var git = CreateGit(publication);

        var published = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);

        Assert.True(published.Success, published.Error);
        Assert.Equal(candidate, Run(origin, "rev-parse", "develop"));
        var receipt = File.ReadAllText(Assert.Single(Directory.GetFiles(receipts, "*.json")));
        Assert.Contains("git-blob:" + Run(repo, "rev-parse", $"{candidate}:{data[1]}"), receipt);

        var changed = Commit(repo, new() { [data[1]] = "[1]" }, "changed matrix");
        var republished = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: changed);

        Assert.True(republished.Success, republished.Error);
        Assert.NotEqual(published.RuntimeCompatibilityReceipt, republished.RuntimeCompatibilityReceipt);
        Assert.Equal(2, File.ReadAllLines(probeLog).Length);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Read_by_content_files_above_the_input_limit_refuse_publication_as_a_fixture_limit()
    {
        var (repo, origin) = Repository("oversized");
        var baseline = Commit(repo, new() { ["README.md"] = "baseline" }, "baseline");
        Run(repo, "push", "origin", "develop");
        var scripts = new[] { 900, 800, 700, 600 }.Select((kib, index) => (Path: $"scripts/check-{index}.mjs", Kib: kib)).ToArray();
        var files = new Dictionary<string, string>
        {
            [ProjectPreparationPaths.Definition] = WebsiteDefinition(scripts.Select(script => $"node {script.Path}").ToArray()),
            [ProjectPreparationPaths.Script] = "#!/bin/sh\ntrue\n",
        };
        foreach (var script in scripts) files[script.Path] = "//" + new string('x', script.Kib * 1024) + "\n";
        var candidate = Commit(repo, files, "oversized checks");
        var total = files.Keys.Sum(path => long.Parse(Run(repo, "cat-file", "-s", $"{candidate}:{path}")));

        var git = CreateGit();
        var single = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        var batch = git.PublishBatchCandidate(repo, "develop", baseline, candidate, default);

        Assert.Equal(RuntimeAssetPublicationPolicy.FixtureLimitExceeded, single.Status);
        Assert.False(RuntimeAssetPublicationPolicy.AwaitsCatalog(single.Status));
        Assert.Equal(single.Status, batch.Status);
        Assert.Equal(single.Error, batch.Error);
        Assert.Equal($"Runtime asset fixture exceeds the input size limit: the files read by content total {total} bytes, "
            + $"above the limit of {2 * 1024 * 1024} bytes. Largest: scripts/check-0.mjs ({900 * 1024 + 3} bytes), "
            + $"scripts/check-1.mjs ({800 * 1024 + 3} bytes), scripts/check-2.mjs ({700 * 1024 + 3} bytes).", single.Error);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task A_program_held_open_for_writing_starts_after_its_release()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Only Linux refuses to start a program that is open for writing.");
        var (program, writer) = BusyProgram();
        await using (writer)
        {
            var output = ReadProgram(program);
            // The first start has already failed when the call returns, so the check is now waiting.
            Assert.False(output.IsCompleted);
            await writer.DisposeAsync();

            Assert.Equal("started\n", Encoding.UTF8.GetString(await output));
        }
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task A_program_that_stays_open_for_writing_is_reported_as_busy_and_other_start_errors_at_once()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Only Linux refuses to start a program that is open for writing.");
        var (program, writer) = BusyProgram();
        await using (writer)
        {
            var waited = Stopwatch.StartNew();
            var busy = await Assert.ThrowsAsync<Win32Exception>(() => ReadProgram(program));

            Assert.Equal(26, busy.NativeErrorCode); // ETXTBSY
            Assert.True(waited.Elapsed > TimeSpan.FromSeconds(1), $"Gave up after {waited.Elapsed}.");
        }

        var missing = ReadProgram(program + "-missing");
        Assert.True(missing.IsCompleted);
        Assert.Equal(2, (await Assert.ThrowsAsync<Win32Exception>(() => missing)).NativeErrorCode); // ENOENT
    }

    private static Task<byte[]> ReadProgram(string program)
        => RuntimeAssetProcess.ReadAsync(new ProcessStartInfo(program), 1024, default,
            RuntimeAssetPublication.ExecutableBusyWait);

    private (string Program, FileStream Writer) BusyProgram()
    {
        var program = Path.Combine(_work.Path, "busy-probe");
        var writer = new FileStream(program, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
        writer.Write("#!/bin/sh\necho started\n"u8);
        writer.Flush();
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return (program, writer);
    }

    private static string WebsiteDefinition(params string[] tests)
        => "schemaVersion: 1\nstack: [node]\ncommands:\n  prepare: .agent-studio/prepare\n  test:\n"
            + string.Concat(tests.Select(test => $"    - {test}\n"));

    private (string Repo, string Origin) Repository(string name)
    {
        var repo = _work.Directory(name + "-source");
        var origin = _work.Directory(name + "-origin.git");
        Run(origin, "init", "--bare");
        Run(repo, "init", "-b", "develop");
        Run(repo, "config", "user.name", "Test");
        Run(repo, "config", "user.email", "test@example.invalid");
        Run(repo, "remote", "add", "origin", origin);
        return (repo, origin);
    }

    private static string Commit(string repo, Dictionary<string, string> files, string message)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(repo, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        Run(repo, "add", ".");
        Run(repo, "commit", "-m", message);
        return Run(repo, "rev-parse", "HEAD");
    }

    private (string Repo, string Origin, string Baseline, string Candidate) Seed()
    {
        var repo = _work.Directory("source");
        var origin = _work.Directory("origin.git");
        Run(origin, "init", "--bare");
        Run(repo, "init", "-b", "develop");
        Run(repo, "config", "user.name", "Test");
        Run(repo, "config", "user.email", "test@example.invalid");
        Run(repo, "commit", "--allow-empty", "-m", "baseline");
        var baseline = Run(repo, "rev-parse", "HEAD");
        Run(repo, "remote", "add", "origin", origin);
        Run(repo, "push", "origin", "develop");
        File.WriteAllText(Path.Combine(repo, "README.md"), "intermediate");
        Run(repo, "add", "README.md");
        Run(repo, "commit", "-m", "intermediate");
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        var fixtures = Path.Combine(RepositoryRoot.Find(), "backend.Tests/Fixtures/runtime-assets");
        File.Copy(Path.Combine(fixtures, "review-required.json"), Path.Combine(repo, RuntimeAssetContracts.ReviewPath));
        Run(repo, "add", ".");
        Run(repo, "commit", "-m", "runtime content");
        return (repo, origin, baseline, Run(repo, "rev-parse", "HEAD"));
    }

    private GitService CreateGit(RuntimeAssetPublication? publication = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _work.Path }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration);
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(NullLogger<GitService>.Instance, scanner, configuration,
            runtimeAssetPublication: publication);
    }

    private static string Run(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(10_000));
        Assert.True(process.ExitCode == 0, errors.GetAwaiter().GetResult());
        return output.GetAwaiter().GetResult().Trim();
    }

    public void Dispose() => _work.Dispose();
}
