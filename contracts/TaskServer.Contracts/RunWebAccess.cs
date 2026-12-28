namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// The web access level of one run (AGT-5655) and the launch arguments that enforce it. A page on
/// the web can carry instructions for the agent, so a research run that reads the web may write
/// only its results folder. The run record stores the level as the plain text of these constants.
/// The level covers the tools of the CLI; it is not a network block.
/// </summary>
public static class RunWebAccess
{
    public const string NoWeb = "no web";
    public const string ReadOnly = "web, read only";
    public const string MayChangeFiles = "web, may change files";

    /// <summary>The Claude tools of a research run with web access. Write and Edit reach only the results folder.</summary>
    public const string ClaudeReadOnlyTools = "Read,Grep,Glob,Write,Edit,WebSearch,WebFetch";

    private const string ClaudeWebTools = "WebSearch,WebFetch";
    private const string CodexWebOff = "web_search=\"disabled\"";

    private static readonly string[] ClaudeToolFlags =
        ["--tools", "--allowedTools", "--allowed-tools", "--disallowedTools", "--disallowed-tools", "--mcp-config", "--agents", "--chrome"];

    private static readonly string[] CodexWideningFlags =
        ["--search", "--add-dir", "--dangerously-bypass-approvals-and-sandbox", "--yolo", "--full-auto"];

    /// <summary>
    /// The level of a run, from what its card allows. Only research is narrowed. Gemini has no
    /// switch for its web tools, so its level says what such a run can do.
    /// </summary>
    public static string Decide(string? cliType, string? mode, bool allowWebAccess)
    {
        if (cliType?.Trim().ToLowerInvariant() is "gemini" or "agy") return MayChangeFiles;
        if (!allowWebAccess) return NoWeb;
        return string.Equals(mode?.Trim(), "research", StringComparison.OrdinalIgnoreCase) ? ReadOnly : MayChangeFiles;
    }

    /// <summary>
    /// The directory the CLI starts in. Codex may always write its working directory, so a
    /// read-only run starts in the results folder. Claude stays in the checkout.
    /// </summary>
    public static string WorkingDirectory(string? level, string cliType, string checkout, string resultsDirectory)
        => level == ReadOnly && cliType == "codex" ? resultsDirectory : checkout;

    /// <summary>
    /// Narrows a prepared launch to <paramref name="level"/>. It throws unless the launch carries
    /// the expected flags, so a changed launcher stops the start and never adds tools. The launch
    /// of a <see cref="ReadOnly"/> run must be built with the read-only permission mode.
    /// </summary>
    /// <param name="readDirectories">Folders outside the checkout that Claude may also read.</param>
    public static void Narrow(string level, string cliType, IList<string> arguments, string resultsDirectory,
        string? workingDirectory, params string[] readDirectories)
    {
        switch (level, cliType)
        {
            case (MayChangeFiles, _):
                return;
            case (NoWeb, "claude"):
                RequireClaudeLaunch(arguments);
                InsertClaude(arguments, ["--disallowedTools", ClaudeWebTools]);
                return;
            case (ReadOnly, "claude"):
                RequireClaudeLaunch(arguments);
                NarrowClaude(arguments, resultsDirectory, readDirectories);
                return;
            case (NoWeb, "codex"):
                RequireCodexLaunch(arguments, webOff: true);
                if (!arguments.Contains(CodexWebOff)) InsertAll(arguments, 0, ["-c", CodexWebOff]);
                return;
            case (ReadOnly, "codex"):
                RequireCodexLaunch(arguments, webOff: false);
                ChatArtifactSandbox.Narrow(cliType, arguments, resultsDirectory, workingDirectory);
                // The user configuration can add MCP servers, which act outside the sandbox.
                InsertAll(arguments, arguments.IndexOf("exec") + 1, ["--ignore-user-config"]);
                foreach (var setting in new[] { "features.plugins=false", "features.apps=false" })
                    if (!arguments.Contains(setting)) InsertAll(arguments, 0, ["-c", setting]);
                return;
            default:
                throw new InvalidOperationException($"The web access level '{level}' cannot be enforced for {cliType}.");
        }
    }

    private static void NarrowClaude(IList<string> arguments, string resultsDirectory, string[] readDirectories)
    {
        if (!Path.IsPathFullyQualified(resultsDirectory))
            throw new InvalidOperationException("The results folder must be an absolute path.");
        var mode = arguments.IndexOf("--permission-mode");
        if (mode < 0 || mode + 1 >= arguments.Count || arguments[mode + 1] != "plan")
            throw new InvalidOperationException("The Claude launch does not carry the expected read-only permission mode.");
        arguments.RemoveAt(mode);
        arguments.RemoveAt(mode);

        // Settings of the user or the repository can allow edits anywhere, so none is loaded.
        var sources = arguments.IndexOf("--setting-sources");
        if (sources >= 0 && (sources + 1 >= arguments.Count || arguments[sources + 1].Length != 0))
            throw new InvalidOperationException("The Claude launch loads settings that can allow more tools.");

        // Claude's list options take every value up to the next option, so each is followed by one.
        List<string> grant = ["--tools", ClaudeReadOnlyTools,
            "--allowedTools", $"{ClaudeWebTools},Edit({ChatArtifactSandbox.ClaudePathRule(resultsDirectory)}/**)",
            "--add-dir", resultsDirectory, .. readDirectories,
            "--strict-mcp-config", "--mcp-config", "{\"mcpServers\":{}}"];
        if (sources < 0) grant.AddRange(["--setting-sources", ""]);
        grant.AddRange(["--permission-mode", "dontAsk"]);
        InsertClaude(arguments, grant);
    }

    private static void RequireClaudeLaunch(IList<string> arguments)
    {
        if (arguments.Count(argument => argument == "-p") != 1)
            throw new InvalidOperationException("The Claude launch does not carry exactly one -p flag.");
        if (ClaudeToolFlags.FirstOrDefault(flag => Carries(arguments, flag)) is { } tools)
            throw new InvalidOperationException($"The Claude launch already carries {tools}, so its web access level cannot be enforced.");
        if (arguments.Count(argument => argument is "--dangerously-skip-permissions" or "--permission-mode") > 1)
            throw new InvalidOperationException("The Claude launch carries more than one permission posture.");
    }

    private static void RequireCodexLaunch(IList<string> arguments, bool webOff)
    {
        if (arguments.Count(argument => argument == "exec") != 1)
            throw new InvalidOperationException("The Codex launch does not carry exactly one exec command.");
        // Without web access the sandbox stays the project's choice; only the search flag is refused.
        if ((webOff ? CodexWideningFlags[..1] : CodexWideningFlags).FirstOrDefault(flag => Carries(arguments, flag)) is { } widening)
            throw new InvalidOperationException($"The Codex launch carries {widening}, so its web access level cannot be enforced.");
        if (webOff && arguments.Any(argument => argument.Contains("web_search", StringComparison.Ordinal) && argument != CodexWebOff))
            throw new InvalidOperationException("The Codex launch turns web search on, but the card does not allow web access.");
    }

    private static bool Carries(IList<string> arguments, string flag)
        => arguments.Any(argument => argument == flag || argument.StartsWith(flag + "=", StringComparison.Ordinal));

    private static void InsertClaude(IList<string> arguments, IReadOnlyList<string> values)
        => InsertAll(arguments, arguments.IndexOf("-p") + 1, values);

    private static void InsertAll(IList<string> arguments, int index, IReadOnlyList<string> values)
    {
        for (var i = 0; i < values.Count; i++) arguments.Insert(index + i, values[i]);
    }
}
