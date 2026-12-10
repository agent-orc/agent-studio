using System.Text.RegularExpressions;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// Every backend Git process goes through <c>GitProcessBoundary</c> (AGT-3321,
/// Git facts S1), the one place that applies the read-request guard, registers
/// the child for the stale-lock guard and records <c>GitProcessTelemetry</c>.
/// Before it, six call sites started Git with their own <c>Process.Start</c>,
/// so their spawns were invisible to telemetry and no guard could stop them on
/// a read request.
/// </summary>
[Trait("Category", "Guard")]
public sealed partial class GitProcessBoundaryGuardTests
{
    private const string Boundary = "backend/Features/Git/GitProcessBoundary.cs";
    private const string Runner = "backend/Features/Git/GitNetworkProcessRunner.cs";

    /// <summary>
    /// Files that start a non-Git tool themselves next to a Git start. Their
    /// Git start must still pass the boundary; the reason is the review record.
    /// </summary>
    private static readonly Dictionary<string, string> OwnsProcessForOtherTools = new(StringComparer.Ordinal)
    {
        ["backend/Features/Gates/RemoteGateTransport.cs"] =
            "RemoteGateProcess streams ssh/scp and Git lines; its process start opens GitProcessBoundary.BeginIfGit.",
        ["backend/Features/Gates/BuildTestGateRunner.cs"] =
            "Starts project-defined stages with a GitProcessBoundary.BeginIfGit span. Fixed Git calls use RunAsync.",
    };

    /// <summary>Files that may call the bounded runner directly for a tool that is not Git.</summary>
    private static readonly Dictionary<string, string> RunsNonGitToolsThroughRunner = new(StringComparer.Ordinal)
    {
        [Boundary] = "The boundary itself.",
        ["backend/Features/Publishing/PublishActionService.cs"] =
            "Repository release shells use the bounded runner; Git calls use GitProcessBoundary.Run.",
    };

    [Fact]
    public void Every_backend_git_start_passes_the_boundary()
    {
        var violations = BackendSources().SelectMany(source => FindBypasses(source.File, source.Code)).ToArray();

        Assert.True(violations.Length == 0,
            "Start Git only through GitProcessBoundary.Run/RunAsync/RunBinary, or a GitProcessBoundary.BeginIfGit span "
            + "when the caller must own the process:\n  " + string.Join("\n  ", violations));
    }

    private static IEnumerable<string> FindBypasses(string file, string code)
    {
        var launches = GitLaunch().Matches(code).Count;
        if (launches == 0 || file == Runner) yield break;
        if (!code.Contains("GitProcessBoundary.", StringComparison.Ordinal))
            yield return $"{file}: {launches} Git start(s) without GitProcessBoundary";
        if (!ProcessStart().IsMatch(code)) yield break;
        if (!OwnsProcessForOtherTools.ContainsKey(file))
            yield return $"{file}: starts a process itself next to a Git start; use GitProcessBoundary.Run";
        else
        {
            foreach (var method in CSharpSourceScanner.Methods(CSharpSourceScanner.MaskCommentsAndLiterals(code)))
            {
                var body = code[method.Start..method.End];
                if (GitLaunch().IsMatch(body) && ProcessStart().IsMatch(body))
                    yield return $"{file}:{method.Line}: {method.Name} has a direct Git start; use GitProcessBoundary.Run";
            }
        }
    }

    [Fact]
    public void Only_the_boundary_runs_records_or_registers_git_children()
    {
        var violations = new List<string>();
        foreach (var (file, code) in BackendSources())
        {
            if (RunnerCall().IsMatch(code) && !RunsNonGitToolsThroughRunner.ContainsKey(file))
                violations.Add($"{file}: calls GitNetworkProcessRunner directly");
            if (code.Contains("GitChildProcessRegistry.Track(", StringComparison.Ordinal) && file != Boundary)
                violations.Add($"{file}: registers a Git child outside the boundary");
            if (code.Contains("GitProcessTelemetry.Record(", StringComparison.Ordinal) && file != Boundary)
                violations.Add($"{file}: records a Git spawn outside the boundary");
            if (code.Contains("HostGitProcessHardening.Apply(", StringComparison.Ordinal) && file != Boundary && file != Runner)
                violations.Add($"{file}: hardens a Git start outside the boundary");
            if (code.Contains("GitProcessBoundary.BeginIfGit(", StringComparison.Ordinal) && !OwnsProcessForOtherTools.ContainsKey(file))
                violations.Add($"{file}: opens a boundary span; prefer GitProcessBoundary.Run unless the caller streams output");
        }

        Assert.True(violations.Count == 0,
            "The Git process boundary owns guard, registry, budget and telemetry:\n  " + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("""new ProcessStartInfo("git")""", "Process.Start(start)")]
    [InlineData("""new ProcessStartInfo { FileName = "/usr/bin/git" }""", "Process.Start(start)")]
    [InlineData("""new ProcessStartInfo("git.exe")""", """Process.Start("git.exe", "status")""")]
    public void Guard_rejects_a_direct_git_start_even_beside_a_valid_call(string startInfo, string launch)
    {
        var source = $$"""
            private void Normal() => GitProcessBoundary.Run(new ProcessStartInfo("git"));

            private void Bypass()
            {
                var start = {{startInfo}};
                using var process = {{launch}};
            }
            """;
        var code = CSharpSourceScanner.MaskComments(source);

        Assert.NotEmpty(FindBypasses("backend/Features/Git/NewGitCommands.cs", code));
        Assert.Contains("Bypass has a direct Git start",
            Assert.Single(FindBypasses("backend/Features/Gates/BuildTestGateRunner.cs", code)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("backend/Features/Gates/RemoteGateTransport.cs", "GitProcessBoundary.BeginIfGit(start)", "Process.Start(start)")]
    [InlineData("backend/Features/Gates/BuildTestGateRunner.cs", "GitProcessBoundary.BeginIfGit(psi)", "StartStage(psi)")]
    public void Streaming_git_launches_open_a_hardened_span_before_starting(string file, string span, string launch)
    {
        var source = BackendSources().Single(source => source.File == file).Code;
        var index = source.IndexOf(launch, StringComparison.Ordinal);
        Assert.True(index >= 0);
        var method = CSharpSourceScanner.Methods(CSharpSourceScanner.MaskCommentsAndLiterals(source))
            .First(method => method.Start < index && index < method.End);
        Assert.Contains(span, source[method.Start..index], StringComparison.Ordinal);
    }

    private static IEnumerable<(string File, string Code)> BackendSources()
    {
        var root = CSharpSourceScanner.RepoRoot();
        return CSharpSourceScanner.SourceFiles(root, "backend")
            .Select(path => (CSharpSourceScanner.Relative(root, path),
                CSharpSourceScanner.MaskComments(CSharpSourceScanner.Read(path))));
    }

    // RemoteGateProcess.RunAsync("git", ...) is covered at the streaming start above.
    [GeneratedRegex("""(?:FileName\s*=|\b(?:new\s+(?:System\.Diagnostics\.)?ProcessStartInfo|Process\.Start|(?<!RemoteGateProcess\.)RunAsync)\s*\()\s*"(?:[^"\r\n]*[\\/])?git(?:\.exe)?"|Run\(\s*\w+\s*,\s*"git"\s*,""", RegexOptions.IgnoreCase)]
    private static partial Regex GitLaunch();

    [GeneratedRegex(@"\bProcess\.Start\(|\.Start\(\)|\bnew\s+Process\b(?!StartInfo)")]
    private static partial Regex ProcessStart();

    [GeneratedRegex(@"GitNetworkProcessRunner\.(Run|RunAsync|RunBinary)\(")]
    private static partial Regex RunnerCall();
}
