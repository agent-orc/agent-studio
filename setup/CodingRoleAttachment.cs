using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Setup;

internal static class CodingRoleAttachment
{
    internal const string ExecutionUser = "agent-host-coding";
    internal const string Role = "coding";
    internal const string ReceiptName = "coding-attachment.json";
    internal const string UnitName = "agent-host.service";

    /// <summary>The Linux machine ID file; AGENT_SETUP_MACHINE_ID_FILE replaces it only in test fixtures.</summary>
    internal static string MachineIdPath
        => Environment.GetEnvironmentVariable("AGENT_SETUP_MACHINE_ID_FILE") is { Length: > 0 } fixture
            ? fixture : "/etc/machine-id";

    internal static string MachineFingerprint(string machineId)
    {
        machineId = machineId.Trim();
        if (machineId.Length != 32 || !machineId.All(char.IsAsciiHexDigit) || machineId.All(ch => ch == '0'))
            throw new InvalidOperationException("The local Linux machine ID is unavailable or invalid.");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"agent-studio/coding-role:{machineId.ToLowerInvariant()}")));
    }

    internal static string ValidateTarget(JoinPayload payload, SetupOptions options, string machineId)
    {
        var host = SetupValidation.RequireSimpleName(payload.HostId!, "Physical host id");
        if (options.Role != Role || options.RunnerName is not null && options.RunnerName != host
            || options.ExecutionUser is not null || options.GitRemote is not null || options.GitPushRemote is not null
            || options.GitAccess is not null || options.GitTokenFile is not null || options.GitSshKeyFile is not null
            || options.GitUsername is not null)
            throw new InvalidOperationException("Use the approved physical host and the dedicated coding account. Authorize Git access separately.");
        var fingerprint = MachineFingerprint(machineId);
        if (payload.Attachment?.MachineFingerprint != fingerprint)
            throw new InvalidOperationException("Coding attachment targets a different Linux machine. No role was installed.");
        return fingerprint;
    }

    internal static FileStream Lock(InstallPaths paths)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Coding attachment requires Linux.");
        Directory.CreateDirectory(paths.HostConfig);
        return new FileStream(Path.Combine(paths.HostConfig, "coding-install.lock"), new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    internal static async Task InstallAsync(JoinPayload payload, SetupOptions options,
        InstallPaths paths, string release, string fingerprint, ProcessRunner processes, CancellationToken ct)
    {
        if (options.DryRun)
        {
            Console.WriteLine($"[dry-run] Attach {payload.RunnerId} to {payload.HostId} using the Linux coding service.");
            return;
        }

        using var installLock = Lock(paths);
        var receiptPath = Path.Combine(paths.HostConfig, ReceiptName);
        var home = Path.Combine(paths.HostState, "coding-home");
        var cli = options.AgentCli ?? "codex";
        Receipt? saved = null;
        if (File.Exists(receiptPath))
        {
            SetupSecrets.RequireProtected(receiptPath, "Coding attachment receipt");
            saved = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(receiptPath));
            if (saved is null || saved.EnrolmentId != payload.EnrolmentId || saved.InstallationId != payload.InstallationId
                || saved.PhysicalHostId != payload.HostId || saved.ServerUrl != payload.ServerUrl
                || saved.ReleaseVersion != payload.ReleaseVersion || saved.Cli != cli)
                throw new InvalidOperationException("A coding attachment is already recorded. Rerun its original join with the same options.");
            if (saved.Complete)
            {
                Console.WriteLine($"Coding enrolment {saved.EnrolmentId} is already installed as {payload.RunnerId}.");
                return;
            }
        }
        var user = await LookupAsync(processes, "passwd", ct);
        if (saved is null)
        {
            await RequireUnoccupiedAsync(paths, home, processes, user, ct);
            saved = new Receipt(payload.EnrolmentId!, payload.InstallationId!, payload.HostId!, payload.ServerUrl,
                payload.ReleaseVersion, cli, RandomNumberGenerator.GetHexString(64).ToLowerInvariant(), false);
            Save(receiptPath, saved);
        }

        // Keep the key durable before talking to the authority. A lost
        // response can be replayed against the same credential, including
        // after the code's first-use deadline.
        var proof = new CodingRoleAttachmentProof(saved.EnrolmentId, fingerprint, saved.ResumeKey!);
        var credential = await SetupApplication.MintRunnerCredentialAsync(payload, payload.RunnerId!, ct,
            attachment: proof);
        if (user is null)
        {
            await processes.RequireAsync("useradd", ["--system", "--user-group", "--no-create-home",
                "--home-dir", home, "--shell", "/usr/sbin/nologin", ExecutionUser], cancellationToken: ct);
            user = await LookupAsync(processes, "passwd", ct);
        }
        var group = await LookupAsync(processes, "group", ct);
        if (user is not { Length: >= 7 } || user[2] == "0" || user[5] != home
            || group is not { Length: >= 4 } || group[2] == "0" || user[3] != group[2] || group[3].Length != 0)
            throw new InvalidOperationException("The dedicated coding account or group does not match the recorded attachment.");
        await processes.RequireAsync("install", ["-d", "-m", "0700", "-o", ExecutionUser, "-g", ExecutionUser, home],
            cancellationToken: ct);
        var configuration = new HostConfiguration(payload.ServerUrl, credential, payload.ReleaseVersion,
            payload.RunnerId!, payload.RunnerId!, Role, ExecutionUser, ExecutionUser,
            home, cli, null, null, null, null, MaxParallelism: 1, HostId: payload.HostId, IsAttachment: true);
        await new NativeInstaller(paths, processes, dryRun: false).InstallAgentHostAsync(release, configuration, ct);
        Save(receiptPath, saved with { Complete = true, ResumeKey = null });
        Console.WriteLine($"Coding enrolment {saved.EnrolmentId} installed as {payload.RunnerId} on {payload.HostId}.");
    }

    private static async Task<string[]?> LookupAsync(ProcessRunner processes, string database, CancellationToken ct)
    {
        var result = await processes.RunAsync("getent", [database, ExecutionUser], printOutput: false, cancellationToken: ct);
        return result.ExitCode switch
        {
            0 => result.Output.TrimEnd().Split(':'),
            2 => null,
            _ => throw new InvalidOperationException($"Could not inspect the dedicated coding account in {database}."),
        };
    }

    private static async Task RequireUnoccupiedAsync(InstallPaths paths, string home, ProcessRunner processes,
        string[]? user, CancellationToken ct)
    {
        var occupied = new[]
        {
            home, Path.Combine(paths.HostState, "coding"), Path.Combine(paths.HostState, "coding-state"),
            Path.Combine(paths.HostOpt, "coding"), Path.Combine(paths.HostConfig, "runner.env"),
            Path.Combine(paths.HostConfig, "runner.token"), Path.Combine(paths.HostConfig, "runner.join"),
            Path.Combine(paths.Systemd, UnitName), Path.Combine(paths.Systemd, "agent-runner.service"),
            Path.Combine(paths.Systemd, UnitName + ".d"), Path.Combine(paths.Systemd, "agent-runner.service.d"),
        };
        if (user is not null || await LookupAsync(processes, "group", ct) is not null
            || occupied.Any(path => Path.Exists(path) || new FileInfo(path).LinkTarget is not null))
            throw new InvalidOperationException("Coding service paths or its account already exist. Inspect the existing installation before attaching coding.");

        if (Environment.GetEnvironmentVariable("AGENT_SETUP_SKIP_SYSTEMD") == "1") return;
        var systemctl = Environment.GetEnvironmentVariable("AGENT_SETUP_SYSTEMCTL") ?? "systemctl";
        foreach (var name in new[] { UnitName, "agent-runner.service" })
        {
            var status = await processes.RunAsync(systemctl, ["show", "--property=LoadState", "--value", name],
                printOutput: false, cancellationToken: ct);
            if (status.Output.Trim() != "not-found")
                throw new InvalidOperationException($"Cannot confirm that {name} is absent. Inspect the existing coding supervision.");
        }
    }

    private static void Save(string path, Receipt receipt)
        => SetupApplication.WriteJoinSecret(path, JsonSerializer.Serialize(receipt));

    private sealed record Receipt(string EnrolmentId, string InstallationId, string PhysicalHostId, string ServerUrl,
        string ReleaseVersion, string Cli, string? ResumeKey, bool Complete);
}
