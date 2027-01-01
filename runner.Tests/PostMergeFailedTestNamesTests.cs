using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5721: a failed test keeps its name when its console lines left the output budget.</summary>
[Collection(HostProcessReapCollection.Name)]
public sealed class PostMergeFailedTestNamesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-names-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// A stand-in for dotnet: the full command names its failure first, prints more than the output
    /// budget afterwards and writes a TRX report. A focused repeat passes.
    /// </summary>
    private const string FakeDotnet = """
        #!/bin/sh
        printf '%s\n' "$*" >> "$PWD/dotnet-calls"
        case "$*" in *FullyQualifiedName~Product.Tests.Early.Breaks*) exit 0 ;; esac
        while [ $# -gt 0 ]; do
          case "$1" in
            trx*) prefix=${1#*LogFilePrefix=} ;;
            --results-directory) results=$2 ;;
          esac
          shift
        done
        echo '  Failed Product.Tests.Early.Breaks [1 ms]'
        echo '  Error Message:'
        echo '   Assert.True() Failure'
        head -c 3000000 /dev/zero | tr '\0' 'x' | fold -w 200
        echo
        echo '[xUnit.net 00:00:01.00]     Product.Tests.Early.Breaks [FAIL]' >&2
        echo 'Test Run Failed.' >&2
        cp .agent-studio/report.trx "$results/${prefix}_net10.0.trx"
        exit 1
        """;

    [Theory]
    [InlineData("Product.Tests.Early.Breaks", "")]
    [InlineData("Product.Tests.Early.Breaks(value: &quot;a.b (c)&quot;)", "")]
    [InlineData("Product.Tests.Early.Breaks", " --filter \"(Category=Routine|Category=Guard)&Category!=MachineBound\"")]
    public async Task An_early_failure_whose_console_lines_were_dropped_is_repeated_alone(string reportedName, string filter)
    {
        var command = "env PATH=\"$PWD/.agent-studio:$PATH\" dotnet test product.csproj --no-build" + filter;
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        var checkout = Path.Combine(_root, "checkout");
        Directory.CreateDirectory(Path.Combine(seed, ".agent-studio"));
        await Git(_root, "init", "--quiet", "--bare", origin);
        await Git(_root, "init", "--quiet", "-b", "develop", seed);
        await Git(seed, "config", "user.name", "Test");
        await Git(seed, "config", "user.email", "test@example.invalid");
        File.WriteAllText(Path.Combine(seed, ".agent-studio", "project.yml"), $$"""
            schemaVersion: 1
            stack: [custom]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
                - "true"
              test:
                - '{{command}}'
              lint:
            testSuites:
              - id: routine
                category: routine
                expectedDurationSeconds: 5
                command: '{{command}}'
            cachePaths:
            capabilities: [git]
            """);
        ExecutableScript.Write(Path.Combine(seed, ".agent-studio", "prepare"), "#!/bin/sh\n");
        ExecutableScript.Write(Path.Combine(seed, ".agent-studio", "dotnet"), FakeDotnet + "\n");
        File.WriteAllText(Path.Combine(seed, ".agent-studio", "report.trx"), $"""
            <TestRun><Results>
              <UnitTestResult testId="1" testName="Product.Tests.Late.Works" outcome="Passed" />
              <UnitTestResult testId="2" testName="{reportedName}" outcome="Failed"><Output><ErrorInfo><Message>Assert.True() Failure</Message></ErrorInfo></Output></UnitTestResult>
            </Results><TestDefinitions>
              <UnitTest id="1"><TestMethod className="Product.Tests.Late" name="Works" /></UnitTest>
              <UnitTest id="2"><TestMethod className="Product.Tests.Early" name="Breaks" /></UnitTest>
            </TestDefinitions></TestRun>
            """);
        await Git(seed, "add", ".");
        await Git(seed, "commit", "--quiet", "-m", "first");
        await Git(seed, "push", "--quiet", origin, "develop");
        await Git(_root, "clone", "--quiet", "--branch", "develop", origin, checkout);

        PostMergeRunRecord? last = null;
        using var http = new HttpClient(new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/runs", StringComparison.Ordinal))
                last = await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(PostMergeProjectState.Empty("PROJ-002")) };
        })) { BaseAddress = new Uri("http://test/") };
        var output = new StringWriter();
        var exit = await new PostMergeRunCommand(new("Agent Studio", checkout, "http://test/", "develop", "origin",
                "unused", "nightly", 6, TimeSpan.Zero, 1, [], false), output, new FakeTimeProvider(new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero)), http, () => new(0.1, 0))
            .ExecuteAsync(CancellationToken.None);

        var calls = File.ReadAllLines(Path.Combine(checkout, "dotnet-calls"));
        Assert.Equal(2, calls.Length);
        Assert.DoesNotContain("FullyQualifiedName~", calls[0]);
        var expected = filter.Length == 0 ? "FullyQualifiedName~Product.Tests.Early.Breaks"
            : "((Category=Routine|Category=Guard)&Category!=MachineBound)&(FullyQualifiedName~Product.Tests.Early.Breaks)";
        Assert.Contains("--filter " + expected + " --logger", calls[1]);
        Assert.Equal(0, exit);
        Assert.Equal("green", last!.Status);
        var verdict = Assert.Single(last.Verdicts, verdict => verdict.Command == command);
        Assert.Equal(["Product.Tests.Early.Breaks"], verdict.FlakyTests);
        Assert.Equal("Assert.True() Failure", verdict.FailureMessages!["Product.Tests.Early.Breaks"]);
    }

    [Theory]
    [InlineData(" && echo done")]
    [InlineData(" | tee output")]
    [InlineData(" > output")]
    [InlineData(" ; echo done")]
    public void A_quoted_filter_does_not_allow_instrumentation_of_a_compound_command(string suffix)
    {
        var command = "dotnet test a.csproj --filter 'Category=Routine|Category=Guard'" + suffix;
        Assert.Equal(command, FullCheckInstrumentation.Instrument(command, _root, "run", new Dictionary<string, string?>()));
    }

    [Fact]
    public void Theory_cases_are_named_once_by_class_and_method()
    {
        var failures = Read("  Failed P.Outer+Inner.Case(value: 1) [1 ms]\n  Failed P.Typed.Generic<Int32>(value: 1) [1 ms]",
            Failed("P.Outer+Inner", "P.Outer+Inner.Case(value: 1)", "first"),
            Failed("P.Outer+Inner", "P.Outer+Inner.Case(value: \"a.b (c)\")", "second"),
            Failed("P.Typed", "P.Typed.Generic<Int32>(value: 1)", "typed"),
            new("P.Typed", "P.Typed.Passes", "passed", 1, null));

        Assert.Equal(["P.Outer+Inner.Case", "P.Typed.Generic"], failures.All);
        Assert.Equal("typed", failures.Messages["P.Typed.Generic"]);
        Assert.Null(failures.WholeRepeatReason);
        Assert.NotNull(PostMergeAttributor.FocusedCommand(Command, failures.All));
    }

    [Fact]
    public void A_late_summary_line_does_not_supply_the_error_of_a_dropped_failure()
    {
        var failures = Read("[xUnit.net 00:01:11.65]     P.Early.Breaks [FAIL]\nTest Run Failed.\n"
                + "  Failed P.Late.Breaks [1 ms]\n  Error Message:\n   Console error",
            Failed("P.Early", "P.Early.Breaks", "Report error"), Failed("P.Late", "P.Late.Breaks", "Report error"),
            Failed("P.Silent", "P.Silent.Breaks", null));

        Assert.Equal("Report error", failures.Messages["P.Early.Breaks"]);
        Assert.Equal("Console error", failures.Messages["P.Late.Breaks"]);
        Assert.Equal(TestFailureMessages.NotRecorded, failures.Messages["P.Silent.Breaks"]);
    }

    [Theory]
    [InlineData("missing", "the test report is missing or unreadable")]
    [InlineData("unreadable", "the test report is missing or unreadable")]
    [InlineData("green", "the test report has no failed test")]
    [InlineData("none", "the command has no .NET test report")]
    [InlineData("limit", "65 failed tests exceed the limit of 64")]
    [InlineData("limit-output", "65 failed tests exceed the limit of 64")]
    [InlineData("display-name", "a failed test without a class and method name")]
    public async Task Without_a_complete_list_of_names_the_whole_command_is_repeated_and_the_log_says_why(string report, string reason)
    {
        var directory = Directory.CreateDirectory(_root).FullName;
        if (report == "unreadable") File.WriteAllText(Path.Combine(directory, "run.trx"), "<TestRun><Results>");
        var numbers = Enumerable.Range(0, 65);
        var failures = PostMergeFailedTests.Read(Command, report switch
        {
            "limit-output" => string.Join('\n', numbers.Select(index => $"  Failed P.Many.Case{index} [1 ms]")),
            "display-name" => "  Failed Ready runs dry [1 ms]",
            _ => "Test host output",
        }, report switch
        {
            "missing" or "unreadable" or "limit-output" => FullCheckReport.Collect("a", directory, "run", false),
            "green" => FullCheckReport.Pack("a", [new("P.Early", "P.Early.Works", "passed", 1, null)]),
            "limit" => FullCheckReport.Pack("a", numbers.Select(index => Failed("P.Many", $"P.Many.Case{index}", "error"))),
            "display-name" => FullCheckReport.Pack("a", [Failed("P.Fleet", "Ready runs dry", "error")]),
            _ => null,
        });
        Assert.InRange(failures.Recorded.Count, 0, 64);
        Assert.Equal(failures.Recorded.Count, failures.Messages.Count);

        var calls = new List<string>();
        var log = new List<string>();
        var verdict = await PostMergeTestRetry.RepeatAsync(new(Command, 1, false, FailedTests: failures.Recorded), tests => tests,
            command => { calls.Add(command); return Task.FromResult((0, false, "")); },
            wholeRepeatReason: failures.WholeRepeatReason, log: log.Add);

        Assert.Equal([Command], calls);
        Assert.Equal(0, verdict.ExitCode);
        var line = Assert.Single(log);
        Assert.StartsWith("post-merge repeats the whole command: ", line);
        Assert.Contains(reason, line);
    }

    private const string Command = "dotnet test a.csproj --no-build --filter Category!=MachineBound";

    private static FullCheckCase Failed(string className, string name, string? message) => new(className, name, "failed", 1, message);

    private static PostMergeFailedTests Read(string output, params FullCheckCase[] cases)
        => PostMergeFailedTests.Read(Command, output, FullCheckReport.Pack("a", cases));

    private static async Task Git(string root, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, root, ct: CancellationToken.None);
        Assert.True(result.Success, result.StdErr);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
