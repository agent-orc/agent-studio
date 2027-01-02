extern alias Runner;

using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Xunit;
using RProgress = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactUploadProgress;
using RUploadClient = Runner::AgentRunner.TaskServerClient;
using RUploadLease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest;
using RUploadRequest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;

namespace AgentStudio.Tests;

public sealed partial class RemoteRunnerEndToEndTests
{
    [Fact]
    public async Task The_board_card_counts_sent_result_files_while_the_upload_runs()
    {
        SeedTask(TaskStates.Progress, TaskKey, "Result upload", "Deliver many files.", publicKey: TaskKey);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RUploadClient(http, RunnerId);
        await client.RegisterAsync("Upload runner", "service", CancellationToken.None);
        StartInProgress(factory, TaskKey);
        var lease = (await client.AcquireLeaseAsync(
            new RUploadLease(TaskKey, RunnerId, ProjectName, "host", 1, "claude", 900), CancellationToken.None)).Lease!;
        System.Net.Http.Headers.EntityTagHeaderValue? seen = null;
        Assert.Null(await ResultUploadOnBoardAsync());

        await client.UploadArtifactsAsync(Request("package", new RProgress(118, 397)), CancellationToken.None);
        Assert.Equal((120, 397), await ResultUploadOnBoardAsync());

        await client.UploadArtifactsAsync(
            Request("finalize", null) with { Artifacts = [], FinalizeResult = true }, CancellationToken.None);
        Assert.Null(await ResultUploadOnBoardAsync());

        RUploadRequest Request(string key, RProgress? progress) => new(
            TaskKey,
            [Upload("a.txt"), Upload("b.txt")],
            lease.RunnerId, lease.LeaseId, lease.FencingToken, lease.AttemptId, lease.FencingToken,
            lease.AuthorityEpoch, key, Progress: progress);

        static RunnerArtifactUpload Upload(string name)
            => new("results/" + name, Convert.ToBase64String(Encoding.UTF8.GetBytes(name)));

        async Task<(int, int)?> ResultUploadOnBoardAsync()
        {
            // A browser polls with the tag it holds; a count behind a 304 would never reach the card.
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/tasks/grouped");
            if (seen is not null) request.Headers.IfNoneMatch.Add(seen);
            using var response = await http.SendAsync(request);
            response.EnsureSuccessStatusCode();
            seen = response.Headers.ETag;
            Assert.NotNull(seen);
            using var board = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var card = Assert.Single(board.RootElement.GetProperty("progress").EnumerateArray());
            var location = card.GetProperty("executionLocation");
            Assert.Equal("remote-running", location.GetProperty("state").GetString());
            return location.TryGetProperty("resultUpload", out var upload)
                ? (upload.GetProperty("sent").GetInt32(), upload.GetProperty("total").GetInt32())
                : null;
        }
    }
}
