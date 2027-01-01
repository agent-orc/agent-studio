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
        var crop = Encoding.UTF8.GetBytes("marked preview crop " + Guid.NewGuid());
        var handler = new CropHandler(crop);
        try
        {
            await GitAsync(workspace, "init", "--separate-git-dir", gitDirectory);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: durable);

            var delivery = await TaskAttachmentMaterializer.MaterializeAsync(
                client, "PFB-8", null,
                "Please fix the marked heading: ![crop](attachments/preview-feedback-crop.png)", null,
                workspace, 25L * 1024 * 1024, CancellationToken.None);

            Assert.Equal(1, delivery.FollowUp);
            var delivered = Assert.Single(delivery.Paths);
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
        Directory.CreateDirectory(root);
        var evidence = Encoding.UTF8.GetBytes("Command: dotnet test\n- Example.First: first error\n- Example.Second: second error\n- Example.Third: third error");
        var handler = new CropHandler(evidence);
        try
        {
            await GitAsync(root, "init");
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: true);
            var delivery = await TaskAttachmentMaterializer.MaterializeAsync(client, "AGT-3985", null, null,
                "Fix the gate.\nReceipt facts: attachments/gate-failure.md\nattachments/gate-failure.md",
                root, 1024 * 1024, CancellationToken.None);
            Assert.Equal(1, delivery.Framing);
            Assert.Equal(evidence, await File.ReadAllBytesAsync(Assert.Single(delivery.Paths)));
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
        Directory.CreateDirectory(root);
        var handler = new CropHandler([42], HttpStatusCode.NotFound);
        try
        {
            await GitAsync(root, "init");
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: durable);
            var missing = new List<string>();
            var delivery = await TaskAttachmentMaterializer.MaterializeAsync(client, "FIX-1",
                "Read attachments/missing.md twice: attachments/missing.md and attachments/input.txt",
                "Review attachments/input.txt and attachments/missing.md", "See attachments/input.txt",
                root, 1024, CancellationToken.None, (name, _) => missing.Add(name));
            Assert.Equal((1, 0, 0), (delivery.Brief, delivery.FollowUp, delivery.Framing));
            Assert.Equal("missing.md", Assert.Single(missing));
            Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(Assert.Single(delivery.Paths)));
            Assert.Equal(2, handler.Paths.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false, "current")]
    [InlineData(false, "stale")]
    [InlineData(true, "tracked")]
    public async Task Reused_checkout_preserves_tracked_files_and_excludes_current_attachments(bool tracked, string prior)
    {
        var root = Directory.CreateTempSubdirectory("runner-reuse-").FullName;
        try
        {
            await GitAsync(root, "init");
            Directory.CreateDirectory(Path.Combine(root, "attachments"));
            const string relative = "attachments/page.png";
            var path = Path.Combine(root, relative);
            await File.WriteAllTextAsync(path, prior);
            if (tracked) await GitAsync(root, "add", relative);
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
            var before = File.GetLastWriteTimeUtc(path);
            var handler = new CropHandler(Encoding.UTF8.GetBytes("current"));
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: true);
            var missing = new List<string>();
            var delivery = await TaskAttachmentMaterializer.MaterializeAsync(client, "FIX-1",
                relative, null, null, root, 1024, CancellationToken.None, (name, _) => missing.Add(name));

            if (tracked)
            {
                Assert.Empty(delivery.Paths);
                Assert.Equal("page.png", Assert.Single(missing));
                Assert.Equal(prior, await File.ReadAllTextAsync(path));
                return;
            }
            Assert.Empty(missing);
            Assert.Equal(path, Assert.Single(delivery.Paths));
            Assert.Equal("current", await File.ReadAllTextAsync(path));
            if (prior == "current") Assert.Equal(before, File.GetLastWriteTimeUtc(path));
            Assert.Empty(await GitAsync(root, "status", "--porcelain", "--untracked-files=all"));
        }
        finally { ResilientDirectory.TryDelete(root); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tracked_case_variant_blocks_delivery_only_when_the_checkout_ignores_case(bool ignoreCase)
    {
        var root = Directory.CreateTempSubdirectory("runner-case-").FullName;
        try
        {
            await GitAsync(root, "init");
            const string tracked = "attachments/Page.png";
            const string requested = "attachments/page.png";
            Directory.CreateDirectory(Path.Combine(root, "attachments"));
            await File.WriteAllTextAsync(Path.Combine(root, tracked), "tracked");
            await GitAsync(root, "add", tracked);
            var destination = Path.Combine(root, requested);
            Skip.If(!ignoreCase && File.Exists(destination), "The filesystem aliases case variants.");
            await GitAsync(root, "config", "core.ignoreCase", ignoreCase ? "true" : "false");

            using var http = new HttpClient(new CropHandler([42])) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: true);
            var missing = new List<string>();
            var delivery = await TaskAttachmentMaterializer.MaterializeAsync(client, "FIX-1",
                requested, null, null, root, 1024, CancellationToken.None, (name, _) => missing.Add(name));

            Assert.Equal("tracked", await File.ReadAllTextAsync(Path.Combine(root, tracked)));
            if (ignoreCase)
            {
                Assert.Empty(delivery.Paths);
                Assert.Equal("page.png", Assert.Single(missing));
                return;
            }
            Assert.Empty(missing);
            Assert.Equal(destination, Assert.Single(delivery.Paths));
            Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(destination));
            Assert.Empty(await GitAsync(root, "status", "--porcelain", "--untracked-files=all", "--", requested));
        }
        finally { ResilientDirectory.TryDelete(root); }
    }

    [Fact]
    public async Task An_override_of_the_git_exclusion_stops_delivery_before_private_bytes_are_written()
    {
        var root = Directory.CreateTempSubdirectory("runner-ignore-").FullName;
        try
        {
            await GitAsync(root, "init");
            await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "!/attachments/page.png\n");
            var handler = new CropHandler([42]);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
            using var client = new TaskServerClient(http, "runner-1", usesDurableTaskServer: true);
            await Assert.ThrowsAsync<IOException>(() => TaskAttachmentMaterializer.MaterializeAsync(
                client, "FIX-1", "attachments/page.png", null, null, root, 1024, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(root, "attachments", "page.png")));
        }
        finally { ResilientDirectory.TryDelete(root); }
    }

    private static async Task<string> GitAsync(string workspace, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workspace, ct: CancellationToken.None);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut;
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
