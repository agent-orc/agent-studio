using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Git;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class RuntimeAssetPublicationTests
{
    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Rollout_and_rollback_rehearse_publication_with_the_pinned_release_cohort()
    {
        var oldTree = Environment.GetEnvironmentVariable("RUNTIME_ROLLOUT_HISTORICAL_TREE");
        Skip.If(string.IsNullOrEmpty(oldTree), "Run scripts/test-historical-runtime-assets.sh --rollout.");
        var repository = RepositoryRoot.Find();
        var currentRevision = Run(repository, "rev-parse", "HEAD");
        var artifacts = _work.Directory("rollout-artifacts");
        var receipts = _work.Directory("rollout-receipts");
        var verifier = Path.Combine(repository, "backend/bin/Debug/net10.0/OrchestratorApi.dll");
        var dotnet = Environment.GetEnvironmentVariable("RUNTIME_ROLLOUT_DOTNET")!;
        var oldStudio = Package(oldTree!, RuntimeReaderRoles.Studio, "studio-before", Revision, "backend", "OrchestratorApi.dll");
        var newStudio = Package(repository, RuntimeReaderRoles.Studio, "studio-after", currentRevision, "backend", "OrchestratorApi.dll");
        var oldRunner = Package(oldTree!, RuntimeReaderRoles.Runner, "runner-before", Revision, "runner", "agent-host.dll");
        var newRunner = Package(repository, RuntimeReaderRoles.Runner, "runner-after", currentRevision, "runner", "agent-host.dll");
        File.WriteAllText(Path.Combine(artifacts, "catalog.json"),
            JsonSerializer.Serialize(new[] { oldStudio, newStudio, oldRunner, newRunner }));

        RuntimeReaderIdentity[] Fleet(ReleaseArtifact studio) =>
        [
            studio.Identity("studio", studio == newStudio ? ["review.required-classes"] : []),
            oldRunner.Identity("runner-draining", ["project.commands"]),
            newRunner.Identity("runner-current", ["project.commands", PortableScriptCapabilities.NamedAuthorCheck]),
        ];

        var (repo, origin, baseline, candidate) = SeedRollout();
        var studio = newStudio;
        var replaceDuringRecheck = false;
        var reads = 0;
        var publication = new RuntimeAssetPublication(artifacts, receipts, _ =>
        {
            if (replaceDuringRecheck && ++reads == 2) studio = oldStudio;
            return Task.FromResult(new RuntimeReaderCohort(Fleet(studio)));
        }, typeof(GitService).Assembly);
        var git = CreateGit(publication);

        async Task<string> Publish(string sha)
        {
            var result = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: sha);
            Assert.True(result.Success, result.Error);
            Assert.Equal(sha, Run(origin, "rev-parse", "develop"));
            return Assert.IsType<string>(result.RuntimeCompatibilityReceipt);
        }

        // Hold the ref after the real probes finish and the observed Studio
        // changes. The resulting green receipt now belongs to the old cohort observation.
        replaceDuringRecheck = true;
        var stale = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        Assert.Equal("runtime-compatibility-changed", stale.Status);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
        var staleReceipt = Assert.Single(Directory.GetFiles(receipts, "*.json"));

        // The same subject is retried with the historical Studio still active.
        // Its known requiredClasses rejection must win over the stored green.
        replaceDuringRecheck = false;
        var incompatible = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        Assert.Equal("runtime-compatibility-incompatible", incompatible.Status);
        Assert.Contains("requiredClasses", incompatible.Error);
        Assert.Contains(Revision, incompatible.Error);
        Assert.Equal(baseline, Run(origin, "rev-parse", "develop"));
        Assert.Equal(candidate, Run(repo, "rev-parse", "develop"));
        Assert.Equal(staleReceipt, Assert.Single(Directory.GetFiles(receipts, "*.json")));

        studio = newStudio;
        var promoted = await Publish(candidate);
        Assert.Equal(promoted, Path.GetFileNameWithoutExtension(staleReceipt));

        // Restore the original asset bytes as a new candidate before rolling back
        // the Studio reader. Keep both runner releases eligible throughout.
        Run(repo, "restore", "--source=" + baseline, "--staged", "--worktree", ".agent-studio");
        Run(repo, "commit", "-m", "restore compatible asset bytes");
        var rollback = Run(repo, "rev-parse", "HEAD");
        _ = await Publish(rollback);
        studio = oldStudio;
        var rolledBack = await publication.VerifyAsync(
            (args, ct) => ReadFixtureGitAsync(repo, args, ct), "refs/heads/develop", candidate, rollback, default);
        Assert.True(rolledBack.Allowed, rolledBack.Detail);
        Assert.NotEqual(promoted, rolledBack.Receipt);

        var evidence = Environment.GetEnvironmentVariable("RUNTIME_ROLLOUT_EVIDENCE");
        if (evidence is not null)
        {
            File.WriteAllText(evidence, JsonSerializer.Serialize(new
            {
                Stale = stale.Status,
                Rejected = incompatible.Error,
                Before = baseline,
                Candidate = candidate,
                Rollback = rollback,
                HistoricalCohort = Fleet(oldStudio),
                Artifacts = new[] { oldStudio, newStudio, oldRunner, newRunner },
                Receipts = Directory.GetFiles(receipts, "*.json").Order(StringComparer.Ordinal)
                    .Select(file => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file))).ToArray(),
            }, new JsonSerializerOptions { WriteIndented = true }));
        }

        ReleaseArtifact Package(string source, string role, string release, string revision, string project, string assembly)
        {
            var build = Path.Combine(source, project, "bin/Debug/net10.0");
            var archiveName = release + ".zip";
            var archivePath = Path.Combine(artifacts, archiveName);
            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(build).Where(file => Path.GetExtension(file) is ".dll" or ".json")
                             .Order(StringComparer.Ordinal))
                    zip.CreateEntryFromFile(file, Path.GetFileName(file));
                using var entry = new StreamWriter(zip.CreateEntry("probe").Open());
                entry.WriteLine("#!/bin/sh");
                entry.WriteLine($"exec {Quote(dotnet)} {Quote(verifier)} --runtime-asset-assembly-probe \"$2\" \"${{0%/*}}/{assembly}\"");
            }
            return new(role, release, revision, archiveName, Hash(archivePath), "probe", Hash(Path.Combine(build, assembly)));
        }
    }

    private (string Repo, string Origin, string Baseline, string Candidate) SeedRollout()
    {
        var (repo, origin, baseline, _) = Seed();
        // Keep the rehearsal isolated from the other fixture's candidate commits.
        Run(repo, "reset", "--hard", baseline);
        var settings = Directory.CreateDirectory(Path.Combine(repo, ".agent-studio")).FullName;
        var fixtures = Path.Combine(RepositoryRoot.Find(), "backend.Tests/Fixtures/runtime-assets");
        File.Copy(Path.Combine(fixtures, "project.yml"), Path.Combine(settings, "project.yml"));
        File.Copy(Path.Combine(fixtures, "review-legacy.json"), Path.Combine(settings, "review-base.json"));
        File.WriteAllText(Path.Combine(settings, "prepare"), "#!/bin/sh\nexit 0\n");
        Run(repo, "add", ".agent-studio");
        Run(repo, "commit", "-m", "legacy asset formats");
        Run(repo, "push", "origin", "develop");
        baseline = Run(repo, "rev-parse", "HEAD");
        File.Copy(Path.Combine(fixtures, "review-required.json"), Path.Combine(settings, "review-base.json"), overwrite: true);
        // The prepare change makes project readers in both runner releases applicable.
        File.AppendAllText(Path.Combine(settings, "prepare"), "# candidate helper\n");
        Run(repo, "commit", "-am", "mandatory review policy");
        return (repo, origin, baseline, Run(repo, "rev-parse", "HEAD"));
    }

    private static Task<byte[]> ReadFixtureGitAsync(string root, string[] arguments, CancellationToken ct)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var result = GitProcessBoundary.RunBinary(start, null, 1024 * 1024, TimeSpan.FromSeconds(10), ct);
        Assert.True(result.Success && !result.OutputTruncated, result.StandardError);
        return Task.FromResult(result.StandardOutput);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed record ReleaseArtifact(string role, string release, string revision, string archive, string sha256,
        string entryPoint, string binarySha256)
    {
        internal RuntimeReaderIdentity Identity(string instance, string[] capabilities)
            => new(role, instance, release, revision, null, capabilities);
    }
}
