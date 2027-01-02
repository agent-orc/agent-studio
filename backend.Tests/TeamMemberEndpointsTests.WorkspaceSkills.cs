using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Git;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5259: workspace skill packages are stored through the API and reach only that workspace's runs.</summary>
public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    private const string DesignReplacement = "Acme design rules: use the Acme palette and spacing scale.";

    [Fact]
    public async Task Workspace_skill_upload_lists_with_workspace_scope_and_versions_are_immutable()
    {
        using var factory = BuildOwnerFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var files = WorkspaceSkillFiles("acme/contracts", body: "Keep API contracts stable.");

        using var created = await UploadSkill(owner, workspace, files);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var digest = (await Body(created)).GetProperty("digest").GetString()!;
        Assert.StartsWith("sha256:", digest);
        var rows = await SkillRows(owner, workspace);
        var row = Assert.Single(rows, entry => entry.Id == "acme/contracts");
        Assert.Equal(("workspace", "1.0.0", (string?)null), (row.Scope, row.Version, row.Error));
        Assert.Equal("product", rows.Single(entry => entry.Id == "studio/dotnet").Scope);

        // The same bytes replay the stored version; other bytes under the same version are refused.
        using var replay = await UploadSkill(owner, workspace, files);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(digest, (await Body(replay)).GetProperty("digest").GetString());
        using var changed = await UploadSkill(owner, workspace,
            WorkspaceSkillFiles("acme/contracts", body: "Keep API contracts stable, with a typo fix."));
        await AssertRefused(changed, HttpStatusCode.Conflict, "skill-version-exists");

        // Retirement removes the version from selection and the library and keeps its bytes.
        using var retired = await owner.DeleteAsync($"/api/workspaces/{workspace}/skills/acme/contracts/1.0.0");
        Assert.Equal(HttpStatusCode.NoContent, retired.StatusCode);
        Assert.DoesNotContain(await SkillRows(owner, workspace), entry => entry.Id == "acme/contracts");
        var stored = Path.Combine(_workspace, ".metadata", WorkspaceSkillStore.FolderName, workspace, "acme", "contracts", "1.0.0");
        Assert.Equal("Keep API contracts stable.", await File.ReadAllTextAsync(Path.Combine(stored, "package", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(stored, "retired.json")));
        using var again = await UploadSkill(owner, workspace, files);
        await AssertRefused(again, HttpStatusCode.Conflict, "skill-version-exists");
        using var unknown = await owner.DeleteAsync($"/api/workspaces/{workspace}/skills/acme/contracts/9.0.0");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // A product id needs replaces with another id: an equal name never shadows a product skill.
        using var taken = await UploadSkill(owner, workspace, WorkspaceSkillFiles("studio/design", body: DesignReplacement));
        await AssertRefused(taken, HttpStatusCode.Conflict, "skill-id-taken");
        using var unknownReplacement = await UploadSkill(owner, workspace,
            WorkspaceSkillFiles("acme/other", body: "Other.", replaces: "studio/missing"));
        await AssertRefused(unknownReplacement, HttpStatusCode.BadRequest, "skill-replaces-unknown");
    }

    [Fact]
    public async Task Workspace_skill_upload_refuses_escaping_paths_and_oversized_bodies_with_typed_errors()
    {
        using var factory = BuildOwnerFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = RegisterAlpha(factory).WorkspaceId;
        var root = Path.Combine(_workspace, ".metadata", WorkspaceSkillStore.FolderName);

        foreach (var path in new[] { "../escape.md", "references/../../escape.md", "/etc/escape.md", "C:\\escape.md", "references\\escape.md" })
        {
            using var refused = await UploadSkill(owner, workspace,
                WorkspaceSkillFiles("acme/paths", body: "Paths.", delivery: [("references/ok.md", "Fine.")], extra: (path, "#!/bin/sh\nexit 1\n")));
            await AssertRefused(refused, HttpStatusCode.BadRequest, "skill-path-invalid");
        }
        using var undeclared = await UploadSkill(owner, workspace,
            WorkspaceSkillFiles("acme/paths", body: "Paths.", extra: ("scripts/run.sh", "#!/bin/sh\nexit 1\n")));
        await AssertRefused(undeclared, HttpStatusCode.BadRequest, "skill-file-undeclared");
        using var missing = await UploadSkill(owner, workspace,
            WorkspaceSkillFiles("acme/paths", body: "Paths.", declared: ["references/absent.md"]));
        await AssertRefused(missing, HttpStatusCode.BadRequest, "skill-file-missing");
        using var oversized = await UploadSkill(owner, workspace,
            WorkspaceSkillFiles("acme/paths", body: new string('x', WorkspaceSkillUpload.MaxBytes)));
        await AssertRefused(oversized, HttpStatusCode.BadRequest, "skill-package-too-large");
        using var malformed = await owner.PostAsync($"/api/workspaces/{workspace}/skills",
            new StringContent("{\"files\":[]}", Encoding.UTF8, "application/json"));
        await AssertRefused(malformed, HttpStatusCode.BadRequest, "invalid-skill-package");
        Assert.False(Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Any());
        Assert.False(File.Exists(Path.Combine(_workspace, ".metadata", "escape.md")));

        // A stored delivery file is prompt text: it is written without execute permission.
        using var stored = await UploadSkill(owner, workspace,
            WorkspaceSkillFiles("acme/paths", body: "Paths.", delivery: [("scripts/run.sh", "#!/bin/sh\nexit 1\n")]));
        Assert.Equal(HttpStatusCode.Created, stored.StatusCode);
        var script = Path.Combine(root, workspace, "acme", "paths", "1.0.0", "package", "scripts", "run.sh");
        Assert.True(File.Exists(script));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(script)
                & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
    }

    [Fact]
    public async Task Workspace_replacement_is_delivered_instead_of_the_product_skill_only_in_its_workspace()
    {
        using var factory = BuildOwnerFactory();
        using var owner = await OwnerClientAsync(factory);
        var alpha = RegisterAlpha(factory);
        var other = await ReadOk(owner.PostAsJsonAsync("/api/workspaces", new { displayName = "Other" }));
        var otherWorkspace = other.GetProperty("id").GetString()!;
        var beta = factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "beta", otherWorkspace, _clock);

        using var created = await UploadSkill(owner, alpha.WorkspaceId,
            WorkspaceSkillFiles("acme/design", body: DesignReplacement, replaces: "studio/design"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var row = Assert.Single(await SkillRows(owner, alpha.WorkspaceId), entry => entry.Id == "acme/design");
        Assert.Equal(("workspace", "studio/design"), (row.Scope, row.Replaces));
        Assert.Equal("candidate", row.Status);
        Assert.Contains(SkillRun(factory, alpha, "candidate-run").Receipt.Candidates,
            candidate => candidate.SkillId == "studio/design" && candidate.Reason == RunSkillSelection.Included);
        await ReadOk(owner.PutAsJsonAsync($"/api/workspaces/{alpha.WorkspaceId}/skills/acme/design/versions/1.0.0/status",
            new { status = "released", @override = true, reason = "Use the workspace design rules." }));
        using var second = await UploadSkill(owner, alpha.WorkspaceId,
            WorkspaceSkillFiles("acme/design-two", body: DesignReplacement, replaces: "studio/design"));
        await AssertRefused(second, HttpStatusCode.Conflict, "skill-replacement-taken");

        var alphaRun = SkillRun(factory, alpha, "replaced-run");
        var receipt = alphaRun.Receipt.Candidates;
        var delivered = Assert.Single(receipt, candidate => candidate.SkillId == "acme/design");
        Assert.Equal(RunSkillSelection.Included, delivered.Reason);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(DesignReplacement))), delivered.ContentDigest);
        Assert.DoesNotContain(receipt, candidate => candidate.SkillId == "studio/design");
        Assert.Contains(DesignReplacement, alphaRun.PromptText);
        var written = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(
            Path.Combine(alpha.StorageLocation, TaskStates.Backlog, "replaced-run", "results"), "skill-selection-*.json")));
        Assert.Contains(delivered.ContentDigest!, written);

        // A project in another workspace never sees the package, in selection or in the library.
        var betaRun = SkillRun(factory, beta, "product-run");
        Assert.DoesNotContain(betaRun.Receipt.Candidates, candidate => candidate.SkillId.StartsWith("acme/", StringComparison.Ordinal));
        Assert.Equal(RunSkillSelection.Included,
            betaRun.Receipt.Candidates.Single(candidate => candidate.SkillId == "studio/design").Reason);
        Assert.DoesNotContain(await SkillRows(owner, otherWorkspace), entry => entry.Id == "acme/design");
        using var foreignDetail = await owner.GetAsync($"/api/workspaces/{otherWorkspace}/skills/acme/design");
        Assert.Equal(HttpStatusCode.NotFound, foreignDetail.StatusCode);
        using var foreignRetire = await owner.DeleteAsync($"/api/workspaces/{otherWorkspace}/skills/acme/design/1.0.0");
        Assert.Equal(HttpStatusCode.NotFound, foreignRetire.StatusCode);

        // Retiring the replacement returns the workspace's runs to the product skill.
        using var retired = await owner.DeleteAsync($"/api/workspaces/{alpha.WorkspaceId}/skills/acme/design/1.0.0");
        Assert.Equal(HttpStatusCode.NoContent, retired.StatusCode);
        Assert.Contains(SkillRun(factory, alpha, "after-retire").Receipt.Candidates, candidate => candidate.SkillId == "studio/design");
    }

    [Fact]
    public async Task Coding_comparison_gates_the_uploaded_bundle_and_discards_each_checkout()
    {
        var model = new ComparisonModel();
        using var factory = BuildOwnerFactory(configureServices: services =>
        {
            services.RemoveAll<IChangeComparisonModel>();
            services.AddSingleton<IChangeComparisonModel>(model);
        });
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var repo = Path.Combine(_workspace, "fixture-repo");
        Directory.CreateDirectory(repo);
        string FixtureGit(params string[] args)
        {
            var result = GitCommandRunner.Default.RunGitArgs(repo, args);
            Assert.True(result.Code == 0, result.Err);
            return result.Out.Trim();
        }
        FixtureGit("init", "--quiet");
        File.WriteAllText(Path.Combine(repo, "fixture.txt"), "Recorded base");
        FixtureGit("add", "fixture.txt");
        FixtureGit("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-m", "Base");
        var commit = FixtureGit("rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(repo, "fixture.txt"), "Live changes");
        factory.Services.GetRequiredService<ProjectRegistry>().Update(project.Id,
            new UpdateProjectRequest { RepositoryPath = repo }, factory.Services.GetRequiredService<WorkspaceRegistry>(),
            new StudioUser { Id = "owner", Username = "owner", DisplayName = "Owner", Role = StudioRoles.Owner, PasswordHash = "unused" });
        var path = $"/api/workspaces/{project.WorkspaceId}/skills/acme/design/versions/";
        using var original = await UploadSkill(owner, project.WorkspaceId,
            WorkspaceSkillFiles("acme/design", body: DesignReplacement, replaces: "studio/design"));
        await ReadOk(owner.PutAsJsonAsync(path + "1.0.0/status",
            new { status = "released", @override = true, reason = "Initial version." }));
        var selection = SkillRun(factory, project, "sample");
        var capture = factory.Services.GetRequiredService<StudioVersionCapture>();
        var decisions = factory.Services.GetRequiredService<StudioDecisionStore>();
        const string brief = "Use the required spacing scale.";
        void Record(int index) => capture.StartCodingRun(project.Id, "T-" + index, "attempt", null,
            "codex", "gpt-6-sol", "high", selection, _clock.GetUtcNow().UtcDateTime,
            RunDispositionPolicy.BriefVersion(brief), "coding", commit, "Frozen platform rules", brief);
        Record(0);
        var files = WorkspaceSkillFiles("acme/design", body: "Short style.", replaces: "studio/design");
        files["skill.json"] = files["skill.json"].Replace("1.0.0", "1.1.0", StringComparison.Ordinal);
        using var candidate = await UploadSkill(owner, project.WorkspaceId, files);
        Assert.Equal(HttpStatusCode.Created, candidate.StatusCode);
        var id = decisions.ChangeHistory(StudioVersionKinds.Skill, "acme/design")
            .Single(row => row.Change!.BeforeVersion != row.Change.AfterVersion).DecisionId;
        var url = $"/api/decision-records/{id}/comparison";
        async Task<SkillComparisonReport> Compare(int expected)
        {
            var view = (await ReadOk<ComparisonView>(owner.GetAsync(url), ComparisonJson))!;
            Assert.True(view.Plan.Available, view.Plan.Reason);
            Assert.Equal(20, view.Plan.Limit);
            Assert.Equal(expected, view.Plan.Cases.Count);
            using var refused = await owner.PostAsJsonAsync(url, new StudioComparisonStartRequest(20, view.Plan.EstimatedUsd + 1));
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            using var started = await owner.PostAsJsonAsync(url, new StudioComparisonStartRequest(20, view.Plan.EstimatedUsd));
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            if (factory.Services.GetRequiredService<ChangeComparisonService>().Running(id) is { } running) await running;
            var result = decisions.Comparison(id)!;
            Assert.Equal(StudioComparisonStates.Completed, result.State);
            var worktrees = model.Calls.Where(call => call.Worktree is not null).Select(call => call.Worktree).ToArray();
            Assert.Equal(worktrees.Length, worktrees.Distinct().Count());
            Assert.DoesNotContain(worktrees, Directory.Exists);
            Assert.Equal("Live changes", File.ReadAllText(Path.Combine(repo, "fixture.txt")));
            return result.Report!;
        }
        var route = path + "1.1.0/status";
        var request = new { status = "released", reason = "Compared." };
        var partial = await Compare(1);
        Assert.True(partial.Insufficient);
        Assert.All(partial.Criteria, line => Assert.Equal(19, line.Missing));
        using var shortRun = await owner.PutAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.Conflict, shortRun.StatusCode);
        for (var index = 1; index < 20; index++) Record(index);
        var report = await Compare(20);
        Assert.Equal(20, report.Matched);
        var style = report.Criteria.Single(line => line.Criterion == "style");
        Assert.Equal(1d, style.WinShare);
        Assert.InRange(style.Lower95!.Value, 0.838, 0.840);
        Assert.Equal(1d, style.Upper95!.Value, 10);
        Assert.Equal(20, report.Criteria.Single(line => line.Criterion == "completeness").Losses);
        Assert.Equal(20, report.Criteria.Single(line => line.Criterion == "style").Wins);
        using var lost = await owner.PutAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.Conflict, lost.StatusCode);
        model.Complete = true;
        model.FailNext = true;
        var incomplete = await Compare(20);
        Assert.True(incomplete.Insufficient);
        Assert.All(incomplete.Criteria, line =>
        {
            Assert.Equal(1, line.Failed);
            Assert.Equal(19, line.Cases);
            Assert.Equal(19, line.Wins + line.Losses + line.Ties);
        });
        using var failed = await owner.PutAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        Assert.True((await Compare(20)).Passes);
        await ReadOk(owner.PutAsJsonAsync(route, request));
    }

    [Fact]
    public async Task Skill_status_controls_new_attempts_and_records_each_change_once()
    {
        using var factory = BuildOwnerFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var path = $"/api/workspaces/{workspace}/skills/acme/design/versions/";
        async Task Decide(string version, string status) =>
            await ReadOk(owner.PutAsJsonAsync(path + version + "/status", new { status, @override = status == "released", reason = "Design review " + status }));

        using var first = await UploadSkill(owner, workspace,
            WorkspaceSkillFiles("acme/design", body: DesignReplacement, replaces: "studio/design"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var invalid = await owner.PutAsJsonAsync(path + "1.0.0/status", new { status = "active", reason = "Invalid." });
        await AssertRefused(invalid, HttpStatusCode.BadRequest, "invalid-skill-status");
        using var blank = await owner.PutAsJsonAsync(path + "1.0.0/status", new { status = "released", reason = " " });
        await AssertRefused(blank, HttpStatusCode.BadRequest, "invalid-skill-status");
        using var unknown = await owner.PutAsJsonAsync(path + "2.0.0/status", new { status = "released", reason = "Unknown." });
        await AssertRefused(unknown, HttpStatusCode.NotFound, "unknown-skill-version");
        await Decide("1.0.0", "candidate");
        using var gated = await owner.PutAsJsonAsync(path + "1.0.0/status", new { status = "released", reason = "Review." });
        await AssertRefused(gated, HttpStatusCode.Conflict, "skill-comparison-required");
        await Decide("1.0.0", "released");
        var decisions = factory.Services.GetRequiredService<StudioDecisionStore>();
        var release = Assert.Single(decisions.ChangeHistory(StudioVersionKinds.Skill, "acme/design"));
        var step = Assert.Single(decisions.Read(release.DecisionId)!.Timeline);
        Assert.True(step.Override);
        Assert.Equal("Design review released", step.Reasons);
        Assert.Equal("owner", Assert.Single(step.Deciders).Kind);
        var before = SkillRun(factory, project, "first").Receipt.Candidates.Single(row => row.SkillId == "acme/design");
        var files = WorkspaceSkillFiles("acme/design", body: "Revised instructions.", replaces: "studio/design");
        files["skill.json"] = files["skill.json"].Replace("1.0.0", "1.1.0", StringComparison.Ordinal);
        using var second = await UploadSkill(owner, workspace, files);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("candidate", (await SkillRows(owner, workspace)).Single(row => row.Id == "acme/design").Status);
        Assert.Contains(before, SkillRun(factory, project, "candidate").Receipt.Candidates);
        await Decide("1.1.0", "released");
        await Decide("1.1.0", "released");
        var released = SkillRun(factory, project, "second");
        Assert.Contains("Revised instructions.", released.PromptText);
        Assert.Contains(released.Receipt.Candidates, row => row.SkillId == "acme/design"
            && row.Version == "1.1.0" && row.ContentDigest != before.ContentDigest);
        await Decide("1.1.0", "paused");
        Assert.Contains(before, SkillRun(factory, project, "rollback").Receipt.Candidates);
        await Decide("1.0.0", "paused");
        var omitted = SkillRun(factory, project, "paused");
        Assert.Contains(omitted.Receipt.Candidates, row => row.SkillId == "acme/design" && row.Reason == "paused");
        Assert.DoesNotContain(DesignReplacement, omitted.PromptText);
        Assert.Null(AgentStudio.OrchestrationDecisions.RunSkillPolicy.AdmissionFailure(omitted, omitted.Receipt.Candidates));
        var history = await ReadOk(owner.GetAsync("/api/versions/history/skill/acme/design"));
        Assert.Equal(4, history.GetProperty("entries").EnumerateArray().Count(row =>
            row.TryGetProperty("change", out var change) && change.ValueKind == JsonValueKind.Object
                && change.GetProperty("reason").GetString()!.StartsWith("Design review ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Only_the_owning_role_can_decide_as_a_team_member()
    {
        using var factory = BuildOwnerFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var collection = $"/api/workspaces/{workspace}/team-members/instances";
        var quality = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Workspace, workspace)));
        _clock.SetUtcNow(quality.ShadowUntil.AddHours(1));
        using var current = await OwnerClientAsync(factory);
        await ReadOk(current.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(current.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/renew-grants", new { }));
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var session = security.MintTeamMemberOccurrenceSession(workspace, quality.InstanceId!, "skill-release");
        using var member = BearerClient(factory, session.Secret, "skill-release");
        member.DefaultRequestHeaders.Add("X-Operator-Instruction-Source", "owner-chat");
        var path = $"/api/workspaces/{workspace}/skills/studio/";
        var change = new { status = "paused", reason = "Check instructions." };
        using var refused = await member.PutAsJsonAsync(path + "design/versions/1.0.0/status", change);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var denied = await member.PutAsJsonAsync(path + "angular/versions/1.0.0/status",
            new { status = "released", @override = true, reason = "Bypass." });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var accepted = await ReadOk(member.PutAsJsonAsync(path + "angular/versions/1.0.0/status", change));
        Assert.Equal("paused", accepted.GetProperty("status").GetString());
        var omitted = SkillRun(factory, project, "paused-angular");
        Assert.Contains(omitted.Receipt.Candidates, row => row.SkillId == "studio/angular" && row.Reason == "paused");
    }

    private static RunSkillSelection SkillRun(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        ProjectRecord project, string id)
    {
        var folder = Path.Combine(project.StorageLocation, TaskStates.Backlog, id);
        Directory.CreateDirectory(folder);
        var task = new TaskInfo
        {
            Id = id, Key = id, TaskKey = project.DisplayName + "::" + id, Mode = "coding",
            ProjectName = project.DisplayName, WatchPath = project.StorageLocation, FolderPath = folder,
        };
        var prepared = factory.Services.GetRequiredService<PromptEnrichmentService>()
            .Prepare(task, "Change `frontend/src/app/x.component.scss`.", null, launchCli: "codex");
        return RunSkillSelector.Bind(task, prepared.Skills!, "attempt-1");
    }

    private static Dictionary<string, string> WorkspaceSkillFiles(string id, string body, string? replaces = null,
        IReadOnlyList<(string Path, string Text)>? delivery = null, IReadOnlyList<string>? declared = null,
        (string Path, string Text)? extra = null)
    {
        var sidecar = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["id"] = id, ["version"] = "1.0.0", ["kind"] = "area-best-practice",
            ["ownerRoleId"] = "design-lead", ["roles"] = new[] { "developer" },
            ["triggers"] = new { anyOf = new[] { new { paths = new[] { "frontend/**" } } }, modes = new[] { "coding" } },
            ["deliveryFiles"] = (declared ?? (delivery ?? []).Select(file => file.Path).ToArray()),
        };
        if (replaces is not null) sidecar["replaces"] = replaces;
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["skill.json"] = JsonSerializer.Serialize(sidecar), ["SKILL.md"] = body,
        };
        foreach (var (path, text) in delivery ?? []) files[path] = text;
        if (extra is { } file) files[file.Path] = file.Text;
        return files;
    }

    private static Task<HttpResponseMessage> UploadSkill(HttpClient client, string workspace,
        IReadOnlyDictionary<string, string> files) =>
        client.PostAsJsonAsync($"/api/workspaces/{workspace}/skills", new { files });

    private static async Task<SkillLibraryEntry[]> SkillRows(HttpClient client, string workspace) =>
        JsonSerializer.Deserialize<SkillLibraryEntry[]>(
            (await ReadOk(client.GetAsync($"/api/workspaces/{workspace}/skills"))).GetRawText(), SkillJson)!;

    private static async Task AssertRefused(HttpResponseMessage response, HttpStatusCode status, string error)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
        Assert.Equal(error, JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
    }
}
