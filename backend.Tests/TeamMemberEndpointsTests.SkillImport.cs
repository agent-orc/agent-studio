using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.DecisionRecords;
using AgentStudio.Runner;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests
{
    [Fact]
    public async Task Skill_import_previews_then_records_local_trust_and_preserves_every_exported_byte_as_a_candidate()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var route = $"/api/workspaces/{workspace}/skills/import";
        var store = factory.Services.GetRequiredService<WorkspaceSkillStore>();
        var decisions = factory.Services.GetRequiredService<StudioDecisionStore>();
        var (bytes, manifest) = ExportForImport();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var malformed = await owner.PostAsync(route + "?dryRun=maybe&trust=local", new ByteArrayContent(bytes));
        await AssertRefused(malformed, HttpStatusCode.BadRequest, "invalid-dry-run");
        using var unsupported = await owner.PostAsync(route + "?trust=external", new ByteArrayContent(bytes));
        await AssertRefused(unsupported, HttpStatusCode.BadRequest, "skill-trust-required");
        var preview = await ReadOk(owner.PostAsync(route, new ByteArrayContent(bytes)));
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal(hash, preview.GetProperty("archiveSha256").GetString());
        Assert.Equal(2, preview.GetProperty("packages").GetArrayLength());
        using var denied = await owner.PostAsync(route + "?dryRun=false", new ByteArrayContent(bytes));
        await AssertRefused(denied, HttpStatusCode.BadRequest, "skill-trust-required");
        Assert.Empty(store.Active(workspace));

        var accepted = await ReadOk(owner.PostAsync(route + "?dryRun=false&trust=local", new ByteArrayContent(bytes)));
        var entries = accepted.GetProperty("packages").EnumerateArray().ToArray();
        foreach (var skill in manifest.Skills)
        {
            var entry = Assert.Single(entries, item => item.GetProperty("id").GetString() == skill.Id);
            Assert.Equal("candidate", entry.GetProperty("status").GetString());
            Assert.True(entry.GetProperty("digestVerified").GetBoolean());
            var stored = store.Version(workspace, skill.Id, skill.Version)!;
            Assert.Equal("candidate", stored.ReleaseStatus);
            Assert.Equal(skill.ContentDigest, SkillExport.ContentDigest(stored.Bundle!));
            foreach (var file in skill.Files)
            {
                var path = Path.Combine(_workspace, ".metadata", WorkspaceSkillStore.FolderName, workspace,
                    skill.Id, skill.Version, "package", file.Path);
                Assert.Equal(file.Sha256, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path))));
            }
        }
        var record = decisions.Read(accepted.GetProperty("changeRecordId").GetString()!)!;
        var step = Assert.Single(record.Timeline);
        Assert.Contains(hash, step.Reasons);
        Assert.False(string.IsNullOrWhiteSpace(step.Change!.Actor));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, step.AtUtc);
        var replay = await ReadOk(owner.PostAsync(route, new ByteArrayContent(bytes)));
        Assert.All(replay.GetProperty("packages").EnumerateArray(), entry =>
            Assert.Equal("skill-version-exists", entry.GetProperty("conflict").GetString()));
        using var duplicate = await owner.PostAsync(route + "?dryRun=false&trust=local", new ByteArrayContent(bytes));
        await AssertRefused(duplicate, HttpStatusCode.Conflict, "skill-version-exists");
        Assert.Equal(2, store.Active(workspace).Count);
    }

    [Fact]
    public async Task Skill_import_rolls_back_the_first_package_when_the_second_write_fails_and_allows_retry()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var store = factory.Services.GetRequiredService<WorkspaceSkillStore>();
        var decisions = factory.Services.GetRequiredService<StudioDecisionStore>();
        var (bytes, _) = ExportForImport();
        var root = Path.Combine(_workspace, ".metadata", WorkspaceSkillStore.FolderName);
        var directory = Path.Combine(root, workspace, "offline");
        Directory.CreateDirectory(directory);
        var obstruction = Path.Combine(directory, "base");
        await File.WriteAllTextAsync(obstruction, "A file blocks the dependency directory.");
        Assert.ThrowsAny<IOException>(() => store.Import(workspace, new(bytes, false, "local"), "owner"));
        Assert.Empty(store.Active(workspace));
        Assert.Empty(decisions.ChangeHistory(StudioVersionKinds.Skill, "offline/root"));
        File.Delete(obstruction);

        // A crash can also leave a complete folder whose decision never committed.
        var abandoned = Path.Combine(directory, "root", "1.0.0");
        Directory.CreateDirectory(abandoned);
        var prior = new WorkspaceSkillManifest(1, workspace, "offline/root", "1.0.0", "pending", [],
            _clock.GetUtcNow(), "owner", "uncommitted");
        await File.WriteAllBytesAsync(Path.Combine(abandoned, "manifest.json"),
            JsonSerializer.SerializeToUtf8Bytes(prior, SkillJson));

        WorkspaceSkillStore Restart()
        {
            var next = new WorkspaceSkillStore(root, _clock, decisions: decisions);
            next.InitializeReleases();
            return next;
        }
        var retry = Restart();
        Assert.Empty(retry.Active(workspace));
        Assert.Null(retry.Import(workspace, new(bytes, false, "local"), "owner").Refusal);
        var reopened = Restart();
        Assert.Equal(2, reopened.Active(workspace).Count);
        Assert.Equal("candidate", reopened.Version(workspace, "offline/root", "1.0.0")!.ReleaseStatus);
    }

    [Fact]
    public async Task Skill_import_rejects_bad_archives_before_publishing_any_member_of_the_closure()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var route = $"/api/workspaces/{workspace}/skills/import?dryRun=false&trust=local";
        var (bytes, _) = ExportForImport();
        async Task Reject(byte[] archive, string code)
        {
            using var refused = await owner.PostAsync(route, new ByteArrayContent(archive));
            await AssertRefused(refused, HttpStatusCode.BadRequest, code);
            Assert.Empty(factory.Services.GetRequiredService<WorkspaceSkillStore>().Active(workspace));
        }
        byte[] Edit(Action<ZipArchive> edit)
        {
            using var buffer = new MemoryStream();
            buffer.Write(bytes);
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true)) edit(zip);
            return buffer.ToArray();
        }

        await Reject([1, 2, 3], SkillImport.Invalid);
        await Reject(new byte[SkillImport.MaxBytes + 1], SkillImport.TooLarge);
        await Reject(Edit(zip =>
        {
            using var stream = zip.CreateEntry("large").Open();
            stream.Write(new byte[SkillImport.MaxBytes]);
        }), SkillImport.TooLarge);
        await Reject(Edit(zip =>
        {
            for (var i = 0; i < SkillImport.MaxFiles; i++) zip.CreateEntry($"extra{i}");
        }), SkillImport.TooLarge);
        foreach (var path in new[] { "../bad", "/absolute", "C:/bad", "one/../two", "one\\two", "unlisted" })
            await Reject(Edit(zip => zip.CreateEntry(path)), SkillImport.Invalid);
        await Reject(Edit(zip => zip.GetEntry("base/SKILL.md")!.ExternalAttributes = unchecked((int)0xA1FF0000)), SkillImport.Invalid);
        await Reject(Edit(zip => zip.GetEntry("base/SKILL.md")!.Delete()), SkillImport.Invalid);
        await Reject(Edit(zip =>
        {
            using var stream = zip.GetEntry("root/SKILL.md")!.Open();
            stream.WriteByte(42);
        }), SkillImport.Mismatch);
    }

    private static (byte[] Archive, SkillExportManifest Manifest) ExportForImport()
    {
        var files = new Dictionary<string, IReadOnlyList<SkillPackageFile>>(StringComparer.Ordinal);
        InstalledSkillPackage Package(string folder, string id, string? requires)
        {
            var content = WorkspaceSkillFiles(id, $"# {id}\n", delivery: [("references/guide.md", "Café.\n")]);
            var sidecar = SkillSidecarValidator.Parse(content["skill.json"]) with
            {
                Requires = requires is null ? null : [new(requires, "^1.0.0")],
            };
            content["skill.json"] = JsonSerializer.Serialize(sidecar, new JsonSerializerOptions(SkillJson)
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            });
            files[folder] = content.Select(pair => new SkillPackageFile(pair.Key, Encoding.UTF8.GetBytes(pair.Value))).ToArray();
            var result = SkillCatalogue.LoadPackage(folder, path => content.GetValueOrDefault(path[(folder.Length + 1)..]));
            Assert.Null(result.Error);
            return result;
        }
        var packages = new[] { Package("base", "offline/base", null), Package("root", "offline/root", "offline/base") };
        return SkillExport.Build("offline/root", packages, folder => files[folder], new("product", "offline"), (_, _) => []);
    }
}
