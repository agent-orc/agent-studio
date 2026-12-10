using System.Text.RegularExpressions;

namespace AgentStudio.Shared;

internal static partial class PersonaSlug
{
    [GeneratedRegex("^[a-z][a-z0-9]*(-[a-z0-9]+)*$")] public static partial Regex Pattern();
}
