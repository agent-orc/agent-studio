using AgentStudio.CliHosting;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ClaudeFolderTrustTests
{
    // 2.1.354 incident screen, with ANSI styling removed.
    private const string NewScreen = """
        Trust this folder?
        /var/lib/agent-runner
        Files here can run code without asking.   Learn more: https://code.claude.com/docs/en/permissions
        ❯ No, exit
          Yes, I trust this folder
        enter to confirm · esc to cancel
        """;

    private const string NumberedScreen = """
        Quick safety check
        Trust this folder?
        ❯ 1. Yes, I trust this folder
          2. No, exit
        Enter to confirm · Esc to cancel
        """;

    [Fact]
    public async Task NumberedDialogUsesNumberOne()
    {
        var terminal = new RecordedTerminal(NumberedScreen);
        Assert.True(await terminal.AcceptAsync());
        Assert.Equal(["1\r"], terminal.Keys);
    }

    [Fact]
    public async Task DefaultExitRequiresFreshSelectedTrustBeforeEnter()
    {
        var terminal = new RecordedTerminal(NewScreen)
        {
            AfterDown = "  No, exit\r\n❯ Yes, I trust this folder"
        };
        Assert.True(await terminal.AcceptAsync());
        Assert.Equal(["\x1b[B", "\r"], terminal.Keys);
    }

    [Fact]
    public async Task RecordedPartialMarkerRedrawConfirmsTrust()
    {
        var terminal = new RecordedTerminal("Trust this folder?\r\r\n❯No,exit\r\r\nYes,Itrustthisfolder")
        {
            // Claude Code 2.1.305, captured after one Down key.
            AfterDown = "\x1b(B\x0f\x1b[?2004h\x1b[1D\x1b[4B\r\x1b[1C\x1b[4A \r\x1b[1C\x1b[1B❯\r\r\n\r\n\r\n\x1b[1C\x1b[3A"
        };
        Assert.True(await terminal.AcceptAsync());
        Assert.Equal(["\x1b[B", "\r"], terminal.Keys);
    }

    [Theory]
    [InlineData("❯")]
    [InlineData(" \r\x1b[1C❯")]
    [InlineData(" \r\x1b[1C\x1b[1A❯")]
    public async Task AmbiguousMarkerRedrawNeverReceivesEnter(string redraw)
    {
        var terminal = new RecordedTerminal(NewScreen) { AfterDown = redraw };
        await Assert.ThrowsAsync<ClaudeStartupException>(terminal.AcceptAsync);
        Assert.Equal(["\x1b[B"], terminal.Keys);
    }

    [Fact]
    public async Task UnchangedSelectionNeverReceivesEnter()
    {
        var terminal = new RecordedTerminal(NewScreen) { AfterDown = NewScreen };
        await Assert.ThrowsAsync<ClaudeStartupException>(terminal.AcceptAsync);
        Assert.Equal(["\x1b[B"], terminal.Keys);
    }

    [Fact]
    public async Task AlreadySelectedTrustReceivesOnlyEnter()
    {
        var terminal = new RecordedTerminal(NewScreen.Replace("❯ No, exit", "  No, exit")
            .Replace("  Yes, I trust this folder", "❯ Yes, I trust this folder"));
        Assert.True(await terminal.AcceptAsync());
        Assert.Equal(["\r"], terminal.Keys);
    }

    [Fact]
    public async Task AlreadyTrustedFolderReceivesNoKeys()
    {
        var terminal = new RecordedTerminal("Claude Code v2.1.327\r\n❯ Try refactoring\r\n? for shortcuts");
        Assert.False(await terminal.AcceptAsync());
        Assert.Empty(terminal.Keys);
    }

    [Theory]
    [InlineData("Claude Code v2.1.354\r\nunknown footer", true)]
    [InlineData("Trust this folder?", false)]
    [InlineData("Choose the text style", false)]
    [InlineData("Try the new fullscreen renderer?", false)]
    [InlineData("Select login method", false)]
    [InlineData("What's new\r\n? for shortcuts", true)]
    [InlineData("What's new\r\n────────────────────\r\n❯ Try a task\r\n────────────────────", true)]
    [InlineData("What's new", false)]
    [InlineData("What's new\r\n❯ Try it\r\n  Not now", false)]
    [InlineData("What's new\r\n❯ 1. Try it\r\n? for shortcuts", false)]
    [InlineData("What's new\r\n? for shortcuts\r\nEnter to confirm", false)]
    public void FallbackRequiresNoStartupDialog(string screen, bool expected)
    {
        Assert.Equal(expected, ClaudeInteractiveStartup.CanSendCommand(screen));
    }

    private sealed class RecordedTerminal(string screen)
    {
        private string _screen = screen;
        public List<string> Keys { get; } = [];
        public string AfterDown { get; init; } = "";

        public Task<bool> AcceptAsync() => ClaudeFolderTrust.AcceptAsync(
            () => _screen, () => _screen = "", SendAsync, () => null, CancellationToken.None, timeoutMs: 200);

        private Task SendAsync(string keys, CancellationToken ct)
        {
            Keys.Add(keys);
            if (keys == "\x1b[B") _screen = AfterDown;
            return Task.CompletedTask;
        }
    }
}
