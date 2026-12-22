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
    [InlineData("Claude Code v2.1.354", true)]
    [InlineData("Claude Code v2.1.354\r\n❯", true)]
    [InlineData("Trust this folder?\r\n❯ No, exit", false)]
    [InlineData("Choose the text style\r\n❯ 1. Auto", false)]
    [InlineData("Try the new fullscreen renderer?\r\nEnter to confirm", false)]
    [InlineData("Choose the text style\r\n❯ Try refactoring\r\nauto mode on (shift+tab to cycle)", true)]
    public void SlashCommandRequiresNoPendingStartupDialog(string screen, bool expected)
    {
        Assert.Equal(expected, ClaudeInteractivePrompt.CanSendCommand(screen));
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
