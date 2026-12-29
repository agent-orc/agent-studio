using System.Text;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;
using AgentStudio.Operator;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>Unabridged receipt facts shared by manual and automatic fix rounds.</summary>
internal static class DeliveryFailureEvidence
{
    internal const string RelativePath = "attachments/gate-failure.md";
    private const string DeferredClear = ".gate-failure-clear-pending";
    internal const string Heading = "## Delivery failure evidence";

    internal static string Gate(BuildTestGateResult gate)
    {
        var text = new StringBuilder($"{Heading}\n\nTested SHA: {gate.TestedSha ?? "not recorded"}\n\n{gate.Reason}\n");
        foreach (var process in gate.Processes.Where(process => process.ExitCode != 0))
        {
            text.AppendLine($"\nCommand: {process.Command}");
            var output = process.StandardOutput + "\n" + process.StandardError;
            foreach (var test in (process.TestReport?.FailedTests ?? []).Concat(process.FailureMessages.Keys)
                         .Concat(GateFlakyRerunPolicy.ParseFailedTests(output)).Distinct(StringComparer.Ordinal))
            {
                var error = process.TestReport?.FailureMessages.GetValueOrDefault(test)
                    ?? process.FailureMessages.GetValueOrDefault(test) ?? FirstError(output, test);
                text.AppendLine($"- {test}: {error}");
            }
            if (process.TestReport?.FailedTests.Count is not > 0)
                text.AppendLine($"First error: {process.FirstError ?? FirstError(output, null)}");
        }
        var reported = gate.Processes.SelectMany(process => (process.TestReport?.FailedTests ?? [])
            .Concat(process.FailureMessages.Keys).Concat(GateFlakyRerunPolicy.ParseFailedTests(process.StandardOutput + "\n" + process.StandardError))).ToHashSet(StringComparer.Ordinal);
        foreach (var test in BatchBaseRedPolicy.FailedTests(gate).Where(test => !reported.Contains(test)))
            text.AppendLine($"- {test}: {FirstError(gate.Output, test)}");
        return text.ToString();
    }

    internal static string Recovery(FailureRecoveryEvidence evidence)
    {
        var text = new StringBuilder(Heading + "\n");
        foreach (var (label, value) in new (string, string?)[]
        {
            ("Tested SHA", evidence.TestedSha), ("Command", evidence.Command), ("Test", evidence.Test),
            ("Error", evidence.Error), ("Baseline", evidence.Baseline), ("Envelope", evidence.Envelope),
            ("Latest result", evidence.ResultRef), ("Cause confidence", evidence.Confidence),
            ("Dependency", evidence.Dependency),
        })
            text.AppendLine($"{label}: {value ?? "unavailable"}");
        return text.ToString();
    }

    internal static FailureRecoveryEvidence ForDevelop(Contract.PostMergeRunRecord run, string test,
        string? baseline, string? dependency)
    {
        var verdict = run.Verdicts.FirstOrDefault(item =>
            item.FailedTests?.Contains(test) == true || item.FailureMessages?.ContainsKey(test) == true);
        return new(run.TipSha, verdict?.Command, test,
            verdict?.FailureMessages?.GetValueOrDefault(test)
                ?? FirstError(verdict?.OutputTail ?? run.Failure?.LogExcerpt ?? "", test),
            run.Failure?.Attribution?.LastGreenSha ?? baseline,
            run.Envelope is null ? null : System.Text.Json.JsonSerializer.Serialize(run.Envelope),
            run.Id, "confirmed red on develop", dependency);
    }

    internal static string FirstError(string output, string? test)
    {
        return Contract.TestFailureMessages.FirstError(output, test);
    }

    internal static void RecordGate(string folder, BuildTestGateResult gate)
    {
        if (gate.Verdict == BuildTestGateVerdict.Fail) Write(folder, Gate(gate));
        else if (gate.Verdict == BuildTestGateVerdict.Ok) Clear(folder);
    }

    internal static void RecordReview(string folder, Contract.ReviewReportRequest request)
    {
        var failed = request.Commands.Where(command => command.ExitCode != 0
            && command.WorkspaceRole == "candidate" && !Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)).ToArray();
        if (failed.Length == 0) return;
        var text = new StringBuilder(Heading + "\n");
        foreach (var command in failed)
        {
            text.AppendLine($"\nTested SHA: {command.HeadBefore}\nCommand: {command.FileName} {string.Join(" ", command.Arguments)}");
            var output = command.OutputTail?.Stdout + "\n" + command.OutputTail?.Stderr;
            var tests = (command.NewFailures ?? []).Concat(command.PreExistingFailures ?? [])
                .Concat(command.InitialFailures ?? []).Concat(command.FailureMessages?.Keys ?? [])
                .Distinct(StringComparer.Ordinal).ToArray();
            foreach (var test in tests)
                text.AppendLine($"- {test}: {command.FailureMessages?.GetValueOrDefault(test) ?? FirstError(output, test)}");
            if (tests.Length == 0) text.AppendLine($"First error: {FirstError(output, null)}");
        }
        Write(folder, text.ToString());
    }

    internal static void Write(string folder, string text)
    {
        var path = Path.Combine(folder, RelativePath);
        lock (TaskJsonFile.SyncRoot(folder))
        {
            // Cancel cleanup only once the replacement has been fully written.
            AtomicFilePublication.Replace(path, ParentDirectoryPolicy.Create,
                stream => stream.Write(Encoding.UTF8.GetBytes(text)),
                beforePublish: () => File.Delete(Path.Combine(folder, DeferredClear)));
        }
    }

    internal static string? Read(string folder)
    {
        var path = Path.Combine(folder, RelativePath);
        try { return TaskIndexWork.Exists(path) ? TaskIndexWork.ReadText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "DeliveryFailureEvidence: input unavailable");
            return null;
        }
    }

    internal static string Append(string folder, string prompt)
    {
        var path = Path.Combine(folder, RelativePath);
        if (!File.Exists(path)) RecoverParkedReceipt(folder);
        if (!File.Exists(path)) return prompt;
        var evidence = File.ReadAllText(path);
        if (prompt.Contains(evidence, StringComparison.Ordinal)) return prompt;
        return prompt.TrimEnd() + $"\n\nReceipt facts are also available in {RelativePath}.\n\n" + evidence;
    }

    private static void RecoverParkedReceipt(string folder)
    {
        var reason = ParkedBlockerMarker.TryRead(folder)?.Reason;
        var marker = reason?.LastIndexOf("Evidence: ", StringComparison.Ordinal) ?? -1;
        if (marker < 0) return;
        var receipt = reason![(marker + "Evidence: ".Length)..].Trim();
        try
        {
            if (!File.Exists(receipt)) return;
            var line = File.ReadLines(receipt).LastOrDefault(value => !string.IsNullOrWhiteSpace(value));
            var gate = line is null ? null : System.Text.Json.JsonSerializer.Deserialize<BuildTestGateResult>(line,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (gate?.Verdict == BuildTestGateVerdict.Fail) RecordGate(folder, gate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SilentCatch.Note(ex, "DeliveryFailureEvidence: parked receipt unavailable");
        }
    }

    private static void Clear(string folder)
    {
        lock (TaskJsonFile.SyncRoot(folder))
        {
            var path = Path.Combine(folder, RelativePath);
            if (!File.Exists(path)) return;
            if (CanClear(folder))
            {
                DeleteReceipt(folder);
                return;
            }

            var marker = Path.Combine(folder, DeferredClear);
            if (!File.Exists(marker))
                AtomicFilePublication.TryCreate(marker, ParentDirectoryPolicy.MustExist, _ => { });
        }
    }

    // The start receipt is durable before intent removal. A cleanup failure leaves
    // the marker for startup reconciliation, even when both intents are gone.
    internal static bool FinishDeferredClear(string folder)
    {
        var marker = Path.Combine(folder, DeferredClear);
        if (!File.Exists(marker)) return true;
        lock (TaskJsonFile.SyncRoot(folder))
        {
            if (!File.Exists(marker)) return true;
            try
            {
                if (CanClear(folder)) DeleteReceipt(folder);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Note(ex, "DeliveryFailureEvidence: deferred cleanup failed");
                return false;
            }
        }
    }

    private static void DeleteReceipt(string folder)
    {
        File.Delete(Path.Combine(folder, RelativePath));
        File.Delete(Path.Combine(folder, DeferredClear));
    }

    private static bool CanClear(string folder)
        => CanClear(ReadRoundPrompt(folder, "pending-intent.json"),
            ReadRoundPrompt(folder, "pending-intent.consumed.json"));

    // An absent round has an empty prompt. A null prompt means delivery is uncertain.
    internal static bool CanClear(string? queuedPrompt, string? claimedPrompt)
        => queuedPrompt is not null && claimedPrompt is not null
            && !queuedPrompt.Contains(RelativePath, StringComparison.Ordinal)
            && !claimedPrompt.Contains(RelativePath, StringComparison.Ordinal);

    private static string? ReadRoundPrompt(string folder, string file)
    {
        try
        {
            var intent = System.Text.Json.JsonSerializer.Deserialize<PendingIntent>(
                File.ReadAllText(Path.Combine(folder, file)), TaskJsonFile.ReadOpts);
            return intent?.Prompt;
        }
        catch (FileNotFoundException) { return string.Empty; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SilentCatch.Note(ex, "DeliveryFailureEvidence: retaining input for unreadable round");
            return null;
        }
    }
}
