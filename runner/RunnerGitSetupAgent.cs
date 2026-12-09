using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Creates host-local credentials and proves repository access without returning secrets.</summary>
public sealed class RunnerGitSetupAgent(RunnerOptions options, TaskServerClient client, Action<string> log,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task PollAsync(CancellationToken shutdown)
    {
        if (options.EnrolledRepositoryIdentity || client.UsesEnrolledRepositoryIdentity) return;
        var pacer = new ClaimPollPacer("git setup", log);
        while (!shutdown.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                if (options.HostAdapter && HostRoleDrainControl.ReadRequest(options.StateDir, options.Role) is { } drain)
                {
                    if (!drain.Standby) return;
                    await Task.Delay(TimeSpan.FromSeconds(options.PollSeconds), _clock, shutdown);
                    continue;
                }
                var work = await client.ClaimGitSetupAsync(options.RunnerId, shutdown);
                delay = pacer.RecordAnswered();
                if (work is not null)
                    await ExecuteAsync(work, shutdown);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
            catch (Exception exception) { delay = pacer.RecordFailed(exception); }
            if (pacer.Stopped) return;
            try { await Task.Delay(delay, _clock, shutdown); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
        }
    }

    private async Task ExecuteAsync(RunnerGitSetupWork work, CancellationToken ct)
    {
        var root = Path.Combine(options.StateDir, "first-run-git", work.Id);
        Directory.CreateDirectory(root);
        var tokenFile = Path.Combine(root, "token");
        var keyPath = Path.Combine(root, "deploy-key");
        if (work.Action == "configure")
        {
            if (work.Method == "token" && work.Token is { } token)
            {
                try
                {
                    await WriteSecretAsync(tokenFile, token, ct);
                    await ConfigureGitAsync(work.RepositoryUrl, tokenFile, null, ct);
                    await File.WriteAllTextAsync(Path.Combine(root, "origin"), work.RepositoryUrl, ct);
                    await client.ReportGitSetupProofAsync(options.RunnerId, work.Id,
                        "configured", true, false, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    log($"git token setup failed type={exception.GetType().Name}");
                    await client.ReportGitSetupProofAsync(options.RunnerId, work.Id,
                        "configured", false, false, ct);
                }
            }
            else if (work.Method == "deploy-key")
            {
                try
                {
                    var result = await ProcessRunner.RunAsync("ssh-keygen",
                        ["-q", "-t", "ed25519", "-N", "", "-C", "agent-studio-deploy", "-f", keyPath],
                        root, ct: ct);
                    if (!result.Success) throw new InvalidOperationException("Deploy key generation failed.");
                    Protect(keyPath);
                    var publicKey = (await File.ReadAllTextAsync(keyPath + ".pub", ct)).Trim();
                    await ConfigureGitAsync(work.RepositoryUrl, null, keyPath, ct);
                    await File.WriteAllTextAsync(Path.Combine(root, "origin"), work.RepositoryUrl, ct);
                    await client.ReportGitSetupKeyAsync(options.RunnerId, work.Id, publicKey, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    log($"git deploy key setup failed type={exception.GetType().Name}");
                    await client.ReportGitSetupProofAsync(options.RunnerId, work.Id,
                        "configured", false, false, ct);
                }
            }
            return;
        }
        if (work.Action != "verify") return;
        var key = work.Method == "deploy-key" ? keyPath : null;
        var store = work.Method == "token" ? tokenFile : null;
        if (key is not null && !File.Exists(key) || store is not null && !File.Exists(store))
        {
            await client.ReportGitSetupProofAsync(options.RunnerId, work.Id, "proof", false, false, ct);
            return;
        }
        RepositoryAccessProof proof;
        try
        {
            var checker = new PlatformRepositoryGitProof(_ => key, options.StateDir,
                credentialHelperForGeneration: _ => store is null ? null
                    : Path.Combine(Path.GetDirectoryName(store)!, "git-helper.sh"));
            proof = await checker.ProveAsync(
                new RepositoryAccessBinding("workspace", work.RepositoryUrl, RequiresPush: true),
                work.Id, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            log($"git access proof failed type={exception.GetType().Name}");
            proof = new RepositoryAccessProof("workspace", work.RepositoryUrl, false, false, true, "probe-failed");
        }
        await client.ReportGitSetupProofAsync(options.RunnerId, work.Id, "proof",
            proof.FetchVerified, proof.PushVerified, ct);
    }

    internal static async Task ConfigureGitAsync(string origin, string? tokenFile,
        string? keyPath, CancellationToken ct, string? configPath = null, string? sshConfigPath = null)
    {
        if (keyPath is not null)
        {
            if (keyPath.IndexOfAny(['\'', '"', '\r', '\n']) >= 0)
                throw new ArgumentException("Key path contains an unsupported character.");
            // The key is selected by the Git operation for this exact origin. A
            // persistent insteadOf rule would also match repository name prefixes.
            return;
        }
        if (tokenFile is null) return;
        var configured = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        var config = configPath ?? (string.IsNullOrWhiteSpace(configured)
            || configured is "/dev/null" or "NUL"
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gitconfig")
            : configured);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        var lines = new List<string>();
        if (File.Exists(config)) lines.Add(await File.ReadAllTextAsync(config, ct));
        if (tokenFile.Contains('\'')) throw new ArgumentException("Credential path contains a quote.");
        var script = Path.Combine(Path.GetDirectoryName(tokenFile)!, "git-helper.sh");
        var path = new Uri(origin).AbsolutePath.TrimStart('/');
        await File.WriteAllTextAsync(script, CredentialHelperScript(tokenFile, path), ct);
        Protect(script);
        lines.Add($"[credential \"{origin}\"]\n\thelper =\n\thelper = !sh '{script.Replace('\\', '/')}'\n\tuseHttpPath = true\n");
        await File.WriteAllTextAsync(config, string.Join("\n", lines), ct);
        Protect(config);
    }

    private static string CredentialHelperScript(string tokenFile, string repositoryPath)
        => "#!/bin/sh\n"
            + "[ \"$1\" = get ] || exit 0\n"
            + "protocol= host= path=\n"
            + "while IFS= read -r line && [ -n \"$line\" ]; do\n"
            + "  case \"$line\" in protocol=*) protocol=${line#protocol=};; host=*) host=${line#host=};; path=*) path=${line#path=};; esac\n"
            + "done\n"
            + $"[ \"$protocol\" = https ] && [ \"$host\" = github.com ] && [ \"$path\" = '{repositoryPath}' ] || exit 0\n"
            + $"IFS= read -r token < '{tokenFile.Replace('\\', '/')}'\n"
            + "printf 'username=x-access-token\\npassword=%s\\n' \"$token\"\n";

    private static void Protect(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static async Task WriteSecretAsync(string path, string value, CancellationToken ct)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None))
            {
                Protect(temporary);
                await using var writer = new StreamWriter(stream);
                await writer.WriteLineAsync(value.AsMemory(), ct);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
