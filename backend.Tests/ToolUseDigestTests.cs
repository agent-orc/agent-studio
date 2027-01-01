using System.Text.Json;
using AgentStudio.Projects;
using AgentStudio.Security;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The tool-use digest (AGT-5769, Dossier <c>docs/tool-use-inspection/</c>):
/// synthetic Claude and Codex frames produce the expected G1 to G8 counts,
/// a credential-shaped value is redacted rather than stored, a wrapped check
/// command still resolves to the same check family, and the weekly fold
/// stays inside its byte budget however many fingerprint groups feed it.
/// </summary>
public sealed class ToolUseDigestTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Func<string, string> Redact = CredentialRedactor.Redact;

    private static CodingAttemptFacts Facts() => new("run_1", "AGT-1", "/w", null, null, "runner-01", null, null, null);

    [Fact]
    public void Calls_CountsPerClassAndFailures()
    {
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            ClaudeUse(T0.AddMinutes(1), "t1", "Bash", new { command = "scripts/agent-check.sh build" }),
            ClaudeResult(T0.AddMinutes(2), "t1", "ok", false),
            ClaudeUse(T0.AddMinutes(3), "t2", "Bash", new { command = "rg -n Foo" }),
            ClaudeResult(T0.AddMinutes(4), "t2", "Exit code 2\nno matches", true),
            ClaudeUse(T0.AddMinutes(5), "t3", "Read", new { file_path = "backend/Foo.cs" }),
            ClaudeResult(T0.AddMinutes(6), "t3", "contents", false),
            ClaudeUse(T0.AddMinutes(7), "t4", "Grep", new { pattern = "TODO" }),
            ClaudeResult(T0.AddMinutes(8), "t4", "no matches", false),
            ClaudeUse(T0.AddMinutes(9), "t5", "Edit", new { file_path = "backend/Foo.cs" }),
            ClaudeResult(T0.AddMinutes(10), "t5", "edited", false),
            ClaudeUse(T0.AddMinutes(11), "t6", "Write", new { file_path = "backend/Bar.cs" }),
            ClaudeResult(T0.AddMinutes(12), "t6", "written", false),
            ClaudeUse(T0.AddMinutes(13), "t7", "WebFetch", new { url = "https://example.com/a" }),
            ClaudeResult(T0.AddMinutes(14), "t7", "fetched", false),
            Exited(T0.AddMinutes(15)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        var byClass = digest.Calls.ToDictionary(c => c.Class);
        Assert.Equal(2, byClass[ToolUseClasses.Shell].Count);
        Assert.Equal(1, byClass[ToolUseClasses.Shell].Failed);
        Assert.Equal(1, byClass[ToolUseClasses.Read].Count);
        Assert.Equal(1, byClass[ToolUseClasses.Search].Count);
        Assert.Equal(1, byClass[ToolUseClasses.Edit].Count);
        Assert.Equal(1, byClass[ToolUseClasses.Write].Count);
        Assert.Equal(1, byClass[ToolUseClasses.Web].Count);
        var failure = Assert.Single(digest.FailedCalls);
        Assert.Equal(ToolUseClasses.Shell, failure.Class);
        Assert.Equal("rg -n Foo", failure.Fingerprint);
    }

    [Fact]
    public void Retries_SameFingerprintCalledAgainWithinTenCallsAfterAFailure()
    {
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            ClaudeUse(T0.AddMinutes(1), "t1", "Bash", new { command = "scripts/agent-check.sh build" }),
            ClaudeResult(T0.AddMinutes(2), "t1", "Exit code 1\nfail", true),
            ClaudeUse(T0.AddMinutes(3), "t2", "Read", new { file_path = "x.cs" }),
            ClaudeResult(T0.AddMinutes(4), "t2", "x", false),
            ClaudeUse(T0.AddMinutes(5), "t3", "Bash", new { command = "scripts/agent-check.sh build" }),
            ClaudeResult(T0.AddMinutes(6), "t3", "ok", false),
            Exited(T0.AddMinutes(7)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        var retry = Assert.Single(digest.Retries);
        Assert.Equal("scripts/agent-check.sh build", retry.Fingerprint);
        Assert.Equal(1, retry.Count);
    }

    [Fact]
    public void RepeatedReads_ThreeInARowWithoutAWriteBetweenAreFlaggedAndAnEditResetsTheStreak()
    {
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            ClaudeUse(T0.AddMinutes(1), "r1", "Read", new { file_path = "backend/Foo.cs" }),
            ClaudeResult(T0.AddMinutes(2), "r1", "a", false),
            ClaudeUse(T0.AddMinutes(3), "r2", "Read", new { file_path = "backend/Foo.cs" }),
            ClaudeResult(T0.AddMinutes(4), "r2", "a", false),
            ClaudeUse(T0.AddMinutes(5), "r3", "Read", new { file_path = "backend/Foo.cs" }),
            ClaudeResult(T0.AddMinutes(6), "r3", "a", false),
            ClaudeUse(T0.AddMinutes(7), "e1", "Edit", new { file_path = "backend/Foo.cs" }),
            ClaudeResult(T0.AddMinutes(8), "e1", "edited", false),
            ClaudeUse(T0.AddMinutes(9), "r4", "Read", new { file_path = "backend/Foo.cs" }),
            ClaudeResult(T0.AddMinutes(10), "r4", "a", false),
            Exited(T0.AddMinutes(11)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        var repeated = Assert.Single(digest.RepeatedReads);
        Assert.Equal("backend/Foo.cs", repeated.Path);
        Assert.Equal(3, repeated.Count);
    }

    [Fact]
    public void Polling_StatusTailAndSleepCallsAreGroupedByTheCheckStillOpen()
    {
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(CodexStarted(T0.AddMinutes(2), "c2", "sleep 300"))
            .Append(CodexCompleted(T0.AddMinutes(2.1), "c2", "sleep 300", 0))
            .Append(CodexStarted(T0.AddMinutes(3), "c3", "tail -n 20 results/agent-check/build.log"))
            .Append(CodexCompleted(T0.AddMinutes(3.1), "c3", "tail -n 20 results/agent-check/build.log", 0))
            .Append(CodexStarted(T0.AddMinutes(4), "c4", "git status"))
            .Append(CodexCompleted(T0.AddMinutes(4.1), "c4", "git status", 0))
            .Append(CodexCompleted(T0.AddMinutes(5), "c1", "bash -lc 'scripts/agent-check.sh build'", 0))
            .Append(Exited(T0.AddMinutes(6)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        var polling = Assert.Single(digest.Polling);
        Assert.Equal("agent-check build", polling.CheckFamily);
        Assert.Equal(1, polling.StatusCalls);
        Assert.Equal(1, polling.TailCalls);
        Assert.Equal(1, polling.SleepCalls);
    }

    [Fact]
    public void Polling_PicksUpTheRunnersStatusCommandSummaryWhenPresent()
    {
        var lines = Started(T0)
            .Append(System(T0.AddMinutes(1),
                "[runner] status-command-summary " + JsonSerializer.Serialize(new
                {
                    attemptId = "run_1",
                    commands = new { commandCalls = 40, delayedCalls = 10, repeatedStatusCalls = 15 },
                })))
            .Append(Exited(T0.AddMinutes(2)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        Assert.NotNull(digest.StatusCommands);
        Assert.Equal(40, digest.StatusCommands!.CommandCalls);
        Assert.Equal(15, digest.StatusCommands.RepeatedStatusCalls);
    }

    [Fact]
    public void TimeoutReruns_ATimedOutCheckFollowedByTheSameFamilyCountsAsARerun()
    {
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(CodexCompleted(T0.AddMinutes(31), "c1", "bash -lc 'scripts/agent-check.sh build'", 124))
            .Append(CodexStarted(T0.AddMinutes(32), "c2", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(CodexCompleted(T0.AddMinutes(50), "c2", "bash -lc 'scripts/agent-check.sh build'", 0))
            .Append(Exited(T0.AddMinutes(51)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        var rerun = Assert.Single(digest.TimeoutReruns);
        Assert.Equal("agent-check build", rerun.CheckFamily);
        Assert.Equal(1, rerun.Timeouts);
        Assert.Equal(1, rerun.Reruns);
        Assert.Equal(2, digest.ChecksByFamily["agent-check build"]);
        Assert.True(digest.CheckSecondsByFamily["agent-check build"] > 0);
        Assert.Equal(0, digest.FailedChecksByFamily["agent-check build"]);
    }

    [Fact]
    public void LargeOutputs_RecordsByteSizeOnlyNeverTheResultText()
    {
        var big = new string('x', 50_000);
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            ClaudeUse(T0.AddMinutes(1), "t1", "Bash", new { command = "cat backend/Foo.generated.cs" }),
            ClaudeResult(T0.AddMinutes(2), "t1", big, false),
            Exited(T0.AddMinutes(3)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        var large = Assert.Single(digest.LargeOutputs);
        Assert.Equal("cat backend/Foo.generated.cs", large.Fingerprint);
        Assert.Equal(1, large.Count);
        Assert.Equal(50_000, large.TotalBytes);
    }

    [Fact]
    public void WallTime_SplitsByToolClassAndModelIsTheUncoveredRest()
    {
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            ClaudeUse(T0.AddMinutes(1), "t1", "Bash", new { command = "scripts/agent-check.sh build" }),
            ClaudeResult(T0.AddMinutes(11), "t1", "ok", false),
            ClaudeUse(T0.AddMinutes(12), "t2", "Read", new { file_path = "x.cs" }),
            ClaudeResult(T0.AddMinutes(14), "t2", "ok", false),
            Exited(T0.AddMinutes(20)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        Assert.Equal(10 * 60, digest.WallSecondsByClass[ToolUseClasses.Shell]);
        Assert.Equal(2 * 60, digest.WallSecondsByClass[ToolUseClasses.Read]);
        Assert.Equal(8 * 60, digest.WallSecondsByClass["model"]);
        Assert.Equal(20 * 60, digest.WallSecondsByClass.Values.Sum());
    }

    [Fact]
    public void Coverage_CountsSkippedFramesAndParserVersion()
    {
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started codex CLI (PID 1), model=gpt-5.5"),
            (T0.AddMinutes(1), "stdout", "{not valid json"),
            CodexStarted(T0.AddMinutes(2), "c1", "scripts/agent-check.sh build"),
            CodexCompleted(T0.AddMinutes(3), "c1", "scripts/agent-check.sh build", 0),
            Exited(T0.AddMinutes(4)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        Assert.Equal(1, digest.Coverage.FramesSkipped);
        Assert.Equal("codex", digest.Coverage.Cli);
        Assert.Equal(ToolUseDigestBuilder.Version, digest.Coverage.ParserVersion);
        Assert.Equal(ToolUseDigestBuilder.Version, digest.BuilderVersion);
    }

    [Fact]
    public void Fingerprint_ACredentialShapedValueBuiltAtRuntimeIsMaskedNotStored()
    {
        // Built at runtime, never a literal in source: a value shaped like a live Anthropic key,
        // placed where Shape() itself would not already generalize it away (unquoted, not an
        // env assignment, no isolated digit run), so this exercises CredentialRedactor itself.
        var secret = "sk-ant-" + string.Concat(Enumerable.Repeat("a1", 15));
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            ClaudeUse(T0.AddMinutes(1), "t1", "Bash", new { command = $"curl --header AuthBearer={secret} https://api.example.com" }),
            ClaudeResult(T0.AddMinutes(2), "t1", "Exit code 1\ncurl: connection refused", true),
            Exited(T0.AddMinutes(3)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, CredentialRedactor.Redact, T0.AddHours(1));
        var failure = Assert.Single(digest.FailedCalls);
        Assert.Equal(1, digest.Coverage.RedactionsApplied);
        Assert.DoesNotContain(secret, failure.Fingerprint);
        Assert.Contains("REDACTED", failure.Fingerprint);
        var serialized = JsonSerializer.Serialize(digest);
        Assert.DoesNotContain(secret, serialized);
    }

    [Fact]
    public void CheckFamily_IgnoresALeadingTimeoutWrapper()
    {
        Assert.Equal(ToolUseFingerprint.CheckFamily("scripts/agent-check.sh build"),
            ToolUseFingerprint.CheckFamily("timeout 1500 scripts/agent-check.sh build"));
    }

    [Fact]
    public void Shape_AShellWrapperKeepsTheExecutableAndSubcommandDistinctFromAnotherWrappedCommand()
    {
        var build = ToolUseFingerprint.Shape("bash -lc 'scripts/agent-check.sh build'");
        var status = ToolUseFingerprint.Shape("bash -lc 'git status'");
        Assert.NotEqual(build, status);
        Assert.Contains("scripts/agent-check.sh build", build);
        Assert.Contains("git status", status);
    }

    [Fact]
    public void Retries_DoesNotMergeTwoDifferentShellWrappedCommandsIntoOneFingerprint()
    {
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(CodexCompleted(T0.AddMinutes(2), "c1", "bash -lc 'scripts/agent-check.sh build'", 1, "Exit code 1\nfail"))
            .Append(CodexStarted(T0.AddMinutes(3), "c2", "bash -lc 'git status'"))
            .Append(CodexCompleted(T0.AddMinutes(4), "c2", "bash -lc 'git status'", 0))
            .Append(CodexStarted(T0.AddMinutes(5), "c3", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(CodexCompleted(T0.AddMinutes(6), "c3", "bash -lc 'scripts/agent-check.sh build'", 0))
            .Append(Exited(T0.AddMinutes(7)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        var retry = Assert.Single(digest.Retries);
        Assert.Contains("scripts/agent-check.sh build", retry.Fingerprint);
        Assert.DoesNotContain("git status", retry.Fingerprint);
    }

    [Fact]
    public void RepeatedReads_NormalizesAndRedactsTheStoredPath()
    {
        var secret = "sk-ant-" + string.Concat(Enumerable.Repeat("a1", 15));
        var path = $"backend/{secret}.cs";
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            ClaudeUse(T0.AddMinutes(1), "r1", "Read", new { file_path = path }),
            ClaudeResult(T0.AddMinutes(2), "r1", "a", false),
            ClaudeUse(T0.AddMinutes(3), "r2", "Read", new { file_path = path }),
            ClaudeResult(T0.AddMinutes(4), "r2", "a", false),
            ClaudeUse(T0.AddMinutes(5), "r3", "Read", new { file_path = path }),
            ClaudeResult(T0.AddMinutes(6), "r3", "a", false),
            Exited(T0.AddMinutes(7)),
        };
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, CredentialRedactor.Redact, T0.AddHours(1));

        var repeated = Assert.Single(digest.RepeatedReads);
        Assert.DoesNotContain(secret, repeated.Path);
        Assert.Contains("REDACTED", repeated.Path);
        var serialized = JsonSerializer.Serialize(digest);
        Assert.DoesNotContain(secret, serialized);
    }

    [Fact]
    public void Polling_AnEmptyWriteStdinCallCountsOncePerCallEvenWithAStartedAndCompletedFrame()
    {
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(WriteStdinStarted(T0.AddMinutes(2), "w1"))
            .Append(WriteStdinCompleted(T0.AddMinutes(2.1), "w1"))
            .Append(CodexCompleted(T0.AddMinutes(3), "c1", "bash -lc 'scripts/agent-check.sh build'", 0))
            .Append(Exited(T0.AddMinutes(4)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        var polling = Assert.Single(digest.Polling);
        Assert.Equal(1, polling.EmptyWriteStdinCalls);
    }

    [Theory]
    [InlineData("item.completed", "")]
    [InlineData("item.updated", "")]
    [InlineData("item.completed", "continue")]
    public void Polling_UsesTheFirstExplicitInputAfterAStartWithoutArguments(string phase, string chars)
    {
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddSeconds(1), "check", "dotnet test"))
            .Append(CodexFrame(2, "item.started", new { id = "w", type = "function_call", name = "write_stdin" }))
            .Append(CodexFrame(3, phase, new { id = "w", type = "function_call", name = "write_stdin",
                arguments = new { chars } }));
        if (phase == "item.updated")
            lines = lines.Append(CodexFrame(4, "item.completed", new { id = "w", type = "function_call", name = "write_stdin" }));

        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        Assert.Equal(1, Assert.Single(digest.Calls, c => c.Class == ToolUseClasses.Other).Count);
        if (chars.Length == 0)
            Assert.Equal(1, Assert.Single(digest.Polling).EmptyWriteStdinCalls);
        else
            Assert.Empty(digest.Polling);
    }

    [Theory]
    [InlineData("", "continue")]
    [InlineData("continue", "")]
    public void Polling_TextOnEitherFrameRulesOutAPoll(string first, string last)
    {
        var lines = Started(T0)
            .Append(CodexFrame(1, "item.started", new { id = "w", type = "function_call", name = "write_stdin", chars = first }))
            .Append(CodexFrame(2, "item.completed", new { id = "w", type = "function_call", chars = last }));

        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        Assert.Empty(digest.Polling);
    }

    [Fact]
    public void Polling_InterleavedCallsKeepTheirSessionAndFirstProvenFamily()
    {
        var lines = Started(T0)
            .Append(CodexFrame(1, "item.started", new { id = "a", type = "command_execution", command = "dotnet build", session_id = 41 }))
            .Append(CodexFrame(2, "item.started", new { id = "b", type = "command_execution", command = "dotnet test", session_id = 42 }))
            .Append(CodexFrame(3, "item.started", new { id = "w1", type = "function_call", name = "write_stdin", session_id = 41 }))
            .Append(CodexFrame(4, "item.started", new { id = "w2", type = "function_call", name = "write_stdin", chars = "" }))
            .Append(CodexFrame(5, "item.completed", new { id = "w1", type = "function_call", chars = "" }))
            .Append(CodexFrame(5, "item.updated", new { id = "w2", type = "function_call", arguments = new { session_id = 42 } }))
            .Append(CodexCompleted(T0.AddSeconds(6), "b", "dotnet test", 0))
            .Append(CodexFrame(7, "item.completed", new { id = "w2", type = "function_call", name = "write_stdin" }))
            .Append(Exited(T0.AddSeconds(8)));

        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        Assert.Equal(2, digest.Polling.Count);
        Assert.Equal(1, Assert.Single(digest.Polling, p => p.CheckFamily == "dotnet build").EmptyWriteStdinCalls);
        Assert.Equal(1, Assert.Single(digest.Polling, p => p.CheckFamily == "dotnet test").EmptyWriteStdinCalls);
    }

    [Fact]
    public void Codex_LateCommandAndExitCodeSurviveASparseCompletion()
    {
        var lines = Started(T0)
            .Append(CodexFrame(1, "item.started", new { id = "a", type = "command_execution", session_id = 41 }))
            .Append(CodexFrame(2, "item.updated", new { id = "a", type = "command_execution", command = "dotnet build" }))
            .Append(CodexFrame(3, "item.completed", new { id = "w", type = "function_call", name = "write_stdin", session_id = 41, chars = "" }))
            .Append(CodexFrame(4, "item.updated", new { id = "a", type = "command_execution", exit_code = 124 }))
            .Append(CodexFrame(5, "item.completed", new { id = "a", type = "command_execution" }))
            .Append(Exited(T0.AddSeconds(6)));

        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        Assert.Equal(4, digest.CheckWallSeconds);
        Assert.Equal("dotnet build", Assert.Single(digest.Polling).CheckFamily);
        Assert.Equal("dotnet build", Assert.Single(digest.TimeoutReruns).CheckFamily);
    }

    [Fact]
    public void Codex_FunctionExitCodeSurvivesASparseCompletion()
    {
        var lines = Started(T0)
            .Append(CodexFrame(1, "item.updated", new { id = "w", type = "function_call", name = "write_stdin", chars = "q", exit_code = 1 }))
            .Append(CodexFrame(2, "item.completed", new { id = "w", type = "function_call", name = "write_stdin" }));

        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        Assert.Equal(1, Assert.Single(digest.Calls).Failed);
        Assert.Empty(digest.Polling);
    }

    [Fact]
    public void Polling_LateSessionIdentifiesTheCheckOpenAtFirstEmptyInput()
    {
        var lines = Started(T0)
            .Append(CodexFrame(0, "item.started", new { id = "w", type = "function_call", name = "write_stdin" }))
            .Append(CodexFrame(1, "item.started", new { id = "a", type = "command_execution", command = "dotnet build", session_id = 41 }))
            .Append(CodexFrame(2, "item.started", new { id = "b", type = "command_execution", command = "dotnet test", session_id = 42 }))
            .Append(CodexFrame(3, "item.updated", new { id = "w", type = "function_call", chars = "" }))
            .Append(CodexCompleted(T0.AddSeconds(3), "a", "dotnet build", 0))
            .Append(CodexFrame(5, "item.completed", new { id = "w", type = "function_call", arguments = new { session_id = 41, chars = "" } }))
            .Append(Exited(T0.AddSeconds(6)));

        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        var poll = Assert.Single(digest.Polling);
        Assert.Equal("dotnet build", poll.CheckFamily);
        Assert.Equal(1, poll.EmptyWriteStdinCalls);
    }

    [Fact]
    public void Polling_SplitFieldsAcrossTwoChecksAndThreePollsGiveTheSameDigest()
    {
        string[] phases = ["item.started", "item.updated", "item.completed"];
        var baseline = Digest(0, 0, 0, 0);
        Assert.Equal(2, baseline.CheckCalls);
        Assert.Equal(2, baseline.Polling.Count);
        Assert.Equal(2, Assert.Single(baseline.Polling, p => p.CheckFamily == "dotnet build").EmptyWriteStdinCalls);
        Assert.Equal(1, Assert.Single(baseline.Polling, p => p.CheckFamily == "dotnet test").EmptyWriteStdinCalls);
        var expected = JsonSerializer.Serialize(baseline);
        var positions = Enumerable.Range(0, phases.Length);
        foreach (var command in positions)
        foreach (var checkSession in positions)
        foreach (var pollSession in positions)
        foreach (var input in positions)
        {
            var actual = Digest(command, checkSession, pollSession, input);
            Assert.Equal(expected, JsonSerializer.Serialize(actual));
        }

        ToolUseDigest Digest(int commandPhase, int checkSessionPhase, int pollSessionPhase, int inputPhase)
        {
            var lines = Started(T0).ToList();
            AddChecks(0);
            for (var phase = 0; phase < phases.Length; phase++)
            {
                AddPoll("w1", 41, phase);
                AddPoll("w2", 42, phase);
                AddPoll("w3", 41, phase);
                if (phase > 0) AddChecks(phase);
            }
            lines.Add(Exited(T0.AddSeconds(lines.Count)));
            return ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

            void AddChecks(int phase)
            {
                AddCheck("a", "dotnet build", 41, phase);
                AddCheck("b", "dotnet test", 42, phase);
            }

            void AddCheck(string id, string command, int session, int phase)
                => lines.Add(CodexFrame(lines.Count, phases[phase], new
                {
                    id, type = "command_execution", command = phase == commandPhase ? command : null,
                    session_id = phase == checkSessionPhase ? session : (int?)null,
                    exit_code = phase == inputPhase ? 1 : (int?)null,
                }));

            void AddPoll(string id, int session, int phase)
                => lines.Add(CodexFrame(lines.Count, phases[phase], new
                {
                    id, type = "function_call", name = phase == commandPhase ? "write_stdin" : null,
                    session_id = phase == pollSessionPhase ? session : (int?)null,
                    chars = phase == inputPhase ? "" : null,
                }));
        }
    }

    private static (DateTime, string, string) CodexFrame(int second, string type, object item)
        => (T0.AddSeconds(second), "stdout", JsonSerializer.Serialize(new { type, item }));

    [Fact]
    public void RepeatedReads_MasksTheEntireExternalPathIncludingSpacesInEveryDigestField()
    {
        const string path = "/home/user/My Files/report.txt";
        var lines = Started(T0);
        for (var i = 1; i <= 3; i++)
        {
            lines = lines.Append(ClaudeUse(T0.AddSeconds(i), $"r{i}", "Read", new { file_path = path }))
                .Append(ClaudeResult(T0.AddSeconds(i + 0.5), $"r{i}", "denied", true));
        }
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        Assert.Equal("<path>", Assert.Single(digest.RepeatedReads).Path);
        Assert.Equal("Read <path>", Assert.Single(digest.FailedCalls).Fingerprint);
        Assert.DoesNotContain("report.txt", JsonSerializer.Serialize(digest));
    }

    [Theory]
    [InlineData("cat '/home/user/My Files/report.txt' --help", "cat <str> --help")]
    [InlineData(@"cat /home/user/My\ Files/report.txt --help", "cat <path> --help")]
    public void Shape_MasksExternalPathsWithSpacesAndKeepsFollowingArguments(string command, string expected)
        => Assert.Equal(expected, ToolUseFingerprint.Shape(command));

    [Fact]
    public void Polling_UsesTheWaitedSessionOnceAndLeavesUnknownSessionsUnassigned()
    {
        var lines = Started(T0)
            .Append(Command(1, "a", "scripts/agent-check.sh build", 41))
            .Append(Command(2, "b", "dotnet test", 42))
            .Append(Wait(3, "item.started", "w1", 41))
            .Append(Wait(4, "item.completed", "w1", 41))
            .Append(Command(5, "status", "git status", 41))
            .Append(Wait(6, "item.completed", "w2", 99))
            .Append(Exited(T0.AddMinutes(7)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        Assert.Equal(2, digest.Polling.Count);
        var build = Assert.Single(digest.Polling, p => p.CheckFamily == "agent-check build");
        Assert.Equal(1, build.EmptyWriteStdinCalls);
        Assert.Equal(1, build.StatusCalls);
        Assert.Equal(1, Assert.Single(digest.Polling, p => p.CheckFamily == ToolUsePolling.NoOpenCheck).EmptyWriteStdinCalls);

        static (DateTime, string, string) Command(int minute, string id, string command, int session)
            => (T0.AddMinutes(minute), "stdout", JsonSerializer.Serialize(new
            {
                type = "item.started", item = new { id, type = "command_execution", command, session_id = session },
            }));

        static (DateTime, string, string) Wait(int minute, string type, string id, int session)
            => (T0.AddMinutes(minute), "stdout", JsonSerializer.Serialize(new
            {
                type, item = new { id, type = "function_call", name = "write_stdin",
                    arguments = JsonSerializer.Serialize(new { session_id = session, chars = "" }) },
            }));
    }

    [Fact]
    public void TimeoutReruns_AnOverlappingCheckIsNotARerun()
    {
        const string command = "scripts/agent-check.sh build";
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "a", command))
            .Append(CodexStarted(T0.AddMinutes(2), "b", command))
            .Append(CodexCompleted(T0.AddMinutes(3), "a", command, 124))
            .Append(CodexCompleted(T0.AddMinutes(4), "b", command, 0))
            .Append(Exited(T0.AddMinutes(5)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));

        var timeout = Assert.Single(digest.TimeoutReruns);
        Assert.Equal(1, timeout.Timeouts);
        Assert.Equal(0, timeout.Reruns);
    }

    [Fact]
    public void CheckWallTime_OverlappingChecksCoverEachSecondOnceInTheWeeklyShare()
    {
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "a", "dotnet build"))
            .Append(CodexStarted(T0.AddMinutes(2), "b", "dotnet test"))
            .Append(CodexCompleted(T0.AddMinutes(5), "a", "dotnet build", 0))
            .Append(CodexCompleted(T0.AddMinutes(6), "b", "dotnet test", 0))
            .Append(Exited(T0.AddMinutes(7)));
        var digest = ToolUseDigestBuilder.Build(Facts(), lines, Redact, T0.AddHours(1));
        var view = ToolUseWeeklyFold.Fold("Demo", "7d", T0, T0.AddDays(7), [digest]);

        Assert.Equal(300, digest.CheckWallSeconds);
        var share = Assert.Single(view.Thresholds, t => t.Id == ToolUseWeeklyFold.CheckWallTimeShareId).Share;
        Assert.Equal(5d / 7, share, 4);

        var legacy = digest with { CheckWallSeconds = 480 };
        var replay = ToolUseWeeklyFold.Fold("Demo", "7d", T0, T0.AddDays(7), [legacy]);
        Assert.Equal(1, Assert.Single(replay.Thresholds, t => t.Id == ToolUseWeeklyFold.CheckWallTimeShareId).Share);
    }

    [Fact]
    public void WeeklyFold_StaysAtOrBelowTenKilobytesWithFiveHundredFingerprintGroups()
    {
        var digests = Enumerable.Range(0, 500).Select(i => new ToolUseDigest
        {
            AttemptId = "run_" + i, TaskKey = "AGT-" + i, WatchPath = "/w", StartedAt = T0.AddMinutes(i),
            Calls = [new ToolUseCallCount(ToolUseClasses.Shell, 3, 1)],
            Waste = [new ToolUseWaste($"scripts/agent-check.sh test-{i} --project backend", ToolUseClasses.Shell, 2, 45.5 + i)],
            ComputedAt = T0.AddHours(1),
        }).ToList();

        var view = ToolUseWeeklyFold.Fold("Demo", "7d", T0, T0.AddDays(7), digests);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(view, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(bytes.Length <= ToolUseWeeklyFold.MaxViewBytes, $"view was {bytes.Length} bytes");
        Assert.True(view.TopByWastedCalls.Count <= ToolUseWeeklyFold.TopGroupCount);
        Assert.True(view.TopByWastedSeconds.Count <= ToolUseWeeklyFold.TopGroupCount);
        Assert.Equal(1500, view.CallTotalsByClass[ToolUseClasses.Shell]);
    }

    // ---- helpers ----

    private static (DateTime, string, string) System(DateTime ts, string text) => (ts, "system", text);

    private static IEnumerable<(DateTime, string, string)> Started(DateTime ts)
        => [System(ts, "[runner] Started codex CLI (PID 1), model=gpt-5.5")];

    private static (DateTime, string, string) Exited(DateTime ts)
        => System(ts, "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly");

    private static (DateTime, string, string) CodexStarted(DateTime ts, string id, string command)
        => RunTimeBreakdownTests.CodexStarted(ts, id, command);

    private static (DateTime, string, string) CodexCompleted(DateTime ts, string id, string command, int exitCode, string output = "")
        => RunTimeBreakdownTests.CodexCompleted(ts, id, command, exitCode, output);

    private static (DateTime, string, string) WriteStdinStarted(DateTime ts, string id)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "item.started",
            item = new { id, type = "function_call", name = "write_stdin", chars = "" },
        }));

    private static (DateTime, string, string) WriteStdinCompleted(DateTime ts, string id)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "item.completed",
            item = new { id, type = "function_call", name = "write_stdin", chars = "", output = "" },
        }));

    private static (DateTime, string, string) ClaudeUse(DateTime ts, string id, string name, object input)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "assistant",
            message = new { content = new object[] { new { type = "tool_use", id, name, input } } },
        }));

    private static (DateTime, string, string) ClaudeResult(DateTime ts, string id, string content, bool isError)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = new object[] { new { tool_use_id = id, type = "tool_result", content, is_error = isError } } },
        }));
}
