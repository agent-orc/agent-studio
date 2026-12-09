using AgentStudio.Deploy;

namespace AgentStudio.Instructions;

/// <summary>
/// The product state of instruction files (AGT-4817): one batched
/// <see cref="ProductStateService.Read"/> of the Studio's source project for
/// every repository path a catalogue response carries. The read serves the
/// background facts of the product state service and starts no Git.
/// Overrides live outside the repository and get no state.
/// </summary>
public sealed class InstructionProductStates
{
    private readonly Func<string?> _project;
    private readonly Func<string, IReadOnlyList<string>, ProductStateResponse> _read;

    public InstructionProductStates(StudioReleasesService studio, ProductStateService states)
        : this(() => studio.Source, (project, paths) => states.Read(project, [], [], paths))
    {
    }

    internal InstructionProductStates(Func<string?> project, Func<string, IReadOnlyList<string>, ProductStateResponse> read)
    {
        _project = project;
        _read = read;
    }

    /// <summary>
    /// Sets <see cref="InstructionItem.ProductState"/> on every repository-backed
    /// item. Null when the installation has no Studio source project.
    /// </summary>
    public InstructionProductStateStatus? Apply(IReadOnlyCollection<InstructionItem> items)
    {
        if (_project() is not { } project) return null;
        var files = items.Where(item => !item.IsOverride && !string.IsNullOrWhiteSpace(item.Path)).ToList();
        var paths = files.Select(item => item.Path!).Distinct(StringComparer.Ordinal).ToArray();
        ProductStateResponse response;
        try { response = _read(project, paths); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The catalogue stays readable; its items then carry no product state.
            return new InstructionProductStateStatus(project, ProductStateAvailability.Unavailable,
                "The product state could not be read: " + exception.Message);
        }
        // Entries come back in request order, one per requested path.
        var byPath = new Dictionary<string, ProductStateEntry>(StringComparer.Ordinal);
        for (var index = 0; index < paths.Length && index < response.Paths.Count; index++)
            byPath[paths[index]] = response.Paths[index];
        foreach (var item in files)
            item.ProductState = byPath.GetValueOrDefault(item.Path!);
        return new InstructionProductStateStatus(response.Project, response.Availability, response.Detail);
    }
}

/// <param name="Project">The Studio source project whose integration branch and environments the states read.</param>
/// <param name="Availability"><see cref="ProductStateAvailability"/>; <c>warming</c> until the first background read.</param>
public sealed record InstructionProductStateStatus(string Project, string Availability, string? Detail);
