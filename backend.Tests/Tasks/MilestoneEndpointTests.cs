using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5024: the milestone API as the Chronicler (AGT-5025) and the Progress
/// view (AGT-5026) call it. Propose with a category, confirm, mark seen, send a
/// course correction and list with filter, summary and days through the host;
/// the decision records are readable through the decision record API.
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
    public async Task A_milestone_is_proposed_confirmed_seen_corrected_and_listed_with_filter_summary_and_days()
    {
        var commit = Commit(host.Repo);
        using var client = host.CreateClient();
        // The local operator session the Studio shell sends with every write.
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var route = $"/api/projects/{Project}/milestones";

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/projects/no-such-project/milestones")).StatusCode);
        var empty = await client.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal(0, empty.GetProperty("milestones").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("summary").GetProperty("autonomyShare").ValueKind);
        Assert.Equal(0, empty.GetProperty("days").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + "?filter=everything")).StatusCode);

        var invalid = await client.PostAsJsonAsync(route, new { name = "x", sourceKind = "wish", sourceRef = "1", commit, proposedBy = "chronicler" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var proposed = await client.PostAsJsonAsync(route, new
        {
            name = "Release 1.0", sourceKind = "release", sourceRef = "1.0.0", commit = commit[..12],
            story = "The board ships.", proposedBy = "chronicler", category = "ui",
        });
        Assert.Equal(HttpStatusCode.Created, proposed.StatusCode);
        var milestone = await proposed.Content.ReadFromJsonAsync<JsonElement>();
        var id = milestone.GetProperty("id").GetString()!;
        Assert.Equal("proposed", milestone.GetProperty("state").GetString());
        Assert.Equal(commit, milestone.GetProperty("commit").GetString());
        Assert.Equal("first-milestone", milestone.GetProperty("codeChange").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, milestone.GetProperty("decisionRecordKey").ValueKind);
        Assert.Equal("ui", milestone.GetProperty("category").GetString());
        Assert.Equal(0, milestone.GetProperty("uiChange").GetProperty("viewsChanged").GetInt32());
        Assert.Equal(0, milestone.GetProperty("usage").GetProperty("tokens").GetInt64());

        var confirmed = await client.PostAsJsonAsync($"{route}/{id}/confirm", new
        {
            reason = "The first release is out.", decidedBy = "team-member:chief-of-staff",
            secondOpinion = new { by = "team-member:design-lead", verdict = "Agreed" },
        });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var decided = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("confirmed", decided.GetProperty("state").GetString());
        var key = decided.GetProperty("decisionRecordKey").GetString()!;
        Assert.StartsWith("DEC-", key);
        Assert.NotEqual(JsonValueKind.Null, decided.GetProperty("decidedAt").ValueKind);
        Assert.Equal("team-member", decided.GetProperty("decidedByKind").GetString());
        Assert.Equal("team-member:design-lead", decided.GetProperty("secondOpinion").GetProperty("by").GetString());
        Assert.Equal("The first release is out.", decided.GetProperty("pitch").GetString());
        Assert.Equal(key, decided.GetProperty("decisions")[0].GetProperty("key").GetString());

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

        // Seen marks the caller; a course correction stays open and writes a decision record. Neither changes the state.
        var seen = await client.PostAsync($"{route}/{id}/seen", null);
        Assert.Equal(HttpStatusCode.OK, seen.StatusCode);
        var seenBy = (await seen.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seenBy");
        Assert.Equal("human:local-default", Assert.Single(seenBy.EnumerateArray()).GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{route}/MS-9/seen", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync($"{route}/{id}/course-corrections", new { text = "" })).StatusCode);
        var corrected = await client.PostAsJsonAsync($"{route}/{id}/course-corrections", new { text = "Keep the old columns." });
        Assert.Equal(HttpStatusCode.Created, corrected.StatusCode);
        var correctedBody = await corrected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("confirmed", correctedBody.GetProperty("state").GetString());
        var correction = correctedBody.GetProperty("courseCorrections")[0];
        Assert.Equal(("open", "human:local-default"),
            (correction.GetProperty("state").GetString(), correction.GetProperty("author").GetString()));
        var correctionRecord = await client.GetFromJsonAsync<JsonElement>(
            $"/api/decision-records/{correction.GetProperty("decisionRecordKey").GetString()}");
        Assert.Equal("open", correctionRecord.GetProperty("status").GetString());
        Assert.Equal("Keep the old columns.", correctionRecord.GetProperty("reasons").GetString());

        var list = await client.GetFromJsonAsync<JsonElement>(route);
        var milestones = list.GetProperty("milestones").EnumerateArray().ToArray();
        Assert.Equal(["MS-2", "MS-1"], milestones.Select(entry => entry.GetProperty("id").GetString()));
        Assert.Equal(key, milestones[1].GetProperty("decisionRecordKey").GetString());
        Assert.Equal("other", milestones[0].GetProperty("category").GetString());
        Assert.Equal(JsonValueKind.Array, milestones[0].GetProperty("uiChange").GetProperty("views").ValueKind);
        var summary = list.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("unreadCount").GetInt32());
        Assert.Equal("MS-1", summary.GetProperty("openCourseCorrections")[0].GetProperty("milestoneId").GetString());
        Assert.Equal(1m, summary.GetProperty("autonomyShare").GetDecimal());
        Assert.Equal(JsonValueKind.Array, summary.GetProperty("codeChangeByArea").ValueKind);
        // Both were proposed just now: one UTC day, or two when the test runs across midnight.
        var days = list.GetProperty("days").EnumerateArray().ToArray();
        Assert.Equal(2, days.Sum(day => day.GetProperty("milestoneCount").GetInt32()));
        Assert.All(days, day => Assert.Matches("^\\d{4}-\\d{2}-\\d{2}$", day.GetProperty("date").GetString()));

        async Task<string?[]> Ids(string filter) => (await client.GetFromJsonAsync<JsonElement>($"{route}?filter={filter}"))
            .GetProperty("milestones").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()).ToArray();
        Assert.Equal(["MS-2"], await Ids("unread"));
        Assert.Equal(["MS-1"], await Ids("autonomous"));
        Assert.Equal(["MS-1"], await Ids("ui"));
        Assert.Empty(await Ids("ops"));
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
