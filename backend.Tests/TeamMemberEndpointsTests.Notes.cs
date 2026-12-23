using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Bus;
using AgentStudio.Integration;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.Registry;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsInstallationTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Project_notes_limit_the_run_and_share_one_daily_commit_that_reads_Git_edits()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = SetNotesRepository(projects, RegisterAlpha(factory));
        var secondProject = SetNotesRepository(projects, projects.EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "Beta", project.WorkspaceId, _clock));
        var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var quality = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var editor = await CreateNoteTeamMember(owner, collection, new("documentation-editor", new(TeamMemberPlaces.Project, project.Id)));
        var secondMember = await CreateNoteTeamMember(owner, collection,
            new("quality-lead", new(TeamMemberPlaces.Project, secondProject.Id), Handle: "@beta-quality"));
        var now = _clock.GetUtcNow().UtcDateTime;
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var notes = factory.Services.GetRequiredService<TeamMemberNotesService>();
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var area = quality.Scope.Areas[0];
        var admitted = Assert.Single(scheduling.Sweep(project.WorkspaceId, now, null, [quality],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [quality.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "notes-test")],
            }, _ => new("ok", true, ["runner"], true)));
        var grounds = new TeamMemberGroundsV1(1, admitted.Key, quality.TeamMemberId, quality.RoleId!, project.WorkspaceId,
            quality.DescriptorRevision, quality.DescriptorDigest,
            [new("card:ALPHA-1", "card", project.DisplayName, 100, "Quality evidence.", true) { Area = area }], admitted.TriggerRefs)
        {
            ActivationRevision = quality.ActivationRevision, AllowedAreas = [area], NoteProject = project.Id,
        };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var body = JsonSerializer.Serialize(grounds, json);
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var claim = scheduling.Claim(project.WorkspaceId, admitted.Key, "runner", now, digest, "model")!;
        var groundDir = Path.Combine(_workspace, ".metadata", "team-member-grounds");
        Directory.CreateDirectory(groundDir);
        File.WriteAllText(Path.Combine(groundDir, claim.ClaimToken + ".json"), body);

        var changes = Enumerable.Range(1, 4).Select(index => new TeamMemberNoteChange("add", Kind: "lesson",
            Source: "card:ALPHA-1", Areas: [area], Text: $"Review sample {index}.")).ToArray();
        var response = new TeamMemberOccurrenceResponseV1([], changes)
        {
            Status = "good",
            StatusReason = "The fixture supplied quality evidence.",
            Figures = [
                new("Samples", 4, "count", "card:ALPHA-1"),
                new("Inspected", 3, "count", "card:ALPHA-1"),
                new("Deferred", 1, "count", "card:ALPHA-1"),
            ],
        };
        var completion = new TeamMemberLeaseCompletion("runner", project.WorkspaceId, claim.Key, claim.ClaimToken!,
            true, JsonSerializer.Serialize(response, json), 100, 20, "model");
        var occurrences = factory.Services.GetRequiredService<TeamMemberOccurrenceService>();
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now.AddSeconds(1), default));
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now.AddSeconds(2), default));
        // AGT-4976: notes a team member writes are not watched one by one; they write no change record.
        var decisions = factory.Services.GetRequiredService<AgentStudio.DecisionRecords.StudioDecisionStore>();
        decisions.DrainChanges();
        Assert.Empty(decisions.Changes(DateTime.MinValue, DateTime.MaxValue));

        var qualityPath = $"{collection}/{quality.InstanceId}/notes";
        var rows = (await owner.GetFromJsonAsync<TeamMemberNoteView[]>(qualityPath))!;
        Assert.Equal(3, rows.Length);
        Assert.DoesNotContain(rows, row => row.Note.Text == "Review sample 4.");
        var evt = Assert.Single(scheduling.ReadLog(project.WorkspaceId, quality.InstanceId!, null, 50).Entries,
            entry => entry.Event.Kind == "notes");
        Assert.Equal("4 refused: run limit", Assert.Single(evt.Event.MemoryWrites, value => value.Contains("refused")));

        WriteGitNotes(project, editor, [new("N-1", "observation", "owner", DateOnly.FromDateTime(now),
            null, [editor.Scope.Areas[0]], "An owner observation.")]);
        var retired = editor with { Handle = "@retired-member" };
        WriteGitNotes(project, retired, [new("N-2", "lesson", "owner", DateOnly.FromDateTime(now),
            null, [editor.Scope.Areas[0]], "Keep this archived note.")], legacyHeading: true);
        var retiredPath = TeamMemberNotesMarkdown.PathFor(retired.Handle!);
        var editorPath = $"{collection}/{editor.InstanceId}/notes";
        var editorRow = Assert.Single((await owner.GetFromJsonAsync<TeamMemberNoteView[]>(editorPath))!);
        var beforeMigration = int.Parse(GitNotes(project, "rev-list --count HEAD"));
        var work = new (ProjectRecord, IReadOnlyList<TeamMemberActivationV1>)[]
        {
            (project, [quality, editor]),
            (secondProject, [secondMember]),
        };

        // This dirty file prevents cleanup and proves the cutover uses the
        // committed copy, even while the old file remains on disk.
        var oldPath = TeamMemberNotesMarkdown.PathFor(editor.Handle!);
        var oldFile = Path.Combine(project.RepositoryPath!, oldPath);
        var original = File.ReadAllText(oldFile);
        File.WriteAllText(oldFile, original.Replace("An owner observation.", "An uncommitted legacy change."));
        notes.Maintain(work, now);
        Assert.True(File.Exists(oldFile));
        Assert.Equal(beforeMigration, int.Parse(GitNotes(project, "rev-list --count HEAD")));
        Assert.Equal(editorRow.Note.Text,
            Assert.Single((await owner.GetFromJsonAsync<TeamMemberNoteView[]>(editorPath))!).Note.Text);
        Assert.Contains(editorRow.Note.Text, data.Read(notes.DataPath(editor)).Content);

        File.WriteAllText(oldFile, original);
        notes.Maintain(work, now);
        Assert.False(File.Exists(oldFile));
        Assert.False(File.Exists(Path.Combine(project.RepositoryPath!, retiredPath)));
        Assert.Contains("Keep this archived note.", data.Read(notes.DataPath(retired)).Content);
        Assert.Equal(beforeMigration + 1, int.Parse(GitNotes(project, "rev-list --count HEAD")));
        Assert.Equal(new[] { oldPath, retiredPath }.Order(StringComparer.Ordinal),
            GitNotes(project, "diff-tree --no-commit-id --name-only -r HEAD").Split('\n'));
        var editorEdit = new TeamMemberNoteEdit("lesson", "owner", null, editorRow.Note.Areas, "The owner changed the observation.", editorRow.Revision);
        using var published = await owner.PutAsJsonAsync($"{editorPath}/N-1", editorEdit);
        Assert.Equal(HttpStatusCode.NoContent, published.StatusCode);
        var ownerName = factory.Services.GetRequiredService<AccessSecurityStore>().ListUsers().Single(user => user.Role == StudioRoles.Owner).DisplayName;
        Assert.Equal(ownerName, GitNotes(data.Root, "log -1 --format=%an"));
        using var stale = await owner.PutAsJsonAsync($"{editorPath}/N-1", editorEdit);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        notes.AddLesson(secondMember, "test-lesson", "owner", "The second project has its own note.", secondMember.Scope.Areas[0], now);
        var beforeBatch = int.Parse(GitNotes(data.Root, "rev-list --count HEAD"));
        notes.Maintain(work, now);
        Assert.Equal(beforeBatch, int.Parse(GitNotes(data.Root, "rev-list --count HEAD")));
        notes.Maintain(work, now.AddDays(1));
        Assert.Equal(beforeBatch + 1, int.Parse(GitNotes(data.Root, "rev-list --count HEAD")));
        var paths = GitNotes(data.Root, "diff-tree --no-commit-id --name-only -r HEAD").Split('\n').Select(path => path.Trim());
        Assert.Equal(new[] { notes.DataPath(quality), notes.DataPath(secondMember) }, paths);
        notes.Maintain(work, now.AddDays(1).AddHours(1));
        Assert.Equal(beforeBatch + 1, int.Parse(GitNotes(data.Root, "rev-list --count HEAD")));
        Assert.Equal(beforeMigration + 1, int.Parse(GitNotes(project, "rev-list --count HEAD")));

        var edited = rows[0].Note with { Text = "Read the owner's Git edit on the next read." };
        WriteDataByHand(data.Root, notes.DataPath(quality),
            TeamMemberNotesMarkdown.Render(rows.Select(row => row.Note.Id == edited.Id ? edited : row.Note)));
        Assert.Equal(edited.Text, notes.Read(quality).Single(row => row.Note.Id == edited.Id).Note.Text);
        var reread = (await owner.GetFromJsonAsync<TeamMemberNoteView[]>(qualityPath))!;
        Assert.Equal(edited.Text, reread.Single(row => row.Note.Id == edited.Id).Note.Text);
        using var proposal = await owner.PostAsJsonAsync($"{qualityPath}/{edited.Id}/propose-rule",
            new { revision = edited.Revision });
        Assert.True(proposal.IsSuccessStatusCode, await proposal.Content.ReadAsStringAsync());
        var taskKey = (await Body(proposal)).GetProperty("taskKey").GetString();
        Assert.False(string.IsNullOrWhiteSpace(taskKey));
        using var retry = await owner.PostAsJsonAsync($"{qualityPath}/{edited.Id}/propose-rule",
            new { revision = edited.Revision });
        Assert.Equal(taskKey, (await Body(retry)).GetProperty("taskKey").GetString());
        using var deleted = await owner.DeleteAsync($"{qualityPath}/{edited.Id}?revision={edited.Revision}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.DoesNotContain((await owner.GetFromJsonAsync<TeamMemberNoteView[]>(qualityPath))!, row => row.Note.Id == edited.Id);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task TeamMember_copy_keeps_the_role_settings_and_only_owner_preferences()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var source = SetNotesRepository(projects, RegisterAlpha(factory));
        var destination = SetNotesRepository(projects, projects.EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "Beta", source.WorkspaceId, _clock));
        var collection = $"/api/workspaces/{source.WorkspaceId}/team-members/instances";
        var original = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, source.Id),
            Allowance: new(TokensPerWeek: 18_000)));
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var preference = new TeamMemberNote("N-1", "owner-preference", "owner", today, null, [],
            "The owner prefers short evidence summaries.");
        WriteGitNotes(source, original,
        [
            preference,
            new("N-2", "lesson", "ALPHA-1", today, null, [original.Scope.Areas[0]], "This project's test gate reads fixtures."),
        ], legacyHeading: true);
        var priorRevision = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(TeamMemberNotesMarkdown.Render([preference], legacyHeading: true))));
        var edited = preference with { Text = "The owner prefers evidence summaries with links." };
        var legacyQueue = JsonSerializer.Serialize(new
        {
            pending = new[] { new { instance = original.InstanceId, day = today, id = preference.Id, before = priorRevision, after = edited } },
            unlogged = new { },
            upkeep = new { },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var queueObject = StudioDataGit.Run(source.RepositoryPath!, ["hash-object", "-w", "--stdin"], legacyQueue).Trim();
        StudioDataGit.Run(source.RepositoryPath!, ["update-ref", "--stdin"],
            StudioDataGit.RefUpdate(TeamMemberNotesData.LegacyQueueRef(source.Id), queueObject, null));
        var copy = await CreateNoteTeamMember(owner, collection, new("documentation-editor", new(TeamMemberPlaces.Project, destination.Id),
            CopyFromInstanceId: original.InstanceId));

        Assert.Equal(original.RoleId, copy.RoleId);
        Assert.Equal(original.Settings.Allowance, copy.Settings.Allowance);
        Assert.Equal([destination.Id], copy.Scope.Projects);
        var copied = Assert.Single((await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{collection}/{copy.InstanceId}/notes"))!);
        Assert.Equal(("N-1", "owner-preference", "owner"), (copied.Note.Id, copied.Note.Kind, copied.Note.Source));
        Assert.Equal(edited.Text, copied.Note.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    public void Studio_data_keeps_the_last_valid_commit_and_records_one_owner_item(bool tooMany)
    {
        using var factory = BuildFactory();
        var service = factory.Services.GetRequiredService<StudioDataRepository>();
        var date = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var note = new TeamMemberNote("N-1", "lesson", "owner", date, null, [], "Keep the last valid note.");
        var path = TeamMemberNotesData.PathFor("ws-default", "PROJ-001", "@a-member");
        var content = TeamMemberNotesMarkdown.Render([note]);
        var read = service.Read(path);
        Assert.Equal(new StudioDataFile(null, null), read);
        var author = new StudioDataAuthor("Acting Owner", "owner@example.test");
        var valid = service.Write(read.CommitSha, new Dictionary<string, string?> { [path] = content }, author, "Publish notes");
        Assert.Equal("1", GitNotes(service.Root, "rev-list --count HEAD"));
        Assert.Equal($"{author.Name}|{author.Email}", GitNotes(service.Root, "log -1 --format=%an|%ae"));
        Assert.Equal(new StudioDataFile(content, valid), service.Read(path));

        var invalid = tooMany
            ? TeamMemberNotesMarkdown.Render(Enumerable.Range(1, 41).Select(index => note with { Id = $"N-{index}" }))
            : TeamMemberNotesMarkdown.Render([note, note with { Id = "N-2", Kind = "unsupported" }]);
        WriteDataByHand(service.Root, path, invalid);
        var rejected = GitNotes(service.Root, "rev-parse HEAD");
        Assert.NotEqual(valid, rejected);
        Assert.Equal(new StudioDataFile(content, valid), service.Read(path));

        // Construct a cold reader over the same repository and feed.
        var restarted = new StudioDataRepository(factory.Services.GetRequiredService<IConfiguration>(),
            factory.Services.GetServices<IStudioDataValidator>(), factory.Services.GetRequiredService<WorkspaceArtifactPushQueue>(),
            factory.Services.GetRequiredService<AgentMessageBusBridge>(), factory.Services.GetRequiredService<ProjectRegistry>(),
            factory.Services.GetRequiredService<TaskScannerService>(), NullLogger<StudioDataRepository>.Instance);
        Assert.Equal(new StudioDataFile(content, valid), restarted.Read(path));
        var feed = factory.Services.GetRequiredService<AgentMessageBusStore>().Query(_workspace, null, new());
        var item = Assert.Single(feed, message => message.Topic == "studio_data_repository_invalid");
        Assert.Contains(path, item.Body);
        Assert.Contains(tooMany ? "at most 40" : "Invalid team member note section N-2", item.Body);

        var correction = TeamMemberNotesMarkdown.Render([note with { Text = "Valid again." }]);
        WriteDataByHand(service.Root, path, correction);
        Assert.Equal(new StudioDataFile(correction, GitNotes(service.Root, "rev-parse HEAD")), restarted.Read(path));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Configured_Studio_data_remote_receives_commits_and_supplies_hand_edits()
    {
        var remote = Path.Combine(_workspace + "-state", "data-origin");
        Directory.CreateDirectory(remote);
        GitNotes(remote, "init -q --bare --initial-branch=main");
        using var factory = BuildFactory(studioDataRemote: remote);
        var repository = factory.Services.GetRequiredService<StudioDataRepository>();
        Assert.False(repository.Exists);
        Assert.True(repository.RefreshRemote());
        var path = "installation/example.txt";
        var commit = repository.Write(repository.Read(path).CommitSha,
            new Dictionary<string, string?> { [path] = "Initial data." }, StudioDataAuthor.Studio, "Publish data");
        Assert.NotNull(commit);

        var publication = factory.Services.GetRequiredService<WorkspaceArtifactPushQueue>();
        var worker = new WorkspaceArtifactPushWorker(publication, NullLogger<WorkspaceArtifactPushWorker>.Instance,
            factory.Services.GetRequiredService<IConfiguration>());
        await worker.SweepPendingAsync(default);
        Assert.Equal(commit, GitNotes(remote, "rev-parse HEAD"));

        WriteDataByHand(remote, path, "Hand edit.");
        Assert.Equal(new StudioDataFile("Hand edit.", GitNotes(remote, "rev-parse HEAD")), repository.Read(path));
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected void WriteDataByHand(string repository, string path, string content)
    {
        var checkout = Path.Combine(_workspace + "-state", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);
        GitNotes(Path.GetDirectoryName(checkout)!, $"clone -q -- \"{repository}\" \"{checkout}\"");
        var file = Path.Combine(checkout, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        GitNotes(checkout, $"add -- {path}");
        GitNotes(checkout, "-c user.name=Owner -c user.email=owner@example.test commit -qm hand-edit");
        GitNotes(checkout, "push -q origin main");
    }

    private protected async Task<TeamMemberActivationV1> CreateNoteTeamMember(HttpClient owner, string collection, TeamMemberCreateRequest request)
    {
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var response = await owner.PostAsJsonAsync(collection, request);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<TeamMemberActivationV1>())!;
    }

    private protected ProjectRecord SetNotesRepository(ProjectRegistry projects, ProjectRecord project)
    {
        var path = Path.Combine(_workspace + "-state", project.Id);
        Directory.CreateDirectory(path);
        var updated = project with { RepositoryPath = path };
        GitNotes(updated, "init -q -b main");
        GitNotes(updated, "config user.name TeamMemberTest");
        GitNotes(updated, "config user.email team member@example.test");
        GitNotes(updated, "commit --allow-empty -qm seed");
        return projects.SetRepositoryPath(project.Id, path);
    }

    private protected static void WriteGitNotes(ProjectRecord project, TeamMemberActivationV1 teamMember,
        IReadOnlyList<TeamMemberNote> notes, bool legacyHeading = false)
    {
        var path = TeamMemberNotesMarkdown.PathFor(teamMember.Handle!);
        var file = Path.Combine(project.RepositoryPath!, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, TeamMemberNotesMarkdown.Render(notes, legacyHeading));
        GitNotes(project, $"add -- {path}");
        GitNotes(project, "commit -qm owner-notes");
    }

    private protected static string GitNotes(ProjectRecord project, string arguments) => GitNotes(project.RepositoryPath!, arguments);

    private protected static string GitNotes(string root, string arguments)
    {
        var (output, error, code) = WorktreeRepositorySeed.RunGit(root, arguments);
        Assert.True(code == 0, error);
        return output.Trim();
    }
}
