using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberActivationStore
{
    public TeamMemberActivationV1 Rename(string workspaceId, string instanceId, TeamMemberRenameRequest request, HumanPrincipal owner)
    {
        _security.RequireTeamMemberOwner(owner);
        lock (_gate)
        {
            var current = RequireInstance(workspaceId, instanceId);
            var state = StateLocked(Workspace(workspaceId));
            // Use the stored state so a rename never materializes a time-dependent lifecycle projection.
            current = state.Activations.Single(value => value.InstanceId == current.InstanceId);
            var id = current.InstanceId!;
            var name = request.DisplayName is null ? current.Name! : DisplayName(request.DisplayName);
            if (!string.Equals(name, current.Name, StringComparison.OrdinalIgnoreCase)
                && UsedNames(state, current.Place!, exceptCurrent: id).Contains(name))
                throw NameTaken();
            var handle = name == current.Name ? current.Handle! : GeneratedHandle(name, current.Place!, id);
            var alias = RequestedAlias(request.Handle, handle, id, current.PreviousHandles);
            if (name == current.Name && alias is null) return Project(current, Now);
            var updated = RecordNameChange(state, current, name, handle, alias, owner.User.Id, "rename");
            try
            {
                _security.AppendTeamMemberAudit(owner.User.Id, "team-member.rename", state.WorkspaceId, id,
                    new { oldName = current.Name, newName = name, oldHandle = current.Handle, handle, alias });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Warn(ex, "Could not mirror the committed team member rename to the IAM audit.");
            }
            return Project(updated, Now);
        }
    }

    internal static bool MatchesName(TeamMemberActivationV1 member, string query) =>
        (member.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (member.Handle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || member.PreviousHandles.Any(handle => handle.Contains(query, StringComparison.OrdinalIgnoreCase))
        || member.NameHistory.Any(change => change.OldName.Contains(query, StringComparison.OrdinalIgnoreCase));

    internal static bool MatchesHandle(TeamMemberActivationV1 member, string identifier) => identifier.StartsWith('@')
        && (string.Equals(member.Handle, identifier, StringComparison.OrdinalIgnoreCase)
            || member.PreviousHandles.Contains(identifier, StringComparer.OrdinalIgnoreCase));

    private static string ShortRole(TeamMemberDescriptorV1 role) => role.Id == "quality-lead" ? "Quality" : role.Title;

    private string PlaceLabel(TeamMemberPlace place, bool legacy = false)
    {
        if (place.Kind == TeamMemberPlaces.Installation) return "Installation";
        if (place.Kind == TeamMemberPlaces.Project && _findProject(place.Id) is { } project)
            return legacy || string.IsNullOrWhiteSpace(project.ShortCode) ? project.DisplayName : project.ShortCode;
        return (place.Kind == TeamMemberPlaces.Workspace ? _workspaceName(place.Id) : null) ?? place.Id;
    }

    private (string Name, string Handle, string? Alias) NewTeamMemberIdentity(TeamMemberWorkspaceStateV1 state,
        TeamMemberDescriptorV1 role, TeamMemberPlace place, string id, TeamMemberRenameRequest? request,
        IReadOnlySet<string>? reservedHandles = null, Random? namingRandom = null)
    {
        var used = UsedNames(state, place);
        var name = request?.DisplayName is { } supplied ? DisplayName(supplied)
            : TeamMemberNames.Next(Strategy(_namingSettings?.Read(), state, place), ShortRole(role), PlaceLabel(place), used, namingRandom);
        if (used.Contains(name)) throw NameTaken();
        var handle = GeneratedHandle(name, place, id, reservedHandles);
        return (name, handle, RequestedAlias(request?.Handle, handle, id, []));
    }

    private static TeamMemberNamingStrategy Strategy(IReadOnlyDictionary<string, string>? settings,
        TeamMemberWorkspaceStateV1 state, TeamMemberPlace place) => settings is null ? TeamMemberNamingStrategy.Default
        : TeamMemberNamingSettings.Resolve(settings, state.WorkspaceId, place);

    private static HashSet<string> UsedNames(TeamMemberWorkspaceStateV1 state, TeamMemberPlace place, string? exceptCurrent = null)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in state.Activations.Where(member => member.Place == place))
        {
            if (member.InstanceId != exceptCurrent && (member.Name ?? member.DisplayName) is { } current)
                used.Add(current.Normalize());
            foreach (var change in member.NameHistory) used.Add(change.OldName.Normalize());
        }
        return used;
    }

    private string GeneratedHandle(string name, TeamMemberPlace place, string id, IReadOnlySet<string>? reservedHandles = null)
    {
        var label = PlaceLabel(place);
        var ending = $" · {label}";
        var stem = name.Length > ending.Length && name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)
            ? name[..^ending.Length] : name;
        var nameSlug = Slug(stem);
        if (nameSlug.Length == 0)
            nameSlug = string.Join('-', stem.EnumerateRunes().Select(rune => $"u{rune.Value:x}"));
        var placeSlug = Slug(label);
        if (placeSlug.Length == 0) placeSlug = Slug(place.Id);
        placeSlug = placeSlug.Length == 0 ? "place" : placeSlug[..Math.Min(placeSlug.Length, 28)].TrimEnd('-');
        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? "" : "-" + number.ToString(CultureInfo.InvariantCulture);
            var maxName = 62 - placeSlug.Length - suffix.Length;
            var stemSlug = nameSlug[..Math.Min(nameSlug.Length, maxName)].TrimEnd('-');
            var candidate = $"@{stemSlug}{suffix}-{placeSlug}";
            if (!HandleTaken(candidate, id) && reservedHandles?.Contains(candidate) != true) return candidate;
        }
    }

    private string LegacyHandle(TeamMemberDescriptorV1 role, TeamMemberPlace place, string id)
    {
        static string LegacySlug(string value, string fallback)
        {
            var slug = SlugSeparators().Replace(value.ToLowerInvariant(), "-").Trim('-');
            return slug.Length == 0 ? SlugSeparators().Replace(fallback.ToLowerInvariant(), "-").Trim('-') : slug;
        }

        var basis = "@" + LegacySlug(ShortRole(role), role.Id) + "-" + LegacySlug(PlaceLabel(place, legacy: true), place.Id);
        if (basis.Length > 52) basis = basis[..52].TrimEnd('-');
        var handle = basis;
        for (var number = 2; HandleTaken(handle, id); number++) handle = $"{basis}-{number}";
        return handle;
    }

    private static string Slug(string value)
    {
        var ascii = string.Concat(value.Normalize(NormalizationForm.FormD)
            .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));
        return SlugSeparators().Replace(ascii.ToLowerInvariant(), "-").Trim('-');
    }

    private static string DisplayName(string value)
        => TeamMemberNames.IsValid(value) ? value.Trim().Normalize()
            : throw new SecurityOperationException(400, "invalid-team-member-name", "A team member name must have 1 to 200 characters.");

    private static SecurityOperationException NameTaken() => new(409, "team-member-name-taken",
        "This name has already been used in this team.");

    private string? RequestedAlias(string? value, string handle, string id, IReadOnlyList<string> aliases)
    {
        if (value is null) return null;
        var alias = value.Trim().ToLowerInvariant();
        if (alias.Length > 64 || !HandlePattern().IsMatch(alias))
            throw new SecurityOperationException(400, "invalid-team-member-handle", "Use an @handle with letters, numbers and single hyphens.");
        if (HandleTaken(alias, id))
            throw new SecurityOperationException(409, "team-member-handle-taken", "This team member handle is already in use.");
        return alias == handle || aliases.Contains(alias) ? null : alias;
    }

    private bool HandleTaken(string handle, string id)
        => _states.Values.SelectMany(state => state.Activations)
            .Any(value => value.InstanceId != id && MatchesHandle(value, handle));

    private TeamMemberActivationV1 RecordNameChange(TeamMemberWorkspaceStateV1 state, TeamMemberActivationV1 current,
        string name, string handle, string? alias, string actor, string action)
    {
        var change = new TeamMemberNameEvent(Now, actor, action, current.Name ?? current.DisplayName!, name,
            current.Handle!, handle, alias, current.State, current.ActivationRevision, current.DescriptorRevision,
            current.DescriptorDigest);
        var updated = ApplyNameChange(current, change);
        _nameJournal.Append(current.InstanceId!, change);
        UpdateNameProjection(state, updated);
        return updated;
    }

    private void UpdateNameProjection(TeamMemberWorkspaceStateV1 state, TeamMemberActivationV1 member)
        => _states[state.WorkspaceId] = state with { Activations = state.Activations
            .Select(current => current.InstanceId == member.InstanceId ? member : current).ToArray() };

    private static TeamMemberActivationV1 ApplyNameChange(TeamMemberActivationV1 current, TeamMemberNameEvent change) =>
        current with
        {
            Name = change.NewName, DisplayName = change.NewName, Handle = change.NewHandle,
            PreviousHandles = current.PreviousHandles.Concat(new[] { change.OldHandle, change.AddedAlias }.OfType<string>())
                .Where(handle => handle != change.NewHandle).Distinct(StringComparer.Ordinal).ToArray(),
            NameHistory = [.. current.NameHistory, change],
            History = change.Action == "rename"
                ? [.. current.History, new(change.At, change.Actor, change.Action, change.State, change.ActivationRevision,
                    change.DescriptorRevision, change.DescriptorDigest, null, change.OldName, change.NewName)]
                : current.History,
        };

    // Structural migration is also used during Git validation. Naming only runs after
    // this pass so validation can resolve existing IDs and handles without entering Git again.
    private void MigrateIdentitiesLocked()
    {
        if (_identitiesMigrated) return;
        var workspaceIds = _root is null ? [] : new[] { _root, Path.Combine(Path.GetDirectoryName(_root)!, "team-members") }
            .Where(Directory.Exists).SelectMany(directory => Directory.EnumerateFiles(directory, "*.json"))
            .Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .Where(id => SafeId().IsMatch(id)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var id in workspaceIds) LoadLocked(id);
        if (_installationCatalogue is not null) LoadLocked(InstallationModelWatch.ScopeId);
        // A later lifecycle write can already include the projection. Apply only
        // the committed journal entries that the loaded record has yet to see.
        var events = _nameJournal.Read();
        foreach (var state in _states.Values.OrderBy(value => value.WorkspaceId, StringComparer.Ordinal).ToArray())
        {
            foreach (var old in state.Activations)
            {
                var place = old.Place ?? (old.Steering is { } binding ? new TeamMemberPlace(TeamMemberPlaces.Project, binding.ProjectId)
                    : DefaultPlace(state.WorkspaceId));
                var id = old.InstanceId ?? InstanceKey(state.WorkspaceId, old.TeamMemberId);
                var member = old;
                // Every load repeats this: an earlier pass can have run without the access state, or the access
                // state can come from a backup that is older than the member id.
                if (old.TeamMemberId != id) _security?.BindTeamMemberInstance(state.WorkspaceId, old.TeamMemberId, id);
                if (old.InstanceId is null || old.RoleId is null || old.Place is null || old.DisplayName is null || old.Handle is null)
                {
                    member = old with
                    {
                        InstanceId = id, RoleId = old.RoleId ?? old.Descriptor.Id, Place = place,
                        DisplayName = old.DisplayName ?? old.Name ?? $"{ShortRole(old.Descriptor)} · {PlaceLabel(place, legacy: true)}",
                        Handle = old.Handle ?? LegacyHandle(old.Descriptor, place, id),
                    };
                    var current = _states[state.WorkspaceId];
                    SaveLocked(current with { Activations = current.Activations.Select(value =>
                        value.TeamMemberId == old.TeamMemberId ? member : value).ToArray() });
                }
                var restored = events[id].Skip(member.NameHistory.Count).Aggregate(member, ApplyNameChange);
                if (restored != member)
                {
                    var current = _states[state.WorkspaceId];
                    UpdateNameProjection(current, restored);
                }
            }
        }
        _identitiesMigrated = true;
    }

    private void MigrateNamesLocked()
    {
        if (_namesMigrated) return;
        var unnamed = _states.Values.SelectMany(state => state.Activations.Where(member => member.Name is null)
            .Select(member => (state.WorkspaceId, Member: member))).OrderBy(row => row.Member.ActivatedAt)
            .ThenBy(row => row.Member.InstanceId, StringComparer.Ordinal).ToArray();
        var settings = unnamed.Length > 0 ? _namingSettings?.Read() : null;
        foreach (var (workspace, member) in unnamed)
        {
            var state = _states[workspace];
            var role = member.Descriptor;
            var place = member.Place!;
            var label = PlaceLabel(place);
            var legacyName = member.DisplayName!;
            var oldDefault = $"{ShortRole(role)} · {PlaceLabel(place, legacy: true)}";
            var keep = legacyName != oldDefault || member.History.Any(change => change.Action == "rename");
            var name = keep && !UsedNames(state, place, exceptCurrent: member.InstanceId).Contains(legacyName.Normalize())
                ? legacyName.Normalize()
                : TeamMemberNames.Next(Strategy(settings, state, place), ShortRole(role), label, UsedNames(state, place));
            var handle = GeneratedHandle(name, place, member.InstanceId!);
            RecordNameChange(state, member, name, handle, null, "system", "backfill");
        }
        _namesMigrated = true;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugSeparators();

    [GeneratedRegex("^@[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex HandlePattern();
}
