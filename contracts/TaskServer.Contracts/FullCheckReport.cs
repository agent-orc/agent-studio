using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AgentStudio.Security;

namespace AgentStudio.TaskServer.Contracts;

public sealed record FullCheckCase(string ClassName, string Name, string Outcome, double? DurationMs, string? Message);

/// <summary>Compressed observations for one command. A null payload means the report was unavailable.</summary>
public sealed record FullCheckReport(string Suite, byte[]? Payload)
{
    public const int DetailDays = 90;
    public const string FrontendVariable = "AGENT_STUDIO_GATE_VITEST_REPORT";
    public static bool IsFrontend(string command) => command.Contains("test:ci", StringComparison.Ordinal)
        || command.Contains("test:release", StringComparison.Ordinal);

    public static string? SuiteFor(string command)
    {
        if (IsFrontend(command)) return "frontend";
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.IndexOf(parts, "dotnet");
        return index >= 0 && index + 2 < parts.Length && parts[index + 1] == "test"
            ? Path.GetFileNameWithoutExtension(parts[index + 2].Trim('\'', '"')) : null;
    }

    public static string? Failure(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var safe = CredentialRedactor.Redact(text);
        if (safe.Length <= 2000) return safe;
        return safe[..(char.IsHighSurrogate(safe[1999]) ? 1999 : 2000)];
    }

    public static FullCheckReport Pack(string suite, IEnumerable<FullCheckCase> cases)
    {
        using var buffer = new MemoryStream();
        using (var stream = new GZipStream(buffer, CompressionLevel.Fastest))
            JsonSerializer.Serialize(stream, cases);
        return new(suite, buffer.ToArray());
    }

    public IReadOnlyList<FullCheckCase>? Read()
    {
        if (Payload is null) return null;
        try
        {
            using var decoded = Decompress(Payload);
            var cases = JsonSerializer.Deserialize<FullCheckCase[]>(decoded.GetBuffer().AsSpan(0, (int)decoded.Length));
            return cases is null || cases.Any(item => item is null || item.ClassName is null
                || string.IsNullOrWhiteSpace(item.Name) || item.DurationMs < 0
                || item.Outcome is not ("passed" or "failed" or "skipped")) ? null : cases;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        { return null; }
    }

    private static MemoryStream Decompress(byte[] payload)
    {
        using var stream = new GZipStream(new MemoryStream(payload), CompressionMode.Decompress);
        var decoded = new MemoryStream();
        var chunk = new byte[65536];
        while (stream.Read(chunk) is > 0 and var count)
        {
            if (decoded.Length + count > 64 * 1024 * 1024) throw new InvalidDataException();
            decoded.Write(chunk, 0, count);
        }
        decoded.Position = 0;
        return decoded;
    }

    public static FullCheckReport FromCompressedFile(string suite, byte[]? bytes, bool frontend)
    {
        if (bytes is null) return new(suite, null);
        try
        {
            using var source = Decompress(bytes);
            return Pack(suite, Parse(source, frontend));
        }
        catch (Exception ex) when (Unreadable(ex)) { return new(suite, null); }
    }

    public static bool Unreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
        or XmlException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException
        or ArgumentException or OverflowException;

    public static FullCheckReport Collect(string suite, string directory, string prefix, bool frontend)
    {
        try
        {
            var files = Directory.GetFiles(directory, prefix + (frontend ? ".json" : "*.trx"));
            if (files.Length == 0) return new(suite, null);
            try
            {
                return Pack(suite, files.SelectMany(path =>
                {
                    using var file = File.OpenRead(path);
                    return Parse(file, frontend);
                }));
            }
            finally
            {
                foreach (var file in files) File.Delete(file);
            }
        }
        catch (Exception ex) when (Unreadable(ex))
        { return new(suite, null); }
    }

    public static IReadOnlyList<FullCheckCase> Parse(Stream source, bool frontend)
    {
        if (frontend) return Vitest(source);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 64 * 1024 * 1024,
        });
        return Trx(XDocument.Load(reader));
    }

    public static IReadOnlyList<FullCheckCase> Trx(XDocument document)
    {
        var classes = document.Descendants().Where(e => e.Name.LocalName == "UnitTest" && e.Attribute("id") != null)
            .GroupBy(e => e.Attribute("id")!.Value)
            .ToDictionary(g => g.Key, g => (string?)g.First().Elements()
                .FirstOrDefault(e => e.Name.LocalName == "TestMethod")?.Attribute("className") ?? "");
        var cases = new List<FullCheckCase>();
        foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            var name = (string?)result.Attribute("testName") ?? throw new InvalidDataException();
            var outcome = ((string?)result.Attribute("outcome"))?.ToLowerInvariant() switch
            {
                "passed" => "passed",
                "failed" or "error" or "timeout" or "aborted" => "failed",
                null => throw new InvalidDataException(),
                _ => "skipped",
            };
            var duration = TimeSpan.TryParse((string?)result.Attribute("duration"), CultureInfo.InvariantCulture,
                out var elapsed) ? elapsed.TotalMilliseconds : (double?)null;
            var message = outcome == "failed"
                ? result.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value : null;
            cases.Add(new(classes.GetValueOrDefault((string?)result.Attribute("testId") ?? "", ""),
                name, outcome, duration, Failure(message)));
        }
        if (cases.Count == 0 || document.Descendants().Any(e => e.Name.LocalName == "ResultSummary"
            && (string?)e.Attribute("outcome") is "Aborted" or "Error" or "Timeout"))
            throw new InvalidDataException();
        return cases;
    }

    private static IReadOnlyList<FullCheckCase> Vitest(Stream source)
    {
        using var document = JsonDocument.Parse(source);
        var cases = new List<FullCheckCase>();
        foreach (var file in document.RootElement.GetProperty("testResults").EnumerateArray())
        {
            var path = (file.GetProperty("name").GetString() ?? throw new InvalidDataException()).Replace('\\', '/');
            var start = path.LastIndexOf("/src/", StringComparison.Ordinal);
            if (start >= 0) path = path[(start + 1)..];
            foreach (var test in file.GetProperty("assertionResults").EnumerateArray())
            {
                var outcome = test.GetProperty("status").GetString() switch
                {
                    "passed" => "passed", "failed" => "failed", _ => "skipped",
                };
                var name = test.GetProperty("fullName").GetString() ?? throw new InvalidDataException();
                var duration = test.TryGetProperty("duration", out var ms) && ms.ValueKind == JsonValueKind.Number
                    ? ms.GetDouble() : (double?)null;
                var message = outcome == "failed" && test.TryGetProperty("failureMessages", out var failures)
                    ? string.Join('\n', failures.EnumerateArray().Select(value => value.GetString())) : null;
                cases.Add(new(path, name, outcome, duration, Failure(message)));
            }
        }
        if (cases.Count == 0) throw new InvalidDataException();
        return cases;
    }
}
