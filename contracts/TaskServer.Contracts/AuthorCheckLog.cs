using System.Text;
using AgentStudio.Security;

namespace AgentStudio.TaskServer.Contracts;

public static class AuthorCheckLog
{
    // The runner also supplies its existing command-output filter for individual lines.
    public static (byte[] Log, long Omitted, bool Redacted) Sanitize(
        ReadOnlySpan<byte> retained, long omitted, Func<string, string>? redactLine = null)
    {
        var text = Encoding.UTF8.GetString(retained);
        long withheld = 0;
        if (redactLine is null)
            text = CredentialRedactor.Redact(text);
        else
        {
            // Keep the whole stream intact for credential matches that span lines.
            var sourceLineEnds = GetSourceLineEnds(retained);
            var lines = CredentialRedactor.Redact(text, sourceLineEnds).Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (line.Length > 16 * 1024)
                {
                    var start = index == 0 ? 0 : sourceLineEnds[index - 1] + 1;
                    withheld += sourceLineEnds[index] - start;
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

    private static List<int> GetSourceLineEnds(ReadOnlySpan<byte> retained)
    {
        var ends = new List<int>();
        var offset = 0;
        while (retained[offset..].IndexOf((byte)'\n') is var newline && newline >= 0)
        {
            offset += newline + 1;
            ends.Add(offset - 1);
        }
        ends.Add(retained.Length);
        return ends;
    }
}
