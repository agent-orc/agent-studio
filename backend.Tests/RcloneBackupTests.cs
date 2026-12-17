using System.Diagnostics;
using System.Globalization;
using AgentStudio.Management;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RcloneBackupTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2027, 1, 6, 12, 0, 0, TimeSpan.Zero);
    private const string RemoteFolder = "Backups/agent studio";
    private readonly BackupFixture _fixture = new();
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task Both_remotes_receive_the_pair_via_partial_files()
    {
        if (OperatingSystem.IsWindows()) return;
        var executable = CreateFakeRclone();
        var service = Service(executable);

        var record = await service.CreateAsync("test", default);

        Assert.Equal("uploaded", record.Upload?.State);
        AssertPair("gdrive", record);
        AssertPair("onedrive", record);
        var calls = File.ReadAllLines(Path.Combine(_fixture.Root, "calls"));
        foreach (var remote in new[] { "gdrive", "onedrive" })
        {
            var archive = $"{remote}:{RemoteFolder}/{record.FileName}";
            Assert.Equal(
                [
                    $"copyto|{_fixture.Catalog.ArchivePath(record.Id)}|{archive}.partial",
                    $"copyto|{_fixture.Catalog.ChecksumPath(record.Id)}|{archive}.sha256.partial",
                    $"moveto|{archive}.sha256.partial|{archive}.sha256",
                    $"moveto|{archive}.partial|{archive}",
                ],
                calls.Where(call => (call.StartsWith("copyto|") || call.StartsWith("moveto|")) &&
                    call.Contains(archive, StringComparison.Ordinal)).ToArray());
        }
        var overview = service.Overview();
        Assert.Equal("current", overview.OffHost.State);
        Assert.Equal("listed", overview.OffHost.Listing?.State);
        Assert.Equal(1, overview.OffHost.Listing?.ArchiveCount);
    }

    [Fact]
    public async Task One_failed_rename_leaves_the_other_remote_complete_and_is_visible_in_the_panel_and_log()
    {
        if (OperatingSystem.IsWindows()) return;
        var executable = CreateFakeRclone();
        var service = Service(executable);
        File.WriteAllText(Path.Combine(_fixture.Root, "fail-remote"), "gdrive");

        var record = await service.CreateAsync("test", default);

        Assert.Equal("failed", record.Upload?.State);
        Assert.Equal("failed", Assert.Single(service.List()).Upload?.State);
        AssertPair("onedrive", record);
        Assert.True(File.Exists(Path.Combine(RemoteDirectory("gdrive"), record.FileName + ".partial")));
        Assert.False(File.Exists(Path.Combine(RemoteDirectory("gdrive"), record.FileName)));
        var overview = service.Overview();
        Assert.Equal("failed", overview.OffHost.State);
        Assert.Contains("rclone failed on 1 of 2 remotes. gdrive:", overview.OffHost.LastError);
        Assert.Contains("moveto exited with code 7", overview.OffHost.LastError);
        Assert.Contains(overview.Warnings, warning => warning.Code == "offhost-failed");
        Assert.Contains(_logger.Errors, error => error.Contains(overview.OffHost.LastError!, StringComparison.Ordinal));

        File.Delete(Path.Combine(_fixture.Root, "fail-remote"));
        // A new service reads the failed catalog entry and retries both remotes.
        Assert.Equal(1, await Service(executable).UploadPendingAsync(force: true, "test", default));
        AssertPair("gdrive", record);
        AssertPair("onedrive", record);
    }

    [Fact]
    public async Task Retention_keeps_ten_of_thirty_archives_across_ninety_days()
    {
        if (OperatingSystem.IsWindows()) return;
        var executable = CreateFakeRclone();
        var directory = RemoteDirectory("gdrive");
        Directory.CreateDirectory(directory);
        for (var index = 0; index < 30; index++)
        {
            var name = ArchiveName(Now.AddDays(-(1 + index * 3)));
            File.WriteAllText(Path.Combine(directory, name), "archive");
            File.WriteAllText(Path.Combine(directory, name + ".sha256"), "checksum");
        }
        var unrelated = Path.Combine(directory, "personal-note.txt");
        File.WriteAllText(unrelated, "unrelated");
        var orphan = Path.Combine(directory, ArchiveName(Now.AddDays(-90)) + ".sha256");
        File.WriteAllText(orphan, "interrupted deletion");

        // Re-copy the newest of the 30, as a retry would. Provider modification times are all the same.
        var newest = ArchiveName(Now.AddDays(-1));
        var local = Path.Combine(_fixture.Root, newest);
        File.WriteAllText(local, "archive");
        File.WriteAllText(local + ".sha256", "checksum");
        await Target(executable, $"gdrive:{RemoteFolder}").UploadArchiveAsync(local, local + ".sha256", newest, default);

        int[] retainedAges = [1, 4, 7, 10, 13, 19, 25, 31, 40, 46];
        var expected = retainedAges.Select(age => ArchiveName(Now.AddDays(-age)))
            .SelectMany(name => new[] { name, name + ".sha256" })
            .Append(Path.GetFileName(unrelated)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Group_and_world_readable_config_refuses_to_launch_rclone()
    {
        if (OperatingSystem.IsWindows()) return;
        var executable = CreateFakeRclone();
        File.SetUnixFileMode(ConfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var service = Service(executable);

        var record = await service.CreateAsync("test", default);

        Assert.Equal("failed", record.Upload?.State);
        Assert.Contains("rclone config file must be accessible only to the backup service account (chmod 600)",
            service.Overview().OffHost.LastError);
        Assert.False(File.Exists(Path.Combine(_fixture.Root, "calls")));
    }

    [Fact]
    public async Task Adding_a_remote_requeues_a_previously_uploaded_pair()
    {
        if (OperatingSystem.IsWindows()) return;
        var executable = CreateFakeRclone();
        var record = await Service(executable, $"gdrive:{RemoteFolder}").CreateAsync("test", default);
        Assert.Equal("uploaded", record.Upload?.State);

        var service = Service(executable);
        var overview = service.Overview();
        Assert.Equal("pending", overview.OffHost.State);
        Assert.Equal("pending", Assert.Single(overview.Backups).OffHost);
        Assert.Equal(1, service.CountPendingUploads(overview.OffHost));
        Assert.Equal(1, await service.UploadPendingAsync(force: false, "test", default));
        AssertPair("gdrive", record);
        AssertPair("onedrive", record);
    }

    [Fact]
    public void Retention_honors_shorter_windows_and_ignores_non_archive_names()
    {
        var monday = Now.AddDays(-2);
        var daily = ArchiveName(Now.AddHours(-2));
        var sameWeek = ArchiveName(monday);
        var atDailyCutoff = ArchiveName(Now.AddDays(-1));
        var previousWeek = ArchiveName(monday.AddSeconds(-1).AddHours(-12));
        var future = ArchiveName(Now.AddDays(1));
        var foreign = "studio-backup-20260101T000000Z-not-studio.tar.gz.sbk";

        Assert.Equal([previousWeek, sameWeek, atDailyCutoff], RcloneBackupRetention.ExpiredFiles(
            [sameWeek, daily, previousWeek, atDailyCutoff, future, foreign], Now, keepDays: 1, keepWeeks: 1)
            .Order(StringComparer.Ordinal));
    }

    private string ConfigPath => Path.Combine(_fixture.Root, "rclone.conf");

    private string RemoteDirectory(string remote) => Path.Combine(_fixture.Root, remote, RemoteFolder);

    private static string ArchiveName(DateTimeOffset date)
        => "studio-backup-" + date.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)
            + "-abcdef" + BackupCatalog.ArchiveSuffix;

    private void AssertPair(string remote, BackupRecord record)
    {
        var directory = RemoteDirectory(remote);
        Assert.Equal([record.FileName, record.FileName + ".sha256"],
            Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(File.ReadAllBytes(_fixture.Catalog.ArchivePath(record.Id)),
            File.ReadAllBytes(Path.Combine(directory, record.FileName)));
        Assert.Equal(File.ReadAllText(_fixture.Catalog.ChecksumPath(record.Id)),
            File.ReadAllText(Path.Combine(directory, record.FileName + ".sha256")));
    }

    private StudioBackupService Service(string executable, string? remotes = null)
        => new(Configuration(remotes), new BackupWritePause(), _clock, logger: _logger,
            targets: options => CreateTarget(executable, options));

    private IBackupTarget Target(string executable, string remotes)
        => CreateTarget(executable, BackupOptions.From(Configuration(remotes)));

    private IBackupTarget CreateTarget(string executable, BackupOptions options)
        => BackupTargets.Create(options.Target, () => throw new InvalidOperationException(),
            new FakeExecutableRunner(executable), _clock)!;

    private IConfiguration Configuration(string? remotes)
    {
        var configuration = _fixture.Configuration();
        configuration["Backup:Target:Kind"] = "rclone";
        configuration["Backup:Target:RcloneRemotes"] = remotes ?? $"gdrive:{RemoteFolder}, onedrive:{RemoteFolder}/";
        configuration["Backup:Target:RcloneConfigFile"] = ConfigPath;
        return configuration;
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private string CreateFakeRclone()
    {
        File.WriteAllText(ConfigPath, "[gdrive]\ntype = drive\n[onedrive]\ntype = onedrive\n");
        File.SetUnixFileMode(ConfigPath, UnixFileMode.UserRead);
        var executable = Path.Combine(_fixture.Root, "rclone");
        File.WriteAllText(executable, """
            #!/bin/sh
            set -eu
            root=${0%/*}
            [ "$1" = --config ] && [ "$2" = "$root/rclone.conf" ] || exit 9
            while [ "${1#--}" != "$1" ]; do
                if [ "$1" = --log-level ] || [ "$1" = --config ]; then shift; fi
                shift
            done
            command=$1
            shift
            printf '%s|%s|%s\n' "$command" "$1" "${2-}" >> "$root/calls"
            path() {
                printf '%s/%s/%s' "$root" "${1%%:*}" "${1#*:}"
            }
            case "$command" in
                copyto)
                    destination=$(path "$2")
                    mkdir -p "${destination%/*}"
                    cp "$1" "$destination"
                    ;;
                moveto)
                    if [ -f "$root/fail-remote" ] && [ "${2%%:*}" = "$(cat "$root/fail-remote")" ]; then
                        case "$2" in *.tar.gz.sbk) exit 7 ;; esac
                    fi
                    mv -f "$(path "$1")" "$(path "$2")"
                    ;;
                lsjson)
                    directory=$(path "$1")
                    [ -d "$directory" ] || exit 3
                    printf '['
                    separator=''
                    for file in "$directory"/*.tar.gz.sbk "$directory"/*.tar.gz.sbk.sha256; do
                        [ -f "$file" ] || continue
                        printf '%s{"Name":"%s","Size":7,"ModTime":"2027-01-06T12:00:00Z"}' "$separator" "${file##*/}"
                        separator=','
                    done
                    printf ']\n'
                    ;;
                deletefile) rm "$(path "$1")" ;;
                *) exit 8 ;;
            esac
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return executable;
    }

    private sealed class FakeExecutableRunner(string executable) : IBackupProcessRunner
    {
        private readonly BackupProcessRunner _runner = new();

        public Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo start, string? standardInput,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            start.FileName = executable;
            return _runner.RunAsync(start, standardInput, timeout, cancellationToken);
        }
    }

    private sealed class RecordingLogger : ILogger<StudioBackupService>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Errors.Add(formatter(state, exception));
        }
    }

    public void Dispose() => _fixture.Dispose();
}
