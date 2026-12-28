using System.Text.Json;

namespace AgentStudio.MorningRound;

/// <summary>A role's chosen widgets; the overview shows one, the report up to four.</summary>
internal sealed record RoundChoice(string Overview, IReadOnlyList<string> Report);

internal sealed record RoundChoiceFile(int SchemaVersion, IReadOnlyDictionary<string, RoundChoice> Roles)
{
    public const int CurrentSchemaVersion = 1;
}

/// <summary>The pure rules of the choice.</summary>
internal static class RoundChoicePolicy
{
    internal static RoundChoice Default(RoundRoleDefinition role)
        => new(role.Widgets[0].Id, [.. role.Widgets.Take(role.ReportDefault).Select(widget => widget.Id)]);

    /// <summary>Why a choice cannot be stored; null when it can.</summary>
    internal static (string Code, string Error)? Refusal(RoundRoleDefinition role, RoundWidgetChoice? choice)
    {
        if (choice is not { Overview: { Length: > 0 } overview, Report: { Count: > 0 } report })
            return ("choice-incomplete", "A choice names one widget for the overview and at least one for the report.");
        if (report.Prepend(overview).FirstOrDefault(id => !role.Has(id)) is { } foreign)
            return ("unknown-widget", $"'{foreign}' is not a widget of the role '{role.RoleId}'.");
        if (report.Distinct(StringComparer.Ordinal).Count() != report.Count)
            return ("duplicate-widget", "The report names each widget once.");
        return report.Count > RoundWidgetCatalog.MaxReport
            ? ("too-many-widgets", $"The report shows at most {RoundWidgetCatalog.MaxReport} widgets.") : null;
    }

    /// <summary>The stored choice without the widgets that no longer exist, or the default.</summary>
    internal static RoundChoice Effective(RoundRoleDefinition role, RoundChoice? stored)
    {
        var standard = Default(role);
        if (stored is null) return standard;
        var report = (stored.Report ?? []).Where(role.Has).Distinct(StringComparer.Ordinal).Take(RoundWidgetCatalog.MaxReport).ToArray();
        return new(role.Has(stored.Overview) ? stored.Overview : standard.Overview, report.Length > 0 ? report : standard.Report);
    }
}

/// <summary>
/// The chosen widgets of a project, in <c>.metadata/morning-round-choices/&lt;workspace&gt;/&lt;project&gt;.json</c> of
/// the installation task repository. It is a setting of the Owner, so the workspace commits keep it.
/// </summary>
internal sealed class RoundChoiceStore(IConfiguration configuration)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _root = configuration["TaskRepository"] is { Length: > 0 } repository
        ? Path.Combine(repository, ".metadata", "morning-round-choices") : null;
    private readonly object _gate = new();

    /// <summary>The stored choice per role; empty before the first one.</summary>
    /// <exception cref="InvalidDataException">The file cannot be read as a choice.</exception>
    internal IReadOnlyDictionary<string, RoundChoice> Read(string workspaceId, string projectId)
    {
        if (_root is null) return new Dictionary<string, RoundChoice>();
        var path = PathFor(workspaceId, projectId);
        if (!File.Exists(path)) return new Dictionary<string, RoundChoice>();
        try
        {
            return JsonSerializer.Deserialize<RoundChoiceFile>(File.ReadAllText(path), Json)
                is { SchemaVersion: RoundChoiceFile.CurrentSchemaVersion, Roles: not null } file ? file.Roles
                : throw new InvalidDataException($"The widget choice {path} has an unknown format.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The widget choice {path} is not valid JSON.", exception);
        }
    }

    /// <summary>Stores the choice of one role. An unreadable file throws: replacing it would drop the other roles.</summary>
    internal void Write(string workspaceId, string projectId, string roleId, RoundChoice choice)
    {
        if (_root is null) throw new InvalidOperationException("A widget choice requires the installation task repository.");
        lock (_gate)
        {
            var roles = new SortedDictionary<string, RoundChoice>(StringComparer.Ordinal);
            foreach (var (role, stored) in Read(workspaceId, projectId)) roles[role] = stored;
            roles[roleId] = choice;
            DurableFile.WriteAllText(PathFor(workspaceId, projectId),
                JsonSerializer.Serialize(new RoundChoiceFile(RoundChoiceFile.CurrentSchemaVersion, roles), Json));
        }
    }

    private string PathFor(string workspaceId, string projectId)
        => MorningRoundStore.ProjectFolder(_root!, workspaceId, projectId) + ".json";
}
