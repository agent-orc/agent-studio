using System.Text;
using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5165: the shared rules for chat artifacts (one self-contained index.html of at most
/// 5 MB, no external loads) and the CLI posture that leaves only the scratch folder writable.
/// </summary>
public sealed class ChatArtifactRulesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chat-artifact-rules-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    internal static string Html(string body = "<p>Pomodoro</p>", string head = "") =>
        $"<!doctype html><html><head>{head}<style>body{{margin:0}}</style></head><body>{body}<script>let t = 25;</script></body></html>";

    [Theory]
    [InlineData("""<script src="https://cdn.example.com/app.js"></script>""", "https://cdn.example.com/app.js")]
    [InlineData("""<link rel="stylesheet" href="http://example.com/a.css">""", "http://example.com/a.css")]
    [InlineData("""<img src='//example.com/a.png'>""", "//example.com/a.png")]
    [InlineData("""<img srcset="a.png 1x, https://example.com/b.png 2x">""", "https://example.com/b.png 2x")]
    [InlineData("""<a href=https://example.com>Docs</a>""", "https://example.com")]
    [InlineData("""<style>body{background:url("https://example.com/bg.png")}</style>""", "https://example.com/bg.png")]
    [InlineData("""<style>@import 'https://example.com/a.css';</style>""", "https://example.com/a.css")]
    public void An_external_load_is_rejected_with_its_address(string fragment, string reference)
    {
        var error = ChatArtifactRules.HtmlError("pomodoro", Encoding.UTF8.GetBytes(Html(fragment)), out var text);

        Assert.Null(text);
        Assert.Equal($"pomodoro was not saved: index.html loads {reference} from the network. Inline every script, style and image.", error);
    }

    [Fact]
    public void Inline_scripts_data_urls_anchors_and_namespaces_are_self_contained()
    {
        var html = Html("""
            <a href="#timer">Timer</a><img src="data:image/png;base64,iVBORw0KGgo=">
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink"><use xlink:href="#dot"/></svg>
            """, """<meta name="studio-artifact-kind" content="report">""");

        Assert.Null(ChatArtifactRules.HtmlError("pomodoro", Encoding.UTF8.GetBytes(html), out var text));
        Assert.Equal(html, text);
        Assert.Equal(ChatArtifactKinds.Report, ChatArtifactRules.KindOf(html));
        Assert.Equal(ChatArtifactKinds.Prototype, ChatArtifactRules.KindOf(Html()));
    }

    [Fact]
    public void Oversized_empty_binary_and_non_html_files_are_rejected_for_the_person()
    {
        var oversized = Encoding.UTF8.GetBytes(Html(new string('x', ChatArtifactRules.MaxHtmlBytes)));

        Assert.Equal($"pomodoro was not saved: index.html is 5.0 MB and the limit is 5 MB.",
            ChatArtifactRules.HtmlError("pomodoro", oversized, out _));
        Assert.Contains("index.html is empty", ChatArtifactRules.HtmlError("pomodoro", [], out _));
        Assert.Contains("must be UTF-8 text", ChatArtifactRules.HtmlError("pomodoro", [0x3c, 0xff, 0xfe], out _));
        Assert.Contains("must be an HTML document", ChatArtifactRules.HtmlError("pomodoro", "plain notes"u8.ToArray(), out _));
    }

    [Fact]
    public void Collect_takes_real_artifact_folders_and_rejects_everything_else()
    {
        var scratch = ChatArtifactRules.CreateScratch(_root, "turn-1");
        Write(scratch, "pomodoro", Html());
        Write(scratch, "Bad_Name", Html());
        Write(scratch, "extra", Html());
        File.WriteAllText(Path.Combine(scratch, "extra", "app.js"), "let a = 1;");
        Directory.CreateDirectory(Path.Combine(scratch, "empty"));
        File.WriteAllText(Path.Combine(scratch, "loose.html"), Html());
        Write(scratch, "remote", Html("""<script src="https://cdn.example.com/x.js"></script>"""));

        var uploads = ChatArtifactRules.Collect(scratch).ToDictionary(upload => upload.Name);

        Assert.Equal(Html(), Encoding.UTF8.GetString(Convert.FromBase64String(uploads["pomodoro"].ContentBase64!)));
        Assert.Null(uploads["pomodoro"].Rejection);
        Assert.Contains("lowercase letters", uploads["Bad_Name"].Rejection);
        Assert.Contains("may hold only index.html, but it also holds app.js", uploads["extra"].Rejection);
        Assert.Contains("has no index.html", uploads["empty"].Rejection);
        Assert.Contains("inside its own folder", uploads["loose.html"].Rejection);
        Assert.Contains("loads https://cdn.example.com/x.js", uploads["remote"].Rejection);
        Assert.All(uploads.Values.Where(upload => upload.Rejection is not null), upload => Assert.Null(upload.ContentBase64));
    }

    [Fact]
    public void Collect_refuses_links_that_point_outside_the_scratch_folder()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(_root, "outside");
        Write(outside, "secret", Html("<p>outside</p>"));
        var scratch = ChatArtifactRules.CreateScratch(_root, "turn-2");
        Directory.CreateSymbolicLink(Path.Combine(scratch, "linked-folder"), Path.Combine(outside, "secret"));
        Directory.CreateDirectory(Path.Combine(scratch, "linked-file"));
        File.CreateSymbolicLink(Path.Combine(scratch, "linked-file", "index.html"), Path.Combine(outside, "secret", "index.html"));

        var uploads = ChatArtifactRules.Collect(scratch).ToDictionary(upload => upload.Name);

        Assert.Contains("inside its own folder", uploads["linked-folder"].Rejection);
        Assert.Contains("must be a regular file, not a link", uploads["linked-file"].Rejection);
        Assert.All(uploads.Values, upload => Assert.Null(upload.ContentBase64));
    }

    [Fact]
    public void Collect_takes_at_most_four_artifacts_per_turn()
    {
        var scratch = ChatArtifactRules.CreateScratch(_root, "turn-3");
        foreach (var name in new[] { "a1", "a2", "a3", "a4", "a5" }) Write(scratch, name, Html());

        var uploads = ChatArtifactRules.Collect(scratch);

        Assert.Equal(4, uploads.Count(upload => upload.ContentBase64 is not null));
        Assert.Equal("a5 was not saved: a turn can write at most 4 artifacts.", Assert.Single(uploads, upload => upload.Rejection is not null).Rejection);
    }

    [Fact]
    public void Collect_keeps_one_turn_within_twelve_megabytes()
    {
        var scratch = ChatArtifactRules.CreateScratch(_root, "turn-5");
        var large = Html(new string('x', 4 * 1024 * 1024 + 512 * 1024));
        foreach (var name in new[] { "a1", "a2", "a3" }) Write(scratch, name, large);

        var uploads = ChatArtifactRules.Collect(scratch);

        Assert.Equal(["a1", "a2"], uploads.Where(upload => upload.ContentBase64 is not null).Select(upload => upload.Name));
        Assert.Equal("a3 was not saved: the artifacts of one turn may hold at most 12 MB together.",
            uploads.Single(upload => upload.Name == "a3").Rejection);
    }

    [Fact]
    public void A_scratch_folder_starts_empty_for_every_turn()
    {
        var scratch = ChatArtifactRules.CreateScratch(_root, "turn-4");
        Write(scratch, "left-over", Html());

        Assert.Equal(scratch, ChatArtifactRules.CreateScratch(_root, "turn-4"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        Assert.Throws<ArgumentException>(() => ChatArtifactRules.CreateScratch(_root, "../escape"));
    }

    [Fact]
    public void Claude_read_only_plan_mode_becomes_an_edit_grant_for_the_scratch_folder_only()
    {
        var scratch = Path.Combine(_root, "scratch");
        var arguments = new List<string> { "-p", "--model", "opus", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan" };

        ChatArtifactSandbox.Narrow("claude", arguments, scratch, workingDirectory: "/checkout");

        Assert.Equal(["-p", "--permission-mode", "default", "--add-dir", scratch, "--allowedTools", $"Edit(/{scratch}/**)",
            "--model", "opus", "--output-format", "stream-json", "--verbose"], arguments);
        Assert.DoesNotContain("plan", arguments);
        Assert.DoesNotContain("--dangerously-skip-permissions", arguments);
    }

    [Fact]
    public void Claude_workstation_skip_permissions_is_replaced_by_the_scratch_grant()
    {
        var scratch = Path.Combine(_root, "scratch");
        var arguments = new List<string> { "-p", "--output-format", "json", "--model", "opus", "--dangerously-skip-permissions" };

        ChatArtifactSandbox.Narrow("claude", arguments, scratch, workingDirectory: "/checkout");

        Assert.DoesNotContain("--dangerously-skip-permissions", arguments);
        Assert.Equal(["-p", "--permission-mode", "default"], arguments.Take(3));
    }

    [Theory]
    [InlineData("--permission-mode", "acceptEdits")]
    [InlineData("--permission-mode", "bypassPermissions")]
    [InlineData("--verbose", "--verbose")]
    public void Claude_narrowing_fails_closed_without_the_expected_read_only_posture(string flag, string value)
    {
        var arguments = new List<string> { "-p", flag, value };

        Assert.Throws<InvalidOperationException>(() =>
            ChatArtifactSandbox.Narrow("claude", arguments, Path.Combine(_root, "scratch"), "/checkout"));
    }

    [Fact]
    public void Codex_runs_in_the_scratch_folder_with_workspace_write_and_no_temp_or_network()
    {
        var scratch = Path.Combine(_root, "scratch");
        var arguments = new List<string> { "exec", "--experimental-json", "--sandbox", "read-only", "-m", "gpt", "-" };

        ChatArtifactSandbox.Narrow("codex", arguments, scratch, scratch);

        Assert.Equal(["exec", "--skip-git-repo-check", "--experimental-json", "--sandbox", "workspace-write",
            "-c", "sandbox_workspace_write.network_access=false",
            "-c", "sandbox_workspace_write.exclude_slash_tmp=true",
            "-c", "sandbox_workspace_write.exclude_tmpdir_env_var=true", "-m", "gpt", "-"], arguments);
        // The working directory is the workspace Codex may write; the checkout must never be it.
        Assert.Throws<InvalidOperationException>(() => ChatArtifactSandbox.Narrow("codex",
            new List<string> { "exec", "--sandbox", "read-only" }, scratch, Path.Combine(_root, "checkout")));
        Assert.Throws<InvalidOperationException>(() => ChatArtifactSandbox.Narrow("codex",
            new List<string> { "exec", "--sandbox", "danger-full-access" }, scratch, scratch));
        Assert.Throws<InvalidOperationException>(() => ChatArtifactSandbox.Narrow("agy",
            new List<string> { "--mode", "plan" }, scratch, scratch));
    }

    [Fact]
    public void Claude_rules_use_the_absolute_path_form_on_every_platform()
    {
        Assert.Equal("//home/runner/chat-artifacts/w1", ChatArtifactSandbox.ClaudePathRule("/home/runner/chat-artifacts/w1/"));
        Assert.Equal("//c/Users/me/Temp/w1", ChatArtifactSandbox.ClaudePathRule(@"C:\Users\me\Temp\w1"));
    }

    [Fact]
    public void Local_codex_one_shot_in_an_artifact_turn_writes_only_its_scratch_folder()
    {
        var scratch = Path.Combine(_root, "scratch");
        var request = new CliOneShotRequest(CliTypes.Codex, "gpt-5.5", "prompt")
        {
            Source = "orchestrator-chat",
            WorkingDirectory = scratch,
            ArtifactScratch = scratch,
        };

        var startInfo = CodexOneShot.BuildStartInfo("codex", request);

        Assert.Equal(scratch, startInfo.WorkingDirectory);
        Assert.Contains("workspace-write", startInfo.ArgumentList);
        Assert.DoesNotContain("read-only", startInfo.ArgumentList);
        Assert.Throws<InvalidOperationException>(() =>
            CodexOneShot.BuildStartInfo("codex", request with { WorkingDirectory = Path.Combine(_root, "checkout") }));
        Assert.Contains("read-only", CodexOneShot.BuildStartInfo("codex", request with { ArtifactScratch = null }).ArgumentList);
    }

    [Fact]
    public async Task The_runner_sends_codex_into_the_scratch_folder_only_inside_an_artifact_turn()
    {
        var oneShot = new RecordingOneShot();
        var runner = new OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance, oneShotRegistry: new CliOneShotRegistry([oneShot]));
        var scratch = Path.Combine(_root, "scratch");

        await runner.DecideCodexAsync("prompt", "gpt-5.5", null, "/checkout");
        using (ChatArtifactScope.Enter(scratch))
            await runner.DecideCodexAsync("prompt", "gpt-5.5", null, "/checkout");
        await runner.DecideCodexAsync("prompt", "gpt-5.5", null, "/checkout");

        Assert.Equal([("/checkout", null), (scratch, scratch), ("/checkout", null)],
            oneShot.Requests.Select(request => (request.WorkingDirectory, request.ArtifactScratch)));
    }

    private static void Write(string scratch, string name, string html)
    {
        Directory.CreateDirectory(Path.Combine(scratch, name));
        File.WriteAllText(Path.Combine(scratch, name, ChatArtifactRules.EntryFile), html);
    }

    private sealed class RecordingOneShot : ICliOneShot
    {
        public List<CliOneShotRequest> Requests { get; } = [];
        public string CliType => CliTypes.Codex;

        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(CliOneShotResult.SpawnFailure("recorded", DateTime.UnixEpoch, DateTime.UnixEpoch));
        }
    }
}
