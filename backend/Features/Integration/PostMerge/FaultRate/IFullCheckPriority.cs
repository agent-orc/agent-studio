namespace AgentStudio.Integration;

/// <summary>
/// AGT-5585: whether the full check of a project comes before those of other
/// projects, because its live version is not sure enough. Read requests ask it,
/// so an implementation never starts Git.
/// </summary>
public interface IFullCheckPriority
{
    bool ComesFirst(string project);
}
