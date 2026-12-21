using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// CH-11: the chat composer's attachment rule, its storage under
/// <c>.orchestrator/chat-attachments/</c>, and stored images reaching
/// <c>codex exec</c> as <c>--image</c> files.
/// </summary>
public sealed class OrchestratorChatAttachmentTests : IDisposable
{
    private readonly string _watchPath = Path.Combine(
        Path.GetTempPath(), "orchestrator-chat-attachments-" + Guid.NewGuid().ToString("N"));

    public OrchestratorChatAttachmentTests() => Directory.CreateDirectory(_watchPath);

    public void Dispose()
    {
        if (Directory.Exists(_watchPath)) Directory.Delete(_watchPath, recursive: true);
    }

    [Theory]
    [InlineData("shot.png", "image/png", ".png")]
    [InlineData("photo.JPEG", "image/jpeg", ".jpg")]
    [InlineData("frame.webp", "image/webp", ".webp")]
    [InlineData("", "image/png", ".png")]
    public void Classify_AcceptsPngJpegAndWebpImages(string fileName, string contentType, string extension)
    {
        var result = OrchestratorChatAttachmentPolicy.Classify(fileName, contentType, 1024);

        Assert.Equal(OrchestratorChatAttachmentKind.Image, result.Kind);
        Assert.Equal(extension, result.Extension);
    }

    [Fact]
    public void Classify_RefusesAnOversizedImageNamingTheFileAndTheLimit()
    {
        var result = OrchestratorChatAttachmentPolicy.Classify(
            "huge.png", "image/png", OrchestratorChatAttachmentPolicy.MaxImageBytes + 1);

        Assert.False(result.Accepted);
        Assert.Equal("huge.png is larger than the 5 MB limit for images.", result.Error);
    }

    [Fact]
    public void Classify_AcceptsTextFilesUpTo200KbAndRefusesLargerOnes()
    {
        Assert.Equal(OrchestratorChatAttachmentKind.Text,
            OrchestratorChatAttachmentPolicy.Classify("notes.md", "text/markdown", OrchestratorChatAttachmentPolicy.MaxTextBytes).Kind);

        var large = OrchestratorChatAttachmentPolicy.Classify(
            "server.log", "text/plain", OrchestratorChatAttachmentPolicy.MaxTextBytes + 1);
        Assert.Equal("server.log is larger than the 200 KB limit for text files.", large.Error);
    }

    [Theory]
    [InlineData("anim.gif", "image/gif")]
    [InlineData("report.pdf", "application/pdf")]
    public void Classify_RefusesOtherTypesNamingTheFileAndTheAllowedTypes(string fileName, string contentType)
    {
        var result = OrchestratorChatAttachmentPolicy.Classify(fileName, contentType, 10);

        Assert.False(result.Accepted);
        Assert.StartsWith($"{fileName}: this file type is not allowed. Attach PNG, JPEG or WebP images, or text files (.txt, .md", result.Error);
    }

    [Fact]
    public void SaveAttachment_StoresTextUnderChatAttachmentsWithItsReadableName()
    {
        var chat = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance);

        var (fileName, relativePath, error) = chat.SaveAttachment(
            _watchPath, Encoding.UTF8.GetBytes("# Notes"), "release notes.md", "text/markdown");

        Assert.Null(error);
        Assert.Matches("^[0-9a-f]{8}-release-notes\\.md$", fileName);
        Assert.Equal($"chat-attachments/{fileName}", relativePath);
        Assert.Equal("# Notes", File.ReadAllText(Path.Combine(_watchPath, ".orchestrator", "chat-attachments", fileName!)));
        Assert.Equal("text/plain; charset=utf-8", OrchestratorChat.ResolveAttachmentPath(_watchPath, fileName!).ContentType);
    }

    [Fact]
    public void SaveAttachment_RefusesGifsAndBinaryTextWithoutWritingAFile()
    {
        var chat = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance);

        var gif = chat.SaveAttachment(_watchPath, [1, 2, 3], "anim.gif", "image/gif");
        var binary = chat.SaveAttachment(_watchPath, [0x61, 0x00, 0xFF], "data.txt", "text/plain");

        Assert.Null(gif.FileName);
        Assert.Contains("anim.gif: this file type is not allowed", gif.Error);
        Assert.Equal("data.txt is not a UTF-8 text file.", binary.Error);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, ".orchestrator", "chat-attachments")));
    }

    [Fact]
    public async Task CodexChatTurn_PassesStoredImagesToTheOneShotAndSkipsTextAttachments()
    {
        var chat = new OrchestratorChat(NullLogger<OrchestratorChat>.Instance);
        var image = chat.SaveAttachment(_watchPath, [0x89, 0x50, 0x4E, 0x47], "shot.png", "image/png");
        var text = chat.SaveAttachment(_watchPath, Encoding.UTF8.GetBytes("text"), "notes.md", "text/markdown");
        var oneShot = new CapturingCodexOneShot();
        var runner = new OrchestratorRunner(
            logger: NullLogger<OrchestratorRunner>.Instance,
            oneShotRegistry: new CliOneShotRegistry([oneShot]));
        var turn = new ChatRuntimeTurn(CliTypes.Codex, "gpt-5.5", null, _watchPath, "project-a", _watchPath,
            "project:project-a", "prompt", "", "", "", "Look",
            [
                new OrchestratorChatAttachment { Alt = "shot.png", RelativePath = image.RelativePath! },
                new OrchestratorChatAttachment { Alt = "notes.md", RelativePath = text.RelativePath! },
            ]);

        await new OneShotChatTurnRuntime(runner).RunAsync(turn, CancellationToken.None);

        var sent = Assert.Single(Assert.Single(oneShot.Requests).InlineImages!);
        Assert.Equal("image/png", sent.MediaType);
        Assert.Equal(Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47]), sent.Base64);
    }

    [Fact]
    public void CodexStartInfo_PassesEachImageAsAnImageArgument()
    {
        var psi = CodexOneShot.BuildStartInfo("codex",
            new CliOneShotRequest(CliTypes.Codex, "gpt-5.5", "prompt") { Source = "orchestrator-chat" },
            ["/tmp/image-01.png"]);

        var args = psi.ArgumentList.ToList();
        Assert.Equal("/tmp/image-01.png", args[args.IndexOf("--image") + 1]);
    }

    private sealed class CapturingCodexOneShot : ICliOneShot
    {
        public string CliType => CliTypes.Codex;
        public List<CliOneShotRequest> Requests { get; } = [];

        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            // clock-independent: the fake one-shot's latency stamps are never compared with now.
            var now = new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
            return Task.FromResult(new CliOneShotResult(
                Ok: true, ExitCode: 0, Stdout: string.Empty, Stderr: string.Empty, Duration: TimeSpan.Zero,
                ParsedText: "ok", Usage: null, RichUsage: null,
                Latency: new AgentMessageLatency(now, null, now, null, 0), Error: null));
        }
    }
}
