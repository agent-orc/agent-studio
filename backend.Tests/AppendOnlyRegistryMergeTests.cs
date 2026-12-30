using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Tests.Architecture;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class AppendOnlyRegistryMergeTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "registry-merge-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("drive-to-conclusion", false)]
    [InlineData("drive-to-conclusion", true)]
    [InlineData("security-overview", false)]
    [InlineData("security-overview", true)]
    [InlineData("operator-agent", false)]
    [InlineData("operator-agent", true)]
    [InlineData("global-team-members", false)]
    [InlineData("global-team-members", true)]
    public void Concurrent_entries_merge_through_the_individual_mechanical_stage(string feature, bool atStart)
    {
        var (rule, original) = Seed(feature);
        var integrationEntry = Entry(feature, "integration");
        var deliveryEntry = Entry(feature, "delivery");
        Git("switch", "-qc", "delivery");
        Write(rule.Path, InsertEntry(original, rule, deliveryEntry, atStart));
        Commit("AGT-2: add delivery entry");
        var deliverySha = Git("rev-parse", "HEAD");
        Git("switch", "-q", "develop");
        Write(rule.Path, InsertEntry(original, rule, integrationEntry, atStart));
        Commit("AGT-1: add integration entry");
        var integrationSha = Git("rev-parse", "HEAD");

        // Reproduce the original failure before exercising the fallback.
        Assert.Equal(1, RunGit("merge", "--no-ff", "--no-commit", "delivery").Code);
        Git("merge", "--abort");
        var result = Service().MergeBranchIntoIntegration(_repo, "delivery", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.True(result.ConflictsResolved, result.Error);
        Assert.Empty(result.RebasedCommits);
        Assert.Equal(integrationSha, Git("rev-parse", "HEAD^1"));
        Assert.Equal(deliverySha, Git("rev-parse", "HEAD^2"));
        var merged = File.ReadAllText(Path.Combine(_repo, rule.Path));
        Assert.Equal(InsertEntry(original, rule, integrationEntry + deliveryEntry, atStart), merged);
        Assert.Equal(string.Empty, Git("status", "--porcelain"));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("base-edit")]
    [InlineData("outside-section")]
    [InlineData("unregistered")]
    [InlineData("mixed-files")]
    public void Unsafe_or_unregistered_conflicts_leave_the_integration_tip_and_files_untouched(string kind)
    {
        var (rule, _) = Seed("operator-agent");
        var baseText = kind == "base-edit" ? "existing paragraph" : "";
        var body = $"outside\n{rule.StartMarker}\n{baseText}\n{rule.EndMarker}\n";
        Write(rule.Path, body);
        if (kind == "unregistered")
            File.Delete(Path.Combine(_repo, AppendOnlyRegistry.DirectoryPath, "operator-agent.json"));
        if (kind == "mixed-files") Write("unregistered.md", "base\n");
        Commit("base shape");
        string Changed(string side) => kind switch
        {
            "base-edit" => body.Replace("existing paragraph", side, StringComparison.Ordinal),
            "outside-section" => side + "\n" + body,
            _ => body.Replace(rule.EndMarker!, side + "\n" + rule.EndMarker, StringComparison.Ordinal),
        };
        Git("switch", "-qc", "delivery");
        Write(rule.Path, Changed("delivery"));
        if (kind == "mixed-files") Write("unregistered.md", "delivery\n");
        Commit("AGT-2: delivery");
        Git("switch", "-q", "develop");
        Write(rule.Path, Changed("integration"));
        if (kind == "mixed-files") Write("unregistered.md", "integration\n");
        Commit("AGT-1: integration");
        var before = Git("rev-parse", "HEAD");

        var result = Service().MergeBranchIntoIntegration(_repo, "delivery", "develop");

        Assert.False(result.Outcome.IsSuccessfulIntegration());
        Assert.Equal(before, Git("rev-parse", "HEAD"));
        Assert.Equal(Changed("integration"), File.ReadAllText(Path.Combine(_repo, rule.Path)));
        Assert.Equal(string.Empty, Git("status", "--porcelain"));
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("drive-to-conclusion")]
    [InlineData("security-overview")]
    [InlineData("operator-agent")]
    [InlineData("global-team-members")]
    public void Registration_has_unique_ordered_markers(string feature)
    {
        var root = CSharpSourceScanner.RepoRoot();
        var rule = JsonSerializer.Deserialize<AppendOnlyRegistry>(File.ReadAllText(
            Path.Combine(root, AppendOnlyRegistry.DirectoryPath, feature + ".json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var text = File.ReadAllText(Path.Combine(root, rule.Path));
        Assert.Equal(1, text.Split(rule.StartMarker!).Length - 1);
        Assert.Equal(1, text.Split(rule.EndMarker!).Length - 1);
        Assert.True(text.IndexOf(rule.StartMarker!, StringComparison.Ordinal)
            < text.IndexOf(rule.EndMarker!, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_registration_names_an_existing_path_and_has_exactly_one_form()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, AppendOnlyRegistry.DirectoryPath), "*.json");
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var rule = JsonSerializer.Deserialize<AppendOnlyRegistry>(File.ReadAllText(file),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.True(File.Exists(Path.Combine(root, rule.Path)), $"{file}: {rule.Path} does not exist");
            Assert.True(rule.IsValid, $"{file}: needs either both markers or a known wholeFile rule");
            Assert.True(AppendOnlyRegistry.Find(root, rule.Path) is not null, $"{file}: {rule.Path} is registered twice");
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_sorted_registration_keeps_its_declared_row_order()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, AppendOnlyRegistry.DirectoryPath), "*.json");
        var rules = AppendOnlyRegistry.Registered(files.Select(File.ReadAllText));
        var sorted = rules.Values.Where(rule => rule.Sorted is not null).ToArray();
        Assert.NotEmpty(sorted);
        foreach (var rule in sorted)
        {
            // Check each list as one side of a conflict so the real resolver reads and compares its keys.
            var lists = ReadLists(Path.Combine(root, rule.Path)).ToArray();
            Assert.NotEmpty(lists);
            foreach (var rows in lists)
            {
                Assert.NotEmpty(rows);
                var result = rule.Resolve(RowListResolutionTests.Hunk(rows, [], []));
                Assert.True(result.Resolved, result.Refusal);
            }
        }
    }

    private static IEnumerable<string[]> ReadLists(string path)
    {
        if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            yield return File.ReadLines(path)
                .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#')).ToArray();
            yield break;
        }

        // Markdown tables restart their order after each header and separator.
        var text = File.ReadAllText(path).ReplaceLineEndings("\n");
        foreach (var block in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var separator = Array.FindIndex(lines, line => line.StartsWith("| ---", StringComparison.Ordinal));
            if (separator >= 0) yield return lines[(separator + 1)..];
        }
    }

    [Theory]
    [InlineData("""{"path":"a","wholeFile":"additions"}""", true)]
    [InlineData("""{"path":"a","wholeFile":"rows"}""", true)]
    [InlineData("""{"path":"a","wholeFile":"rows","sorted":"ordinal"}""", true)]
    [InlineData("""{"path":"a","wholeFile":"rows","sorted":"ignore-case"}""", true)]
    [InlineData("""{"path":"a","startMarker":"s","endMarker":"e"}""", true)]
    [InlineData("""{"path":"a"}""", false)]
    [InlineData("""{"path":"a","startMarker":"s"}""", false)]
    [InlineData("""{"path":"a","wholeFile":"lines"}""", false)]
    [InlineData("""{"path":"a","wholeFile":true}""", false)]
    [InlineData("""{"path":"a","wholeFile":"rows","sorted":"descending"}""", false)]
    [InlineData("""{"path":"a","wholeFile":"additions","sorted":"ordinal"}""", false)]
    [InlineData("""{"path":"a","wholeFile":"rows","startMarker":"s","endMarker":"e"}""", false)]
    public void Only_one_complete_and_known_form_registers_a_file(string registration, bool registered)
        => Assert.Equal(registered, AppendOnlyRegistry.Registered([registration]).ContainsKey("a"));

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("""{"path":"list.tsv","wholeFile":"additions"}""", "a\t1\nc\t3\nb\t2\nd\t4\n")]
    [InlineData("""{"path":"list.tsv","wholeFile":"rows"}""", "a\t1\nc\t3\nb\t2\nd\t4\n")]
    [InlineData("""{"path":"list.tsv","wholeFile":"rows","sorted":"ordinal"}""", "a\t1\nb\t2\nc\t3\nd\t4\n")]
    public void Additions_to_a_registered_list_merge_with_both_deliveries_as_parents(string registration, string expected)
    {
        // One more registration has no form and one is no JSON. They register nothing and must not stop the merge.
        var (integration, delivery) = SeedList("list.tsv", "a\t1\nd\t4\n", "a\t1\nc\t3\nd\t4\n",
            "a\t1\nb\t2\nd\t4\n", registration, """{"path":"other.tsv"}""", "{ not json");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", integration, delivery);
        var result = Service().MergeBranchIntoIntegration(_repo, "delivery", "develop");

        Assert.Equal("mechanical-merge-may-resolve", check.Detail);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Equal(expected, File.ReadAllText(Path.Combine(_repo, "list.tsv")));
        Assert.Equal(integration, Git("rev-parse", "HEAD^1"));
        Assert.Equal(delivery, Git("rev-parse", "HEAD^2"));
        Assert.Equal(string.Empty, Git("status", "--porcelain"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Git_read_route_census_keeps_the_route_added_by_each_branch()
    {
        const string path = "backend.Tests/Architecture/Fixtures/git-read-route-census.tsv";
        const string ours = "/api/fixture/integration\tfree\t-\t-\t-\n";
        const string theirs = "/api/fixture/delivery\tfree\t-\t-\t-\n";
        var root = CSharpSourceScanner.RepoRoot();
        var registration = File.ReadAllText(Path.Combine(root, AppendOnlyRegistry.DirectoryPath, "git-read-route-census.json"));
        var original = File.ReadAllText(Path.Combine(root, path));
        SeedList(path, original, original + ours, original + theirs, registration);

        var result = Service().MergeBranchIntoIntegration(_repo, "delivery", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.True(result.ConflictsResolved, result.Error);
        Assert.Equal(original + ours + theirs, File.ReadAllText(Path.Combine(_repo, path)));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("""{"path":"other.tsv","wholeFile":"rows"}""")]
    [InlineData("""{"path":"list.tsv"}""")]
    [InlineData("""{"path":"list.tsv","wholeFile":"lines"}""")]
    public void The_same_additions_without_a_valid_registration_go_to_the_agent(string registration)
    {
        var (integration, delivery) = SeedList("list.tsv", "a\t1\nd\t4\n", "a\t1\nc\t3\nd\t4\n",
            "a\t1\nb\t2\nd\t4\n", registration);

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", integration, delivery);
        var result = Service().MergeBranchIntoIntegration(_repo, "delivery", "develop");

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Conflict, check.Verdict);
        AssertUntouched(result, integration);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Different_changes_of_one_row_go_to_the_agent_and_the_log_names_the_row()
    {
        var (integration, _) = SeedList("list.tsv", "x\told\n", "x\tours\n", "x\ttheirs\n",
            """{"path":"list.tsv","wholeFile":"rows"}""");
        var log = new RecordingLogger();

        var result = Service(log).MergeBranchIntoIntegration(_repo, "delivery", "develop");

        AssertUntouched(result, integration);
        Assert.Contains(log.Messages, message => message.Contains("both sides changed \"x\"", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("{\n}\n", "{\n\"a\": 1\n}\n", "{\n\"b\": 2\n}\n", false)]
    [InlineData("{\n\"z\": 0\n}\n", "{\n\"a\": 1,\n\"z\": 0\n}\n", "{\n\"b\": 2,\n\"z\": 0\n}\n", true)]
    public void Combined_json_merges_only_when_it_parses(string original, string ours, string theirs, bool merges)
    {
        var (integration, _) = SeedList("list.json", original, ours, theirs,
            """{"path":"list.json","wholeFile":"additions"}""");

        var result = Service().MergeBranchIntoIntegration(_repo, "delivery", "develop");

        if (!merges)
        {
            AssertUntouched(result, integration);
            return;
        }
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Equal("{\n\"a\": 1,\n\"b\": 2,\n\"z\": 0\n}\n", File.ReadAllText(Path.Combine(_repo, "list.json")));
    }

    private void AssertUntouched(MergeIntoIntegrationResult result, string integration)
    {
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, result.Outcome);
        Assert.Equal(integration, Git("rev-parse", "HEAD"));
        Assert.Equal(string.Empty, Git("status", "--porcelain"));
    }

    private (string Integration, string Delivery) SeedList(
        string path, string original, string integration, string delivery, params string[] registrations)
    {
        InitRepository();
        foreach (var (index, registration) in registrations.Index())
            Write($"{AppendOnlyRegistry.DirectoryPath}/{index}.json", registration);
        Write(path, original);
        Commit("base");
        Git("switch", "-qc", "delivery");
        Write(path, delivery);
        Commit("AGT-2: delivery");
        var deliverySha = Git("rev-parse", "HEAD");
        Git("switch", "-q", "develop");
        Write(path, integration);
        Commit("AGT-1: integration");
        return (Git("rev-parse", "HEAD"), deliverySha);
    }

    private void InitRepository()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "-q", "-b", "develop");
        Git("config", "user.name", "Registry fixture");
        Git("config", "user.email", "registry@example.invalid");
        Git("config", "core.autocrlf", "false");
    }

    private (AppendOnlyRegistry Rule, string Original) Seed(string feature)
    {
        InitRepository();
        var root = CSharpSourceScanner.RepoRoot();
        var registration = AppendOnlyRegistry.DirectoryPath + "/" + feature + ".json";
        Write(registration, File.ReadAllText(Path.Combine(root, registration)));
        var rule = AppendOnlyRegistry.Find(_repo, JsonSerializer.Deserialize<AppendOnlyRegistry>(
            File.ReadAllText(Path.Combine(root, registration)), new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Path)!;
        var original = File.ReadAllText(Path.Combine(root, rule.Path));
        Write(rule.Path, original);
        Commit("base");
        return (rule, original);
    }

    private static string Entry(string feature, string side) => feature switch
    {
        "drive-to-conclusion" => $"<tr id=\"fixture-{side}\"><td>{side}</td></tr>\n",
        "global-team-members" => $"      <li data-implementation-entry=\"\" data-task-key=\"fixture-{side}\">{side}</li>\n",
        _ => $"\n## Fixture {side}\n\n{side} paragraph.\n\n",
    };

    private static string InsertEntry(string original, AppendOnlyRegistry rule, string entry, bool atStart)
    {
        var marker = original.IndexOf((atStart ? rule.StartMarker : rule.EndMarker)!, StringComparison.Ordinal);
        var offset = atStart ? original.IndexOf('\n', marker) + 1 : original.LastIndexOf('\n', marker) + 1;
        return original.Insert(offset, entry);
    }

    private sealed class RecordingLogger : ILogger<GitService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private GitService Service(ILogger<GitService>? logger = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(logger ?? NullLogger<GitService>.Instance, scanner, config);
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void Commit(string message) { Git("add", "."); Git("commit", "-qm", message); }

    private (int Code, string Output, string Error) RunGit(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30_000), "Fixture Git timed out.");
        return (process.ExitCode, output.GetAwaiter().GetResult().TrimEnd('\r', '\n'), error.GetAwaiter().GetResult());
    }

    private string Git(params string[] args)
    {
        var result = RunGit(args);
        Assert.True(result.Code == 0, result.Error);
        return result.Output;
    }

    public void Dispose()
    {
        if (Directory.Exists(_repo)) Directory.Delete(_repo, recursive: true);
    }
}
