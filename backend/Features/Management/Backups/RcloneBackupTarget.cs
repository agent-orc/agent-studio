using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using AgentStudio.CliHosting.Security;

namespace AgentStudio.Management;

internal sealed class RcloneBackupTarget : IBackupTarget
{
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromHours(2);
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromMinutes(2);
    private const string ChecksumSuffix = ".sha256";

    private readonly string[] _remotes;
    private readonly string? _configFile;
    private readonly int _keepDays;
    private readonly int _keepWeeks;
    private readonly IBackupProcessRunner _processes;
    private readonly TimeProvider _clock;

    public RcloneBackupTarget(BackupTargetOptions options, IBackupProcessRunner processes, TimeProvider clock)
    {
        _remotes = (options.RcloneRemotes ?? "").Split(',', StringSplitOptions.TrimEntries)
            .Select(remote => remote.TrimEnd('/')).Distinct(StringComparer.Ordinal).ToArray();
        if (_remotes.Any(remote => !IsNamedRemote(remote)))
            throw new BackupException("backup-target-invalid",
                "STUDIO_BACKUP_RCLONE_REMOTES must contain comma-separated named remotes such as gdrive:Backups/agent-studio.");
        if (options.RcloneKeepDays < 1 || options.RcloneKeepWeeks < 1)
            throw new BackupException("backup-target-invalid", "rclone retention days and weeks must be positive.");

        _configFile = options.RcloneConfigFile;
        _keepDays = options.RcloneKeepDays;
        _keepWeeks = options.RcloneKeepWeeks;
        _processes = processes;
        _clock = clock;
    }

    public string Kind => "rclone";
    public string Description => string.Join(", ", _remotes);

    private static bool IsNamedRemote(string remote)
    {
        var colon = remote.IndexOf(':');
        return colon > 0 && char.IsAsciiLetterOrDigit(remote[0])
            && remote[..colon].All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')
            && !remote[(colon + 1)..].Any(char.IsControl)
            && !remote[(colon + 1)..].Split('/').Any(part => part is "." or "..");
    }

    public Task UploadAsync(string localPath, string remoteName, CancellationToken cancellationToken)
    {
        BackupTargets.ValidateRemoteName(remoteName);
        return ForEachRemoteAsync(async remote =>
        {
            var destination = RemoteFile(remote, remoteName);
            await CopyPartialAsync(localPath, destination, cancellationToken).ConfigureAwait(false);
            await PublishAsync(destination, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task UploadArchiveAsync(string archivePath, string checksumPath, string remoteName,
        CancellationToken cancellationToken)
    {
        BackupTargets.ValidateRemoteName(remoteName);
        return ForEachRemoteAsync(async remote =>
        {
            var archive = RemoteFile(remote, remoteName);
            var checksum = archive + ChecksumSuffix;
            await CopyPartialAsync(archivePath, archive, cancellationToken).ConfigureAwait(false);
            await CopyPartialAsync(checksumPath, checksum, cancellationToken).ConfigureAwait(false);
            // The final archive becomes visible once its checksum is in place.
            await PublishAsync(checksum, cancellationToken).ConfigureAwait(false);
            await PublishAsync(archive, cancellationToken).ConfigureAwait(false);
            await RetainAsync(remote, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    private async Task ForEachRemoteAsync(Func<string, Task> operation, CancellationToken cancellationToken)
    {
        ValidateConfig();
        var failures = new List<string>();
        foreach (var remote in _remotes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await operation(remote).ConfigureAwait(false); }
            catch (BackupException ex) { failures.Add($"{remote}: {ex.Message}"); }
        }

        if (failures.Count > 0)
            throw new BackupException("backup-target-upload-failed",
                $"rclone failed on {failures.Count} of {_remotes.Length} remotes. {string.Join(" ", failures)}");
    }

    public IReadOnlyList<BackupTargetFile> ListArchives()
    {
        ValidateConfig();
        using var deadline = new CancellationTokenSource(StudioBackupService.ListTimeout - TimeSpan.FromSeconds(1));
        try { return ListArchivesAsync(deadline.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            throw new BackupException("backup-target-unreachable", "rclone could not list every remote within the panel timeout.");
        }
    }

    private async Task<IReadOnlyList<BackupTargetFile>> ListArchivesAsync(CancellationToken cancellationToken)
    {
        var archives = new Dictionary<string, BackupTargetFile>(StringComparer.Ordinal);
        foreach (var remote in _remotes)
        {
            var files = await ListFilesAsync(remote, cancellationToken).ConfigureAwait(false);
            foreach (var file in files.Where(file => RcloneBackupRetention.ArchiveDate(file.Name) is not null))
                archives.TryAdd(file.Name, new BackupTargetFile(file.Name, file.Size, file.ModTime));
        }
        return archives.Values.OrderByDescending(file => file.Name, StringComparer.Ordinal).ToArray();
    }

    private async Task RetainAsync(string remote, CancellationToken cancellationToken)
    {
        var files = await ListFilesAsync(remote, cancellationToken).ConfigureAwait(false);
        var expired = RcloneBackupRetention.ExpiredFiles(files.Select(file => file.Name), _clock.GetUtcNow(),
            _keepDays, _keepWeeks);
        foreach (var name in expired)
            await RunAsync("deletefile", MetadataTimeout, cancellationToken, RemoteFile(remote, name)).ConfigureAwait(false);
    }

    private async Task<RcloneFile[]> ListFilesAsync(string remote, CancellationToken cancellationToken)
    {
        var output = await RunAsync("lsjson", MetadataTimeout, cancellationToken, remote, "--files-only",
            "--include", "/" + BackupCatalog.IdPrefix + "*" + BackupCatalog.ArchiveSuffix + "{,.sha256}").ConfigureAwait(false);
        try
        {
            var files = JsonSerializer.Deserialize<RcloneFile[]>(output);
            if (files is null || files.Any(file => string.IsNullOrEmpty(file?.Name)))
                throw new JsonException("Missing archive listing or file name.");
            return files;
        }
        catch (JsonException)
        {
            throw new BackupException("backup-target-unreachable", "rclone returned an invalid archive listing.");
        }
    }

    private sealed record RcloneFile(string Name, long Size, string ModTime);

    private void ValidateConfig()
    {
        if (!File.Exists(_configFile))
            throw new BackupException("backup-target-credentials-missing",
                "The rclone config file is missing. Install backup-target/rclone.conf.");
        try
        {
            ProtectedLocalFile.RejectForeignAccess(_configFile!, _ => new BackupException("backup-target-credentials-loose",
                "The rclone config file must be accessible only to the backup service account (chmod 600)."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BackupException("backup-target-credentials-missing", "The rclone config file permissions could not be checked.");
        }
    }

    private static string RemoteFile(string remote, string name)
        => remote.EndsWith(':') ? remote + name : remote + "/" + name;

    private Task<string> CopyPartialAsync(string localPath, string destination, CancellationToken cancellationToken)
        => RunAsync("copyto", TransferTimeout, cancellationToken, localPath, destination + ".partial");

    private Task<string> PublishAsync(string destination, CancellationToken cancellationToken)
        => RunAsync("moveto", TransferTimeout, cancellationToken, destination + ".partial", destination);

    private async Task<string> RunAsync(string command, TimeSpan timeout, CancellationToken cancellationToken,
        params string[] arguments)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo("rclone")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // rclone can refresh an access token in memory with a read-only config.
        // Keep provider diagnostics and OAuth details out of the catalog and panel.
        foreach (var argument in new[] { "--config", _configFile!, "--ask-password=false", "--log-level", "EMERGENCY",
                     "--drive-use-trash=true", "--onedrive-hard-delete=false", command })
            start.ArgumentList.Add(argument);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            var (code, output) = await _processes.RunAsync(start, null, timeout, cancellationToken).ConfigureAwait(false);
            if (code != 0 && !(command == "deletefile" && code == 4))
                throw new BackupException("backup-target-upload-failed", $"rclone {command} exited with code {code}.");
            return output;
        }
        catch (Win32Exception)
        {
            throw new BackupException("backup-target-unreachable", "The rclone executable could not be started.");
        }
    }
}
