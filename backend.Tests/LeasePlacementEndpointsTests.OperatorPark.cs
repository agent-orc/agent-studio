extern alias Runner;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

using RClient = Runner::AgentRunner.TaskServerClient;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4782: an operator park takes a Ready card out of dispatch without
/// moving it. On 6 December 2026 the operator held AGT-4745 by moving it to
/// Backlog while its first run was live; the park replaces that move and
/// refuses a card whose run is live.
/// </summary>
public sealed partial class LeasePlacementEndpointsTests
{
    [Fact]
    public async Task Claim_skips_a_parked_ready_card_until_it_is_unparked()
    {
        SeedTask(TaskStates.Ready, "LP-PARK-1");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");

        using var parked = await http.PostAsJsonAsync($"/api/tasks/LP-PARK-1/park?project={ProjectName}",
            new { reason = "Hold until the duplicate is resolved." });
        Assert.Equal(HttpStatusCode.OK, parked.StatusCode);
        using (var answer = JsonDocument.Parse(await parked.Content.ReadAsStringAsync()))
        {
            Assert.Equal(TaskStates.Ready, answer.RootElement.GetProperty("state").GetString());
            Assert.Equal("Hold until the duplicate is resolved.",
                answer.RootElement.GetProperty("operatorPark").GetProperty("reason").GetString());
        }

        var skipped = await client.ClaimAsync(Claim("park-skipped"), CancellationToken.None);
        Assert.NotEqual(RClaimStatus.Claimed, skipped.Status);
        Assert.NotEqual(RClaimStatus.PreflightRequired, skipped.Status);
        Assert.True(File.Exists(Path.Combine(_watchPath, TaskStates.Ready, "LP-PARK-1", "task.json")), "the card keeps its lane");

        // The card, the board hold and the capacity view name the park and its reason.
        using (var detail = JsonDocument.Parse(await http.GetStringAsync($"/api/tasks/LP-PARK-1?project={ProjectName}")))
        {
            var info = detail.RootElement.GetProperty("info");
            Assert.Equal("Hold until the duplicate is resolved.", info.GetProperty("operatorPark").GetProperty("reason").GetString());
            Assert.Equal("operator-park", info.GetProperty("pickupHold").GetProperty("mechanism").GetString());
        }

        using var unparked = await http.PostAsync($"/api/tasks/LP-PARK-1/unpark?project={ProjectName}", null);
        Assert.Equal(HttpStatusCode.OK, unparked.StatusCode);
        using (var answer = JsonDocument.Parse(await unparked.Content.ReadAsStringAsync()))
            Assert.True(answer.RootElement.GetProperty("wasParked").GetBoolean());
        using (var again = await http.PostAsync($"/api/tasks/LP-PARK-1/unpark?project={ProjectName}", null))
        using (var answer = JsonDocument.Parse(await again.Content.ReadAsStringAsync()))
            Assert.False(answer.RootElement.GetProperty("wasParked").GetBoolean());

        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("park-released"));
        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Contains("LP-PARK-1", claimed.TaskKey, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Park_refuses_a_live_run_a_closed_card_and_a_missing_reason()
    {
        SeedTask(TaskStates.Ready, "LP-PARK-LIVE");
        SeedTask(TaskStates.Completed, "LP-PARK-DONE");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        var lease = await AcquireAsync(http, client, "LP-PARK-LIVE");
        Assert.True(lease.Body.Granted, lease.Body.Message);

        var reason = new { reason = "Hold while the brief is rewritten." };
        using var live = await http.PostAsJsonAsync($"/api/tasks/LP-PARK-LIVE/park?project={ProjectName}", reason);
        Assert.Equal(HttpStatusCode.Conflict, live.StatusCode);
        Assert.Contains("\"run-live\"", await live.Content.ReadAsStringAsync());

        using var closed = await http.PostAsJsonAsync($"/api/tasks/LP-PARK-DONE/park?project={ProjectName}", reason);
        Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
        Assert.Contains("\"card-terminal\"", await closed.Content.ReadAsStringAsync());

        using var blank = await http.PostAsJsonAsync($"/api/tasks/LP-PARK-DONE/park?project={ProjectName}", new { reason = " " });
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        using var twoLines = await http.PostAsJsonAsync($"/api/tasks/LP-PARK-DONE/park?project={ProjectName}",
            new { reason = "first line\nsecond line" });
        Assert.Equal(HttpStatusCode.BadRequest, twoLines.StatusCode);

        // A refused park writes nothing; the live run is untouched.
        foreach (var (state, key) in new[] { (TaskStates.Progress, "LP-PARK-LIVE"), (TaskStates.Ready, "LP-PARK-LIVE"), (TaskStates.Completed, "LP-PARK-DONE") })
        {
            var file = Path.Combine(_watchPath, state, key, "task.json");
            if (File.Exists(file)) Assert.DoesNotContain("operatorPark", File.ReadAllText(file));
        }
    }
}
