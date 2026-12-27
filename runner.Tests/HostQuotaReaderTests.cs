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
