using System.Net;

using AgentStudio.Runner;
using AgentStudio.Tasks;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5341: the waiting reason of a Ready card comes from the runner's pickup
/// gate and per-card skips. A pickup tick changes them in memory only, so the
/// board validator has to fold them, or a conditional read keeps answering 304
/// with the old reason. Runs in its own host because it activates a runner,
/// which <see cref="BoardConditionalReadTests"/> must not see.
/// </summary>
public sealed class BoardPickupReasonReadTests(BoardConditionalReadTests.Host host)
    : IClassFixture<BoardConditionalReadTests.Host>
{
    [Fact]
    public async Task PickupSkipAndGateChange_AnswerTwoHundredUnderANewTag()
    {
        host.Reset();
        var watchPath = host.WatchPath(BoardConditionalReadTests.ProjectName);
        BoardConditionalReadTests.Seed(watchPath, "t-waiting", "Waiting task", TaskStates.Ready);
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        var runners = host.Services.GetRequiredService<TaskRunnerService>();
        Assert.True(runners.EnsureRunner(scanner.GetWatchPaths()
            .Single(entry => entry.Name == BoardConditionalReadTests.ProjectName)));
        Assert.True(runners.SetMode(BoardConditionalReadTests.ProjectName, "auto-continuous"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        await BoardConditionalReadTests.WaitForBoardQuiescenceAsync(host.Services);
        await BoardConditionalReadTests.WaitForSettledValidatorAsync(client, BoardConditionalReadTests.Grouped);
        var before = await BoardConditionalReadTests.GetAsync(client, BoardConditionalReadTests.Grouped);

        const string skipDetail = "codex 5h window exhausted until the next reset";
        Assert.True(runners.PublishPickupForTest(BoardConditionalReadTests.ProjectName, null,
            [new RunnerPickupSkip("t-waiting", RunnerPickupWaitCodes.QuotaDefer, skipDetail)]));
        var skipped = await BoardConditionalReadTests.GetAsync(client, BoardConditionalReadTests.Grouped, before.ETag);

        Assert.Equal(HttpStatusCode.OK, skipped.Status);
        Assert.NotEqual(before.ETag, skipped.ETag);
        Assert.Contains(skipDetail, skipped.Body, StringComparison.Ordinal);

        const string gateDetail = "All 1 runner slot is occupied.";
        Assert.True(runners.PublishPickupForTest(BoardConditionalReadTests.ProjectName,
            new RunnerPickupWait(RunnerPickupWaitCodes.SlotsFull, gateDetail), []));
        var gated = await BoardConditionalReadTests.GetAsync(client, BoardConditionalReadTests.Grouped, skipped.ETag);

        Assert.Equal(HttpStatusCode.OK, gated.Status);
        Assert.NotEqual(skipped.ETag, gated.ETag);
        Assert.Contains(gateDetail, gated.Body, StringComparison.Ordinal);
    }
}
