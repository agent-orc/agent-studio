using System.Globalization;

namespace AgentStudio.Management;

internal static class RcloneBackupRetention
{
    private const string ChecksumSuffix = ".sha256";
    private const DateTimeStyles Utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    internal static DateTimeOffset? ArchiveDate(string name)
    {
        if (!name.StartsWith(BackupCatalog.IdPrefix, StringComparison.Ordinal) ||
            !name.EndsWith(BackupCatalog.ArchiveSuffix, StringComparison.Ordinal))
            return null;

        var id = name.AsSpan(BackupCatalog.IdPrefix.Length,
            name.Length - BackupCatalog.IdPrefix.Length - BackupCatalog.ArchiveSuffix.Length);
        const int timestampLength = 16;
        if (id.Length != timestampLength + 1 + 2 * BackupCatalog.IdNonceBytes || id[timestampLength] != '-'
            || id[(timestampLength + 1)..].IndexOfAnyExcept("0123456789abcdef") >= 0)
            return null;
        return DateTimeOffset.TryParseExact(id[..timestampLength], BackupCatalog.IdDateFormat, CultureInfo.InvariantCulture,
            Utc, out var date)
            ? date
            : null;
    }

    internal static IReadOnlyList<string> ExpiredFiles(IEnumerable<string> names, DateTimeOffset now,
        int keepDays, int keepWeeks)
    {
        now = now.ToUniversalTime();
        var daysSinceMonday = ((int)now.DayOfWeek + 6) % 7;
        var monday = now.UtcDateTime.Date.AddDays(-daysSinceMonday);
        bool OutsideDailyWindow(DateTimeOffset date) => (now - date).TotalDays >= keepDays;

        var files = names.ToHashSet(StringComparer.Ordinal);
        var archives = files.Select(name => (Name: name, Date: ArchiveDate(name)))
            .Where(file => file.Date is not null).OrderByDescending(file => file.Name, StringComparer.Ordinal).ToArray();
        var weekly = archives.Where(file => file.Date <= now
                && (monday - file.Date!.Value.UtcDateTime.Date).TotalDays <= 7L * (keepWeeks - 1))
            .DistinctBy(file => (ISOWeek.GetYear(file.Date!.Value.UtcDateTime), ISOWeek.GetWeekOfYear(file.Date.Value.UtcDateTime)))
            .Select(file => file.Name).ToHashSet(StringComparer.Ordinal);

        // Delete the archive first. A later pass can clean up its checksum if interrupted.
        var expired = archives.Where(file => OutsideDailyWindow(file.Date!.Value) && !weekly.Contains(file.Name))
            .Select(file => file.Name).ToList();
        var expiredArchives = expired.ToHashSet(StringComparer.Ordinal);
        expired.AddRange(files.Where(name => name.EndsWith(ChecksumSuffix, StringComparison.Ordinal))
            .Where(name =>
            {
                var archive = name[..^ChecksumSuffix.Length];
                return expiredArchives.Contains(archive)
                    || (!files.Contains(archive) && ArchiveDate(archive) is { } date && OutsideDailyWindow(date));
            }).Order(StringComparer.Ordinal));
        return expired;
    }
}
