using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Git;
using AgentStudio.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskReadTests
{
    private const int CommitCount = 30;

    [Fact]
    public async Task Large_delivery_answers_below_100_KB_with_full_counts()
    {
        // 30 commits and 5,000 files: 20 commits with 167 files, 10 with 166.
        var large = Commits("large", LargeFileCount);
        Assert.Equal(5_000, large.Sum(commit => commit.Files.Length));
        var card = WriteDelivery("ALPHA-21", large);
        for (var index = 0; index < 120; index++) WriteResult(card, $"capture-{index:000}.txt", "evidence");
        var timelineLog = new TimelineLog(NullLogger<TimelineLog>.Instance);
        for (var index = 0; index < 80; index++)
            timelineLog.Append(card, new TimelineEvent { Ts = At.AddMinutes(index), Kind = "note", Summary = $"event {index}" });

        using var factory = Build();
        var known = large[0].Sha;
        factory.Services.GetRequiredService<GitFactStore>().WriteCardFacts(new GitCardFactsWrite(Project,
            [new GitCommitFact(known, known[..7], [], known, At, "Restore Author", "large 0", new Dictionary<string, string>(), [])],
            [], new Dictionary<string, IReadOnlyList<string>>(), [], [], new Dictionary<string, string>(), null), generation: 1);
        factory.Services.GetRequiredService<GitCardFactReader>().Publish(Store,
            GitPublishedFacts.Unavailable(Store, "develop") with { RepoId = Project });
        using var http = LocalClient(factory);
        using var response = await Read(http, await Occurrence(http, "ALPHA-21"), "ALPHA-21");
        var detail = await Body(response);

        var bytes = Encoding.UTF8.GetByteCount(await response.Content.ReadAsStringAsync());
        Assert.True(bytes < 100_000, $"The answer has {bytes} bytes.");

        var delivery = detail["delivery"]!;
        var totals = delivery["totals"]!;
        Assert.Equal(CommitCount, Count(totals, "commits"));
        var commits = delivery["commits"]!["value"]!.AsArray();
        Assert.Equal(CommitCount, commits.Count);
        Assert.Equal(large.Select(commit => commit.Files.Length), commits.Select(commit => Count(commit!, "fileCount")));
        Assert.Equal(50, commits.Sum(commit => commit!["commit"]!["files"]!.AsArray().Count));
        Assert.Equal(large[0].Files.Take(50), commits[0]!["commit"]!["files"]!.AsArray().Select(name => name!.GetValue<string>()));
        Assert.Equal("large 0", Value(commits[0]!["commit"]!, "message"));
        Assert.Equal("Restore Author", Value(commits[0]!, "author"));
        Assert.Contains($"/commits/{known}/files", Value(commits[0]!["files"]!, "href"));
        Assert.Equal(50, delivery["results"]!["value"]!.AsArray().Count);
        Assert.Equal(120, Count(totals, "results"));
        Assert.Equal(50, detail["evidence"]!.AsArray().Count);
        Assert.True(Count(totals, "evidence") > 120);
        var events = delivery["timeline"]!["value"]!.AsArray();
        Assert.Equal(50, events.Count);
        Assert.Equal("event 79", Value(events[^1]!, "summary"));
        Assert.True(Count(totals, "timeline") >= 80);

        using var allResponse = await http.PostAsJsonAsync(Route, new DecisionDeskQuery(
            Value(detail, "occurrenceId"), "card", "ALPHA-21", Project, Value(detail, "revision"), AllEntries: true));
        var all = await Body(allResponse);
        Assert.Equal(120, all["delivery"]!["results"]!["value"]!.AsArray().Count);
        Assert.Equal(Count(totals, "evidence"), all["evidence"]!.AsArray().Count);
        Assert.Equal(Count(totals, "timeline"), all["delivery"]!["timeline"]!["value"]!.AsArray().Count);
        Assert.Equal(50, all["delivery"]!["commits"]!["value"]!.AsArray()
            .Sum(commit => commit!["commit"]!["files"]!.AsArray().Count));

        // The shared card record still carries every name for its other readers.
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob("ALPHA-21", Store)!;
        Assert.Equal(5_000, task.Commits.Sum(commit => commit.Files.Count));
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task Git_calls_do_not_grow_with_the_number_of_files()
    {
        WriteDelivery("ALPHA-20", ImportCommits("small", _ => 1));
        WriteDelivery("ALPHA-21", ImportCommits("large", LargeFileCount));
        using var factory = Build();
        // The client copies this flag when it is created; it carries the Git tally into the request.
        factory.Server.PreserveExecutionContext = true;
        using var http = LocalClient(factory);

        var small = await GitCalls(http, "ALPHA-20");
        var large = await GitCalls(http, "ALPHA-21");

        Assert.True(small > 0, "The fixture must reach the Git-backed part of the read.");
        Assert.True(large <= small, $"{large} Git calls for 5,000 files, {small} for {CommitCount}.");
    }

    [Fact]
    public void Integration_commits_share_one_limit_across_repositories()
    {
        TaskRepositoryIntegrationStatus Repository(string name) => new()
        {
            Repository = name,
            Commits = Enumerable.Range(0, 40).Select(index => new TaskRepositoryCommitMembership { Sha = $"{name}-{index}" }).ToList(),
        };
        var status = new TaskIntegrationStatus { Repositories = [Repository("one"), Repository("two"), Repository("three")] };

        var limited = DecisionDeskLimits.Limit(status, DecisionDeskLimits.Entries)!;

        Assert.Equal([40, 10, 0], limited.Repositories.Select(repository => repository.Commits.Count));
        Assert.All(status.Repositories, repository => Assert.Equal(40, repository.Commits.Count));
        Assert.Equal(120, DecisionDeskLimits.Limit(status, DecisionDeskLimits.For(allEntries: true))!
            .Repositories.Sum(repository => repository.Commits.Count));
    }

    private static int Count(JsonNode node, string field) => node[field]!.GetValue<int>();

    private static int LargeFileCount(int commit) => commit < 20 ? 167 : 166;

    private static async Task<int> GitCalls(HttpClient http, string key)
    {
        var occurrence = await Occurrence(http, key);
        using var scope = GitProcessTelemetry.BeginRequest("decision-desk-limits", NullLogger.Instance, includeNested: true);
        using var response = await Read(http, occurrence, key);
        response.EnsureSuccessStatusCode();
        return GitProcessTelemetry.CurrentTally()!.Value.Spawns;
    }

    private string WriteDelivery(string key, IReadOnlyList<(string Sha, string Message, string[] Files)> commits)
    {
        var card = WriteCard(key, TaskStates.HumanReview, TaskModes.Coding);
        TaskJsonFile.UpdateFieldOrThrow(card, "commits", commits.Select(commit => new
        {
            sha = commit.Sha, shortSha = commit.Sha[..7], message = commit.Message,
            filesChanged = commit.Files.Length, files = commit.Files, at = At,
        }).ToArray());
        return card;
    }

    private static List<(string Sha, string Message, string[] Files)> Commits(string area, Func<int, int> count)
        => Enumerable.Range(0, CommitCount).Select(index => ((index + 1).ToString("x40"), $"{area} {index}",
            Enumerable.Range(0, count(index)).Select(file => $"backend/Features/{area}/a-long-enough-component-folder-{index:00}"
                + $"/generated-contracts/DeliveredContractFile{file:0000}.cs").ToArray())).ToList();

    /// <summary>Writes the commits as one Git import and returns them with their real SHAs.</summary>
    private List<(string Sha, string Message, string[] Files)> ImportCommits(string area, Func<int, int> count)
    {
        var commits = Commits(area, count);
        var stream = new StringBuilder();
        for (var index = 0; index < commits.Count; index++)
        {
            stream.Append($"commit refs/heads/{area}\nmark :{index + 1}\ncommitter test <test@example.invalid> {1_795_000_000 + index} +0000\n")
                .Append($"data {commits[index].Message.Length}\n{commits[index].Message}\n");
            foreach (var file in commits[index].Files) stream.Append($"M 100644 inline {file}\ndata {file.Length}\n{file}\n");
        }
        stream.Append("done\n");
        Directory.CreateDirectory(Repository);
        Git("", "init", "-q", "-b", "develop");
        var marks = Path.Combine(_root, area + ".marks");
        Git(stream.ToString(), "fast-import", "--quiet", "--done", "--export-marks=" + marks);
        var shas = File.ReadLines(marks).Select(line => line.Split(' ')).ToDictionary(row => int.Parse(row[0][1..]), row => row[1]);
        return commits.Select((commit, index) => (shas[index + 1], commit.Message, commit.Files)).ToList();
    }

    private void Git(string input, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repository, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult());
    }
}
