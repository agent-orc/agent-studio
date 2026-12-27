using System.Text.Json;
using AgentStudio.CliHosting;
using Xunit;

namespace AgentRunner.Tests;

public sealed class HostQuotaReaderTests
{
    [Theory]
    [InlineData("numbered", "2.1.354", "? for shortcuts")]
    [InlineData("unnumbered", "2.1.354", "? for shortcuts")]
    [InlineData("partial", "2.1.305", "? for shortcuts")]
    [InlineData("trusted", "2.1.327", "? for shortcuts")]
    [InlineData("trusted", "2.1.327", "auto mode on (shift+tab to cycle) · ← for agents")]
    [InlineData("trusted", "2.1.354", "auto mode on (shift+tab to cycle) · ← for agents")]
    [InlineData("trusted", "2.1.354", "accept edits on (shift+tab to cycle)")]
    [InlineData("trusted", "2.1.354", "plan mode on (shift+tab to cycle)")]
    [InlineData("trusted", "2.1.354", "bypass permissions on (shift+tab to cycle)")]
    [InlineData("trusted", "2.1.354", "unrecognized footer")]
    public async Task ReadsUsageAfterStartup(string form, string version, string footer)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("quota-reader-test-");
        try
        {
            var executable = Path.Combine(directory.FullName, "claude");
            var startup = form switch
            {
                "numbered" => """
                    printf '%s\r\n' 'Quick safety check' 'Trust this folder?' '❯ 1. Yes, I trust this folder' '  2. No, exit'
                    [ "$(dd bs=1 count=2 2>/dev/null | od -An -tx1 | tr -d ' \n')" = '310d' ] || exit 21
                    """,
                "unnumbered" or "partial" => """
                    printf '%s\r\n' 'Trust this folder?' '/var/lib/agent-runner' 'Files here can run code without asking.   Learn more: https://code.claude.com/docs/en/permissions' '❯ No, exit' '  Yes, I trust this folder' 'enter to confirm · esc to cancel'
                    [ "$(dd bs=1 count=1 2>/dev/null | od -An -tx1 | tr -d ' \n')" = '1b' ] || exit 22
                    [ "$(dd bs=1 count=2 2>/dev/null)" = '[B' ] || exit 23
                    REDRAW
                    [ "$(dd bs=1 count=1 2>/dev/null | od -An -tx1 | tr -d ' \n')" = '0d' ] || exit 24
                    """,
                _ => ""
            };
            startup = startup.Replace("REDRAW", form == "partial"
                ? """printf '\033(B\017\033[?2004h\033[1D\033[4B\r\033[1C\033[4A \r\033[1C\033[1B❯\r\r\n\r\n\r\n\033[1C\033[3A'"""
                : """printf '%s\r\n' '  No, exit' '❯ Yes, I trust this folder'""");
            await File.WriteAllTextAsync(executable, "#!/bin/sh\nstty raw -echo\n" + startup + "\n" + $$"""
                printf '%s\r\n' 'Claude Code v{{version}}' '{{footer}}'
                [ "$(dd bs=1 count=7 2>/dev/null | od -An -tx1 | tr -d ' \n')" = '2f75736167650d' ] || exit 25
                printf '%s\r\n' 'Current session 12% used' 'Current week (all models) 27% used'
                sleep 2
                """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var lines = new List<string>();
            var reading = await HostQuotaReader.ReadAsync("claude", executable, timeout.Token, lines.Add);
            Assert.Null(reading.Error);
            Assert.Equal($"host quota claude (CLI {version}): week 27 %, five hours 12 %", Assert.Single(lines));
            Assert.Equal(version, reading.CliVersion);
            Assert.Equal(2, reading.Windows.Count);
            Assert.Equal(12, reading.Windows[0].UsedPct);
            Assert.Equal(27, reading.Windows[1].UsedPct);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnparseablePanelLogsOneFixedReasonWithVersion()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("quota-reader-test-");
        try
        {
            var executable = Path.Combine(directory.FullName, "claude");
            await File.WriteAllTextAsync(executable, """
                #!/bin/sh
                stty raw -echo
                printf '%s\r\n' 'Claude Code v2.1.354' '? for shortcuts'
                [ "$(dd bs=1 count=7 2>/dev/null | od -An -tx1 | tr -d ' \n')" = '2f75736167650d' ] || exit 25
                printf '%s\r\n' 'Current session private account information'
                sleep 2
                """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var warnings = new List<string>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var reading = await HostQuotaReader.ReadAsync("claude", executable, timeout.Token, warnings.Add);
            Assert.Empty(reading.Windows);
            Assert.Equal("Quota panel did not contain a parseable window.", reading.Error);
            Assert.Equal("host quota claude (CLI 2.1.354): Quota panel did not contain a parseable window.",
                Assert.Single(warnings));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EarlyExitReportsCodeWithoutTerminalContent()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("quota-reader-test-");
        try
        {
            var executable = Path.Combine(directory.FullName, "claude");
            await File.WriteAllTextAsync(executable, """
                #!/bin/sh
                echo 'private account information'
                exit 23
                """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var warnings = new List<string>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var reading = await HostQuotaReader.ReadAsync("claude", executable, timeout.Token, warnings.Add);
            Assert.Empty(reading.Windows);
            Assert.Contains("exit code 23", reading.Error);
            Assert.DoesNotContain("private account information", reading.Error);
            Assert.Contains(warnings, line => line.Contains("exit code 23"));
            Assert.DoesNotContain(warnings, line => line.Contains("private account information"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

/// <summary>Scripted usage panels. A separate class lets these slow terminals run beside the startup cases.</summary>
public sealed class HostQuotaReaderPanelTests
{
    // Recorded from Claude Code 2.1.354. See backend.Tests/Fixtures/quota/claude/README.md.
    private static readonly IReadOnlyDictionary<string, string> Recording =
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "quota", "claude", "claude-usage-v2.1.354-slow-panel.json")))!;

    private const string ExpectUsage =
        """[ "$(dd bs=1 count=7 2>/dev/null | od -An -tx1 | tr -d ' \n')" = '2f75736167650d' ] || exit 25""";
    private const string ExpectRetry =
        """[ "$(dd bs=1 count=1 2>/dev/null)" = 'r' ] || exit 26""";

    [Fact]
    public async Task NumbersFiveSecondsAfterTheTabLineAreRead()
    {
        if (OperatingSystem.IsWindows()) return;
        var (reading, warnings) = await ReadScriptAsync($"""
            cat start
            {ExpectUsage}
            cat loading
            sleep 5
            cat numbers
            sleep 20
            """);
        AssertRecordedWindows(reading);
        Assert.Equal("2.1.354", reading.CliVersion);
        Assert.Equal("Max", reading.Plan);
        Assert.Equal("host quota claude (CLI 2.1.354): week 27 %, five hours 12 %", Assert.Single(warnings));
    }

    [Fact]
    public async Task PanelThatNeverFinishesReportsLoading()
    {
        if (OperatingSystem.IsWindows()) return;
        var (reading, warnings) = await ReadScriptAsync($"""
            cat start
            {ExpectUsage}
            cat loading
            sleep 60
            """);
        Assert.Empty(reading.Windows);
        Assert.Equal("The usage panel was still loading.", reading.Error);
        Assert.Matches("still loading\\. Last screen line: \".*Loading usage data…\"$", Assert.Single(warnings));
    }

    [Fact]
    public async Task LoadErrorIsRetriedOnceWithTheNamedKey()
    {
        if (OperatingSystem.IsWindows()) return;
        var (reading, warnings) = await ReadScriptAsync($"""
            cat start
            {ExpectUsage}
            cat loading
            sleep 1
            cat error
            {ExpectRetry}
            cat retryLoading
            sleep 1
            cat retryNumbers
            sleep 20
            """);
        AssertRecordedWindows(reading);
        Assert.Equal("host quota claude (CLI 2.1.354): week 27 %, five hours 12 %", Assert.Single(warnings));
    }

    [Fact]
    public async Task RepeatedLoadErrorReportsAPlainReason()
    {
        if (OperatingSystem.IsWindows()) return;
        var (reading, warnings) = await ReadScriptAsync($"""
            cat start
            {ExpectUsage}
            cat loading
            cat error
            {ExpectRetry}
            printf '\033[2J\033[HLoading usage data…'
            sleep 1
            printf '\033[2J\033[HFailed to load usage data'
            sleep 20
            """);
        Assert.Empty(reading.Windows);
        Assert.Equal("The usage panel could not load its data.", reading.Error);
        Assert.EndsWith("Last screen line: \"Failed to load usage data\"", Assert.Single(warnings));
    }

    [Fact]
    public async Task LoadErrorWithoutAKeyReopensThePanel()
    {
        if (OperatingSystem.IsWindows()) return;
        var (reading, _) = await ReadScriptAsync($"""
            cat start
            {ExpectUsage}
            printf '\033[2J\033[HFailed to load usage data'
            [ "$(dd bs=1 count=1 2>/dev/null | od -An -tx1 | tr -d ' \n')" = '1b' ] || exit 27
            {ExpectUsage}
            printf '\033[2J\033[HCurrent session 12%% used\r\nCurrent week (all models) 27%% used'
            sleep 20
            """);
        Assert.Null(reading.Error);
        Assert.Equal([12d, 27d], reading.Windows.Select(window => window.UsedPct));
    }

    [Fact]
    public async Task StartScreenNewsDoesNotBlockAReadyInputLine()
    {
        if (OperatingSystem.IsWindows()) return;
        // The footer is unknown, so only the recorded input line proves that the prompt is ready.
        // An Escape key sent to dismiss the news would fail the check of the next keys.
        var (reading, _) = await ReadScriptAsync($"""
            printf "What's new\r\nTry the new release notes\r\n"
            sed -e 's/shift+tab/unknown/' -e 's/for/xxx/g' start
            {ExpectUsage}
            cat loading
            cat numbers
            sleep 20
            """);
        Assert.Null(reading.Error);
        Assert.Equal(2, reading.Windows.Count);
    }

    [Fact]
    public async Task OpenDialogStillBlocks()
    {
        if (OperatingSystem.IsWindows()) return;
        var (reading, warnings) = await ReadScriptAsync("""
            printf '%s\r\n' 'Claude Code v2.1.354' 'Try the new fullscreen renderer?' '❯ 1. Yes, try it' '  2. Not now' 'Enter to confirm · Esc to cancel'
            sleep 60
            """);
        Assert.Empty(reading.Windows);
        Assert.Equal("Claude startup dialog remained open.", reading.Error);
        Assert.EndsWith("Last screen line: \"2. Not now\"", Assert.Single(warnings));
    }

    [Fact]
    public void RecordedRepaintNeedsTheRenderedScreen()
    {
        var output = Recording["start"] + Recording["loading"] + Recording["numbers"];
        var screen = new TerminalScreen(160, 40);
        // One character at a time also covers control sequences that are split between reads.
        foreach (var c in output) screen.Write([c]);
        Assert.Contains("Current session\n", screen.Render());
        Assert.DoesNotContain("Current session", output);
        Assert.Equal(ClaudeUsagePanelState.Numbers, ClaudeInteractiveStartup.PanelState(screen.Render()));
    }

    [Theory]
    [InlineData("Usage limits moved to the web\n────\n esc to close", "Usage limits moved to the web")]
    [InlineData("Signed in as someone@example.invalid", null)]
    [InlineData("Example Organization", null)]
    [InlineData("/home/someone/work", null)]
    [InlineData("──── ✻", null)]
    public void LastTextLineLeavesOutAccountData(string screen, string? expected)
        => Assert.Equal(expected, ClaudeInteractiveStartup.LastTextLine(screen));

    [Fact]
    public void LastTextLineIsLimited()
        => Assert.Equal(80, ClaudeInteractiveStartup.LastTextLine(string.Concat(Enumerable.Repeat("new text ", 20)))!.Length);

    private static void AssertRecordedWindows(HostQuotaRead reading)
    {
        Assert.Null(reading.Error);
        Assert.Equal(["Current session (5h)", "Weekly (all models)"], reading.Windows.Select(window => window.Label));
        Assert.Equal([12d, 27d], reading.Windows.Select(window => window.UsedPct));
        Assert.All(reading.Windows, window => Assert.NotNull(window.ResetAt));
    }

    private static async Task<(HostQuotaRead Reading, List<string> Warnings)> ReadScriptAsync(string script)
    {
        var directory = Directory.CreateTempSubdirectory("quota-reader-test-");
        try
        {
            foreach (var (name, output) in Recording)
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, name), output);
            var executable = Path.Combine(directory.FullName, "claude");
            await File.WriteAllTextAsync(executable,
                $"#!/bin/sh\nstty raw -echo\ncd '{directory.FullName}'\n{script}\n");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var warnings = new List<string>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var reading = await HostQuotaReader.ReadAsync("claude", executable, timeout.Token, warnings.Add);
            return (reading, warnings);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
