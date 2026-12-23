using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5268: a skill version and the skills it requires export as a deterministic archive.</summary>
public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Skill_export_returns_identical_bytes_with_a_manifest_whose_hashes_match_the_files()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var installed = SkillCatalogue.Installed.Single(package => package.Sidecar?.Id == "studio/dotnet");
        var digest = SkillExport.ContentDigest(installed.Bundle!);
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var at = _clock.GetUtcNow().UtcDateTime;
        store.KeepVersion(StudioVersionKinds.Skill, "studio/dotnet", "sha256:" + new string('b', 64), at.AddDays(-2), "Older text.");
        store.KeepVersion(StudioVersionKinds.Skill, "studio/dotnet", digest, at.AddDays(-1), installed.Bundle);
        var changeRecords = store.ChangeHistory(StudioVersionKinds.Skill, "studio/dotnet")
            .Where(entry => entry.Change?.AfterVersion == digest).Select(entry => entry.DecisionId).Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(changeRecords);
        var route = $"/api/workspaces/{workspace}/skills/studio/dotnet/export";

        using var first = await owner.GetAsync(route + "?version=1.0.0");
        using var second = await owner.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/zip", first.Content.Headers.ContentType?.MediaType);
        Assert.Equal("studio-dotnet-1.0.0.zip", first.Content.Headers.ContentDisposition?.FileNameStar
            ?? first.Content.Headers.ContentDisposition?.FileName);
        var bytes = await first.Content.ReadAsByteArrayAsync();
        Assert.Equal(bytes, await second.Content.ReadAsByteArrayAsync());

        var entries = ReadArchive(bytes);
        Assert.Equal(entries.Keys.Order(StringComparer.Ordinal), entries.Keys);
        using (var archive = new ZipArchive(new MemoryStream(bytes)))
            Assert.All(archive.Entries, entry => Assert.Equal(SkillExport.EntryTime.DateTime, entry.LastWriteTime.DateTime));
        var manifest = JsonSerializer.Deserialize<SkillExportManifest>(entries[SkillExport.ManifestName], SkillJson)!;
        Assert.Equal((1, "studio/dotnet", "1.0.0"), (manifest.FormatVersion, manifest.Skill, manifest.Version));
        var skill = Assert.Single(manifest.Skills);
        Assert.Equal(("studio/dotnet", "1.0.0", "studio-dotnet", digest), (skill.Id, skill.Version, skill.Package, skill.ContentDigest));
        Assert.Equal(new SkillExportSource("product", factory.Services.GetRequiredService<BuildIdentity>().Commit), skill.Source);
        Assert.Equal(changeRecords, skill.ChangeRecordIds);
        Assert.Equal(["SKILL.md", "skill.json"], skill.Files.Select(file => file.Path));
        AssertManifestMatchesArchive(manifest, entries);

        using (var malformed = await owner.GetAsync(route + "?version=not-a-version"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Contains("invalid-skill-version", await malformed.Content.ReadAsStringAsync());
        }
        foreach (var missing in new[] { route + "?version=9.9.9", $"/api/workspaces/{workspace}/skills/studio/missing/export",
                     "/api/workspaces/no-such-workspace/skills/studio/dotnet/export" })
        {
            using var response = await owner.GetAsync(missing);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public void Skill_export_contains_the_whole_requires_closure_and_nothing_else()
    {
        var files = new Dictionary<string, IReadOnlyList<SkillPackageFile>>(StringComparer.Ordinal);
        InstalledSkillPackage Package(string folder, string id, string version, params (string Id, string Range)[] requires)
        {
            var requirements = string.Join(",", requires.Select(item => $$"""{"id":"{{item.Id}}","version":"{{item.Range}}"}"""));
            var sidecar = $$"""
                {"schemaVersion":1,"id":"{{id}}","version":"{{version}}","kind":"task-procedure","ownerRoleId":"developer",
                 "roles":["developer"],"triggers":{"anyOf":[{"paths":["**"]}],"modes":["coding"]},
                 "deliveryFiles":["references/guide.md"],"requires":[{{requirements}}]}
                """;
            files[folder] =
            [
                new("SKILL.md", Encoding.UTF8.GetBytes($"# {id}\n")),
                new("references/guide.md", Encoding.UTF8.GetBytes($"Guide of {id}.\n")),
                new("skill.json", Encoding.UTF8.GetBytes(sidecar)),
            ];
            return new(folder, SkillSidecarValidator.Parse(sidecar), $"# {id}\n", $"# {id}\n\n## guide\n", null);
        }
        var catalogue = SkillCatalogue.ValidateRelations(
        [
            Package("chain-a", "fixture/a", "1.2.0", ("fixture/b", "^1.0.0")),
            Package("chain-b", "fixture/b", "1.4.0", ("fixture/c", "~2.1")),
            Package("chain-c", "fixture/c", "2.1.3"),
            Package("unrelated", "fixture/d", "1.0.0"),
        ]);
        var source = new SkillExportSource("product", "0123456789abcdef0123456789abcdef01234567");

        var closure = SkillExport.Closure(catalogue, "fixture/a", "1.2.0")!;
        Assert.Equal(["fixture/a", "fixture/b", "fixture/c"], closure.Select(package => package.Sidecar!.Id));
        var (bytes, manifest) = SkillExport.Build("fixture/a", closure, folder => files[folder], source,
            (id, _) => id == "fixture/b" ? ["dr-2", "dr-1"] : []);
        Assert.Equal(bytes, SkillExport.Build("fixture/a", SkillExport.Closure(catalogue, "fixture/a", null)!,
            folder => files[folder], source, (id, _) => id == "fixture/b" ? ["dr-1", "dr-2"] : []).Archive);

        var entries = ReadArchive(bytes);
        Assert.Equal(["chain-a/SKILL.md", "chain-a/references/guide.md", "chain-a/skill.json",
            "chain-b/SKILL.md", "chain-b/references/guide.md", "chain-b/skill.json",
            "chain-c/SKILL.md", "chain-c/references/guide.md", "chain-c/skill.json", "manifest.json"], entries.Keys);
        Assert.Equal(["fixture/a", "fixture/b", "fixture/c"], manifest.Skills.Select(skill => skill.Id));
        Assert.Equal([new SkillRequirementV1("fixture/b", "^1.0.0")], manifest.Skills[0].Requires);
        Assert.Equal(["dr-1", "dr-2"], manifest.Skills[1].ChangeRecordIds);
        var parsed = JsonSerializer.Deserialize<SkillExportManifest>(entries[SkillExport.ManifestName], SkillJson)!;
        Assert.Equal(manifest.Skills.Select(skill => skill.ContentDigest), parsed.Skills.Select(skill => skill.ContentDigest));
        AssertManifestMatchesArchive(parsed, entries);

        Assert.Null(SkillExport.Closure(catalogue, "fixture/a", "1.1.0"));
        Assert.Null(SkillExport.Closure(catalogue, "fixture/missing", null));
        var broken = SkillCatalogue.ValidateRelations([Package("lonely", "fixture/lonely", "1.0.0", ("fixture/gone", "^1.0.0"))]);
        Assert.Null(SkillExport.Closure(broken, "fixture/lonely", null));
        var duplicated = SkillCatalogue.Load(typeof(TeamMemberEndpointsTests).Assembly);
        var duplicateId = duplicated.First(package => package.Package.StartsWith("duplicate-", StringComparison.Ordinal)).Sidecar!.Id;
        Assert.Null(SkillExport.Closure(duplicated, duplicateId, null));
        var invalid = catalogue.Select(package => package.Sidecar!.Id == "fixture/c"
            ? package with { Error = "SKILL.md is missing or empty." } : package).ToArray();
        Assert.Null(SkillExport.Closure(invalid, "fixture/c", null));
        Assert.Null(SkillExport.Closure(invalid, "fixture/a", null));
    }

    [Fact]
    public async Task Skill_export_holds_no_receipt_card_text_or_credential_shaped_value()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var now = _clock.GetUtcNow().UtcDateTime;
        var cardText = "Export marker card text " + Guid.NewGuid().ToString("N");
        var token = "ghp_" + new string('x', 36);
        var folder = Path.Combine(project.StorageLocation, TaskStates.Backlog, "export-card");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "export-card", title = cardText, state = TaskStates.Backlog, createdAt = now, prompt = "Use " + token,
        }));
        var task = new TaskInfo { Id = "export-card", ProjectName = project.DisplayName,
            WatchPath = project.StorageLocation, FolderPath = folder, Mode = "coding" };
        var selection = RunSkillSelector.Select("export-card", "coding", null, ["backend/X.cs"]);
        var bound = RunSkillSelector.Bind(task, selection, "export-attempt-" + Guid.NewGuid().ToString("N"));
        bound.WriteDeliveryEvidence(Path.Combine(folder, "results"), "delivered");
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        store.ImportSkillReceipts(task);
        store.StartRun(StudioRunIds.Coding(project.Id, "export-card", "run-1"),
            [new(StudioVersionKinds.Skill, "studio/dotnet", "sha256:" + new string('a', 64)) { Number = "1.0.0" }], now);

        var bytes = await ReadOkBytes(owner.GetAsync($"/api/workspaces/{project.WorkspaceId}/skills/studio/dotnet/export"));
        var entries = ReadArchive(bytes);

        Assert.All(entries.Keys, path => Assert.True(path == SkillExport.ManifestName
            || path.StartsWith("studio-dotnet/", StringComparison.Ordinal), path));
        Assert.DoesNotContain(entries.Keys, path => path.Contains("skill-selection", StringComparison.Ordinal)
            || path.Contains("skill-delivery", StringComparison.Ordinal) || path.EndsWith("task.json", StringComparison.Ordinal));
        foreach (var (path, content) in entries)
        {
            var text = Encoding.UTF8.GetString(content);
            Assert.DoesNotContain(cardText, text);
            Assert.DoesNotContain(token, text);
            Assert.DoesNotContain(bound.Receipt.AttemptId, text);
            Assert.DoesNotContain(bound.Receipt.SelectionId, text);
            Assert.DoesNotContain("export-card", text);
            Assert.True(CredentialRedactor.Redact(text) == text, $"{path} holds a credential-shaped value.");
        }
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static async Task<byte[]> ReadOkBytes(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private protected static Dictionary<string, byte[]> ReadArchive(byte[] bytes)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes));
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            entries.Add(entry.FullName, buffer.ToArray());
        }
        return entries;
    }

    /// <summary>Every archive file is listed with its SHA-256 and size, and the manifest lists nothing else.</summary>
    private protected static void AssertManifestMatchesArchive(SkillExportManifest manifest, IReadOnlyDictionary<string, byte[]> entries)
    {
        var listed = manifest.Skills.SelectMany(skill => skill.Files.Select(file => (Path: skill.Package + "/" + file.Path, file)))
            .ToArray();
        Assert.Equal(entries.Keys.Where(path => path != SkillExport.ManifestName).Order(StringComparer.Ordinal),
            listed.Select(item => item.Path).Order(StringComparer.Ordinal));
        foreach (var (path, file) in listed)
        {
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(entries[path])), file.Sha256);
            Assert.Equal(entries[path].LongLength, file.Size);
        }
    }
}
