using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Shared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Project_notes_limit_the_run_and_share_one_daily_commit_that_reads_Git_edits()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = SetNotesRepository(projects, RegisterAlpha(factory));
        var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var quality = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var editor = await CreateNoteTeamMember(owner, collection, new("documentation-editor", new(TeamMemberPlaces.Project, project.Id)));
        var now = _clock.GetUtcNow().UtcDateTime;
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var notes = factory.Services.GetRequiredService<TeamMemberNotesService>();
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
        var groundDir = Path.Combine(_workspace, ".metadata", "persona-grounds");
        Directory.CreateDirectory(groundDir);
        File.WriteAllText(Path.Combine(groundDir, claim.ClaimToken + ".json"), body);

        var changes = Enumerable.Range(1, 4).Select(index => new TeamMemberNoteChange("add", Kind: "lesson",
            Source: "card:ALPHA-1", Areas: [area], Text: $"Review sample {index}.")).ToArray();
        var completion = new TeamMemberLeaseCompletion("runner", project.WorkspaceId, claim.Key, claim.ClaimToken!,
            true, JsonSerializer.Serialize(new TeamMemberOccurrenceResponseV1([], changes), json), 100, 20, "model");
        var occurrences = factory.Services.GetRequiredService<TeamMemberOccurrenceService>();
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now.AddSeconds(1), default));
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now.AddSeconds(2), default));

        var qualityPath = $"{collection}/{quality.InstanceId}/notes";
        var rows = (await owner.GetFromJsonAsync<TeamMemberNoteView[]>(qualityPath))!;
        Assert.Equal(3, rows.Length);
        Assert.DoesNotContain(rows, row => row.Note.Text == "Review sample 4.");
        var evt = Assert.Single(scheduling.ReadLog(project.WorkspaceId, quality.InstanceId!, null, 50).Entries,
            entry => entry.Event.Kind == "notes");
        Assert.Equal("4 refused: run limit", Assert.Single(evt.Event.MemoryWrites, value => value.Contains("refused")));

        WriteGitNotes(project, editor, [new("N-1", "observation", "owner", DateOnly.FromDateTime(now),
            null, [editor.Scope.Areas[0]], "An owner observation.")]);
        var editorPath = $"{collection}/{editor.InstanceId}/notes";
        var editorRow = Assert.Single((await owner.GetFromJsonAsync<TeamMemberNoteView[]>(editorPath))!);
        var editorEdit = new TeamMemberNoteEdit("lesson", "owner", null, editorRow.Note.Areas, "The owner changed the observation.", editorRow.Revision);
        using var queued = await owner.PutAsJsonAsync($"{editorPath}/N-1", editorEdit);
        Assert.Equal(HttpStatusCode.NoContent, queued.StatusCode);
        using var stale = await owner.PutAsJsonAsync($"{editorPath}/N-1", editorEdit);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var before = GitNotes(project, "rev-list --count HEAD");

        notes.Maintain(project, [quality, editor], now);
        Assert.Equal(before, GitNotes(project, "rev-list --count HEAD"));
        notes.Maintain(project, [quality, editor], now.AddDays(1));
        Assert.Equal(int.Parse(before) + 1, int.Parse(GitNotes(project, "rev-list --count HEAD")));
        var paths = GitNotes(project, "diff-tree --no-commit-id --name-only -r HEAD").Split('\n').Select(path => path.Trim());
        Assert.Contains(TeamMemberNotesMarkdown.PathFor(quality.Handle!), paths);
        Assert.Contains(TeamMemberNotesMarkdown.PathFor(editor.Handle!), paths);
        notes.Maintain(project, [quality, editor], now.AddDays(1).AddHours(1));
        Assert.Equal(int.Parse(before) + 1, int.Parse(GitNotes(project, "rev-list --count HEAD")));

        var edited = rows[0].Note with { Text = "Read the owner's Git edit on the next read." };
        WriteGitNotes(project, quality, rows.Select(row => row.Note.Id == edited.Id ? edited : row.Note).ToArray());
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
        WriteGitNotes(source, original,
        [
            new("N-1", "owner-preference", "owner", today, null, [], "The owner prefers short evidence summaries."),
            new("N-2", "lesson", "ALPHA-1", today, null, [original.Scope.Areas[0]], "This project's test gate reads fixtures."),
        ]);
        var copy = await CreateNoteTeamMember(owner, collection, new("documentation-editor", new(TeamMemberPlaces.Project, destination.Id),
            CopyFromInstanceId: original.InstanceId));

        Assert.Equal(original.RoleId, copy.RoleId);
        Assert.Equal(original.Settings.Allowance, copy.Settings.Allowance);
        Assert.Equal([destination.Id], copy.Scope.Projects);
        var copied = Assert.Single((await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{collection}/{copy.InstanceId}/notes"))!);
        Assert.Equal(("N-1", "owner-preference", "owner"), (copied.Note.Id, copied.Note.Kind, copied.Note.Source));
        Assert.Equal("The owner prefers short evidence summaries.", copied.Note.Text);
    }

    private async Task<TeamMemberActivationV1> CreateNoteTeamMember(HttpClient owner, string collection, TeamMemberCreateRequest request)
    {
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var response = await owner.PostAsJsonAsync(collection, request);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<TeamMemberActivationV1>())!;
    }

    private ProjectRecord SetNotesRepository(ProjectRegistry projects, ProjectRecord project)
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

    private static void WriteGitNotes(ProjectRecord project, TeamMemberActivationV1 teamMember, IReadOnlyList<TeamMemberNote> notes)
    {
        var path = TeamMemberNotesMarkdown.PathFor(teamMember.Handle!);
        var file = Path.Combine(project.RepositoryPath!, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, TeamMemberNotesMarkdown.Render(notes));
        GitNotes(project, $"add -- {path}");
        GitNotes(project, "commit -qm owner-notes");
    }

    private static string GitNotes(ProjectRecord project, string arguments)
    {
        var (output, error, code) = WorktreeRepositorySeed.RunGit(project.RepositoryPath!, arguments);
        Assert.True(code == 0, error);
        return output.Trim();
    }
}
