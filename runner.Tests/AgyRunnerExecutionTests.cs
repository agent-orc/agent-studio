using AgentRunner;
using CodingAgentRunner.Model;
using Xunit;

namespace AgentRunner.Tests;

public sealed class AgyRunnerExecutionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_and_selection_require_a_successful_agy_version(bool installed)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temporary = new TempDirectory();
        var agy = Path.Combine(temporary.Path, "agy");
        if (installed)
            await WriteExecutableAsync(agy, """
                [ "$AGY_CLI_DISABLE_AUTO_UPDATE" = true ] && [ "$1" = --version ] || exit 91
                echo 'agy 1.5.30'
                """);
        var options = Options(temporary.Path, agy);
        var capabilities = RunnerCapabilityProbe.Advertise(options, gitPushReady: true);
        var spec = new RunSpecDto(CliType: "gemini", Model: "gemini-4-argon", ThinkingLevel: "high");
        if (installed)
        {
            var capability = Assert.Single(capabilities, item => item.Key == "cli-execution:gemini");
            Assert.Equal("1.5.30", capability.Version);
            Assert.Equal("ready", capability.Status);
            var selection = CliSelection.Resolve(options, spec);
            Assert.Equal(agy, selection.FileName);
            Assert.Equal("gemini", selection.CliType);
            Assert.Equal("high", selection.ThinkingLevel);
            File.Delete(agy);
            Assert.Equal(selection, CliSelection.Describe(options, spec));
        }
        else
        {
            Assert.DoesNotContain(capabilities, item => item.Key == "cli-execution:gemini");
            Assert.StartsWith("toolchain-unavailable", Assert.Throws<CliExecutionUnavailableException>(
                () => CliSelection.Resolve(options, spec)).Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_only_worker_uses_plan_and_effort_and_discards_changes(bool modifyCheckout)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temporary = new TempDirectory();
        var workspace = Directory.CreateDirectory(Path.Combine(temporary.Path, "checkout")).FullName;
        var worker = Directory.CreateDirectory(Path.Combine(temporary.Path, "worker")).FullName;
        Assert.True((await AgyReadOnlyCheckout.InitializeProbeAsync(workspace, default)).Success);
        await File.WriteAllTextAsync(Path.Combine(workspace, "tracked"), "original");
        Assert.True((await ProcessRunner.RunAsync("git", ["add", "tracked"], workspace)).Success);
        Assert.True((await ProcessRunner.RunAsync("git",
            ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgSign=false",
                "commit", "-qm", "add fixture"], workspace)).Success);
        var agy = Path.Combine(temporary.Path, "agy");
        await WriteExecutableAsync(agy, $$$"""
            [ "$AGY_CLI_DISABLE_AUTO_UPDATE" = true ] || exit 91
            case " $* " in *" --effort high "*) ;; *) exit 92 ;; esac
            case " $* " in *" --mode plan "*) ;; *) exit 92 ;; esac
            IFS= read -r prompt || exit 93
            printf '%s\n' "$prompt" > "$0.prompt"
            {{{(modifyCheckout ? "echo changed > tracked; git add tracked; echo data > untracked" : ":")}}}
            printf '%s\n' '{"event":"result","result":{"status":"SUCCESS","response":"[[TASK_DONE]]"}}'
            """);
        var (result, timedOut, launchFailed) = await CarWorkerExecution.RunAsync(
            new DetachedJobSpec(agy, [], workspace, "Read the checkout.", worker, 10, "gemini", "gemini-4-argon",
                "high", CliPermissionModes.ReadOnly, CliContextModes.Clean),
            worker, (_, _) => { });

        Assert.Contains("Read the checkout.", await File.ReadAllTextAsync(agy + ".prompt"));
        Assert.False(timedOut);
        Assert.False(launchFailed);
        Assert.Equal(!modifyCheckout, result.Success);
        Assert.Equal(modifyCheckout ? "read-only-violation" : null, result.RunnerFailureReason);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(workspace, "tracked")));
        Assert.False(File.Exists(Path.Combine(workspace, "untracked")));
        Assert.Empty((await ProcessRunner.RunAsync("git", ["status", "--porcelain"], workspace)).StdOut);
    }

    [Fact]
    public async Task Configured_gemini_model_probe_uses_the_read_only_worker()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temporary = new TempDirectory();
        var agy = Path.Combine(temporary.Path, "agy");
        await WriteExecutableAsync(agy, """
            [ "$AGY_CLI_DISABLE_AUTO_UPDATE" = true ] || exit 91
            if [ "$1" = --version ]; then
                echo 1.5.30
                exit 0
            fi
            case " $* " in *" --mode plan "*) ;; *) exit 92 ;; esac
            IFS= read -r prompt || exit 93
            printf '%s\n' '{"event":"result","result":{"status":"SUCCESS","response":"OK"}}'
            """);
        var options = Options(temporary.Path, agy);
        var candidates = RunnerCapabilityProbe.ModelCandidates(options,
            [("gemini", "gemini-4-argon"), ("gemini", "claude-sonnet-5")]);
        Assert.Contains(("gemini", "gemini-4-argon"), candidates);
        Assert.DoesNotContain(("gemini", "claude-sonnet-5"), candidates);
        var contexts = new ProviderAuthProbeContexts(_ => throw new InvalidOperationException(), _ => { });
        var result = await ModelAcceptanceProbeProcess.RunAsync(options, contexts, "gemini", "gemini-4-argon", default);
        Assert.True(result.Success, result.StdErr);
        Assert.Contains("SUCCESS", result.StdOut);
    }

    private static RunnerOptions Options(string directory, string agy) => new()
    {
        ServerUrl = "http://localhost", RunnerId = "runner", RunnerName = "runner",
        Hostname = "host", BackendName = "test", WorkDir = directory,
        BaseBranch = "main", AgyCliBin = agy, ModelAcceptanceProbeTimeoutSeconds = 10,
    };

    [Theory]
    [InlineData("user:[123]", false)]
    [InlineData("user:[456]", true)]
    [InlineData("UNAVAILABLE", false)]
    public void Sandbox_proof_requires_an_id_and_a_different_user_namespace(string toolOutput, bool expected)
    {
        var shellOutput = $"uid=1000(git)\n{toolOutput}";
        Assert.Equal(expected, AgySandboxProbe.HasSandboxProof(shellOutput, "user:[123]"));
    }

    private sealed class TempDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("runner-agy-test-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }

    private static async Task WriteExecutableAsync(string path, string body)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        await File.WriteAllTextAsync(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
