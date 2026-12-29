namespace AgentStudio.Deploy;

/// <param name="Reason">Why the check is red, in plain words; null when it is green.</param>
public sealed record QuickCheckVerdict(string? Reason, string? FailedStep)
{
    public bool Green => Reason is null;
}

/// <summary>
/// AGT-5566: whether a short check is green. Only a finished run of exactly the
/// quick commit with exit code 0 and all of its output files is; everything
/// else is red with the reason a person can read on the card.
/// </summary>
public static class QuickCheckPolicy
{
    public const string NoScript = "This project has no short check yet. Add scripts/quick-check.sh.";
    public const string HostTooOld = "The gate host is too old for short checks.";
    public const string NoGateHost = "No gate host took the short check within 10 minutes.";
    public const string HostSilent = "The gate host stopped answering during the short check.";
    public const string Unreadable = "Studio could not read the quick commit from Git.";
    public const string NotFinished = "Studio could not finish the short check.";

    private const string StepLine = "quick-check: ";

    public static bool ServerStepsPassed(IReadOnlyList<QuickCheckStep>? steps)
        => steps is not null && new[] { "server", "affected", "build", "templates", "pages" }
            .All(name => steps.Any(step => step.Name == name && step.Result == "passed"));

    public static QuickCheckVerdict Decide(string commit, QuickCheckOutcome outcome, QuickCheckFiles files)
    {
        if (outcome.Result is not { } run)
            return new(outcome.End switch
            {
                QuickCheckEnd.HostTooOld => HostTooOld,
                QuickCheckEnd.NoGateHost => NoGateHost,
                _ => HostSilent,
            }, null);
        if (run.ViolatedBudget?.Name == BuildTestGateRunner.QueueBudget) return new(NoGateHost, null);
        if (run is { Processes.Count: 0, Verdict: BuildTestGateVerdict.Fail, FailureKind: BuildTestGateFailureKind.Code,
            FailedStepKind: VerifyCommandKind.Test })
            return new(FirstLine(run.Reason), "affected");
        if (run.Processes.Count == 0)
            return new($"The gate host could not prepare the short check: {FirstLine(run.Reason)}", null);

        var step = files.Steps?.FirstOrDefault(item => item.Result != "passed")?.Name;
        var script = run.Processes[^1];
        if (script.StageStall is not null)
            return new("The short check made no progress and was stopped.", step ?? LastStarted(script));
        if (script.TimedOut) return new("The short check did not finish within 10 minutes.", step ?? LastStarted(script));
        if ((script.AdmissionError ?? script.LaunchError) is { } error)
            return new($"The gate host could not start the short check: {FirstLine(error)}", null);
        if (run.ExitCode != 0)
            return new(step is not null ? $"The step \"{step}\" of the short check failed."
                : run.ExitCode is { } code ? $"The short check ended with exit code {code}."
                : "The short check was stopped on the gate host.", step ?? LastStarted(script));
        if (!string.Equals(run.TestedSha, commit, StringComparison.OrdinalIgnoreCase))
            return new("The gate host checked another commit.", null);

        string[] missing = [.. files.SiteSha256 is null ? ["the built files"] : Array.Empty<string>(),
            .. files.Pictures.Count == 0 ? ["the pictures"] : Array.Empty<string>(),
            .. files.Steps is null ? ["result.json"] : Array.Empty<string>()];
        if (missing.Length > 0) return new($"The short check left out {string.Join(" and ", missing)}.", null);
        return step is null ? new(null, null) : new($"The step \"{step}\" of the short check failed.", step);
    }

    /// <summary>The script names each step before it starts, so an interrupted run still tells where it was.</summary>
    private static string? LastStarted(BuildTestGateProcessEvidence script)
        => script.StandardOutput.Split('\n').Select(line => line.Trim())
            .LastOrDefault(line => line.StartsWith(StepLine, StringComparison.Ordinal))?[StepLine.Length..];

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 300 ? line[..300] : line;
    }
}
