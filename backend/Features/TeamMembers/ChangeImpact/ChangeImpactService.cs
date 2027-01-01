using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.StudioData;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The proposed change of a preview. Fields that do not apply to the object kind are ignored.
/// <c>TemplateDraft</c> marks a team draft loaded from a template: it can list members the
/// template creates, so its fixed limits come from the template check the editor runs first.
/// </summary>
internal sealed record ChangePreviewProposal(string? Action = null, string? ModelCategory = null,
    bool ResetModelCategory = false, JsonElement? Definition = null, string? ShortlistId = null, string? Candidate = null,
    bool TemplateDraft = false, string? Successor = null, IReadOnlyList<TeamMemberRelationChoice>? Relations = null)
{
    /// <summary>The handover choices a retirement preview checks its fixed limits with (AGT-4984).</summary>
    internal TeamMemberHandover Handover => new(string.IsNullOrWhiteSpace(Successor) ? null : Successor.Trim(), Relations);
}

/// <summary><c>POST /api/changes/preview</c>: the object by its version set kind and id, and the proposed change.</summary>
internal sealed record ChangePreviewRequest(string Kind, string Id, string? WorkspaceId = null,
    ChangePreviewProposal? Change = null, string? ChatProposalId = null);

/// <summary>
/// AGT-4977, owner decision E55: the consequences of a watched change before it is saved.
/// Who uses the object, which relations would be left without a holder, open cards and
/// running decisions, the weekly cost before and after, and fixed-limit violations from the
/// existing checks. Every preview is kept, so the save can store what it showed.
/// </summary>
internal sealed partial class ChangeImpactService(TeamMemberActivationStore activations, StudioDataRepository data,
    TeamDefinitionEditor editor, TeamChangeLog changes, TeamHiring hiring, StudioDecisionStore decisions,
    ProjectRegistry projects, WorkspaceRegistry workspaces, GoalService goals, ITaskScanner scanner,
    TeamMemberItemStore items, ITokenPricing pricing, TimeProvider clock)
{
    /// <summary>Runs that read an object within this window use it (Do step 1).</summary>
    internal static readonly TimeSpan ReadWindow = TimeSpan.FromDays(30);

    internal const string Retire = "retire";
    internal const string Adopt = "adopt";
    internal const string Settings = "settings";
    internal const string Publish = "publish";
    internal const string Hire = "hire";
    internal const string Edit = "edit";

    private static readonly HashSet<string> ReadKinds = new(StringComparer.Ordinal)
    {
        StudioVersionKinds.Goal, StudioVersionKinds.Prompt, StudioVersionKinds.Skill, StudioVersionKinds.AgentDoc,
        StudioVersionKinds.Charter, StudioVersionKinds.Rule,
    };

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    internal StudioChangePreview Preview(ChangePreviewRequest request, string actor)
    {
        if (string.IsNullOrWhiteSpace(request.Kind) || string.IsNullOrWhiteSpace(request.Id) || request.Id.Length > 400)
            throw Invalid("Name the object kind and id.");
        var change = request.Change ?? new();
        var preview = request.Kind switch
        {
            StudioVersionKinds.TeamMember => Member(Workspace(request), request.Id, change),
            StudioVersionKinds.Team => Team(request.Id, change),
            StudioVersionKinds.AgentRole => Role(request.Id),
            StudioVersionKinds.OwnerPreference => Preference(request.Id),
            _ when ReadKinds.Contains(request.Kind) => Readers(request.Kind, request.Id),
            _ => throw Invalid($"No preview for '{request.Kind}'."),
        };
        preview = preview with
        {
            UsedBy = preview.UsedBy.Take(StudioChangePreview.MaxRows).ToArray(),
            UnheldRelations = preview.UnheldRelations.Take(StudioChangePreview.MaxRows).ToArray(),
            OpenCards = preview.OpenCards.Take(StudioChangePreview.MaxRows).ToArray(),
            RunningDecisions = preview.RunningDecisions.Take(StudioChangePreview.MaxRows).ToArray(),
        };
        decisions.KeepPreview(preview, actor, request.ChatProposalId is null ? null : JsonSerializer.SerializeToElement(request));
        return preview;
    }

    private StudioChangePreview Empty(string kind, string id, string? action) =>
        new(Guid.NewGuid().ToString("N"), kind, id, action, Now, [], [], [], [], null, []);

    private string Workspace(ChangePreviewRequest request) =>
        request.WorkspaceId is { Length: > 0 } workspace && workspaces.Find(workspace) is not null
            ? workspace : throw Invalid("Name the workspace of the team member.");

    /// <summary>Prompts, skills, agent docs, charters, goals and rules: the runs that read them in the last 30 days.</summary>
    private StudioChangePreview Readers(string kind, string id)
    {
        if (kind == StudioVersionKinds.Goal && StudioDecisionStore.ChangeProject(kind, id) is null)
            throw Invalid("A goal id is '<project>:<goal key>'.");
        return Empty(kind, id, Edit) with { UsedBy = UsedBy(kind, id), RunningDecisions = Running(decisions.OpenUsing(kind, id)) };
    }

    /// <summary>
    /// Team members and pipeline steps whose runs read the object since the read window
    /// started, from the version sets per run (AGT-4975). A team member run names its member
    /// in its set; any other run is a pipeline step named by its run id.
    /// </summary>
    internal IReadOnlyList<StudioChangeUser> UsedBy(string kind, string id)
    {
        var readers = new Dictionary<(string Kind, string Id), (string Label, string? Detail, int Runs, DateTime Last)>();
        foreach (var read in decisions.Reads(kind, id, Now - ReadWindow))
        {
            var (readerKind, readerId, label, detail) = Reader(read);
            var key = (readerKind, readerId);
            readers[key] = readers.TryGetValue(key, out var known)
                ? known with { Runs = known.Runs + 1, Last = known.Last > read.AtUtc ? known.Last : read.AtUtc }
                : (label, detail, 1, read.AtUtc);
        }
        return readers.OrderByDescending(pair => pair.Value.Last)
            .Select(pair => new StudioChangeUser(pair.Key.Kind, pair.Key.Id, pair.Value.Label,
                $"{pair.Value.Runs} {(pair.Value.Runs == 1 ? "run" : "runs")}{(pair.Value.Detail is { } detail ? " · " + detail : "")}",
                pair.Value.Last)).ToArray();
    }

    private (string Kind, string Id, string Label, string? Detail) Reader(StudioObjectRead read)
    {
        var parts = read.Run.Split(':');
        var instance = read.Versions.FirstOrDefault(entry => entry.Kind == StudioVersionKinds.TeamMember)?.Id
            ?? read.Versions.Select(entry => entry.Id)
                .FirstOrDefault(entry => entry.StartsWith(StudioVersionCapture.TeamMemberPrompt + ":", StringComparison.Ordinal))
                ?[(StudioVersionCapture.TeamMemberPrompt.Length + 1)..];
        if (instance is not null)
        {
            var member = parts is ["team-member", var workspace, ..] ? activations.FindInstance(workspace, instance) : null;
            return (StudioVersionKinds.TeamMember, instance, Name(member, instance), member?.Descriptor.Title);
        }
        var step = parts[0];
        var project = step is "coding" or "review" or "brief-check" && parts.Length > 1 ? parts[1] : null;
        var title = step switch
        {
            "coding" => "Coding run",
            "review" => "Review decision",
            "brief-check" => "Brief check",
            "engine" => "Engine decision",
            _ => step,
        };
        return ("pipeline-step", project is null ? step : step + ":" + project, title, project);
    }

    private IReadOnlyList<StudioChangeDecision> Running(IEnumerable<StudioDecisionRecord> records) =>
        records.Where(record => record.Status == StudioDecisionStatuses.Open)
            .Select(record => new StudioChangeDecision(record.Id, record.Question, record.Timeline[^1].AtUtc))
            .DistinctBy(decision => decision.Id).ToArray();

    /// <summary>Agent roles: the team members of that role and the team templates that contain it.</summary>
    private StudioChangePreview Role(string role)
    {
        var users = new List<StudioChangeUser>();
        foreach (var workspace in workspaces.List())
            foreach (var member in Instances(workspace.Id).Where(member => member.RoleId == role
                && member.State != TeamMemberStates.Retired))
                users.Add(new(StudioVersionKinds.TeamMember, member.InstanceId!, Name(member, member.InstanceId!),
                    $"{workspace.DisplayName} · {member.State}"));
        var snapshot = data.Exists ? data.ReadSnapshot(refreshRemote: false) : null;
        foreach (var template in Templates(snapshot).Where(template => template.Shape.Members.Any(member => member.RoleId == role)))
            users.Add(new("team-template", template.Id, template.Name, $"Version {template.Version}"));
        return Empty(StudioVersionKinds.AgentRole, role, Edit) with
        {
            UsedBy = users, RunningDecisions = Running(decisions.OpenUsing(StudioVersionKinds.AgentRole, role)),
        };
    }

    /// <summary>The newest version of each saved team template.</summary>
    private static IEnumerable<TeamTemplate> Templates(StudioDataSnapshot? snapshot)
    {
        if (snapshot is null) return [];
        var templates = new List<TeamTemplate>();
        foreach (var (path, content) in snapshot.Files.Where(file => file.Key.StartsWith(TeamTemplate.Root, StringComparison.Ordinal)))
        {
            try { templates.Add(TeamTemplate.Parse(content)); }
            catch (JsonException error) { SilentCatch.Note(error, "Change preview skipped an invalid team template."); }
        }
        return templates.GroupBy(template => template.Id).Select(group => group.MaxBy(template => template.Version)!);
    }

    /// <summary>Owner preferences: the team member they belong to and the runs that read them.</summary>
    private StudioChangePreview Preference(string id)
    {
        if (id.Split(':') is not [var workspace, var instance] || workspaces.Find(workspace) is null)
            throw Invalid("An owner preference id is '<workspace>:<instance>'.");
        var member = activations.FindInstance(workspace, instance) ?? throw NotFound();
        var users = UsedBy(StudioVersionKinds.OwnerPreference, id).ToList();
        if (users.All(user => user.Id != member.InstanceId))
            users.Insert(0, new(StudioVersionKinds.TeamMember, member.InstanceId!, Name(member, instance), "Reads them on every run"));
        return Empty(StudioVersionKinds.OwnerPreference, id, Edit) with
        {
            UsedBy = users,
            RunningDecisions = Running(decisions.OpenUsing(StudioVersionKinds.OwnerPreference, id)
                .Concat(decisions.List(StudioVersionKinds.TeamMember, instance))),
        };
    }

    private IReadOnlyList<TeamMemberActivationV1> Instances(string workspace)
    {
        try { return activations.Instances(workspace); }
        catch (SecurityOperationException error) when (error.Code == "workspace-not-found") { return []; }
    }

    internal static string Name(TeamMemberActivationV1? member, string id) => member?.DisplayName ?? member?.Name ?? id;

    private static SecurityOperationException Invalid(string message) => new(400, "invalid-change-preview", message);

    private static SecurityOperationException NotFound() =>
        new(404, "change-object-not-found", "The object of this change was not found.");
}
