using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests.WorkContainers;

[Trait("Category", "MachineBound")]
[Trait("Category", "ReviewFlaky")]
public sealed class PreparedCheckoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("prepared-checkout-").FullName;

    [Fact]
    public async Task Quarantine_and_failed_concurrent_restore_preserve_live_borrower_and_seeds()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        await Git(source, "init", "-q");
        await File.WriteAllTextAsync(Path.Combine(source, "input"), "pinned content");
        await Git(source, "add", "input");
        await Git(source, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-qm", "base");
        var delivery = await Git(source, "rev-parse", "HEAD");
        await Git(source, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-qm", "continuation");
        var sha = await Git(source, "rev-parse", "HEAD");
        var seeds = Directory.CreateDirectory(Path.Combine(_root, "seeds")).FullName;
        var mirror = Directory.CreateDirectory(Path.Combine(seeds, "repo", "generations")).FullName;
        await Git(source, "clone", "-q", "--bare", "--no-local", ".", Path.Combine(mirror, "good.git"));
        var pointer = Path.Combine(seeds, "repo", "current");
        File.CreateSymbolicLink(pointer, "generations/good.git");
        foreach (var kind in new[] { "npm", "nuget", "playwright" })
        {
            var content = Directory.CreateDirectory(Path.Combine(seeds, kind, "seed", "content")).FullName;
            await File.WriteAllTextAsync(Path.Combine(content, "package"), "known good");
            await File.WriteAllTextAsync(Path.Combine(seeds, kind, "seed", "subject-sha"), sha + "\n");
        }

        // This double makes the reflink outcome independent of the test disk.
        // It accepts only the production command that forbids full-copy fallback.
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var cp = Path.Combine(bin, "cp");
        await File.WriteAllTextAsync(cp, """
            #!/bin/sh
            set -eu
            [ "$1 $2 $3" = "-R --reflink=always --" ]
            [ "${TEST_COW_UNAVAILABLE:-0}" = 0 ] || exit 1
            shift 3
            exec /bin/cp -R -- "$@"
            """);
        File.SetUnixFileMode(cp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = Path.Combine(_root, "release");
        var live = Checkout("live", """
            set -eu
            test "$(git rev-parse HEAD)" = "$AGENT_EXPECTED_SHA"
            test "$(git symbolic-ref HEAD)" = refs/heads/task/fixture
            for cache in "$npm_config_cache" "$NUGET_FALLBACK_PACKAGES" "$PLAYWRIGHT_BROWSERS_PATH"; do
              test "$(cat "$cache/package")" = 'known good'
            done
            echo live-ready
            until [ -f "$TEST_RELEASE" ]; do sleep 0.05; done
            git show HEAD:input
            test "$(cat "$npm_config_cache/package")" = 'known good'
            """, line => { if (line == "live-ready") ready.TrySetResult(); });
        try
        {
            await ready.Task.WaitAsync(stop.Token);
            // Withdraw the live generation, then advertise a commit with a missing tree.
            File.Delete(pointer);
            var broken = Path.Combine(mirror, "broken.git");
            await Git(source, "init", "--quiet", "--bare", broken);
            var looseCommit = Path.Combine("objects", sha[..2], sha[2..]);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(broken, looseCommit))!);
            File.Copy(Path.Combine(source, ".git", looseCommit), Path.Combine(broken, looseCommit));
            File.CreateSymbolicLink(pointer, "generations/broken.git");
            var failed = await Checkout("failed", """
                set -eu
                test "$(git rev-parse HEAD)" = "$AGENT_EXPECTED_SHA"
                for cache in "$npm_config_cache" "$PLAYWRIGHT_BROWSERS_PATH"; do
                  test "$(cat "$cache/package")" = 'known good'
                  echo poisoned > "$cache/package"
                done
                test "$(cat "$NUGET_FALLBACK_PACKAGES/package")" = 'known good'
                echo poisoned > "$NUGET_PACKAGES/package"
                exit 3
                """);
            Assert.Equal(3, failed.ExitCode);
            Assert.Contains("AGENT_MIRROR_REJECTED broken.git", failed.StdOut);
            Assert.Contains("AGENT_CACHE repo miss", failed.StdOut);
            File.Delete(pointer);
            foreach (var kind in new[] { "npm", "nuget", "playwright" })
                Assert.Equal("known good", await File.ReadAllTextAsync(Path.Combine(seeds, kind, "seed", "content", "package")));

            // This generation can check out the exact tree but lacks the required delivery commit.
            await Git(source, "clone", "-q", "--bare", "--depth=1", new Uri(source).AbsoluteUri,
                Path.Combine(mirror, "shallow.git"));
            File.CreateSymbolicLink(pointer, "generations/shallow.git");
            var restored = await Checkout("missing-ancestor", """
                set -eu
                test "$(git rev-parse HEAD)" = "$AGENT_EXPECTED_SHA"
                git merge-base --is-ancestor "$AGENT_DELIVERY_SHA" HEAD
                test ! -e .git/objects/info/alternates
                """);
            Assert.True(restored.Success, restored.StdOut + restored.StdErr);
            Assert.Contains("AGENT_CACHE repo miss", restored.StdOut);
            Assert.Contains("AGENT_MIRROR_REJECTED shallow.git", restored.StdOut);
            File.Delete(pointer);

            var cold = await Checkout("no-cow", """
                test ! -e "$npm_config_cache/package" &&
                test ! -e "$NUGET_PACKAGES/package" &&
                test "$(cat "$NUGET_FALLBACK_PACKAGES/package")" = 'known good' &&
                test ! -e "$PLAYWRIGHT_BROWSERS_PATH/package"
                """, noCow: true);
            Assert.True(cold.Success, cold.StdErr);
            Assert.Contains("AGENT_CACHE npm cow-unavailable", cold.StdOut);
        }
        finally
        {
            await File.WriteAllTextAsync(release, "");
            await live;
        }
        var warm = await live;
        Assert.True(warm.Success, warm.StdErr);
        Assert.Contains("pinned content", warm.StdOut);
        Assert.Contains("AGENT_CACHE repo hit", warm.StdOut);
        Assert.Contains("AGENT_CACHE playwright hit", warm.StdOut);
        Assert.Contains("AGENT_CACHE nuget hit", warm.StdOut);
        Assert.Contains("AGENT_ALLOCATED_BYTES checkout ", warm.StdOut);

        Task<ProcessResult> Checkout(string id, string command, Action<string>? log = null, bool noCow = false)
        {
            var work = Directory.CreateDirectory(Path.Combine(_root, id)).FullName;
            // Rebase the fixed mount targets into a temporary fixture.
            var script = System.Text.RegularExpressions.Regex.Replace(WorkContainerLaunchPlanner.EntryScript,
                "/work|(?<!/work)/cache", match => match.Value == "/work" ? work : seeds);
            var environment = PreparationCacheEnvironment.ContainerPaths(Path.Combine(work, "cache"))
                .ToDictionary(entry => entry.Key, entry => (string?)entry.Value, StringComparer.Ordinal);
            environment["HOME"] = Path.Combine(work, "home");
            environment["AGENT_EXPECTED_SHA"] = sha;
            environment["AGENT_REPOSITORY_SOURCE"] = source;
            environment["AGENT_DELIVERY_SHA"] = delivery;
            environment["AGENT_INTEGRATION_SHA"] = "";
            environment["AGENT_WORK_BRANCH"] = "task/fixture";
            environment["AGENT_PREPARE_PROJECT"] = "0";
            environment["TEST_RELEASE"] = release;
            environment["TEST_COW_UNAVAILABLE"] = noCow ? "1" : "0";
            environment["PATH"] = bin + ":/usr/bin:/bin";
            return ProcessRunner.RunAsync("/bin/sh", ["-c", script, "agent-work", "/bin/sh", "-c", command],
                onStdOut: log, environment: environment, ct: stop.Token);
        }
    }

    [Fact]
    public async Task Verification_uses_the_prepare_environment_and_failed_prepare_never_verifies()
    {
        if (!OperatingSystem.IsLinux()) return;
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "checkout")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(workspace, ".agent-studio")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        foreach (var cache in new[] { "npm", "nuget", "playwright" })
            Directory.CreateDirectory(Path.Combine(work, "cache", cache));
        await File.WriteAllTextAsync(Path.Combine(project, "project.yml"), """
            schemaVersion: 1
            stack: [dotnet, node, playwright]
            commands:
              prepare: .agent-studio/prepare
              build: [echo build]
              test: [echo test]
            environment:
              PREPARED_FIXTURE: test-value
              npm_config_cache: /ignored
            """);
        var script = Path.Combine(project, "prepare");
        await File.WriteAllTextAsync(script, """
            set -eu
            for cache in "$npm_config_cache" "$NUGET_PACKAGES" "$PLAYWRIGHT_BROWSERS_PATH"; do
              printf '%s' "$PREPARED_FIXTURE" > "$cache/prepared"
            done
            """);
        string[] verify = ["/bin/sh", "-ec", """
            for cache in "$npm_config_cache" "$NUGET_PACKAGES" "$PLAYWRIGHT_BROWSERS_PATH"; do
              test "$(cat "$cache/prepared")" = "$PREPARED_FIXTURE"
            done
            echo verified
            """];
        using var output = new StringWriter();
        using var error = new StringWriter();
        var result = await WorkContainerCommand.PrepareAndRunAsync(verify, workspace, work, output, error, default);
        Assert.True(result == 0, error.ToString());
        Assert.Contains("verified", output.ToString());
        Assert.Contains("AGENT_ALLOCATED_BYTES dependency-cache ", output.ToString());
        Assert.True(File.Exists(Path.Combine(work, ProjectPreparationPaths.ManifestFileName)));

        output.GetStringBuilder().Clear();
        Assert.Equal(88, await WorkContainerCommand.PrepareAndRunAsync(
            ["/bin/sh", "-c", "exit 88"], workspace, work, output, error, default));
        Assert.Contains("AGENT_PHASE first-command", output.ToString());
        Assert.Contains("AGENT_PHASE exit 88", output.ToString());

        await File.WriteAllTextAsync(script, "exit 3\n");
        output.GetStringBuilder().Clear();
        Assert.Equal(WorkContainerLaunchPlanner.PreparationFailedExitCode,
            await WorkContainerCommand.PrepareAndRunAsync(verify, workspace, work, output, error, default));
        Assert.DoesNotContain("AGENT_PHASE first-command", output.ToString());
    }

    private static async Task<string> Git(string path, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, path);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut.Trim();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
