using AgentStudio.Shared;

namespace AgentRunner.RunTargets;

/// <summary>Builds a reviewed checkout without mounting host credentials into the build commands.</summary>
internal sealed class RunTargetPreviewBuilder(string buildImage, string staticImage,
    Func<string, IReadOnlyList<string>, string?, CancellationToken, Task<ProcessResult>>? execute = null)
{
    // The host can select a different pinned toolchain for projects needing other SDKs.
    public const string DefaultBuildImage =
        "node:22.23.1-bookworm-slim@sha256:6c74791e557ce11fc957704f6d4fe134a7bc8d6f5ca4403205b2966bd488f6b3";
    public const int ScreenshotWidth = 1400;

    public async Task BuildAsync(PreviewRunZoneJob job, string key, string directory, CancellationToken ct)
    {
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        await RequiredAsync("git", ["init", "--quiet"], source, ct);
        await RequiredAsync("git", ["fetch", "--quiet", "--no-tags", "--depth=1", "--", job.SourceRepository, job.SourceRef], source, ct);
        var fetched = await RequiredAsync("git", ["rev-parse", "FETCH_HEAD^{commit}"], source, ct);
        if (!string.Equals(fetched.StdOut.Trim(), job.SourceCommit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Preview ref did not resolve to the reviewed commit.");
        await RequiredAsync("git", ["checkout", "--quiet", "--detach", job.SourceCommit], source, ct);

        if (job.BuildCommands.Count > 0)
        {
            var uid = (await RequiredAsync("id", ["-u"], null, ct)).StdOut.Trim();
            var gid = (await RequiredAsync("id", ["-g"], null, ct)).StdOut.Trim();
            await RequiredAsync("docker", ["run", "--rm", "--name", BuildContainer(key),
                "--cpus", "2", "--memory", "2g", "--memory-swap", "2g", "--pids-limit", "512",
                "--security-opt", "no-new-privileges:true", "--cap-drop", "ALL",
                "--user", $"{uid}:{gid}", "--env", "HOME=/tmp", "--mount", $"type=bind,source={source},target=/src",
                "--workdir", "/src", buildImage, "sh", "-ec", string.Join('\n', job.BuildCommands)], null, ct);
        }

        if (job.Template == "static")
        {
            var artifact = ResolveSourcePath(source, job.ArtifactPath ?? "dist");
            if (!Directory.Exists(artifact)) throw new InvalidDataException("Preview static artifact directory is missing.");
            var dockerfile = Path.Combine(directory, "Static.Dockerfile");
            // A separate generated Dockerfile keeps the static server independent of the project's build scripts.
            File.WriteAllText(dockerfile, $"FROM {staticImage}\nCOPY . /site/\nCMD [\"caddy\",\"file-server\",\"--root\",\"/site\",\"--listen\",\":80\"]\n");
            await RequiredAsync("docker", ["build", "--file", dockerfile, "--tag", Image(key), artifact], null, ct);
        }
        else
        {
            var dockerfile = ResolveSourcePath(source, job.Dockerfile ?? "Dockerfile");
            if (!File.Exists(dockerfile)) throw new InvalidDataException("Preview Dockerfile is missing.");
            await RequiredAsync("docker", ["build", "--file", dockerfile, "--tag", Image(key), source], null, ct);
        }
    }

    public async Task<byte[]?> CaptureAsync(string address, string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, "preview.png");
        try
        {
            var result = await ExecuteAsync("playwright", ["screenshot", "--browser", "chromium",
                "--viewport-size", $"{ScreenshotWidth},1000", address, path], null, ct, TimeSpan.FromMinutes(1));
            if (!result.Success || !File.Exists(path) || new FileInfo(path).Length > 2_000_000) return null;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return ImageHeaderReader.Read(bytes) is { Format: "png", Width: ScreenshotWidth, Height: 1000 } ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public static string BuildContainer(string key) => key + "-build";
    public static string Image(string key) => key + ":preview";

    private static string ResolveSourcePath(string source, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(part => part == ".."))
            throw new InvalidDataException("Preview build path must be relative to the checkout.");
        var path = source;
        foreach (var part in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, part);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Preview build path must not traverse a symbolic link.");
        }
        return path;
    }

    private async Task<ProcessResult> RequiredAsync(string executable, IReadOnlyList<string> args, string? directory, CancellationToken ct)
    {
        var result = await ExecuteAsync(executable, args, directory, ct, TimeSpan.FromMinutes(15));
        if (!result.Success) throw new InvalidOperationException($"Preview {executable} command failed (exit {result.ExitCode}).");
        return result;
    }

    private async Task<ProcessResult> ExecuteAsync(string executable, IReadOnlyList<string> args, string? directory,
        CancellationToken ct, TimeSpan timeout)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        return execute is null
            ? await ProcessRunner.RunAsync(executable, args, workingDirectory: directory, ct: limit.Token)
            : await execute(executable, args, directory, limit.Token);
    }
}
