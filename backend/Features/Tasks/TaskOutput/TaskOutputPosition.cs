using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Tasks;

/// <summary>
/// The place in a task's output up to which a caller has read: the run, the
/// byte offset in the stored log with a fingerprint of the bytes before it, and
/// the number of the next line of the live run. The fingerprint detects a log
/// that was rotated and grew past the old offset again.
/// </summary>
internal sealed record TaskOutputPosition(string Run, long LogOffset, string LogFingerprint, long NextLiveLine)
{
    public static string RunToken(string run) => Token(Encoding.UTF8.GetBytes(run));

    public static string Token(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 8));

    public static TaskOutputPosition? Parse(string value)
    {
        var parts = value.Split('.');
        return parts.Length == 4
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var logOffset)
            && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var nextLiveLine)
                ? new(parts[0], logOffset, parts[2], nextLiveLine)
                : null;
    }

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Run}.{LogOffset}.{LogFingerprint}.{NextLiveLine}");
}
