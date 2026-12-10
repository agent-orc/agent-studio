using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.TaskServer;

/// <summary>Runs a single GitHub transport command with a process-scoped installation token.</summary>
public sealed class GitHubRepositoryGit(
    string gitCommand,
    Func<GitHubRepositoryName, string, CancellationToken, Task<GitHubInstallationToken?>> issue,
    Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<WorkspaceExportGitResult>>? run = null)
{
    private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<WorkspaceExportGitResult>> _run =
        run ?? RunProcessAsync;

    public async Task<WorkspaceExportGitResult> RunAsync(
        GitHubRepositoryName repository, string access, string? checkout, TimeSpan timeout, CancellationToken ct,
        Func<string, string[]> arguments, Func<Task>? beforeTransport = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        var scratch = Directory.CreateTempSubdirectory("task-server-git-");
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(scratch.FullName, "home")).FullName;
            var workingDirectory = checkout ?? scratch.FullName;
            var url = repository.CloneUrl;
            var config = new List<(string Key, string Value)>
            {
                ("credential.helper", ""),
                ("core.askPass", ""),
                ($"http.{url}.followRedirects", "false"),
                ($"http.{url}.sslVerify", "true"),
                ($"http.{url}.extraHeader", ""),
            };

            if (checkout is not null && !await UsesExactUrlAsync(checkout, url, access, home, config, timeout, budget.Token))
                return new(-1, "", "The checkout rewrites the authorized GitHub URL.");

            if (checkout is null && access == RepositoryAccess.Write)
            {
                // Even a deletion-only push needs a local Git repository.
                workingDirectory = Path.Combine(scratch.FullName, "repository");
                var init = StartInfo(gitCommand, scratch.FullName, ["init", "--bare", "--template=", "--", workingDirectory]);
                Isolate(init, home, config);
                var initialized = await _run(init, timeout, budget.Token);
                if (initialized.Code != 0)
                    return new(-1, "", "Git could not initialize a temporary repository.");
            }

            GitHubInstallationToken? token;
            try
            {
                token = await issue(repository, access, budget.Token);
            }
            catch (Exception exception) when (exception is GitHubAppException or HttpRequestException or IOException
                                              or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
                                              or System.Text.Json.JsonException)
            {
                return new(-1, "", "The Task Server GitHub App could not issue a repository token.");
            }

            if (token is null)
                return new(-1, "", "The Task Server GitHub App has no authorization for this repository.");

            var start = StartInfo(gitCommand, workingDirectory, arguments(url));
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{GitHubAppBroker.CredentialUsername}:{token.Value}"));
            config.Add(($"http.{url}.extraHeader", $"Authorization: Basic {basic}"));
            Isolate(start, home, config);
            if (beforeTransport is not null) await beforeTransport();
            budget.Token.ThrowIfCancellationRequested();
            var result = await _run(start, timeout, budget.Token);
            var error = result.TimedOut ? "GitHub operation timed out." : result.Code == 0 ? "" : $"Git exited {result.Code}.";
            return result with { Error = error };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return new(-1, "", "GitHub operation timed out.", TimedOut: true);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new(-1, "", "Git could not start.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private async Task<bool> UsesExactUrlAsync(
        string checkout, string url, string access, string home, IReadOnlyList<(string Key, string Value)> config,
        TimeSpan timeout, CancellationToken ct)
    {
        var expand = StartInfo(gitCommand, checkout, ["ls-remote", "--get-url", "--", url]);
        Isolate(expand, home, config);
        var effective = await _run(expand, timeout, ct);
        if (effective.Code != 0 || !string.Equals(effective.Output.Trim(), url, StringComparison.Ordinal)) return false;
        if (access != RepositoryAccess.Write) return true;

        // ls-remote expands fetch URLs. Inspect pushInsteadOf rewrites separately before granting access.
        var inspect = StartInfo(gitCommand, checkout, ["config", "--null", "--get-regexp", @"^url\..*\.pushinsteadof$"]);
        Isolate(inspect, home, config);
        var rewrites = await _run(inspect, timeout, ct);
        if (rewrites.Code == 1) return true;
        return rewrites.Code == 0 && rewrites.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry[(entry.IndexOf('\n') + 1)..])
            .All(prefix => !url.StartsWith(prefix, StringComparison.Ordinal));
    }

    internal static async Task<WorkspaceExportGitResult> RunLocalAsync(
        string gitCommand, string root, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("task-server-git-");
        try
        {
            var start = StartInfo(gitCommand, root, args);
            Isolate(start, scratch.FullName, []);
            return await RunProcessAsync(start, timeout, ct);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static void Isolate(ProcessStartInfo start, string home, IReadOnlyList<(string Key, string Value)> config)
    {
        foreach (var key in start.Environment.Keys.Where(key =>
                     key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment.Remove("NETRC");
        start.Environment.Remove("SSH_AUTH_SOCK");
        start.Environment.Remove("SSH_ASKPASS");
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        start.Environment["XDG_CONFIG_HOME"] = home;
        start.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(home);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "https";
        start.Environment["GIT_CONFIG_COUNT"] = config.Count.ToString(CultureInfo.InvariantCulture);
        for (var index = 0; index < config.Count; index++)
        {
            start.Environment[$"GIT_CONFIG_KEY_{index}"] = config[index].Key;
            start.Environment[$"GIT_CONFIG_VALUE_{index}"] = config[index].Value;
        }
    }

    internal static ProcessStartInfo StartInfo(string gitCommand, string? root, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(gitCommand) ? "git" : gitCommand.Trim(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (root is not null) start.WorkingDirectory = root;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return start;
    }

    internal static async Task<WorkspaceExportGitResult> RunProcessAsync(
        ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        using var process = new Process { StartInfo = start };
        ct.ThrowIfCancellationRequested();
        if (!process.Start()) return new(-1, "", "Git did not start.");
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(timeout);
        var stdout = process.StandardOutput.ReadToEndAsync(bounded.Token);
        var stderr = process.StandardError.ReadToEndAsync(bounded.Token);
        try
        {
            await process.WaitForExitAsync(bounded.Token);
            return new(process.ExitCode, await stdout, (await stderr).Trim());
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                              or System.ComponentModel.Win32Exception or TimeoutException)
            {
                // The operation has already timed out or been canceled.
            }
            ct.ThrowIfCancellationRequested();
            return new(-1, "", "Git timed out.", TimedOut: true);
        }
    }
}
