using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Deploy;
using AgentStudio.Gates;
using AgentStudio.Pipeline;
using AgentStudio.Review;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5566: the short check of a prepared quick change. The test is the gate
/// host: it takes the run over the pull way and answers it.
/// </summary>
public sealed partial class QuickChangeServiceTests
{
    private const string Host = "gate-1";
    private static readonly string[] Kinds = [QuickCheckRuns.Kind];
    private const string PassedReport =
        """{"steps":[{"name":"build","result":"passed","durationMs":61000},{"name":"pages","result":"passed","durationMs":9500}]}""";
    private static readonly string ServerReport = JsonSerializer.Serialize(new
    {
        steps = new[] { "server", "affected", "build", "templates", "pages" }
            .Select(name => new { name, result = "passed", durationMs = 100 }),
    });
    private const string FailedReport =
        """{"steps":[{"name":"build","result":"passed","durationMs":61000},{"name":"pages","result":"failed","durationMs":9500}]}""";

    private PullGateStore Gates => _factory!.Services.GetRequiredService<PullGateStore>();
    private QuickCheckService Checks => _factory!.Services.GetRequiredService<QuickCheckService>();
    private QuickChangeRecord Change => _factory!.Services.GetRequiredService<QuickChangeService>().Record(Project, "QC-1")!;

    [Fact]
    public async Task An_empty_selection_records_check_red_without_a_host_job()
    {
        var prepared = PrepareWithScript();
        Store.SaveQuickChange(prepared with { Server = true });
        Gates.Register(Host, Host, runKinds: Kinds);
        Checks.StartOpen();
        await UntilAsync(() => Change.Check?.RunId is { } offered && Gates.RunState(offered) == PullGateRunState.Queued);
        var claim = Gates.Claim(Host, runKinds: Kinds)!;
        const string reason = "Studio selected no affected tests for this server change.";
        Gates.Complete(Host, claim.RunId, claim.Lease, new RemoteGateResponse(1, claim.RunId, Invocation(claim).BundleSha256,
            new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 0, "", reason, false, false)
            {
                ExpectedSha = prepared.QuickCommit, TestedSha = prepared.QuickCommit,
                FailureKind = BuildTestGateFailureKind.Code, FailedStepKind = VerifyCommandKind.Test,
            }));
        await SettleAsync(TimeSpan.FromSeconds(1));
        AssertRed(reason, "affected");
        Assert.Null(Change.Job);
        Assert.Null(Change.Live);
        await AssertNoSecondRunAsync();
    }

    [Fact]
    public async Task A_red_affected_test_ends_the_server_path_before_any_host_job()
    {
        var prepared = PrepareWithScript();
        Store.SaveQuickChange(prepared with { Server = true });
        Gates.Register(Host, Host, runKinds: Kinds);
        Checks.StartOpen();
        await UntilAsync(() => Change.Check?.RunId is { } offered && Gates.RunState(offered) == PullGateRunState.Queued);
        var claim = Gates.Claim(Host, runKinds: Kinds)!;
        Assert.Equal(QuickCheckRuns.Kind, Invocation(claim).Request.RunKind);
        Answer(claim, new() { ExitCode = 1 }, report: FailedReport.Replace("pages", "affected"));
        await SettleAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(QuickChangeStates.CheckRed, Change.State);
        Assert.Equal("affected", Change.Check!.FailedStep);
        Assert.Null(Change.Job);
        Assert.Null(Change.Live);
    }

    [Fact]
    public async Task A_prepared_quick_change_gets_exactly_one_run_also_after_a_restart()
    {
        var prepared = PrepareWithScript();
        Gates.Register(Host, Host, runKinds: Kinds);
        using (var firstStudio = new CancellationTokenSource())
        {
            Checks.StartOpen(firstStudio.Token);
            Checks.StartOpen(firstStudio.Token);
            await UntilAsync(() => Change.Check?.RunId is { } offered && Gates.RunState(offered) == PullGateRunState.Queued);
            await firstStudio.CancelAsync();
            await Checks.WhenIdleAsync();
        }
        var runId = Change.Check!.RunId!;
        Assert.Equal(QuickChangeStates.Checking, Change.State);

        _factory!.Dispose();
        _factory = null;
        Start();
        Gates.Register(Host, Host, runKinds: Kinds);
        Checks.StartOpen();
        var claim = Gates.Claim(Host, runKinds: Kinds)!;
        Assert.Equal(runId, claim.RunId);
        var invocation = Invocation(claim);
        Assert.Equal(prepared.QuickCommit, invocation.Request.ExpectedSha);
        Assert.Equal(QuickCheckRuns.Kind, invocation.Request.RunKind);
        Assert.Equal(600, invocation.TimeoutSeconds);

        var site = Encoding.UTF8.GetBytes("built files");
        Answer(claim, new() { ExitCode = 0 }, site: site, report: PassedReport, picture: true);
        await SettleAsync(TimeSpan.FromSeconds(1));

        var green = Change;
        Assert.Equal(QuickChangeStates.CheckGreen, green.State);
        Assert.Null(green.Reason);
        Assert.Equal([QuickChangeStates.Prepared, QuickChangeStates.Checking, QuickChangeStates.CheckGreen],
            green.States.Select(entry => entry.State));
        Assert.Equal(runId, green.Check!.RunId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(site)), green.Check.SiteSha256);
        Assert.Null(green.Check.FailedStep);
        Assert.Equal([new("build", "passed", 61000), new("pages", "passed", 9500)], green.Check.Steps);
        Assert.Equal(new QuickCheckPicture("board-1440.png", 1440), Assert.Single(green.Check.Pictures));
        await AssertNoSecondRunAsync();

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        const string route = $"/api/projects/{Project}/deploy/quick-changes";
        var read = await client.GetFromJsonAsync<JsonElement>($"{route}/QC-1");
        Assert.Equal("check-green", read.GetProperty("state").GetString());
        Assert.Equal(1440, read.GetProperty("check").GetProperty("pictures")[0].GetProperty("width").GetInt32());
        Assert.Equal(9500, read.GetProperty("check").GetProperty("steps")[1].GetProperty("durationMs").GetInt64());
        using var picture = await client.GetAsync($"{route}/QC-1/pictures/board-1440.png");
        Assert.Equal("image/png", picture.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Picture(1440), await picture.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{route}/QC-1/pictures/result.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync($"{route}/QC-2")).StatusCode);
    }

    [Theory]
    [InlineData("exit", "The step \"pages\" of the short check failed.", "pages")]
    [InlineData("time", "The short check did not finish within 10 minutes.", "build")]
    [InlineData("files", "The short check left out the built files and the pictures and result.json.", null)]
    [InlineData("silent", QuickCheckPolicy.HostSilent, null)]
    public async Task A_run_that_does_not_pass_ends_the_quick_way_with_its_reason(string end, string reason, string? step)
    {
        PrepareWithScript();
        Gates.Register(Host, Host, runKinds: Kinds);
        var card = CardFiles();
        Checks.StartOpen();
        await UntilAsync(() => Change.Check?.RunId is { } offered && Gates.RunState(offered) == PullGateRunState.Queued);
        var claim = Gates.Claim(Host, runKinds: Kinds)!;
        switch (end)
        {
            case "exit":
                Answer(claim, new() { ExitCode = 1 }, report: FailedReport, picture: true);
                break;
            case "time":
                Answer(claim, new() { TimedOut = true, StandardOutput = "quick-check: build\ncompiling\n" });
                break;
            case "files":
                Answer(claim, new() { ExitCode = 0 });
                break;
        }
        await SettleAsync(TimeSpan.FromSeconds(1));

        AssertRed(reason, step);
        Assert.Equal(claim.RunId, Change.Check!.RunId);
        await AssertNoSecondRunAsync();
        // The normal review reads these files; the short check leaves them alone.
        Assert.Equal(card, CardFiles());
    }

    [Fact]
    public async Task Without_a_gate_host_for_ten_minutes_the_check_is_red()
    {
        PrepareWithScript();
        Checks.StartOpen();
        await UntilAsync(() => Change.State == QuickChangeStates.Checking);
        _clock.Advance(TimeSpan.FromMinutes(9));
        await Task.Delay(100);
        Assert.Equal(QuickChangeStates.Checking, Change.State);

        await SettleAsync(TimeSpan.FromSeconds(10));

        AssertRed(QuickCheckPolicy.NoGateHost, null);
        Assert.Null(Change.Check!.RunId);
        await AssertNoSecondRunAsync();
    }

    [Fact]
    public async Task A_gate_host_that_never_takes_the_run_does_not_get_it_later()
    {
        PrepareWithScript();
        Gates.Register(Host, Host, runKinds: Kinds);
        Checks.StartOpen();
        await UntilAsync(() => Change.Check?.RunId is { } offered && Gates.RunState(offered) == PullGateRunState.Queued);
        for (var minute = 0; minute < 10; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            Gates.Register(Host, Host, runKinds: Kinds);
        }
        await SettleAsync(TimeSpan.FromSeconds(1));

        AssertRed(QuickCheckPolicy.NoGateHost, null);
        await AssertNoSecondRunAsync();
    }

    [Fact]
    public async Task An_older_gate_worker_is_named_as_the_reason()
    {
        PrepareWithScript();
        Gates.Register(Host, Host);
        Checks.StartOpen();
        await UntilAsync(() => Change.Check?.RunId is { } offered && Gates.RunState(offered) == PullGateRunState.Queued);
        Assert.Null(Gates.Claim(Host));

        await SettleAsync(TimeSpan.FromSeconds(1));

        AssertRed("The gate host is too old for short checks.", null);
        await AssertNoSecondRunAsync();
    }

    [Fact]
    public async Task A_project_without_the_script_is_told_to_add_it_and_no_run_exists()
    {
        Deliver("QC-1", () => Write(Page, "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n"));
        Assert.Equal(QuickChangeStates.Prepared, Prepare("QC-1").State);
        Gates.Register(Host, Host, runKinds: Kinds);

        Checks.StartOpen();
        await Checks.WhenIdleAsync();

        AssertRed("This project has no short check yet. Add scripts/quick-check.sh.", null);
        Assert.Null(Change.Check!.RunId);
        await AssertNoSecondRunAsync();
    }

    private QuickChangeRecord PrepareWithScript()
    {
        Git("checkout", "-q", "--detach", _live);
        Write(QuickCheckRuns.Script, "exit 0\n");
        var live = Commit("add the short check");
        Git("checkout", "-q", "develop");
        GoLive("stage", live);
        Deliver("QC-1", () => Write(Page, "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n"));
        var record = Prepare("QC-1");
        Assert.Equal(QuickChangeStates.Prepared, record.State);
        return record;
    }

    private string[] CardFiles() => [File.ReadAllText(Path.Combine(Folder("QC-1"), "task.json")),
        File.ReadAllText(ReviewSubjectStore.PathFor(Folder("QC-1")))];

    private RemoteGateInvocation Invocation(PullGateClaim claim) => JsonSerializer.Deserialize<RemoteGateInvocation>(
        File.ReadAllText(Gates.FileForLease(Host, claim.RunId, claim.Lease, "request.json")), RemoteBuildTestGateRunner.Json)!;

    /// <summary>The gate host uploads what the script left and reports how its process ended.</summary>
    private void Answer(PullGateClaim claim, BuildTestGateProcessEvidence script, byte[]? site = null,
        string? report = null, bool picture = false, string key = "QC-1")
    {
        void Upload(string name, byte[] content)
            => Gates.UploadArtifact(Host, claim.RunId, claim.Lease, name, new MemoryStream(content));
        if (site is not null) Upload(QuickCheckRuns.SiteFile, site);
        if (report is not null) Upload(QuickCheckRuns.ResultFile, Encoding.UTF8.GetBytes(report));
        if (picture) Upload("board-1440.png", Picture(1440));
        var commit = _factory!.Services.GetRequiredService<QuickChangeService>().Record(Project, key)!.QuickCommit;
        var bundle = Invocation(claim).BundleSha256;
        var passed = script is { ExitCode: 0, TimedOut: false };
        Gates.Complete(Host, claim.RunId, claim.Lease, new RemoteGateResponse(1, claim.RunId, bundle,
            new BuildTestGateResult(passed ? BuildTestGateVerdict.Ok : BuildTestGateVerdict.Fail, script.ExitCode, 1, "",
                "short check", false, false) { ExpectedSha = commit, TestedSha = commit, Processes = [script] }));
    }

    private static byte[] Picture(int width)
        => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8,
            0, 0, (byte)(width >> 8), (byte)width, 0, 0, 3, 0x84];

    private void AssertRed(string reason, string? step)
    {
        Assert.Equal(QuickChangeStates.CheckRed, Change.State);
        Assert.Equal(reason, Change.Reason);
        Assert.Equal(step, Change.Check!.FailedStep);
        Assert.Equal(QuickChangeStates.CheckRed, Change.States[^1].State);
    }

    /// <summary>The next rounds leave a finished check alone, and a healthy gate host gets nothing more to do.</summary>
    private async Task AssertNoSecondRunAsync()
    {
        var before = JsonSerializer.Serialize(Change);
        Checks.StartOpen();
        await Checks.WhenIdleAsync();
        Assert.Equal(before, JsonSerializer.Serialize(Change));
        Gates.Register("gate-2", "gate-2", runKinds: Kinds);
        Assert.Null(Gates.Claim("gate-2", runKinds: Kinds));
    }

    private async Task SettleAsync(TimeSpan step)
    {
        var idle = Checks.WhenIdleAsync();
        await UntilAsync(() =>
        {
            if (!idle.IsCompleted) _clock.Advance(step);
            return idle.IsCompleted;
        });
        await idle;
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!done()) await Task.Delay(10, deadline.Token);
    }
}
