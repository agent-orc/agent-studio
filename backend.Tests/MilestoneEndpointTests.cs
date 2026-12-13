using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5024: the milestone API as the Chronicler (AGT-5025) and the Progress
/// view (AGT-5026) call it. Propose, confirm and list through the host; the
/// confirmation's decision record is readable through the decision record API.
/// </summary>
public sealed class MilestoneEndpointTests(MilestoneEndpointTests.Host host) : IClassFixture<MilestoneEndpointTests.Host>
{
    private const string Project = "milestone-demo";

    public sealed class Host() : BoardTestHost("atp-milestones-http-", Project)
    {
        public string Repo => Path.Combine(Root, "repo");

        protected override IEnumerable<KeyValuePair<string, string?>> Settings() =>
            [new("WatchPaths:0:RepositoryPath", Repo)];
    }

    // MachineBound: the propose request resolves the commit in a real fixture repository.
    [Fact, Trait("Category", "MachineBound")]
    public async Task A_milestone_is_proposed_confirmed_with_a_decision_record_and_listed_newest_first()
    {
        var commit = Commit(host.Repo);
        using var client = host.CreateClient();
        // The local operator session the Studio shell sends with every write.
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var route = $"/api/projects/{Project}/milestones";

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/projects/no-such-project/milestones")).StatusCode);
        Assert.Empty(await client.GetFromJsonAsync<JsonElement[]>(route) ?? []);

        var invalid = await client.PostAsJsonAsync(route, new { name = "x", sourceKind = "wish", sourceRef = "1", commit, proposedBy = "chronicler" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var proposed = await client.PostAsJsonAsync(route, new
        {
            name = "Release 1.0", sourceKind = "release", sourceRef = "1.0.0", commit = commit[..12],
            story = "The board ships.", proposedBy = "chronicler",
        });
        Assert.Equal(HttpStatusCode.Created, proposed.StatusCode);
        var milestone = await proposed.Content.ReadFromJsonAsync<JsonElement>();
        var id = milestone.GetProperty("id").GetString()!;
        Assert.Equal("proposed", milestone.GetProperty("state").GetString());
        Assert.Equal(commit, milestone.GetProperty("commit").GetString());
        Assert.Equal("first-milestone", milestone.GetProperty("codeChange").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, milestone.GetProperty("decisionRecordKey").ValueKind);

        var confirmed = await client.PostAsJsonAsync($"{route}/{id}/confirm", new { reason = "The first release is out." });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var decided = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("confirmed", decided.GetProperty("state").GetString());
        var key = decided.GetProperty("decisionRecordKey").GetString()!;
        Assert.StartsWith("DEC-", key);
        Assert.NotEqual(JsonValueKind.Null, decided.GetProperty("decidedAt").ValueKind);

        var record = await client.GetFromJsonAsync<JsonElement>($"/api/decision-records/{key}");
        Assert.Equal("confirm", record.GetProperty("choice").GetString());

        var again = await client.PostAsJsonAsync($"{route}/{id}/reject", new { reason = "Changed my mind." });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var second = await client.PostAsJsonAsync(route, new
        {
            name = "Goal reached", sourceKind = "goal", sourceRef = "G-7", commit, proposedBy = "chronicler",
        });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var compared = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("compared", compared.GetProperty("codeChange").GetProperty("state").GetString());
        Assert.Equal(0, compared.GetProperty("codeChange").GetProperty("areas").GetArrayLength());

        var list = await client.GetFromJsonAsync<JsonElement[]>(route);
        Assert.Equal(["MS-2", "MS-1"], list!.Select(entry => entry.GetProperty("id").GetString()));
        Assert.Equal(key, list[1].GetProperty("decisionRecordKey").GetString());
        Assert.Equal(JsonValueKind.Array, list[0].GetProperty("uiChange").ValueKind);
    }

    private static string Commit(string repo)
    {
        if (Directory.Exists(Path.Combine(repo, ".git"))) return Git(repo, "rev-parse", "HEAD");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "index.md"), "index\n");
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "first");
        return Git(repo, "rev-parse", "HEAD");
    }

    private static string Git(string repo, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-c", "user.name=Fixture", "-c", "user.email=fixture@example.com",
                     "-c", "commit.gpgsign=false" }.Concat(arguments))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {error}");
        return output.Trim();
    }
}
