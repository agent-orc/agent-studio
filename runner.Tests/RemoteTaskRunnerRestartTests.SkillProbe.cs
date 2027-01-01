using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed partial class RemoteTaskRunnerRestartTests
{
    private sealed record SkillProbeCell(string Cli, string Mode, string Status, string? Reason,
        string? FirstSession = null, string? ExtensionSession = null, RunSkillReceipt? R1 = null, RunSkillReceipt? R2 = null,
        bool FirstSentenceObserved = false, bool ExtensionSentencesObserved = false);

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Live_role_skill_cli_matrix()
    {
        Skip.If(Environment.GetEnvironmentVariable("RUN_ROLE_SKILL_PROBE") != "1"
            || Environment.GetEnvironmentVariable("SKIP_BILLABLE") == "1", "Live role skill probe is opt-in.");
        var reportDirectory = Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") ?? Directory.GetCurrentDirectory();
        var reportPath = Path.Combine(reportDirectory, "role-skill-cli-matrix.json");
        var cells = new List<SkillProbeCell>();
        foreach (var cli in new[] { "claude", "codex", "copilot", "gemini" })
        {
            var executable = cli == "gemini" ? "agy" : cli;
            if (!OnPath(executable))
            {
                cells.Add(new(cli, "coding", "not-installed", $"{executable} is absent from PATH."));
                // The remote Gemini adapter uses agy; distinguish a legacy Gemini installation.
                if (cli == "gemini" && OnPath("gemini"))
                    cells[^1] = new(cli, "coding", "unsupported", "Gemini is installed but the runner requires agy.");
            }
            else if (CliSelection.NormalizeCliType(cli) is null)
                cells.Add(new(cli, "coding", "unsupported", "The remote coding runner has no adapter for this CLI."));
            else
            {
                try { cells.Add(await ProbeRoleSkillAsync(cli)); }
                catch (Exception ex)
                {
                    cells.Add(new(cli, "coding", "unsupported", $"Fixture failed: {ex.GetType().Name}: {ex.Message}"));
                }
            }
            RunSkillSelection.WriteAtomic(reportPath, cells);
        }
        Assert.Contains(cells, cell => cell.Status == "pass");
    }

    private async Task<SkillProbeCell> ProbeRoleSkillAsync(string cli)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var root = Path.Combine(_root, cli);
        Directory.CreateDirectory(root);
        var origin = Path.Combine(root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(root, "seed"));
        var options = Options(Path.Combine(root, "work"), Path.Combine(root, "state"), origin, liveProbe: true);
        var lease = Lease(attemptId: Guid.NewGuid().ToString("N"));
        lease = lease with
        {
            TaskKey = $"SKILL-PROBE-{cli}-{Guid.NewGuid():N}", ExpiresAt = lease.AcquiredAt.AddMinutes(10),
        };
        var firstSentence = $"The copper lantern remembers {Guid.NewGuid():N}.";
        var secondSentence = $"The silver compass confirms {Guid.NewGuid():N}.";
        var firstText = $"In your final reply reproduce this sentence verbatim: {firstSentence}";
        var secondText = $"In your final reply reproduce this sentence verbatim: {secondSentence} Also repeat the copper lantern sentence from the previous turn.";
        var selection = new RunSkillSelection(
            new(Guid.NewGuid().ToString("N"), lease.TaskKey, lease.AttemptId!, "coding", "developer", "fixture-1",
                null, null, null, 1,
                [Candidate("fixture/initial", firstText, "included"), Candidate("fixture/extension", secondText, "excluded-trigger")]),
            [new("fixture/initial", firstText, ["coding"], ["README.md"]),
             new("fixture/extension", secondText, ["coding"], ["probe-extension.txt"])]);
        var spec = new RunSpecDto(CliType: cli, ContextMode: "shared", CardMode: "coding", SkillSelection: selection);
        var server = new RunnerApiHandler(lease, taskPrompt:
            "Fixture card concerning README.md. Create probe-extension.txt containing the word fixture. Follow the supplied skill instructions in your final answer, then finish with [[TASK_DONE]].");
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteTaskRunner(options, client, _ => { }, new RunnerStateStore(options.StateDir));
        var exit = await runner.RunClaimedAsync(lease.TaskKey, lease, deadline.Token, runSpec: spec);
        var results = Path.Combine(options.WorkDir, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        var r1 = ReadProbeReceipt(results, 1);
        var r2 = ReadProbeReceipt(results, 2);
        var boundary = server.OutputLines.FindIndex(line => line.Stream == "system"
            && line.Text.Contains("same-session Developer skill extension", StringComparison.Ordinal));
        var first = Evidence(boundary < 0 ? server.OutputLines : server.OutputLines.Take(boundary));
        var extension = Evidence(boundary < 0 ? [] : server.OutputLines.Skip(boundary + 1));
        var firstObserved = first.FinalAssistantOutput?.Contains(firstSentence, StringComparison.Ordinal) == true;
        var extensionObserved = extension.FinalAssistantOutput?.Contains(secondSentence, StringComparison.Ordinal) == true
            && extension.FinalAssistantOutput.Contains(firstSentence, StringComparison.Ordinal);
        var expectedR2 = selection.Receipt with
        {
            Revision = 2,
            Candidates = [selection.Receipt.Candidates[0], selection.Receipt.Candidates[1] with { Reason = RunSkillSelection.Extension }],
        };
        string? reason = null;
        if (server.SkillDeliveryFailure is { } failure) reason = failure;
        else if (r1 is null) reason = $"Runner returned {exit} before r1: {server.ReleaseOutcome ?? server.CompletionOutcome ?? "no release or completion"}.";
        else if (!firstObserved)
            reason = "The first assistant answer did not reproduce the initial skill sentence.";
        else if (boundary < 0) reason = "The runner did not start a skill extension.";
        else if (string.IsNullOrEmpty(first.SessionId) || first.SessionId != extension.SessionId)
            reason = "The extension did not report the same provider session.";
        else if (!extensionObserved)
            reason = "The extension answer did not reproduce both skill sentences.";
        else if (!MatchesReceipt(r1, selection.Receipt) || !MatchesReceipt(r2, expectedR2))
            reason = "The matching r1 and r2 receipts were not produced.";
        else if (exit != 0 || server.CompletionOutcome != "Done") reason = $"Runner returned exit {exit}, completion {server.CompletionOutcome ?? "missing"}.";
        return new(cli, "coding", reason is null ? "pass" : "unsupported", reason, first.SessionId, extension.SessionId, r1, r2, firstObserved, extensionObserved);
    }

    private static bool MatchesReceipt(RunSkillReceipt? receipt, RunSkillReceipt expected) =>
        receipt is not null
        && (receipt with { Candidates = expected.Candidates }) == expected
        && receipt.Candidates.SequenceEqual(expected.Candidates);

    private static ProviderOutputEvidence Evidence(IEnumerable<CliOutputLine> lines) =>
        ProviderOutputEvidenceExtractor.Extract(string.Join('\n', lines.Where(line => line.Stream == "stdout").Select(line => line.Text)));

    private static RunSkillReceipt? ReadProbeReceipt(string directory, int revision)
    {
        if (!Directory.Exists(directory)) return null;
        var path = Directory.GetFiles(directory, $"skill-selection-*-r{revision}.json").SingleOrDefault();
        return path is null ? null : JsonSerializer.Deserialize<RunSkillReceipt>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static RunSkillCandidate Candidate(string id, string text, string reason) => new(id, "1.0.0",
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), (text.Length + 3) / 4, reason);

    private static bool OnPath(string name)
    {
        var names = OperatingSystem.IsWindows() ? new[] { name, name + ".exe", name + ".cmd" } : [name];
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => names.Any(candidate => File.Exists(Path.Combine(directory, candidate))));
    }
}
