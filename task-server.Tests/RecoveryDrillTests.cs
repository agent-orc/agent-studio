using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Recovery;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// Empty-target recovery rehearsal (Dossier AGT-W63 D7 option A, I07). The source authority stands in for
/// production and is never restored over; every target starts from an empty directory and only the copy.
/// </summary>
public abstract class RecoveryDrillTests
{
    private protected const string RunnerPrincipal = "runner:runner-full";

    /// <summary>
    /// Re-enrolment of the lost Studio credential to a file whose I/O fails at <paramref name="failedStep"/>
    /// keeps the valid credential and any prior file. Its theory is split by <paramref name="priorFile"/>
    /// into two classes so the cases run side by side.
    /// </summary>
    private protected static async Task ReenrolFileFailureKeepsTheValidCredentialAsync(bool priorFile, string failedStep)
    {
        using var temp = new TempDirectory("recovery-reenrol-io-steps");
        var (target, _, drill) = await RestoredWithLostStudioAsync(temp.Path);
        var credentialPath = Path.Combine(temp.Path, "studio.credential");
        if (priorFile) await File.WriteAllTextAsync(credentialPath, drill.OldStudioCredential!);
        var failing = new RecoveryWorkflow(target, Options(Path.Combine(temp.Path, "target")), new OriginRefProbe(Http), drill.Clock)
        {
            CredentialFileStep = step =>
            {
                if (step == "during-backup-copy" && !OperatingSystem.IsWindows())
                {
                    var backup = Assert.Single(Directory.EnumerateFiles(temp.Path, ".studio.credential.*.previous"));
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup));
                }
                if (step == failedStep) throw new IOException($"simulated {step} failure");
            },
            PlaceCredentialFile = failedStep == "partial-placement"
                ? (staging, destination, _) =>
                {
                    File.Move(staging, destination, overwrite: true);
                    throw new IOException("simulated partial placement failure");
                }
                : null,
        };

        await Assert.ThrowsAsync<IOException>(
            () => failing.ReenrolClientToFileAsync("studio:recovery", credentialPath, "drill", default));

        Assert.Equal(priorFile, File.Exists(credentialPath));
        if (priorFile) Assert.Equal(drill.OldStudioCredential, await File.ReadAllTextAsync(credentialPath));
        Assert.NotNull(await target.AuthenticatePrincipalAsync(drill.OldStudioCredential!, default));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".studio.credential.*"));
    }

    private protected static async Task<(TaskServerStore Target, RecoveryWorkflow Workflow, Drill Drill)> RestoredWithLostStudioAsync(string root)
    {
        var drill = await CaptureAsync(root, includeLostStudio: true);
        var targetDirectory = Path.Combine(root, "target");
        Assert.True((await Workflow(Store(targetDirectory, drill.Clock), targetDirectory, drill.Clock)
            .RestoreToEmptyAsync(drill.CopyRoot, null, null, "drill", default)).Restored);
        var target = Store(targetDirectory, drill.Clock);
        await target.InitializeAsync();
        drill.Clock.Advance(TimeSpan.FromSeconds(1));
        return (target, Workflow(target, targetDirectory, drill.Clock), drill);
    }

    private protected sealed record Drill(
        TaskServerStore Source,
        string SourceDirectory,
        ManualTimeProvider Clock,
        string ProjectId,
        string BackupId,
        string CopyRoot,
        string Origin,
        string OldRunnerCredential,
        int SourceTaskCount,
        string? OldStudioCredential);

    private protected static async Task<Drill> CaptureAsync(string root, string credentialCustody = RecoveryCredentialCustody.SecretBundle,
        bool includeLostStudio = false)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var sourceDirectory = Path.Combine(root, "source");
        InitializedStoreFixture.SeedNewDatabase(sourceDirectory);
        var source = Store(sourceDirectory, clock);
        await source.InitializeAsync();

        var workspace = await source.CreateWorkspaceAsync(new CreateWorkspaceRequest("Recovery"), "test", default);
        var project = await source.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, "Recovery", "RCV"), "test", default);
        await source.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Archived task", State: "2-ready"), "test", default);
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(source, clock.GetUtcNow().UtcDateTime);
        var runner = await source.CreatePrincipalAsync(
            new CreatePrincipalRequest(RunnerPrincipal, TaskServerPrincipalKinds.Runner, RunnerId: "runner-full", HostId: "host-full"),
            "test", default, await owner.VerifyAsync(source, clock));
        var studio = includeLostStudio
            ? await source.CreatePrincipalAsync(new CreatePrincipalRequest("studio:recovery", TaskServerPrincipalKinds.Studio), "test", default)
            : null;
        await source.RegisterRunnerAsync("runner-full",
            new RegisterRunnerRequest("runner-full", "host-full", "runner-full:1", "1.0.0", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor]), "test", default);
        var claim = await source.ClaimAsync(new ClaimRequest("runner-full", "runner-full:1"), "test", default);
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("recovery drill log\n", 40)));
        await source.IngestArtifactAsync(claim.Run!.RunId, new ArtifactIngestRequest(
            "art-recovery-cold", "logs/cli-output.log", "text/plain", Convert.ToBase64String(bytes),
            Convert.ToHexStringLower(SHA256.HashData(bytes)), "recovery-ingest", claim.Lease!.Fence), "runner-full", default);
        await source.ReleaseLeaseAsync(claim.Run.RunId,
            new LeaseReleaseRequest("runner-full", "runner-full:1", claim.Lease.LeaseId, claim.Lease.Fence, "completed"), "test", default);
        var completedTask = await source.GetTaskAsync(project.ProjectId, claim.Task!.TaskId, default);
        await source.UpdateTaskAsync(project.ProjectId, claim.Task!.TaskId,
            new UpdateTaskRequest(null, null, "7-archive", completedTask!.Version), "test", default);
        clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, (await source.ApplyRetentionRunAsync(new RunRetentionRequest(), "test", default)).AppliedActions);
        await source.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Open task", State: "1-backlog"), "test", default);

        var origin = Path.Combine(root, "origin.git");
        var work = Path.Combine(root, "work");
        Git(root, "init", "--bare", "-b", "main", origin);
        Git(root, "init", "-b", "main", work);
        await File.WriteAllTextAsync(Path.Combine(work, "README.md"), "recovery drill\n");
        Git(work, "add", ".");
        Git(work, "-c", "user.name=drill", "-c", "user.email=drill@example.invalid", "commit", "-m", "canonical");
        Git(work, "push", origin, "main");

        var bundle = Path.Combine(root, "offhost", "secrets.age");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        await File.WriteAllTextAsync(bundle, "age-encrypted-placeholder");
        var clientCustody = new List<RecoveryClientCustodyDeclaration> { new(RunnerPrincipal, credentialCustody) };
        if (includeLostStudio) clientCustody.Add(new("studio:recovery", RecoveryCredentialCustody.Undeclared));
        var custody = new RecoveryCustodyDeclaration(
            "inst_drill",
            [new("compose environment", Path.Combine(root, "compose.env"), RecoveryCredentialCustody.SecretBundle, null)],
            new(bundle, "age", "administrator"),
            clientCustody,
            [new("recovery-repo", origin, ["refs/heads/main"])]);

        var workflow = Workflow(source, sourceDirectory, clock);
        var manifest = await workflow.CaptureAsync(custody, "drill", default);
        Assert.Equal(RecoveryManifest.CurrentSchema, manifest.Schema);
        Assert.Equal(1, manifest.ColdEvidence.PayloadCount);
        Assert.Equal(2, manifest.Identities.TaskCount);
        Assert.Equal(40, Assert.Single(Assert.Single(manifest.Repositories).SampledRefs).Sha.Length);
        Assert.Contains(manifest.SecretCustody.Clients, item => item.PrincipalId == RunnerPrincipal && item.Custody == credentialCustody);
        Assert.NotEmpty(manifest.RebuildableCaches);

        var receipt = await workflow.CopyAsync(manifest.DataSet.BackupId, Path.Combine(root, "offhost"), default);
        Assert.Empty(receipt.Warnings);
        return new Drill(source, sourceDirectory, clock, project.ProjectId, manifest.DataSet.BackupId, receipt.Destination, origin,
            runner.Credential, manifest.Identities.TaskCount, studio?.Credential);
    }

    /// <summary>Runs a side effect on the first probe, after verification hashed the set.</summary>
    private protected sealed class MutatingProbe(IRecoveryGitProbe inner, Action onFirstProbe) : IRecoveryGitProbe
    {
        private bool _done;

        public Task<IReadOnlyDictionary<string, string>?> ListRemoteAsync(string origin, CancellationToken ct)
        {
            if (!_done)
            {
                _done = true;
                onFirstProbe();
            }
            return inner.ListRemoteAsync(origin, ct);
        }
    }

    private protected static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    private protected static RecoveryWorkflow Workflow(TaskServerStore store, string directory, TimeProvider clock)
        => new(store, Options(directory), new OriginRefProbe(Http), clock);

    private protected static readonly HttpClient Http = new();

    // Capture advances 31 days to age cold evidence; keep the drill runner
    // credential live so resume must still fence it after restore.
    private protected static TaskServerOptions Options(string directory) => new()
    {
        DataDirectory = directory,
        RunnerCredentialLifetimeDays = 60,
    };

    private protected static TaskServerStore Store(string directory, TimeProvider clock)
        => new(Microsoft.Extensions.Options.Options.Create(Options(directory)), clock);

    private protected static string Git(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {error}");
        return output;
    }
}
