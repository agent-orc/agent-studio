using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting.RuntimeAssets;

public sealed record RuntimeAssetPublicationResult(RuntimeAssetPublicationAction Action, string? Detail, string? Receipt)
{
    public const string IncompatibleStatus = "runtime-compatibility-incompatible";

    public bool ProjectDefinitionIncompatible { get; init; }
    public bool Allowed => Action == RuntimeAssetPublicationAction.Publish;
    public string Status => Action switch
    {
        RuntimeAssetPublicationAction.EvidenceUnavailable => RuntimeAssetPublicationPolicy.EvidenceUnavailable,
        RuntimeAssetPublicationAction.Incompatible => ProjectDefinitionIncompatible
            ? ProjectDefinitionIssueText.Incompatibility : IncompatibleStatus,
        RuntimeAssetPublicationAction.EvidenceChanged => RuntimeAssetPublicationPolicy.EvidenceChanged,
        RuntimeAssetPublicationAction.FixtureLimitExceeded => RuntimeAssetPublicationPolicy.FixtureLimitExceeded,
        _ => "runtime-compatible",
    };
}

/// <summary>
/// Builds proof from commit objects and installed release artifacts. The catalog and receipt
/// directory belong to the publication host. Candidate worktrees supply neither.
/// </summary>
public sealed class RuntimeAssetPublication(string? artifactRoot, string receiptRoot,
    Func<CancellationToken, Task<RuntimeReaderCohort>> observe, Assembly probeHost)
{
    private const int ReceiptVersion = 2;
    private const string CatalogFileName = "catalog.json";
    /// <summary>Longest wait for an extracted program that a concurrent fork still holds open for writing.</summary>
    internal static readonly TimeSpan ExecutableBusyWait = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Artifact(string Role, string Release, string Revision, string? Integrity,
        string Archive, string Sha256, string EntryPoint);
    private sealed record Reader(RuntimeReaderIdentity Identity, Artifact Artifact);
    private sealed record Subject(int Version, string Ref, string? Target, string Candidate, string Tree,
        RuntimeAssetTree.Input[] Inputs, Reader[] Readers);
    private sealed record Receipt(string Key, Subject Subject, DateTimeOffset CheckedAt);

    public async Task<RuntimeAssetPublicationResult> VerifyAsync(RuntimeAssetGit git, string targetRef,
        string? target, string candidate, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var check = deadline.Token;
            var change = await new RuntimeAssetTree(git).FindChangeAsync(target, candidate, check);
            if (change is null) return Result(assetsChanged: false);
            var tree = System.Text.Encoding.ASCII.GetString(
                await git(["rev-parse", $"{candidate}^{{tree}}"], check)).Trim();

            var readers = await ResolveAsync(check);
            var subject = new Subject(ReceiptVersion, targetRef, target, candidate, tree, change.Inputs, readers);
            var key = Digest(subject);
            var receiptPath = Path.Combine(receiptRoot, key + ".json");
            if (!await HasReceiptAsync(receiptPath, key, check))
            {
                using var fixture = new PrivateDirectory();
                await change.WriteFixtureAsync(fixture.Path, check);
                foreach (var artifact in readers.Select(reader => reader.Artifact).Distinct())
                {
                    if (artifact.Role != RuntimeReaderRoles.Studio && !change.CheckProject) continue;
                    var verdict = await ProbeAsync(artifact, change, fixture.Path, check);
                    if (!verdict.Compatible)
                    {
                        // Older executable probes report a refused project
                        // parser through its file prefix, without issue codes.
                        var legacyProjectRefusal = change.CheckProject
                            && !verdict.ProjectCheckedStrictly
                            && verdict.Detail?.StartsWith(RuntimeAssetTree.Definition + ":", StringComparison.Ordinal) == true;
                        var finding = legacyProjectRefusal
                            ? $"{ProjectDefinitionIssueText.CompatibilityRecovery} {verdict.Detail}"
                            : verdict.Detail;
                        return Result(readersCompatible: false, detail:
                            $"{artifact.Role} {artifact.Release} ({artifact.Revision}): {finding}")
                            with { ProjectDefinitionIncompatible = verdict.ProjectDefinitionIncompatible || legacyProjectRefusal };
                    }
                    if (change.CheckProject && change.Entries.ContainsKey(RuntimeAssetTree.Definition)
                        && !verdict.ProjectCheckedStrictly)
                        return Result(evidenceAvailable: false, detail:
                            $"{artifact.Role} {artifact.Release} ({artifact.Revision}) did not attest strict project definition validation.");
                }
                await WriteReceiptAsync(receiptPath, new Receipt(key, subject, DateTimeOffset.UtcNow), check);
            }

            // Verify archive bytes first so the live read is the last operation before publication.
            foreach (var artifact in readers.Select(item => item.Artifact).Distinct())
            {
                await using var verified = await OpenArchiveAsync(artifact, check);
            }
            var current = await ResolveAsync(check);
            return Result(evidenceCurrent: Digest(subject with { Readers = current }) == key, receipt: key,
                detail: "The deployed reader cohort or artifact digest changed before publication.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result(evidenceAvailable: false, detail: "Runtime compatibility evidence timed out.");
        }
        catch (RuntimeAssetFixtureLimitException ex)
        {
            // No catalog change can make this commit fit; never hold it as unavailable evidence.
            return Result(fixtureWithinLimits: false, detail: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or HttpRequestException or InvalidOperationException or ArgumentException or Win32Exception)
        {
            return Result(evidenceAvailable: false, detail: ex.Message);
        }
    }

    private static RuntimeAssetPublicationResult Result(bool assetsChanged = true, bool evidenceAvailable = true,
        bool readersCompatible = true, bool evidenceCurrent = true, string? detail = null, string? receipt = null,
        bool fixtureWithinLimits = true)
    {
        var action = RuntimeAssetPublicationPolicy.Decide(assetsChanged, evidenceAvailable, readersCompatible,
            evidenceCurrent, fixtureWithinLimits);
        return action == RuntimeAssetPublicationAction.Publish
            ? new(action, null, receipt) : new(action, detail, null);
    }

    public async Task<string?> ReadCatalogRefusalAsync(CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var path = RequireCatalogPath();
            if (!File.Exists(path))
                return $"No readable runtime compatibility catalog exists at '{path}'.";
            await ResolveAsync(budget.Token);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "Resolving the runtime compatibility catalog timed out.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or HttpRequestException or InvalidOperationException or ArgumentException)
        {
            return ex.Message;
        }
    }

    public bool CatalogFileExists()
        => artifactRoot is not null && Path.IsPathFullyQualified(artifactRoot)
            && File.Exists(Path.Combine(artifactRoot, CatalogFileName));

    public async Task<(bool Readable, bool[] Resolved)> InspectCatalogAsync(
        IReadOnlyList<RuntimeReaderIdentity> readers, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var catalog = await ReadCatalogAsync(RequireCatalogPath(), budget.Token);
            return (true, readers.Select(reader => HasReleaseIdentity(reader)
                && Matches(catalog, reader).Take(2).Count() == 1).ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, new bool[readers.Count]);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or ArgumentException)
        {
            return (false, new bool[readers.Count]);
        }
    }

    private async Task<Reader[]> ResolveAsync(CancellationToken ct)
    {
        var catalogPath = RequireCatalogPath();
        var observed = await observe(ct);
        if (!observed.Readers.Any(reader => reader.Role == RuntimeReaderRoles.Studio))
            throw new InvalidDataException("Active Studio identity is unavailable.");
        var catalog = await ReadCatalogAsync(catalogPath, ct);
        var resolved = new List<Reader>();
        foreach (var reader in observed.Readers.OrderBy(reader => reader.Role, StringComparer.Ordinal)
                     .ThenBy(reader => reader.Instance, StringComparer.Ordinal))
        {
            if (!HasReleaseIdentity(reader))
                throw new InvalidDataException($"Recorded {reader.Role} release identity for {reader.Instance} is unavailable.");
            var matches = Matches(catalog, reader).Take(2).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Expected one artifact for {reader.Role} {reader.Release} ({reader.Revision}), reader {reader.Instance}.");
            resolved.Add(new(reader with { Capabilities = reader.Capabilities.Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray() }, matches[0]));
        }
        return resolved.ToArray();
    }

    private string RequireCatalogPath()
    {
        if (artifactRoot is null || !Path.IsPathFullyQualified(artifactRoot))
            throw new InvalidDataException("Set an absolute runtime compatibility artifact directory.");
        return Path.Combine(artifactRoot, CatalogFileName);
    }

    private static async Task<Artifact[]> ReadCatalogAsync(string path, CancellationToken ct)
    {
        await using var catalogFile = File.OpenRead(path);
        var catalog = await JsonSerializer.DeserializeAsync<Artifact[]>(catalogFile, Json, ct)
            ?? throw new InvalidDataException("Runtime compatibility artifact catalog is empty.");
        // Deserialization admits null rows and missing members; malformed evidence is unavailable evidence.
        if (catalog.Any(artifact => artifact is null || string.IsNullOrWhiteSpace(artifact.Role)
                || string.IsNullOrWhiteSpace(artifact.Release) || string.IsNullOrWhiteSpace(artifact.Revision)
                || string.IsNullOrWhiteSpace(artifact.Archive) || string.IsNullOrWhiteSpace(artifact.Sha256)
                || string.IsNullOrWhiteSpace(artifact.EntryPoint)))
            throw new InvalidDataException("Runtime compatibility artifact catalog has a malformed row.");
        return catalog;
    }

    private static bool HasReleaseIdentity(RuntimeReaderIdentity reader)
        => !string.IsNullOrWhiteSpace(reader.Release) && IsHex(reader.Revision, 7, 64);

    private static IEnumerable<Artifact> Matches(Artifact[] catalog, RuntimeReaderIdentity reader)
        => catalog.Where(artifact => artifact.Role == reader.Role && artifact.Release == reader.Release
            && IsHex(artifact.Revision, 40, 64)
            && artifact.Revision.StartsWith(reader.Revision!, StringComparison.OrdinalIgnoreCase)
            && (reader.Integrity is null || artifact.Integrity == reader.Integrity));

    private async Task<FileStream> OpenArchiveAsync(Artifact artifact, CancellationToken ct)
    {
        var archive = File.OpenRead(Path.Combine(artifactRoot!, Segment(artifact.Archive)));
        try
        {
            if (!IsHex(artifact.Sha256, 64, 64)
                || !string.Equals(artifact.Sha256, Convert.ToHexString(await SHA256.HashDataAsync(archive, ct)),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Artifact archive digest does not match for {artifact.Role} {artifact.Release}.");
            archive.Position = 0;
            return archive;
        }
        catch
        {
            await archive.DisposeAsync();
            throw;
        }
    }

    private async Task<RuntimeAssetProbeResult> ProbeAsync(Artifact artifact, RuntimeAssetTree.Change change,
        string fixture, CancellationToken ct)
    {
        using var work = new PrivateDirectory();
        await using var stream = await OpenArchiveAsync(artifact, ct);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count > 20000 || archive.Entries.Sum(entry => entry.Length) > 2L * 1024 * 1024 * 1024)
            throw new InvalidDataException("Runtime compatibility artifact archive exceeds its extraction limit.");
        archive.ExtractToDirectory(work.Path);

        var entry = Path.Combine(work.Path, Segment(artifact.EntryPoint));
        if (!File.Exists(entry)) throw new FileNotFoundException($"Reader entry point '{artifact.EntryPoint}' is missing.");
        var studio = artifact.Role == RuntimeReaderRoles.Studio;
        var request = Path.Combine(work.Path, "fixture-request.json");
        await using (var file = new FileStream(request, FileMode.CreateNew))
            await JsonSerializer.SerializeAsync(file, new RuntimeAssetProbeRequest(fixture,
                change.CheckProject, studio && change.CheckReview, studio && change.CheckQuality), cancellationToken: ct);
        var legacy = entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = legacy
            ? LegacyProbe(request, entry)
            : ExecutableProbe(entry, request);
        start.WorkingDirectory = fixture;
        start.Environment.TryGetValue("DOTNET_ROOT", out var runtimeRoot);
        start.Environment.Clear();
        start.Environment["HOME"] = work.Path;
        start.Environment["TMPDIR"] = work.Path;
        start.Environment["DOTNET_CLI_HOME"] = work.Path;
        if (runtimeRoot is not null) start.Environment["DOTNET_ROOT"] = runtimeRoot;
        var output = await RuntimeAssetProcess.ReadAsync(start, 64 * 1024, ct,
            legacy ? TimeSpan.Zero : ExecutableBusyWait);
        return JsonSerializer.Deserialize<RuntimeAssetProbeResult>(output)
            ?? throw new InvalidDataException($"Release {artifact.Release} returned no runtime asset probe result.");
    }

    private ProcessStartInfo LegacyProbe(string request, string entry)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("The verifier executable is unavailable.");
        var start = new ProcessStartInfo(path) { CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(probeHost.Location))
                throw new InvalidOperationException("The verifier assembly path is unavailable.");
            start.ArgumentList.Add(probeHost.Location);
        }
        start.ArgumentList.Add(RuntimeAssetProbe.LegacyFlag);
        start.ArgumentList.Add(request);
        start.ArgumentList.Add(entry);
        return start;
    }

    private static ProcessStartInfo ExecutableProbe(string entry, string request)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var start = new ProcessStartInfo(entry) { CreateNoWindow = true };
        start.ArgumentList.Add(RuntimeAssetProbe.Flag);
        start.ArgumentList.Add(request);
        return start;
    }

    private static string Segment(string path)
        => !string.IsNullOrEmpty(path) && path is not ("." or "..")
            && !path.Contains(':') && !path.Contains('/') && !path.Contains('\\') ? path
            : throw new InvalidDataException("Artifact archive and entry point must be plain file names.");

    private static bool IsHex(string? value, int min, int max)
        => value is not null && value.Length >= min && value.Length <= max && value.All(Uri.IsHexDigit);

    private static string Digest(Subject subject)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(subject, Json)));

    private static async Task<bool> HasReceiptAsync(string path, string key, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        try
        {
            await using var file = File.OpenRead(path);
            var receipt = await JsonSerializer.DeserializeAsync<Receipt>(file, Json, ct);
            return receipt?.Subject is not null && receipt.Key == key && Digest(receipt.Subject) == key;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task WriteReceiptAsync(string path, Receipt receipt, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew))
            {
                await JsonSerializer.SerializeAsync(file, receipt, Json, ct);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private sealed class PrivateDirectory : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("studio-runtime-assets-");
        public string Path => _folder.FullName;
        public void Dispose() => _folder.Delete(recursive: true);
    }
}
