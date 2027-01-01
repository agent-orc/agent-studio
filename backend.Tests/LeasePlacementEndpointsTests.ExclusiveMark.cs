extern alias Runner;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Xunit;

using RClient = Runner::AgentRunner.TaskServerClient;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5029: an operator marks a card to run alone in its project through
/// <c>PUT /api/tasks/{id}/exclusive</c>. The remote claim then starts nothing
/// else of the project while the marked card runs, names the exclusive reason
/// on the refused card, and the coding-capacity snapshot behind
/// <c>studio-op why</c> shows the same reason.
/// </summary>
public sealed partial class LeasePlacementEndpointsTests
{
    private const string ExclusiveReason = "Migration touches every module.";

    [Fact]
    public async Task Claim_holds_the_project_while_a_marked_card_runs_and_names_the_exclusive_reason()
    {
        SeedTask(TaskStates.Ready, "EX-ALONE-1", 1, prompt: "Edit docs/system/domains/runner.md.");
        SeedTask(TaskStates.Ready, "EX-NEXT-2", 2, prompt: "Edit tools/scripts/run.sh.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");

        using var marked = await http.PutAsJsonAsync($"/api/tasks/EX-ALONE-1/exclusive?project={ProjectName}",
            new { exclusive = true, reason = ExclusiveReason });
        Assert.Equal(HttpStatusCode.OK, marked.StatusCode);

        var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("exclusive-1"));
        Assert.Equal(RClaimStatus.Claimed, first.Status);
        Assert.Equal("EX-ALONE-1", first.JobId);

        // The disjoint card would run beside an unmarked one; the mark holds it.
        var second = await client.ClaimAsync(Claim("exclusive-2"), CancellationToken.None);
        Assert.NotEqual(RClaimStatus.Claimed, second.Status);
        var rejection = AgentStudio.Runner.RemoteDispatchRejectionStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, "EX-NEXT-2"));
        Assert.Equal(RunnerPickupWaitCodes.ParallelConflict, rejection?.Code);
        Assert.Equal("exclusive task 'EX-ALONE-1' is running", rejection?.Reason);

        // studio-op why reads the coding-capacity blocks of the waiting card.
        var capacity = await http.GetStringAsync("/api/operator/coding-capacity");
        Assert.Contains("exclusive task 'EX-ALONE-1' is running", capacity);
    }

    [Fact]
    public async Task Claim_holds_a_marked_ready_card_while_another_card_of_its_project_runs()
    {
        SeedTask(TaskStates.Ready, "EX-FIRST-1", 1, prompt: "Edit docs/system/domains/runner.md.");
        SeedTask(TaskStates.Ready, "EX-WAITS-2", 2, prompt: "Edit tools/scripts/run.sh.");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        using var marked = await http.PutAsJsonAsync($"/api/tasks/EX-WAITS-2/exclusive?project={ProjectName}",
            new { exclusive = true, reason = ExclusiveReason });
        Assert.Equal(HttpStatusCode.OK, marked.StatusCode);

        var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("exclusive-first"));
        Assert.Equal("EX-FIRST-1", first.JobId);

        var second = await client.ClaimAsync(Claim("exclusive-waits"), CancellationToken.None);
        Assert.NotEqual(RClaimStatus.Claimed, second.Status);
        var rejection = AgentStudio.Runner.RemoteDispatchRejectionStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, "EX-WAITS-2"));
        Assert.Equal(RunnerPickupWaitCodes.ParallelConflict, rejection?.Code);
        Assert.Equal("exclusive: waits for 1 running task(s) to drain", rejection?.Reason);
    }

    [Fact]
    public async Task Exclusive_route_sets_and_clears_the_mark_with_actor_reason_and_timeline_rows()
    {
        SeedTask(TaskStates.Ready, "EX-MARK-1");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);
        var folder = Path.Combine(_watchPath, TaskStates.Ready, "EX-MARK-1");

        using var set = await http.PutAsJsonAsync($"/api/tasks/EX-MARK-1/exclusive?project={ProjectName}",
            new { exclusive = true, reason = $"  {ExclusiveReason} " });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        string by;
        using (var answer = JsonDocument.Parse(await set.Content.ReadAsStringAsync()))
        {
            var mark = answer.RootElement.GetProperty("exclusive");
            Assert.Equal(ExclusiveReason, mark.GetProperty("reason").GetString());
            by = mark.GetProperty("by").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(by));
            Assert.True(answer.RootElement.GetProperty("changed").GetBoolean());
        }
        using (var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "task.json"))))
        {
            var mark = stored.RootElement.GetProperty("exclusive");
            Assert.Equal(ExclusiveReason, mark.GetProperty("reason").GetString());
            Assert.Equal(by, mark.GetProperty("by").GetString());
            Assert.NotEqual(default, mark.GetProperty("at").GetDateTime());
        }
        using (var detail = JsonDocument.Parse(await http.GetStringAsync($"/api/tasks/EX-MARK-1?project={ProjectName}")))
            Assert.Equal(ExclusiveReason, detail.RootElement.GetProperty("info").GetProperty("exclusive").GetProperty("reason").GetString());

        var setRow = Assert.Single(ExclusiveTimeline(folder));
        Assert.Equal(by, setRow.GetProperty("actor").GetString());
        Assert.Equal("true", setRow.GetProperty("details").GetProperty("exclusive").GetString());
        Assert.Equal(ExclusiveReason, setRow.GetProperty("details").GetProperty("reason").GetString());

        // The same reason again changes nothing and writes no row.
        using (var again = await http.PutAsJsonAsync($"/api/tasks/EX-MARK-1/exclusive?project={ProjectName}",
                   new { exclusive = true, reason = ExclusiveReason }))
        using (var answer = JsonDocument.Parse(await again.Content.ReadAsStringAsync()))
            Assert.False(answer.RootElement.GetProperty("changed").GetBoolean());
        Assert.Single(ExclusiveTimeline(folder));

        using var clear = await http.PutAsJsonAsync($"/api/tasks/EX-MARK-1/exclusive?project={ProjectName}",
            new { exclusive = false });
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        using (var answer = JsonDocument.Parse(await clear.Content.ReadAsStringAsync()))
        {
            Assert.Equal(JsonValueKind.Null, answer.RootElement.GetProperty("exclusive").ValueKind);
            Assert.True(answer.RootElement.GetProperty("changed").GetBoolean());
        }
        Assert.DoesNotContain("\"exclusive\"", File.ReadAllText(Path.Combine(folder, "task.json")));
        var rows = ExclusiveTimeline(folder);
        Assert.Equal(2, rows.Count);
        Assert.Equal(by, rows[1].GetProperty("actor").GetString());
        Assert.Equal("false", rows[1].GetProperty("details").GetProperty("exclusive").GetString());
        Assert.Equal(ExclusiveReason, rows[1].GetProperty("details").GetProperty("previousReason").GetString());

        using (var unmarked = await http.PutAsJsonAsync($"/api/tasks/EX-MARK-1/exclusive?project={ProjectName}",
                   new { exclusive = false }))
        using (var answer = JsonDocument.Parse(await unmarked.Content.ReadAsStringAsync()))
            Assert.False(answer.RootElement.GetProperty("changed").GetBoolean());
        Assert.Equal(2, ExclusiveTimeline(folder).Count);
    }

    [Fact]
    public async Task Exclusive_route_refuses_a_missing_flag_a_missing_reason_and_a_closed_card()
    {
        SeedTask(TaskStates.Ready, "EX-OPEN-1");
        SeedTask(TaskStates.Completed, "EX-DONE-2");
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http, platformClass: null);
        await AssignAsync(http, ProjectName);

        using var noFlag = await http.PutAsJsonAsync($"/api/tasks/EX-OPEN-1/exclusive?project={ProjectName}",
            new { reason = ExclusiveReason });
        Assert.Equal(HttpStatusCode.BadRequest, noFlag.StatusCode);
        Assert.Contains("\"exclusive-required\"", await noFlag.Content.ReadAsStringAsync());

        foreach (var reason in new string?[] { null, " ", "first line\nsecond line" })
        {
            using var refused = await http.PutAsJsonAsync($"/api/tasks/EX-OPEN-1/exclusive?project={ProjectName}",
                new { exclusive = true, reason });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("\"exclusive-reason-required\"", await refused.Content.ReadAsStringAsync());
        }

        using var closed = await http.PutAsJsonAsync($"/api/tasks/EX-DONE-2/exclusive?project={ProjectName}",
            new { exclusive = true, reason = ExclusiveReason });
        Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
        Assert.Contains("\"card-terminal\"", await closed.Content.ReadAsStringAsync());

        foreach (var (state, key) in new[] { (TaskStates.Ready, "EX-OPEN-1"), (TaskStates.Completed, "EX-DONE-2") })
        {
            var folder = Path.Combine(_watchPath, state, key);
            Assert.DoesNotContain("\"exclusive\"", File.ReadAllText(Path.Combine(folder, "task.json")));
            Assert.Empty(ExclusiveTimeline(folder));
        }
    }

    private static List<JsonElement> ExclusiveTimeline(string folder)
    {
        var path = Path.Combine(folder, "logs", "timeline.jsonl");
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(row => row.GetProperty("kind").GetString() == TimelineEventKinds.ExclusiveMarkChanged)
            .ToList();
    }
}
