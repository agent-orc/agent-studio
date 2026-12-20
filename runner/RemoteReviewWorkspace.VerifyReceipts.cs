using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Review verification receipts (AGT-4753): a review reuses the green result
/// of an identical command on an identical tree, toolchain and check
/// definition instead of running it again. The daemon looks the receipts up on
/// the Task Server before it launches the worker (<see cref="VerifyReceiptKeysAsync"/>)
/// and publishes this attempt's executed results before its report; the
/// worker only reads what the daemon offered (<see cref="EnableVerifyReceipts"/>)
/// and stamps every eligible command's evidence with its key.
/// </summary>
public sealed partial class RemoteReviewWorkspace
{
    private IReadOnlyList<ReviewVerifyReceiptDto>? _offeredReceipts;
    private ReceiptContext? _receiptContext;

    // Receipt reuse tests exercise real trees and commands with a stable SDK
    // identity, independently of host SDK startup and process-output timing.
    internal Func<string, CancellationToken, Task<string>>? ReceiptToolVersionReader { get; set; }

    /// <summary>What every receipt key of this attempt shares.</summary>
    private sealed record ReceiptContext(string Tree, string DotNetSdk, string Node, string HostClass);

    /// <summary>
    /// Turns receipt keys and reuse on for this attempt. Without this call (the
    /// gate daemon, an older daemon's worker) the attempt neither reuses nor
    /// stamps keys.
    /// </summary>
    internal void EnableVerifyReceipts(IReadOnlyList<ReviewVerifyReceiptDto> offered)
        => _offeredReceipts = offered;

    /// <summary>
    /// The receipt key of every planned command that may be reused: tool
    /// steps without required tests. Called by the daemon on the prepared
    /// checkout; the worker computes the same keys again and reuses only a
    /// receipt whose key still matches.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, ReviewVerifyReceiptKeyDto>> VerifyReceiptKeysAsync(CancellationToken ct)
    {
        _offeredReceipts ??= [];
        await EnsureReceiptContextAsync(ct);
        var keys = new Dictionary<string, ReviewVerifyReceiptKeyDto>(StringComparer.Ordinal);
        foreach (var command in _subject.Plan.Commands.Where(ReviewVerifyReceiptReuse.IsEligible))
            keys[command.StepId] = ReceiptKey(command);
        return keys;
    }

    private async Task<IReadOnlyDictionary<string, ReviewVerifyReceiptDto>> ReusableVerifyReceiptsAsync(
        IReadOnlyList<ReviewCommandDto> plannedCommands,
        CancellationToken ct)
    {
        var reusable = new Dictionary<string, ReviewVerifyReceiptDto>(StringComparer.Ordinal);
        if (_offeredReceipts is null) return reusable;
        var offered = _offeredReceipts;
        var now = _utcNow();
        try
        {
            await EnsureReceiptContextAsync(ct);
            foreach (var command in plannedCommands.Where(ReviewVerifyReceiptReuse.IsEligible))
            {
                var key = ReceiptKey(command);
                var receipt = offered.FirstOrDefault(item => ReviewVerifyReceiptPolicy.IsReusable(item, key, now));
                if (receipt is not null) reusable[command.StepId] = receipt;
                else if (offered.Any(item => item.Key.StepId == command.StepId))
                    _log($"review verify receipt not reused step={command.StepId}: key, result or age no longer matches");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                               or ReviewInfrastructureException or InvalidOperationException)
        {
            // Receipts are an optimisation: without keys every command runs
            // and nothing is published.
            _log($"review verify receipts off for this attempt: {exception.Message}");
            _offeredReceipts = null;
            _receiptContext = null;
            return new Dictionary<string, ReviewVerifyReceiptDto>(StringComparer.Ordinal);
        }
        var kept = ReviewVerifyReceiptReuse.WithoutBuildsOfExecutedTests(
            plannedCommands, _subject.Plan, reusable.Keys.ToArray());
        foreach (var stepId in reusable.Keys.Except(kept, StringComparer.Ordinal).ToArray())
        {
            reusable.Remove(stepId);
            _log($"review verify receipt not reused step={stepId}: a --no-build test that executes needs its output");
        }
        return reusable;
    }

    /// <summary>
    /// Records a receipt's green result as this attempt's candidate evidence:
    /// a short note becomes the stdout artefact, the verdict is the pass the
    /// exit code yields, and its summary and the evidence cite the source.
    /// </summary>
    private async Task ReuseVerifyReceiptAsync(
        ReviewCommandDto command,
        ReviewVerifyReceiptDto receipt,
        string headBefore,
        string treeBefore,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        ICollection<ReviewVerdictDto> verdicts,
        CancellationToken ct)
    {
        var now = _utcNow();
        var age = now - receipt.FinishedAt;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        commands.Add(await AddCommandEvidenceAsync(
            command.StepId,
            command.Aspect,
            command.FileName,
            command.Arguments,
            headBefore,
            treeBefore,
            new ProcessResult(0, ReviewVerifyReceiptPolicy.ReuseNote(receipt), string.Empty),
            now,
            now,
            signal: null,
            command.TimeoutSeconds,
            "verification",
            "candidate",
            baselineSha: null,
            comparison: null,
            retryPerformed: false,
            dependencyCacheHit: false,
            dependencyCache: null,
            artifacts,
            ct,
            command,
            verifyReusedFromAttemptId: receipt.AttemptId,
            verifyReusedAge: age,
            verifyReceipt: new ReviewCommandVerifyReceiptDto(
                receipt.Key,
                receipt.AttemptId,
                receipt.ExecutorId,
                receipt.HostId,
                receipt.DurationMs,
                receipt.Conflicts?.Count ?? 0)));
        var citation = ReviewVerifyReuse.Citation(receipt.AttemptId, (long)age.TotalSeconds);
        var verdict = ReviewCommandVerdictPolicy.FromExitCode(command.Aspect, command.StepId, 0);
        verdicts.Add(ReviewVerdictCitationPolicy.Normalize(
            verdict with { Summary = $"{verdict.Summary.TrimEnd('.')}; {citation}." },
            semanticAspect: false));
        _log(
            $"review verify receipt reused repository={_subject.RepositoryId} tree={receipt.Key.TreeHash} " +
            $"step={command.StepId} reusedFromAttempt={receipt.AttemptId} host={receipt.HostId} " +
            $"savedSeconds={receipt.DurationMs / 1000} redRuns={receipt.Conflicts?.Count ?? 0}");
    }

    /// <summary>
    /// The receipt key of an executed candidate verification command, when
    /// receipts are on. A red run of a key the daemon found green names that
    /// green attempt, so the report shows the contradiction.
    /// </summary>
    private ReviewCommandVerifyReceiptDto? ExecutedVerifyReceipt(
        string phase,
        string workspaceRole,
        ReviewCommandDto? command,
        ProcessResult process)
    {
        if (_receiptContext is null || command is null || phase != "verification" || workspaceRole != "candidate"
            || !ReviewVerifyReceiptReuse.IsEligible(command))
            return null;
        ReviewVerifyReceiptKeyDto key;
        try
        {
            key = ReceiptKey(command);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log($"review verify receipt key unavailable step={command.StepId}: {exception.Message}");
            return null;
        }
        var digest = key.Digest();
        var green = process.ExitCode == 0
            ? null
            : _offeredReceipts?.FirstOrDefault(item => item.ExitCode == 0 && item.Key.Digest() == digest);
        return new ReviewCommandVerifyReceiptDto(key, ContradictsAttemptId: green?.AttemptId);
    }

    private ReviewVerifyReceiptKeyDto ReceiptKey(ReviewCommandDto command)
    {
        var context = _receiptContext ?? throw new InvalidOperationException("Receipt context is not initialized.");
        return new ReviewVerifyReceiptKeyDto(
            _subject.RepositoryId,
            context.Tree,
            command.StepId,
            ReceiptCommandDigest(command),
            ReceiptToolchainDigest(command, context),
            context.HostClass);
    }

    private async Task EnsureReceiptContextAsync(CancellationToken ct)
    {
        if (_receiptContext is not null) return;
        var tree = (await GitValueAsync("rev-parse", "HEAD^{tree}", ct)).ToLowerInvariant();
        var readVersion = ReceiptToolVersionReader ?? ToolVersionAsync;
        var dotnet = await readVersion("dotnet", ct);
        var node = await readVersion("node", ct);
        var os = OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsWindows() ? "windows"
            : RuntimeInformation.OSDescription.Split(' ', 2)[0];
        _receiptContext = new ReceiptContext(
            tree, dotnet, node,
            ReviewVerifyReceiptPolicy.HostClass(os, RuntimeInformation.ProcessArchitecture.ToString()));
    }

    /// <summary>
    /// What decides a command's result besides the tree: the command line and
    /// working directory, the preparation before it, the library step digest,
    /// the declared test environment, and the check-plan version. The
    /// processor count and host paths are left out on purpose, so a green
    /// result counts on every review host of the same class.
    /// </summary>
    private string ReceiptCommandDigest(ReviewCommandDto command)
    {
        var plan = _subject.Plan;
        var text = new StringBuilder("receipt-command-v1");
        text.Append("\0step=").Append(command.StepId)
            .Append("\0file=").Append(command.FileName);
        foreach (var argument in command.Arguments) text.Append("\0arg=").Append(argument);
        text.Append("\0subdir=").Append(command.WorkingSubdir)
            .Append("\0baseline-mode=").Append(command.BaselineMode)
            .Append("\0library=").Append(command.LibraryStep?.Digest)
            .Append("\0environment-contract=").Append(ReviewBaselineResultCache.EnvironmentContractVersion)
            .Append("\0declared=").Append(TestEnvelope.DeclaredDigest(
                _candidateDeclaration
                ?? ProjectDefinitionReader.ReadWorkspace(RepositoryPath).Definition?.Environment
                ?? TestEnvelope.EmptyEnvironment));
        // AGT-4990: only a command whose stage declares variables gets the extra field.
        if (command.StageEnvironment is { Count: > 0 } stage)
            text.Append("\0stage-environment=").Append(TestEnvelope.DeclaredDigest(stage));
        foreach (var preparation in plan.Preparation ?? [])
        {
            text.Append("\0prepare:").Append(preparation.StepId).Append('=').Append(preparation.FileName);
            foreach (var argument in preparation.Arguments) text.Append('\0').Append(argument);
            text.Append('\0').Append(preparation.WorkingSubdir)
                .Append('\0').Append(preparation.LibraryStep?.Digest);
        }
        text.Append("\0build-profile=").Append(plan.BuildProfileFingerprint)
            .Append("\0library-version=").Append(plan.LibraryVersion)
            .Append("\0suite-selection=").Append(plan.TestSelectionDigest);
        return HashText(text.ToString());
    }

    private string ReceiptToolchainDigest(ReviewCommandDto command, ReceiptContext context)
    {
        var environment = ProcessEnvironment();
        var text = new StringBuilder("receipt-toolchain-v1");
        text.Append("\0runtime=").Append(RuntimeInformation.FrameworkDescription)
            .Append("\0dotnet-sdk=").Append(context.DotNetSdk)
            .Append("\0node=").Append(context.Node)
            .Append("\0git=").Append(ContentIdentity("git", environment))
            .Append("\0command=").Append(ContentIdentity(command.FileName, environment));
        foreach (var preparation in _subject.Plan.Preparation ?? [])
            text.Append("\0prepare:").Append(preparation.StepId).Append('=')
                .Append(ContentIdentity(preparation.FileName, environment));
        return HashText(text.ToString());
    }

    /// <summary>File name, digest and size of a resolved executable, without its host path.</summary>
    private string ContentIdentity(string fileName, IReadOnlyDictionary<string, string?> environment)
    {
        var path = ResolveExecutable(fileName, environment);
        if (path is null) return $"unresolved:{fileName}";
        using var stream = File.OpenRead(path);
        var digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return $"{Path.GetFileName(path)};sha256={digest};size={stream.Length}";
    }

    /// <summary>
    /// The version an SDK or runtime reports in the checkout (for .NET this
    /// honours <c>global.json</c>). A missing tool and a failed probe are
    /// distinct values, so neither matches a working toolchain. The probe runs
    /// through the host-owned <c>--version</c> metadata probe of
    /// <see cref="RunnerCapabilityProbe.ReadCliVersionOutput"/>, the one place
    /// in the runner that starts a resolved executable for its version only.
    /// </summary>
    private async Task<string> ToolVersionAsync(string tool, CancellationToken ct)
    {
        var environment = ProcessEnvironment();
        var path = ResolveExecutable(tool, environment);
        if (path is null) return "absent";
        var result = await Task.Run(
            () => RunnerCapabilityProbe.ReadCliVersionOutput(
                path, ToolVersionTimeoutMilliseconds, RepositoryPath,
                new Dictionary<string, string?>(environment, StringComparer.Ordinal)),
            ct);
        if (result is null) return "unavailable:probe";
        var version = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        return result.ExitCode == 0 && !string.IsNullOrEmpty(version) ? version : $"unavailable:exit={result.ExitCode}";
    }

    private const int ToolVersionTimeoutMilliseconds = 60_000;
}

/// <summary>Pure reuse rules of the review executor over receipts (AGT-4753).</summary>
internal static class ReviewVerifyReceiptReuse
{
    /// <summary>Tool steps without required tests; aspects and required-test controls always run.</summary>
    internal static bool IsEligible(ReviewCommandDto command)
        => !ReviewCommandKinds.IsAgent(command.ExecutionKind) && command.RequiredTests is null;

    /// <summary>
    /// Preparation (<c>dotnet restore</c>, <c>npm ci</c>) is skipped only when
    /// every tool step that still has to produce a result is reused: any step
    /// that runs may need it.
    /// </summary>
    internal static bool MaySkipPreparation(
        IReadOnlyList<ReviewCommandDto> pendingToolCommands,
        IReadOnlyCollection<string> reusedStepIds)
        => pendingToolCommands.Count > 0
           && pendingToolCommands.All(command => reusedStepIds.Contains(command.StepId, StringComparer.Ordinal));

    /// <summary>
    /// A reused command leaves no output in this attempt's fresh workspace. A
    /// test that runs with <c>--no-build</c> needs the build before it
    /// (<see cref="ReviewTargetedRerunPolicy.PrecedingBuild"/>), so whenever
    /// such a test executes, the build it depends on executes too.
    /// </summary>
    internal static IReadOnlyList<string> WithoutBuildsOfExecutedTests(
        IReadOnlyList<ReviewCommandDto> plannedCommands,
        ReviewPlanDto plan,
        IReadOnlyCollection<string> reusableStepIds)
    {
        var reusable = reusableStepIds.ToHashSet(StringComparer.Ordinal);
        foreach (var command in plannedCommands)
        {
            if (reusable.Contains(command.StepId)
                || ReviewCommandKinds.IsAgent(command.ExecutionKind)
                || !command.Arguments.Any(argument => argument.Contains("--no-build", StringComparison.Ordinal)))
                continue;
            if (ReviewTargetedRerunPolicy.PrecedingBuild(plan, command) is { } build)
                reusable.Remove(build.StepId);
        }
        return plannedCommands.Select(command => command.StepId).Where(reusable.Contains).ToArray();
    }
}
