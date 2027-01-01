using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamMemberNamingStrategy(string Kind, string? Theme = null,
    IReadOnlyList<string>? Names = null, string? Order = null)
{
    internal static readonly TeamMemberNamingStrategy Default = new("V2");

    internal bool IsValid => Kind switch
    {
        "V1" or "V2" or "V3" => Theme is null && Names is null && Order is null,
        "V4" => Theme is "stars" or "rivers" or "minerals" && Names is null && Order is null,
        "V5" => Theme is null && Names is not null && Order is null or "in-order" or "random"
            && Names.All(TeamMemberNames.IsValid)
            && Names.Select(name => name.Trim().Normalize()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Names.Count,
        _ => false,
    };

    internal static TeamMemberNamingStrategy? Parse(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind == JsonValueKind.Null) return null;
        var strategy = element.Value.ValueKind == JsonValueKind.String
            ? new(element.Value.GetString()!)
            : element.Value.Deserialize<TeamMemberNamingStrategy>(TeamDefinition.Json);
        return strategy is { IsValid: true } ? strategy : throw new JsonException(
            "Use namingStrategy V1, V2, V3, V4 with a theme, or V5 with a list of names.");
    }
}

public sealed class TeamMemberNamingSettings
{
    internal const string Path = "installation/settings.json";
    private readonly StudioDataRepository _repository;

    internal TeamMemberNamingSettings(StudioDataRepository repository) => _repository = repository;

    internal void Prime(ILogger logger)
    {
        try { _repository.ReadSnapshot(refreshRemote: false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Could not load the Studio data snapshot at startup.");
        }
    }

    // Startup and the maintenance worker observe Git. Request handlers only read the published snapshot.
    internal IReadOnlyDictionary<string, string> Read()
    {
        if (_repository.Published is { } snapshot) return snapshot.Files;
        if (!_repository.Exists) return StudioDataSnapshot.Empty.Files;
        throw new SecurityOperationException(503, "team-member-naming-settings-unavailable",
            "The Studio data snapshot is not available. Try again after the data repository refreshes.");
    }

    internal static TeamMemberNamingStrategy Resolve(IReadOnlyDictionary<string, string> files, string workspace, TeamMemberPlace place)
    {
        if (place.Kind != TeamMemberPlaces.Installation)
        {
            var scope = new TeamScope(workspace, place.Kind == TeamMemberPlaces.Project ? place.Id : null);
            if (files.TryGetValue(scope.Path, out var team)
                && TeamMemberNamingStrategy.Parse(TeamDefinition.Parse(team).NamingStrategy) is { } strategy)
                return strategy;
        }
        return files.TryGetValue(Path, out var settings) ? Parse(settings) ?? TeamMemberNamingStrategy.Default
            : TeamMemberNamingStrategy.Default;
    }

    internal static TeamMemberNamingStrategy? Parse(string settings)
    {
        using var document = JsonDocument.Parse(settings, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Installation settings must be a JSON object.");
        return root.TryGetProperty("namingStrategy", out var value) ? TeamMemberNamingStrategy.Parse(value) : null;
    }
}

internal sealed class TeamMemberNamingSettingsValidator : IStudioDataValidator
{
    public bool Matches(string path) => path == TeamMemberNamingSettings.Path;

    public string? Error(string path, string content)
    {
        try { TeamMemberNamingSettings.Parse(content); return null; }
        catch (JsonException error) { return error.Message; }
    }
}
