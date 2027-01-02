extern alias Runner;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RArtifact = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerArtifactUpload;
using RArtifactIngest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using RBundle = Runner::AgentRunner.VisualReviewScreenshotBundle;
using RClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5419: the networked monolith hands the pictures of a card to the runner
/// that reviews it. Every request passes the real credential, scope and lease checks.
/// </summary>
public sealed class RunScreenshotRoutesTests : IDisposable
{
    private const string Project = "demo";
    private const string Card = "AGT-1";
    private const string ResultSha = "589c462f589c462f589c462f589c462f589c462f";
    private static readonly byte[] Light = PngFixture.Create(4, 3);
    private static readonly byte[] Dark = PngFixture.Create(5, 3);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "run-screenshots-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly AttemptAuthorityService _authority;
    private readonly (string Id, HttpClient Http) _coder;
    private readonly (string Id, HttpClient Http) _reviewer;

    public RunScreenshotRoutesTests()
    {
        var watchPath = Path.Combine(_root, "projects", Project);
        CardFolder = Path.Combine(watchPath, TaskStates.AutoReview, Card);
        Directory.CreateDirectory(CardFolder);
        File.WriteAllText(Path.Combine(CardFolder, "task.json"), JsonSerializer.Serialize(new
        { id = Card, key = Card, title = Card, state = TaskStates.AutoReview, order = 1, kind = TaskKinds.Task }));
        File.WriteAllText(Path.Combine(CardFolder, "prompt.md"), "Prompt.");
        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = watchPath,
                ["WatchPaths:0:RootPath"] = watchPath,
                ["Security:Profile"] = SecurityProfiles.Networked,
                ["AllowedHosts"] = "studio.test",
            }));
        });
        _authority = _factory.Services.GetRequiredService<AttemptAuthorityService>();
        _coder = Enroll("coding-host", RunnerProjectBinding.AllProjects);
        _reviewer = Enroll("review-host", RunnerProjectBinding.AllProjects);
    }

    private string CardFolder { get; }

    public void Dispose()
    {
        _coder.Http.Dispose();
        _reviewer.Http.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Screenshot route test cleanup is best-effort."); }
    }

    [Fact]
    public async Task Review_claim_reads_only_the_named_picture_of_its_card_until_the_claim_ends()
    {
        const string brief = """
            ```design-reference
            {"source":"settings-v7","images":[{"view":"settings","width":1440,"theme":"light","image":"attachments/card.png"}]}
            ```
            """;
        File.WriteAllText(Path.Combine(CardFolder, "prompt.md"), brief);
        var folder = Directory.CreateDirectory(Path.Combine(CardFolder, "attachments")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "card.png"), Dark);
        File.WriteAllBytes(Path.Combine(folder, "private.png"), Light);
        var run = AcquireRun("design");
        await UploadAsync(run, ("results/settings-after-1440-light.png", Light));
        using var client = new RClient(_reviewer.Http, _reviewer.Id);
        Task<byte[]> Read(string key, string file) => client.ReadTaskAttachmentAsync(key, file,
            Contract.VisualReviewEvidence.MaximumImageBytes, default);
        await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() => Read(Card, "card.png"));
        await ClaimReviewAsync(run);
        Assert.Equal(Dark, await Read(Card, "card.png"));
        var attempt = Path.Combine(_root, "review");
        using var versioned = new RClient(_reviewer.Http, _reviewer.Id, usesDurableTaskServer: true);
        await RBundle.CaptureAsync(versioned, run.AttemptId, attempt, error => Assert.Fail(error), default,
            Contract.CardDesignReference.Parse(brief)! with { TaskKey = Card });
        var comparison = RBundle.Comparison(attempt)!;
        Assert.Empty(comparison.Concerns);
        Assert.Equal("results/settings-after-1440-light.png", Assert.Single(comparison.Pairs).Screenshot);
        Assert.Equal(Dark, File.ReadAllBytes(Path.Combine(attempt, "visual-evidence", "mockup-01.png")));
        var local = LocalVisualScreenshotEvidence.Select(CardFolder, null);
        Assert.Equal(comparison.Pairs.Select(item => item.Picture), local.Comparison!.Pairs.Select(item => item.Picture));
        Assert.Equal(Dark, Convert.FromBase64String(Assert.Single(local.Mockups).Base64));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _reviewer.Http.GetAsync($"/api/tasks/{Card}/attachments/private.png")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _reviewer.Http.GetAsync("/api/tasks/AGT-2/attachments/card.png")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _coder.Http.GetAsync($"/api/tasks/{Card}/attachments/card.png")).StatusCode);
        Assert.Single(_authority.SupersedeOpenReviewAttempts(_ => "another delivery"));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _reviewer.Http.GetAsync($"/api/tasks/{Card}/attachments/card.png")).StatusCode);
    }

    [Fact]
    public async Task Reviewed_delivery_prioritizes_its_own_pairs_in_both_reviewers()
    {
        var run = AcquireRun("listed");
        var pairs = new[] { new { view = "Detail", width = 390, theme = "light",
            before = "results/z/before-390-light.png", after = "results/z/after-390-light.png" } };
        await UploadAsync(run, ("results/a/after.png", Dark), (pairs[0].before, Dark), (pairs[0].after, Light),
            ("results/test-failed-1.png", Light), ("results/picture-pairs.json", JsonSerializer.SerializeToUtf8Bytes(new { pairs })));
        await ClaimReviewAsync(run);
        Assert.DoesNotContain(await ListAsync(run), artifact => artifact.Name.EndsWith(".json", StringComparison.Ordinal));
        var attempt = Path.Combine(_root, "listed");
        using var client = new RClient(_reviewer.Http, _reviewer.Id);
        var prompt = await RBundle.CaptureAsync(client, run.AttemptId, attempt, error => Assert.Fail(error), default);
        var local = LocalVisualScreenshotEvidence.Select(CardFolder, null, run.CreatedAt);
        var selected = local.Delivered.Select(path => Path.GetRelativePath(CardFolder, path).Replace('\\', '/')).ToArray();
        Assert.Equal([pairs[0].after, pairs[0].before, "results/a/after.png"], selected);
        Assert.StartsWith($"- \"{pairs[0].after}\"", prompt);
        Assert.DoesNotContain("test-failed-", prompt);
        Assert.Empty(local.Omitted);
    }

    [Fact]
    public async Task Review_runner_captures_the_pictures_the_coding_runner_uploaded()
    {
        var run = AcquireRun("first");
        await UploadAsync(run, ("results/shots/after--light.png", Light), ("results/shots/after--dark.png", Dark),
            ("results/notes.md", Encoding.UTF8.GetBytes("notes")));
        await ClaimReviewAsync(run);
        var attemptRoot = Path.Combine(_root, "attempt");

        using var client = new RClient(_reviewer.Http, _reviewer.Id);
        await RBundle.CaptureAsync(client, run.AttemptId, attemptRoot, message => Assert.Fail(message), default);

        var evidence = Path.Combine(attemptRoot, "visual-evidence");
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(evidence, "index.json")));
        var shots = index.RootElement.GetProperty("screenshots").EnumerateArray().ToArray();
        Assert.Equal(["results/shots/after--dark.png", "results/shots/after--light.png"],
            shots.Select(shot => shot.GetProperty("name").GetString()));
        Assert.Equal([Dark, Light],
            shots.Select(shot => File.ReadAllBytes(Path.Combine(evidence, shot.GetProperty("path").GetString()!))));
        Assert.Empty(index.RootElement.GetProperty("notes").EnumerateArray());
    }

    [Fact]
    public async Task List_describes_each_picture()
    {
        var run = AcquireRun("first");
        await UploadAsync(run, ("mobile-shell/menu--dark.png", Dark));
        await ClaimReviewAsync(run);

        var picture = Assert.Single(await ListAsync(run));

        const string name = "results/mobile-shell/menu--dark.png";
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..32];
        Assert.Equal(new Contract.ArtifactDto(id, run.AttemptId, name, "image/png",
            Convert.ToHexStringLower(SHA256.HashData(Dark)), Dark.Length, id, run.LastFence,
            File.GetLastWriteTimeUtc(Path.Combine(CardFolder, name))), picture);
    }

    [Fact]
    public async Task Local_and_remote_review_choose_the_same_pictures_across_two_runs()
    {
        var first = AcquireRun("first");
        await UploadAsync(first, ("results/earlier/after.png", Light), ("results/unrelated/initial.png", Dark));
        foreach (var file in Directory.GetFiles(Path.Combine(CardFolder, "results"), "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, first.CreatedAt.AddHours(-1));
        Settle(first);

        var second = AcquireRun("second");
        var current = (from view in Enumerable.Range(0, 3)
                       from width in new[] { 390, 1440 }
                       from theme in new[] { "dark", "light" }
                       select ($"results/latest-{view}/after-{width}-{theme}.png", Light)).ToArray();
        await UploadAsync(second, current[..11]);
        await ClaimReviewAsync(second);

        using var client = new RClient(_reviewer.Http, _reviewer.Id);
        var attempt = Path.Combine(_root, "attempt");
        await RBundle.CaptureAsync(client, second.AttemptId, attempt, message => Assert.Fail(message), default);
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(attempt, "visual-evidence", "index.json")));
        var remote = index.RootElement.GetProperty("screenshots").EnumerateArray()
            .Select(shot => shot.GetProperty("name").GetString()).ToArray();
        var local = LocalVisualScreenshotEvidence.Select(CardFolder, null, second.CreatedAt);
        Assert.Equal(12, remote.Length);
        Assert.Equal("results/earlier/after.png", remote[^1]);
        Assert.Equal(remote, local.Delivered.Select(path => Path.GetRelativePath(CardFolder, path).Replace('\\', '/')));
        Assert.Equal(["unrelated/initial.png"], local.Omitted);
        Assert.Contains("unrelated/initial.png", LocalVisualScreenshotEvidence.PromptSection(CardFolder, null, second.CreatedAt));
    }

    [Theory]
    [InlineData(true, new[] { "results/c.png" })]
    [InlineData(false, new[] { "results/a.png", "results/b.png" })]
    public async Task Later_run_shows_its_own_pictures_or_else_the_earlier_ones(bool uploadsNew, string[] expected)
    {
        var first = AcquireRun("first");
        await UploadAsync(first, ("a.png", Light), ("b.png", Dark));
        // The uploads belong to an earlier round than the run below.
        foreach (var file in Directory.GetFiles(Path.Combine(CardFolder, "results")))
            File.SetLastWriteTimeUtc(file, first.CreatedAt.AddHours(-1));
        Settle(first);

        var second = AcquireRun("second");
        if (uploadsNew) await UploadAsync(second, ("c.png", Light));
        await ClaimReviewAsync(second);

        Assert.Equal(expected, (await ListAsync(second)).Select(item => item.Name));
    }

    [Fact]
    public async Task Card_without_results_has_an_empty_list()
    {
        var run = AcquireRun("first");
        await ClaimReviewAsync(run);

        Assert.False(Directory.Exists(Path.Combine(CardFolder, "results")));
        Assert.Empty(await ListAsync(run));
    }

    [Fact]
    public async Task Runner_without_the_review_lease_is_refused()
    {
        var run = AcquireRun("first");
        await UploadAsync(run, ("a.png", Light));
        await AssertRefusedAsync(_reviewer.Http, List(run), HttpStatusCode.Forbidden, "review-lease-required");

        await ClaimReviewAsync(run);
        var id = Assert.Single(await ListAsync(run)).ArtifactId;
        var other = Enroll("other-review-host", RunnerProjectBinding.AllProjects);
        using var http = other.Http;
        await AssertRefusedAsync(http, List(run), HttpStatusCode.Forbidden, "review-lease-required");
        await AssertRefusedAsync(http, Content(run, id), HttpStatusCode.Forbidden, "review-lease-required");
    }

    [Fact]
    public async Task Runner_of_another_project_is_refused()
    {
        var run = AcquireRun("first");
        await UploadAsync(run, ("a.png", Light));
        await ClaimReviewAsync(run);
        var id = Assert.Single(await ListAsync(run)).ArtifactId;
        var foreign = Enroll("foreign-host", "another-project");
        using var http = foreign.Http;

        await AssertRefusedAsync(http, List(run), HttpStatusCode.Forbidden, "runner-project-denied");
        await AssertRefusedAsync(http, Content(run, id), HttpStatusCode.Forbidden, "runner-project-denied");
    }

    [Fact]
    public async Task Unknown_run_and_unlisted_ids_are_not_found()
    {
        var run = AcquireRun("first");
        await UploadAsync(run, ("a.png", Light));
        await ClaimReviewAsync(run);

        await AssertRefusedAsync(_reviewer.Http, "/api/v1/runs/no-such-run/artifacts", HttpStatusCode.NotFound, "run-not-found");
        foreach (var id in new[] { RunScreenshot.IdOf("../task.json"), RunScreenshot.IdOf("results/../task.json"), "..%2Ftask.json" })
            await AssertRefusedAsync(_reviewer.Http, Content(run, id), HttpStatusCode.NotFound, "artifact-not-found");
    }

    [Fact]
    public async Task Picture_above_the_review_limit_is_listed_but_not_transferred()
    {
        var run = AcquireRun("first");
        var atLimit = new byte[Contract.VisualReviewEvidence.MaximumImageBytes];
        var above = new byte[atLimit.Length + 1];
        await UploadAsync(run, ("above.png", above), ("limit.png", atLimit));
        await ClaimReviewAsync(run);

        var listed = await ListAsync(run);

        Assert.Equal([above.LongLength, atLimit.LongLength], listed.Select(item => item.SizeBytes));
        await AssertRefusedAsync(_reviewer.Http, Content(run, listed[0].ArtifactId),
            HttpStatusCode.RequestEntityTooLarge, "artifact-too-large");
        using var accepted = await _reviewer.Http.GetAsync(Content(run, listed[1].ArtifactId));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task Links_inside_results_are_not_listed()
    {
        var run = AcquireRun("first");
        await UploadAsync(run, ("a.png", Light));
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllBytes(Path.Combine(outside, "secret.png"), Dark);
        File.CreateSymbolicLink(Path.Combine(CardFolder, "results", "file-link.png"), Path.Combine(outside, "secret.png"));
        Directory.CreateSymbolicLink(Path.Combine(CardFolder, "results", "folder-link"), outside);
        await ClaimReviewAsync(run);

        Assert.Equal(["results/a.png"], (await ListAsync(run)).Select(item => item.Name));
        foreach (var name in new[] { "results/file-link.png", "results/folder-link/secret.png" })
            await AssertRefusedAsync(_reviewer.Http, Content(run, RunScreenshot.IdOf(name)),
                HttpStatusCode.NotFound, "artifact-not-found");
    }

    private (string Id, HttpClient Http) Enroll(string name, string project)
    {
        var store = _factory.Services.GetRequiredService<AccessSecurityStore>();
        var enrolled = store.EnrollRunner(store.CreateEnrollment(
            new RunnerEnrollmentRequest(name, null, null, null, [project])).Code);
        var http = _factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        http.DefaultRequestHeaders.Authorization = new("Bearer", enrolled.Secret);
        return (enrolled.Runner.Id, http);
    }

    private RunAttemptDto AcquireRun(string key)
        => _authority.AcquireRun(Card, "PROJ-DEMO", null, _coder.Id, "coding-host", 120, "acquire-" + key).RunAttempt!;

    private void Settle(RunAttemptDto run)
        => Assert.True(_authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-" + run.AttemptId),
            Outcome = "done",
            ResultSha = ResultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                "PROJ-DEMO", run.AttemptId, "4136f00d4136f00d4136f00d4136f00d4136f00d", ResultSha,
                "refs/heads/result", null, new string('a', 64)),
        }).Accepted);

    private async Task UploadAsync(RunAttemptDto run, params (string Path, byte[] Bytes)[] files)
    {
        using var response = await _coder.Http.PostAsJsonAsync("/api/runner/artifacts", new RArtifactIngest(
            Card, files.Select(file => new RArtifact(file.Path, Convert.ToBase64String(file.Bytes))).ToList(),
            RunnerId: _coder.Id, LeaseId: run.Lease!.LeaseId, FencingToken: run.LastFence, AttemptId: run.AttemptId,
            Fence: run.LastFence, AuthorityEpoch: run.AuthorityEpoch, IdempotencyKey: "upload-" + files[0].Path));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Settles the run and lets the review runner claim its review over HTTP.</summary>
    private async Task ClaimReviewAsync(RunAttemptDto run)
    {
        Settle(run);
        Assert.True(_authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            Card, "PROJ-DEMO", ResultSha, run.AttemptId, "requirements", "policy", [], "review-" + run.AttemptId,
            Plan: new Contract.ReviewPlanDto([V1ReviewPlaneEndpoints.CompletionOnlyCommand()], ["completion"]))).Accepted);
        const string instance = "review-host:1";
        await RemoteRunnerEndToEndTests.RegisterReviewExecutorAsync(_reviewer.Http, _reviewer.Id, instance);
        using var response = await _reviewer.Http.PostAsJsonAsync($"/api/v1/runners/{_reviewer.Id}/review-claims",
            new Contract.ReviewClaimRequest(_reviewer.Id, instance, 120, AvailableSlots: 1));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.True((await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!.Status == "claimed", body);
    }

    private async Task<Contract.ArtifactDto[]> ListAsync(RunAttemptDto run)
        => (await _reviewer.Http.GetFromJsonAsync<Contract.ArtifactDto[]>(List(run)))!;

    private static string List(RunAttemptDto run) => $"/api/v1/runs/{run.AttemptId}/artifacts";

    private static string Content(RunAttemptDto run, string id) => $"{List(run)}/{id}/content";

    private static async Task AssertRefusedAsync(HttpClient http, string path, HttpStatusCode status, string code)
    {
        using var response = await http.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{path}: {(int)response.StatusCode} {body}");
        Assert.Equal(code, JsonSerializer.Deserialize<Contract.ApiError>(body, JsonSerializerOptions.Web)!.Code);
    }
}
