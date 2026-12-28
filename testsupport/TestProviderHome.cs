namespace AgentStudio.TestSupport;

/// <summary>
/// Gives a test host its own Codex and Claude folders with stand-in sign-ins
/// (AGT-5448).
///
/// Heavy provider processes wait for a free sign-in in the folders named by
/// <c>CODEX_HOME</c> and <c>CLAUDE_CONFIG_DIR</c>, or in <c>~/.codex</c> and
/// <c>~/.claude</c> without them. A test that starts a stand-in program takes the
/// same way: on a machine without a sign-in it waited without an end, and on a
/// machine with one it held the locks of real work.
/// </summary>
public static class TestProviderHome
{
    // Enough entries that tests running at the same time do not wait for each other.
    private const int CodexSignIns = 16;

    private static string Home => Path.Combine(Path.GetTempPath(), "provider-home");

    /// <summary>
    /// Whether this variable holds a stand-in folder that <see cref="Install"/> set
    /// in this process, and not a value the process inherited.
    /// </summary>
    public static bool IsStandIn(string name, string? value)
        => name is "CODEX_HOME" or "CLAUDE_CONFIG_DIR"
           && Path.GetDirectoryName(value) == Home;

    /// <summary>
    /// Creates <c>provider-home</c> below the temp root of this process and points
    /// both variables at it. Child processes inherit them. A failure is thrown: a
    /// test host that carried on would use the real folders of the machine.
    /// </summary>
    public static void Install()
    {
        var home = Home;
        // Only the pool next to .codex exists; ProviderProcessAdmission finds it there.
        var codex = Path.Combine(home, ".codex");
        for (var id = 1; id <= CodexSignIns; id++)
        {
            var entry = Directory.CreateDirectory(Path.Combine(codex + "-sign-ins", id.ToString()));
            File.WriteAllText(Path.Combine(entry.FullName, "auth.json"), "{}");
        }

        var claude = Directory.CreateDirectory(Path.Combine(home, ".claude")).FullName;
        Environment.SetEnvironmentVariable("CODEX_HOME", codex);
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", claude);
    }
}
