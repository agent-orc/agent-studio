using System.Text;
using AgentStudio.Security;

namespace AgentStudio.TaskServer.Contracts;

public static class AuthorCheckLog
{
    // The runner also supplies its existing command-output filter for individual lines.
    public static (byte[] Log, long Omitted, bool Redacted) Sanitize(
        ReadOnlySpan<byte> retained, long omitted, Func<string, string>? redactLine = null)
    {
        var text = CredentialRedactor.Redact(Encoding.UTF8.GetString(retained));
        long withheld = 0;
        if (redactLine is not null)
        {
            // Keep the whole stream intact for credential matches that span lines.
            var lines = text.Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (line.Length > 16 * 1024)
                {
                    withheld += Encoding.UTF8.GetByteCount(line);
                    lines[index] = "[oversized line withheld]";
                }
                else
                    lines[index] = redactLine(line);
            }
            text = string.Join('\n', lines);
        }

        if (Encoding.UTF8.GetByteCount(text) > AuthorCheckProtocol.LogLimit)
        {
            // All input was withheld. Count it once, including any oversized lines.
            return ("[log withheld after redaction exceeded the retention limit]\n"u8.ToArray(),
                Math.Min(omitted, long.MaxValue - retained.Length) + retained.Length, true);
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        return (bytes, omitted + withheld, !retained.SequenceEqual(bytes));
    }
}
