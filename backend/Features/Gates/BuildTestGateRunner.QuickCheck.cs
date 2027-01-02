using AgentStudio.TaskServer.Contracts;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;

namespace AgentStudio.Gates;

public sealed partial class BuildTestGateRunner
{
    /// <summary>
    /// AGT-5566: runs the short check script of one exact commit and puts its
    /// output files flat into <paramref name="artifacts"/>. It waits for a slot
    /// before the other waiting gates and shares their checkout, preparation
    /// and process handling. Nothing is repeated, diagnosed or cached.
    /// </summary>
    /// <param name="warmCopy">The folder of a ready warm copy, which the script may use for its build.</param>
    internal async Task<BuildTestGateResult> RunQuickCheckAsync(BuildTestGateRequest request, string artifacts,
        TimeSpan limit, CancellationToken ct, string? warmCopy = null)
    {
        using var temporary = new TestEnvelopeWorkspace();
        ActiveTestWorkspace.Value = temporary;
        var runId = Guid.NewGuid().ToString("N");
        var infrastructure = request.InfrastructureTimeout;
        var repository = Path.GetFullPath(request.RepositoryPath);
        MachineGateSlots.Lease? slot = null;
        ExactWorkspaceLease? workspace = null;
        ProjectPreparationResult? preparation = null;
        BuildTestGateResult Finish(BuildTestGateResult result) => result with
        {
            GateRunId = runId, GateId = request.GateId, Repository = repository, ExpectedSha = request.ExpectedSha,
            TestedSha = workspace?.TestedSha, Executor = request.Executor, GateQueueWaitMs = slot?.QueueWaitMs ?? 0,
        };
        try
        {
            if (_machineGateMode == BuildTestMachineGateMode.Shared)
            {
                var queue = ResolveQueueWaitTimeout(request.QueueWaitTimeout, limit, infrastructure);
                slot = await _machineSlots.AcquireAsync(request.GateSlots == 1 ? _localGateSlots : request.GateSlots, queue,
                    (busy, total) => request.OnMachineGateSlotWaiting?.Invoke(busy, total), ct, first: true)
                    .ConfigureAwait(false);
                if (slot is null)
                {
                    var spent = NewBudgetEvidence(QueueBudget, queue, queue, "queue");
                    return Finish(InfrastructureFailure(BuildTestGateFailureKind.Timeout,
                        BudgetFailureReason("gate slot wait", spent), string.Empty, spent));
                }
                ActiveSlot.Value = slot.Slot;
                request.OnMachineGateSlotAcquired?.Invoke(slot.Slot, slot.Count);
            }
            request.OnMachineGateAcquired?.Invoke();

            var checkout = await PrepareExactWorkspaceAsync(repository, request.ExpectedSha, request.SubjectRef, runId,
                infrastructure, ct).ConfigureAwait(false);
            if (checkout.Lease is null)
                return Finish(InfrastructureFailure(checkout.FailureKind, checkout.Reason, checkout.Output, checkout.ViolatedBudget));
            workspace = checkout.Lease;
            request.OnSourceReady?.Invoke();

            preparation = await ProjectPreparationExecutor.RunAsync(workspace.Path, _preparationCacheRoot,
                PreparationManifestPath(repository, _preparationCacheRoot), workspace.TestedSha,
                message => _logger.LogInformation("{ProjectPreparationMessage}", message), limit, ct).ConfigureAwait(false);
            if (preparation is { Configured: true, Succeeded: false })
                return Finish(InfrastructureFailure(BuildTestGateFailureKind.Environment,
                    preparation.FailureReason ?? "project preparation failed", preparation.Output));

            var output = Path.Combine(temporary.Temp, "quick-output");
            Directory.CreateDirectory(output);
            var plan = VerifyCommandPlanner.PlanAtRevision(workspace.Path, null, workspace.TestedSha);
            var server = "";
            if (request.ExpectedSha is { } commit && Directory.Exists(Path.Combine(workspace.Path, "backend", "Features")))
            {
                var diff = await RunGitAsync(repository, ["diff-tree", "--no-commit-id", "--name-only", "-r",
                    "--no-renames", commit + "^", commit], infrastructure, ct).ConfigureAwait(false);
                if (diff.ExitCode != 0)
                    return Finish(InfrastructureFailure(BuildTestGateFailureKind.MissingSource,
                        "The short check could not read the changed paths.", diff.StandardError));
                var paths = diff.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (paths.Any(path => path.StartsWith("backend/Features/", StringComparison.Ordinal)))
                {
                    var commands = ServerTests(workspace.Path, plan, paths);
                    if (commands.Length == 0)
                        return Finish(new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 0, "",
                            "Studio selected no affected tests for this server change.", false, false)
                        {
                            FailureKind = BuildTestGateFailureKind.Code,
                            FailedStepKind = VerifyCommandKind.Test,
                        });
                    server = $"QUICK_SERVER_TESTS={RemoteGateTransport.Quote(string.Join("\n", commands))} ";
                }
            }
            var ring = new RingOutput(MaxOutputLines);
            var budget = new GateContentionBudget(limit) { AllowExtension = false, Stages = StageContext(request, plan) };
            var process = await RunShellAsync(workspace.Path,
                $"{QuickCheckRuns.OutputVariable}={RemoteGateTransport.Quote(output)} "
                + (warmCopy is null ? "" : $"{QuickWarmCopy.DirectoryVariable}={RemoteGateTransport.Quote(warmCopy)} ")
                + server + QuickCheckRuns.Command,
                VerifyCommandShell.Bash, budget, TimeSpan.Zero, ring, ct, "verification", preparation,
                verification: QuickCheckCommand(plan)).ConfigureAwait(false);
            await CollectQuickOutputAsync(output, artifacts, ct).ConfigureAwait(false);

            var passed = CompletedNormally(process) && process.ExitCode == 0;
            return Finish(new BuildTestGateResult(passed ? BuildTestGateVerdict.Ok : BuildTestGateVerdict.Fail, process.ExitCode,
                (long)(process.CompletedAtUtc - process.StartedAtUtc).TotalMilliseconds, ring.Text,
                passed ? "short check passed" : "short check failed", false, false)
            {
                FailureKind = passed ? BuildTestGateFailureKind.None
                    : process.TimedOut ? BuildTestGateFailureKind.Timeout
                    : process.Cancelled ? BuildTestGateFailureKind.Cancellation
                    : process.OomKilled ? BuildTestGateFailureKind.OutOfMemory
                    : process.LaunchError is not null || process.AdmissionError is not null
                        ? BuildTestGateFailureKind.Environment : BuildTestGateFailureKind.Code,
                TerminationSignal = process.TerminationSignal,
                ViolatedBudget = process.ViolatedBudget,
                Processes = [process],
            });
        }
        finally
        {
            if (workspace is not null) await workspace.RemoveBestEffortAsync(infrastructure).ConfigureAwait(false);
            ProjectPreparationExecutor.ReleaseRunRoot(preparation);
            slot?.Dispose();
            ActiveSlot.Value = null;
            ActiveTestWorkspace.Value = null;
        }
    }

    internal const string QueueBudget = "machine-gate-queue";

    /// <summary>
    /// The script builds the interface, so it takes the reservation and the
    /// variables of the largest build the project declares.
    /// </summary>
    internal static string[] ServerTests(string workspace, VerifyPlan plan, IReadOnlyList<string> paths)
    {
        var selection = TestSelectionPlanner.Plan(workspace, plan, paths, null, QuickCheckRuns.Kind,
            TestExecutionLevels.WorkPackage, new DotNetReferenceSelection());
        // A short check never widens to an entire project. Unbounded selection goes the normal way.
        var tests = selection.Commands.Where(command => command.Kind == VerifyCommandKind.Test
            && command.Command.StartsWith("dotnet test ", StringComparison.Ordinal))
            .Select(command => command.Command).ToArray();
        return tests.All(command => command.Contains("FullyQualifiedName~", StringComparison.Ordinal)) ? tests : [];
    }

    private static VerifyCommand QuickCheckCommand(VerifyPlan plan)
    {
        var build = plan.Commands.Where(command => command.Kind == VerifyCommandKind.Build)
            .Select(command => command.Stage).OfType<ProjectExecutionStage>()
            .MaxBy(stage => stage.Resources?.MemoryBytes ?? 0);
        return new(VerifyEcosystem.Custom, VerifyCommandKind.Build, "", QuickCheckRuns.Command)
        {
            Stage = build?.Resources is { } resources
                ? new ProjectExecutionStage(QuickCheckRuns.Kind, ProjectStageKind.Build, QuickCheckRuns.Command,
                    new ProjectStageResources(resources.MemoryBytes)) { Environment = build.Environment }
                : null,
        };
    }

    /// <summary>Packs <c>site/</c> and copies the pictures and the report. Links are left out: they could name files of the host.</summary>
    private static async Task CollectQuickOutputAsync(string output, string artifacts, CancellationToken ct)
    {
        static bool IsRegular(FileSystemInfo item) => item.Exists && item.LinkTarget is null;
        var site = new DirectoryInfo(Path.Combine(output, "site"));
        if (IsRegular(site))
        {
            await using var file = File.Create(Path.Combine(artifacts, QuickCheckRuns.SiteFile));
            await using var packed = new GZipStream(file, CompressionLevel.Optimal);
            await TarFile.CreateFromDirectoryAsync(site.FullName, packed, includeBaseDirectory: false, ct).ConfigureAwait(false);
        }
        var pages = new DirectoryInfo(Path.Combine(output, "pages"));
        var files = IsRegular(pages) ? pages.EnumerateFiles("*.png") : [];
        foreach (var file in files.Append(new FileInfo(Path.Combine(output, QuickCheckRuns.ResultFile))))
            if (IsRegular(file) && QuickCheckRuns.IsOutputName(file.Name))
                file.CopyTo(Path.Combine(artifacts, file.Name), overwrite: true);
    }
}
