namespace AgentStudio.Cli;

/// <summary>
/// The posture of a lookup's one-shot call (AGT-5519). The usual Claude one-shot skips every
/// permission check, so Claude gets its file reading tools and nothing else: no shell, no edit, no
/// web, no MCP server, and no prompt that could grant more. Codex keeps <c>--sandbox read-only</c>.
/// </summary>
/// <param name="ReadFolder">A folder outside the working directory that Claude may also read.</param>
/// <param name="CodexHome">The Codex home of the sender's approved sign-in, or null for the host's.</param>
public sealed record CliLookupPosture(string ReadFolder, string? CodexHome = null)
{
    /// <summary>
    /// Replaces the skip-permissions flag. It throws unless it finds exactly that flag and no other
    /// posture, so a changed launcher can never start a lookup with writing tools.
    /// </summary>
    internal void NarrowClaude(IList<string> arguments)
    {
        if (arguments.Count(argument => argument == HostOneShotIsolation.SkipPermissions) != 1
            || arguments.Any(argument => argument is "--permission-mode" or "--allowedTools" or "--tools"))
            throw new InvalidOperationException("The Claude launch does not carry the expected permission posture.");
        // Claude's list options take every value up to the next option, so each one is followed by an option.
        var index = arguments.IndexOf(HostOneShotIsolation.SkipPermissions);
        arguments.RemoveAt(index);
        foreach (var argument in new[]
                 {
                     "--add-dir", ReadFolder,
                     "--tools", "Read,Grep,Glob",
                     "--strict-mcp-config", "--mcp-config", "{\"mcpServers\":{}}",
                     "--permission-mode", "dontAsk",
                 })
            arguments.Insert(index++, argument);
    }
}
