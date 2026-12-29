using System.Net;
using System.Text;
using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

public sealed class TaskAttachmentMaterializerTests
{
    [Theory]
    [InlineData(true, "/api/v1/runner/tasks/PFB-8/attachments/preview-feedback-crop.png")]
    [InlineData(false, "/api/tasks/PFB-8/attachments/preview-feedback-crop.png")]
    public async Task Continuation_crop_is_downloaded_into_the_runner_workspace(
        bool durable, string expectedPath)
    {
        var root = Path.Combine(Path.GetTempPath(), "runner-crop-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var gitDirectory = Path.Combine(root, "git");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(gitDirectory);
        await File.WriteAllTextAsync(Path.Combine(workspace, ".git"), "gitdir: ../git\n");
        var crop = Encoding.UTF8.GetBytes("marked preview crop " + Guid.NewGuid());
        var handler = new CropHandler(crop);
        try
        {
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: durable);

            var files = await TaskAttachmentMaterializer.MaterializeAsync(
                client, "PFB-8",
                "Please fix the marked heading: ![crop](attachments/preview-feedback-crop.png)",
                workspace, 25L * 1024 * 1024, CancellationToken.None);

            var delivered = Assert.Single(files);
            Assert.Equal(Path.Combine(workspace, "attachments", "preview-feedback-crop.png"), delivered);
            Assert.Equal(crop, await File.ReadAllBytesAsync(delivered));
            Assert.Equal(expectedPath, Assert.Single(handler.Paths));
            Assert.Contains("/attachments/preview-feedback-crop.png",
                await File.ReadAllTextAsync(Path.Combine(gitDirectory, "info", "exclude")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Gate_failure_input_is_downloaded_once_from_claim_framing()
    {
        var root = Path.Combine(Path.GetTempPath(), "runner-gate-input-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var evidence = Encoding.UTF8.GetBytes("Command: dotnet test\n- Example.First: first error\n- Example.Second: second error\n- Example.Third: third error");
        var handler = new CropHandler(evidence);
        try
        {
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: true);
            var paths = await TaskAttachmentMaterializer.MaterializeAsync(client, "AGT-3985",
                "Fix the gate.\nReceipt facts: attachments/gate-failure.md\nattachments/gate-failure.md",
                root, 1024 * 1024, CancellationToken.None);
            Assert.Equal(evidence, await File.ReadAllBytesAsync(Assert.Single(paths)));
            Assert.Equal("/api/v1/runner/tasks/AGT-3985/attachments/gate-failure.md", Assert.Single(handler.Paths));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_input_does_not_hide_the_next_file_or_repeat_its_notice(bool durable)
    {
        var root = Path.Combine(Path.GetTempPath(), "runner-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var handler = new CropHandler([42], HttpStatusCode.NotFound);
        try
        {
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: durable);
            var missing = new List<string>();
            var paths = await TaskAttachmentMaterializer.MaterializeAsync(client, "FIX-1",
                "Read attachments/missing.md twice: attachments/missing.md and attachments/input.txt",
                root, 1024, CancellationToken.None, missing.Add);
            Assert.Equal("missing.md", Assert.Single(missing));
            Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(Assert.Single(paths)));
            Assert.Equal(2, handler.Paths.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class CropHandler(byte[] crop, HttpStatusCode firstStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(Paths.Count == 1 ? firstStatus : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(crop),
            });
        }
    }
}
