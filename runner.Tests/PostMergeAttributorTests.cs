using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class PostMergeAttributorTests
{
    [Fact]
    public void Unittest_headers_report_class_and_method_once()
    {
        var tests = PostMergeAttributor.FailedTests(
            "ERROR: test_one (__main__.First.test_one)\r\n" +
            "FAIL: test_two (package.module.Second.test_two)\n" +
            "FAIL: test_two (package.module.Second.test_two) (value=1)\n" +
            "ERROR: unrelated message (some.context)\n");
        Assert.Equal(["First.test_one", "Second.test_two"], tests);
    }

    [Fact]
    public void Unnamed_failures_ignore_run_details_and_keep_diagnostics()
    {
        static string Fingerprint(string text) => PostMergeAttributor.Fingerprint([], "check", text);
        Assert.Equal(
            Fingerprint("2026-12-29T01:03:04Z pid=123 /tmp/tmpa1234/check.py localhost:5101 at 0x7ffc0123 in 12 ms SHA abcdef0"),
            Fingerprint("2026-12-30T12:40:09Z pid=892 /tmp/tmpb5678/check.py localhost:5102 at 0x1234abcd in 78 ms SHA 1234567"));
        Assert.Equal(Fingerprint(@"Process ID: 415 C:\Users\dev\AppData\Local\Temp\run1\check.py /tmp/tmpabcd"),
            Fingerprint(@"Process ID: 512 C:\Users\dev\AppData\Local\Temp\run2\check.py /tmp/tmpefgj"));
    }

    [Theory]
    [InlineData("PermissionError", "ValueError")]
    [InlineData("check.py", "other.py")]
    [InlineData("1234567", "1234568")]
    [InlineData("permission denied", "permission granted")]
    public void Unnamed_failures_keep_the_error_and_source_location(string original, string replacement)
    {
        const string error = "PermissionError: /tmp/tmpa1234/check.py, line 1234567: permission denied";
        Assert.NotEqual(PostMergeAttributor.Fingerprint([], "check", error),
            PostMergeAttributor.Fingerprint([], "check", error.Replace(original, replacement)));
    }

    [Fact]
    public void ReadsFailingTestsAndNarrowsTheExistingFilter()
    {
        var tests = PostMergeAttributor.FailedTests("  Failed A.One [2 ms]\n  Failed B.Two [1 ms]\n");
        Assert.Equal(["A.One", "B.Two"], tests);
        var command = PostMergeAttributor.FocusedCommand(
            "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound", tests);
        Assert.Contains("(Category!=MachineBound)&(FullyQualifiedName~A.One|FullyQualifiedName~B.Two)", command);
        Assert.Equal("task_123", PostMergeAttributor.TaskIdFromMergeMessage(
            "Integrate task_123 (abcdef012345)"));
    }

    [Fact]
    public void Known_test_reach_excludes_unrelated_changes_in_the_same_project()
    {
        var scope = new PostMergeCoveringFolders.Result("backend.Tests/RepairTests.cs",
            ["backend/Features/Pipeline/PostMerge"], false);
        Assert.True(PostMergeAttributor.TouchesFailure(["backend.Tests/RepairTests.cs"], [scope]));
        Assert.True(PostMergeAttributor.TouchesFailure(["backend/Features/Pipeline/PostMerge/Service.cs"], [scope]));
        Assert.True(PostMergeAttributor.TouchesFailure(["Directory.Build.props"], [scope]));
        Assert.True(PostMergeAttributor.TouchesFailure(["agent-taskboard.sln", "NuGet.config"], [scope]));
        Assert.False(PostMergeAttributor.TouchesFailure(["backend/Features/Tasks/Other.cs"], [scope]));
        Assert.False(PostMergeAttributor.TouchesFailure(["backend/Features/Pipeline/PostMergeOther/Service.cs"], [scope]));
        Assert.False(PostMergeAttributor.TouchesFailure(["backend/Features/Pipeline/PostMerge/Unrelated/Service.cs"], [scope]));
        Assert.True(PostMergeAttributor.TouchesFailure(["RootService.cs"], [scope with { Folders = [""] }]));
        Assert.True(PostMergeAttributor.TouchesFailure(["backend/Features/Tasks/Other.cs"],
            [scope with { Fallback = true }]));
    }

    [Fact]
    public void ActiveQuarantineRemovesOnlyItsExactTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "post-merge-quarantine-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".agent-studio"));
            // clock-independent: BlockingTests receives fixed dates below; the wall clock is never read.
            File.WriteAllText(Path.Combine(root, ".agent-studio", "test-quarantine.json"),
                """
                {"tests":[{"test":"A.One","card":"AGT-1","expiresOn":"2026-10-28"}]}
                """);
            Assert.Equal(["B.Two"], PostMergeAttributor.BlockingTests(root, ["A.One", "B.Two"],
                new DateTimeOffset(2026, 10, 27, 0, 0, 0, TimeSpan.Zero)));
            Assert.Equal(["A.One"], PostMergeAttributor.BlockingTests(root, ["A.One"],
                new DateTimeOffset(2026, 10, 29, 0, 0, 0, TimeSpan.Zero)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SuspectMapIncludesTransitiveTestProjectReferences()
    {
        var root = Path.Combine(Path.GetTempPath(), "post-merge-map-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var folder in new[] { "backend", "runner.Tests", "other" })
                Directory.CreateDirectory(Path.Combine(root, folder));
            File.WriteAllText(Path.Combine(root, "backend", "App.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(root, "other", "Other.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(root, "runner.Tests", "Runner.Tests.csproj"),
                "<Project><ItemGroup><ProjectReference Include=\"..\\backend\\App.csproj\" />"
                + "</ItemGroup></Project>");
            var definition = new ProjectExecutionDefinition(1, [], new Dictionary<string, string>(),
                new("", [], [], []),
                [new("backend-routine", "routine", 10, "dotnet test backend/App.csproj"),
                 new("runner-routine", "routine", 10, "dotnet test runner.Tests/Runner.Tests.csproj")],
                [], [], new Dictionary<string, string>(), null, null, null, null, null);
            var map = new PostMergeProjectMap(root,
                ["backend/App.csproj", "other/Other.csproj", "runner.Tests/Runner.Tests.csproj"]);
            const string failed = "dotnet test runner.Tests/Runner.Tests.csproj --no-build";
            Assert.True(map.CouldAffect(definition, ["backend/Changed.cs"], failed));
            Assert.False(map.CouldAffect(definition, ["other/Changed.cs"], failed));
            Assert.False(map.CouldAffect(definition, ["docs/guide.md", "README.md"], failed));
            Assert.False(new PostMergeProjectMap(root, []).CouldAffect(definition, ["docs/guide.html"], failed));
            Assert.True(map.CouldAffect(definition, ["Directory.Build.props"], failed));
            Assert.True(map.CouldAffect(definition, ["other/Other.csproj"], failed));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>
    /// AGT-4750: the split backend test projects take their production
    /// references from backend.Tests/Directory.Build.props.
    /// </summary>
    [Fact]
    public void SuspectMapIncludesReferencesOfDirectoryBuildFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "post-merge-map-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var folder in new[] { "backend", "other", Path.Combine("backend.Tests", "Runner") })
                Directory.CreateDirectory(Path.Combine(root, folder));
            File.WriteAllText(Path.Combine(root, "backend", "App.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(root, "other", "Other.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(root, "backend.Tests", "Directory.Build.props"),
                "<Project><ItemGroup><ProjectReference Include=\"$(MSBuildThisFileDirectory)..\\backend\\App.csproj\" />"
                + "</ItemGroup></Project>");
            File.WriteAllText(Path.Combine(root, "backend.Tests", "Runner", "Runner.Tests.csproj"), "<Project />");
            var definition = new ProjectExecutionDefinition(1, [], new Dictionary<string, string>(),
                new("", [], [], []),
                [new("backend-runner-routine", "routine", 10, "dotnet test backend.Tests/Runner/Runner.Tests.csproj")],
                [], [], new Dictionary<string, string>(), null, null, null, null, null);
            var map = new PostMergeProjectMap(root,
                ["backend/App.csproj", "other/Other.csproj", "backend.Tests/Runner/Runner.Tests.csproj"]);
            const string failed = "dotnet test backend.Tests/Runner/Runner.Tests.csproj --no-build";
            Assert.True(map.CouldAffect(definition, ["backend/Changed.cs"], failed));
            Assert.False(map.CouldAffect(definition, ["other/Changed.cs"], failed));
        }
        finally { Directory.Delete(root, true); }
    }
}
