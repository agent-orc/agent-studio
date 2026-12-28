using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Gates;

public sealed record QuickCheckStep(string Name, string Result, long DurationMs);

public sealed record QuickCheckPicture(string Name, int Width);

/// <param name="SiteSha256">SHA-256 of <c>site.tar.gz</c>; null when the script left no site.</param>
/// <param name="Steps">The steps of <c>result.json</c>; null when the file is missing or unreadable.</param>
public sealed record QuickCheckFiles(string? SiteSha256, IReadOnlyList<QuickCheckStep>? Steps,
    IReadOnlyList<QuickCheckPicture> Pictures)
{
    public static readonly QuickCheckFiles None = new(null, null, []);
}

/// <summary>
/// AGT-5566: the built files, the pictures and the report of each short check,
/// one folder per run. Both ways to a gate host store here, so a reader does not
/// need to know which one carried the run.
/// </summary>
public sealed class QuickCheckOutputStore(string root)
{
    private sealed record Report(IReadOnlyList<QuickCheckStep>? Steps);

    /// <summary>Copies the known output files of a finished run. A stored run stays as it is.</summary>
    public void Import(string runId, string source)
    {
        var target = FilesOf(runId);
        if (Directory.Exists(target)) return;
        var staging = Path.Combine(RunFolder(runId), "incoming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            if (Directory.Exists(source))
                foreach (var file in new DirectoryInfo(source).EnumerateFiles())
                    if (file.LinkTarget is null && QuickCheckRuns.IsOutputName(file.Name))
                        file.CopyTo(Path.Combine(staging, file.Name));
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public QuickCheckFiles Read(string runId)
    {
        var pictures = Directory.Exists(FilesOf(runId))
            ? Directory.EnumerateFiles(FilesOf(runId), "*.png").Order(StringComparer.Ordinal)
                .Select(path => PngWidth(path) is { } width ? new QuickCheckPicture(Path.GetFileName(path), width) : null)
                .OfType<QuickCheckPicture>().ToArray()
            : [];
        string? digest = null;
        if (Open(runId, QuickCheckRuns.SiteFile) is { } site)
        {
            using var input = File.OpenRead(site);
            digest = Convert.ToHexStringLower(SHA256.HashData(input));
        }
        return new(digest, ReadSteps(runId), pictures);
    }

    /// <summary>The path of one stored output file, or null.</summary>
    public string? Open(string runId, string name)
    {
        if (!RemoteGateTransport.IsRunFolderName(runId) || !QuickCheckRuns.IsOutputName(name)) return null;
        var path = Path.Combine(FilesOf(runId), name);
        return File.Exists(path) ? path : null;
    }

    internal void SaveFlight(DetachedGateRun flight)
        => DurableFile.WriteAllText(FlightOf(flight.RunId), JsonSerializer.Serialize(flight, RemoteBuildTestGateRunner.Json));

    /// <summary>The worker Studio started over SSH for this run; null for a run on the pull way.</summary>
    internal DetachedGateRun? ReadFlight(string runId)
        => File.Exists(FlightOf(runId))
            ? JsonSerializer.Deserialize<DetachedGateRun>(File.ReadAllText(FlightOf(runId)), RemoteBuildTestGateRunner.Json)
            : null;

    private IReadOnlyList<QuickCheckStep>? ReadSteps(string runId)
    {
        if (Open(runId, QuickCheckRuns.ResultFile) is not { } path) return null;
        try
        {
            var steps = JsonSerializer.Deserialize<Report>(File.ReadAllText(path), RemoteBuildTestGateRunner.Json)?.Steps;
            return steps is { Count: > 0 } && steps.All(step => step is { Name.Length: > 0, Result.Length: > 0 }) ? steps : null;
        }
        catch (JsonException exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "Short check: result.json is not readable, so it counts as missing");
            return null;
        }
    }

    /// <summary>The width in the header of a PNG file; null when the file is no PNG.</summary>
    private static int? PngWidth(string path)
    {
        Span<byte> header = stackalloc byte[24];
        using var input = File.OpenRead(path);
        return input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
            && header[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            ? BinaryPrimitives.ReadInt32BigEndian(header[16..]) : null;
    }

    private string RunFolder(string runId) => RemoteGateTransport.IsRunFolderName(runId)
        ? Path.Combine(root, runId) : throw new ArgumentException("Invalid run ID.", nameof(runId));
    private string FilesOf(string runId) => Path.Combine(RunFolder(runId), "files");
    private string FlightOf(string runId) => Path.Combine(RunFolder(runId), "flight.json");
}
