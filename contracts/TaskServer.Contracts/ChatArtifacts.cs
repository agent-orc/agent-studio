using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// One artifact a chat turn wrote into its scratch folder (AGT-5165, owner decisions E3 to E5).
/// The turn host sends either the HTML as Base64 or the reason the artifact was not taken.
/// The API validates the content again before it commits a version.
/// </summary>
public sealed record ChatArtifactUpload(string Name, string? ContentBase64 = null, string? Rejection = null);

/// <summary>The artifact kinds of <c>meta.json</c>. A turn declares one in the HTML; prototype is the default.</summary>
public static class ChatArtifactKinds
{
    public const string Prototype = "prototype";
    public const string App = "app";
    public const string Report = "report";

    public static bool IsValid(string? kind) => kind is Prototype or App or Report;
}

/// <summary>
/// The rules for a chat artifact: one self-contained <c>index.html</c> of at most 5 MB per
/// artifact folder, no external loads, at most four artifacts and 12 MB per turn. Shared by the
/// runner, which collects the scratch folder, and the API, which commits the versions.
/// </summary>
public static partial class ChatArtifactRules
{
    public const int MaxHtmlBytes = 5 * 1024 * 1024;
    public const int MaxArtifactsPerTurn = 4;
    /// <summary>All artifacts of one turn together; keeps a Runner's completion within the API's request limit.</summary>
    public const int MaxTurnBytes = 12 * 1024 * 1024;
    public const string EntryFile = "index.html";
    public const int MaxNameLength = 63;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsName(string? name) => name is { Length: > 0 and <= MaxNameLength } && NamePattern().IsMatch(name);

    /// <summary>What a Claude or Codex turn sent without the Artifact switch is told (AGT-5437).</summary>
    public const string SwitchHint =
        "A prototype, app or report can only be stored when the message is sent with the Artifact switch on.";

    /// <summary>The chat instructions for a turn that may write artifacts into <paramref name="scratch"/>.</summary>
    public static string Instructions(string scratch, string? checkout) =>
        $"""
        === ARTIFACTS ===
        You may create or update an artifact (a prototype, a small app or a report) when the person asks for one.
        Write artifacts only into this folder: {scratch}
        Use one subfolder per artifact, named with lowercase letters, digits and hyphens (for example {scratch}{Path.DirectorySeparatorChar}pomodoro).
        Each subfolder holds exactly one self-contained file, index.html, of at most 5 MB. Inline all CSS, JavaScript and images (data: URLs); load nothing from http or https.
        Declare the kind with <meta name="studio-artifact-kind" content="prototype|app|report"> in the head; prototype is the default.
        To update an artifact, write the complete new index.html under the same name; Studio stores it as the next version.
        Write nothing anywhere else.{(checkout is null ? "" : $" The project checkout at {checkout} is read-only; product code changes go through cards.")}
        """;

    /// <summary>The artifact kind the HTML declares, or prototype.</summary>
    public static string KindOf(string html)
    {
        var match = KindPattern().Match(html);
        var kind = match.Success ? (match.Groups["a"].Success ? match.Groups["a"] : match.Groups["b"]).Value.ToLowerInvariant() : null;
        return ChatArtifactKinds.IsValid(kind) ? kind! : ChatArtifactKinds.Prototype;
    }

    /// <summary>
    /// The reason an artifact's <c>index.html</c> cannot be stored, written for the person in the
    /// chat, or null when it is valid. <paramref name="text"/> receives the decoded HTML.
    /// </summary>
    public static string? HtmlError(string name, byte[] content, out string? text)
    {
        text = null;
        if (content.Length == 0) return $"{name} was not saved: index.html is empty.";
        if (content.Length > MaxHtmlBytes) return SizeError(name, content.Length);
        string html;
        try { html = StrictUtf8.GetString(content); }
        catch (DecoderFallbackException) { return $"{name} was not saved: index.html must be UTF-8 text."; }
        if (!HtmlPattern().IsMatch(html))
            return $"{name} was not saved: index.html must be an HTML document with an <html> element.";
        if (ExternalReference(html) is { } reference)
            return $"{name} was not saved: index.html loads {reference} from the network. Inline every script, style and image.";
        text = html;
        return null;
    }

    public static string TurnSizeError(string name) =>
        $"{name} was not saved: the artifacts of one turn may hold at most 12 MB together.";

    public static string SizeError(string name, long bytes) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{name} was not saved: index.html is {bytes / 1048576.0:0.0} MB and the limit is 5 MB.");

    /// <summary>The first http, https or protocol-relative <c>src</c>, <c>href</c> or CSS reference, or null.</summary>
    public static string? ExternalReference(string html)
    {
        foreach (Match attribute in AttributePattern().Matches(html))
        {
            var value = attribute.Groups["v1"].Success ? attribute.Groups["v1"].Value
                : attribute.Groups["v2"].Success ? attribute.Groups["v2"].Value : attribute.Groups["v3"].Value;
            if (NetworkValuePattern().Match(value) is { Success: true } url) return Shorten(value[url.Index..].Trim());
        }
        return CssPattern().Match(html) is { Success: true } css ? Shorten(css.Groups["url"].Value) : null;
    }

    /// <summary>
    /// Collects the artifacts a turn wrote into <paramref name="scratch"/>. Only real folders with
    /// a valid name and exactly one regular <c>index.html</c> are taken; links, loose files, extra
    /// files and anything past the per-turn limit become rejections. Nothing outside the scratch
    /// folder is read: links are refused before any content is opened.
    /// </summary>
    public static IReadOnlyList<ChatArtifactUpload> Collect(string scratch)
    {
        var root = new DirectoryInfo(scratch);
        if (!root.Exists) return [];
        if (root.LinkTarget is not null) throw new IOException("The artifact scratch folder must not be a link.");
        var uploads = new List<ChatArtifactUpload>();
        var taken = 0;
        long total = 0;
        foreach (var entry in root.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            if (entry is not DirectoryInfo folder || entry.LinkTarget is not null)
            {
                uploads.Add(new(entry.Name, Rejection:
                    $"{entry.Name} was not saved: write each artifact as index.html inside its own folder."));
                continue;
            }
            if (!IsName(folder.Name))
            {
                uploads.Add(new(folder.Name, Rejection:
                    $"{folder.Name} was not saved: artifact names use lowercase letters, digits and hyphens."));
                continue;
            }
            if (taken == MaxArtifactsPerTurn)
            {
                uploads.Add(new(folder.Name, Rejection:
                    $"{folder.Name} was not saved: a turn can write at most {MaxArtifactsPerTurn} artifacts."));
                continue;
            }
            var entries = folder.EnumerateFileSystemInfos().ToArray();
            var others = entries.Where(file => file.Name != EntryFile).Select(file => file.Name).Order(StringComparer.Ordinal).ToArray();
            var html = entries.FirstOrDefault(file => file.Name == EntryFile);
            if (others.Length > 0)
            {
                uploads.Add(new(folder.Name, Rejection:
                    $"{folder.Name} was not saved: the folder may hold only index.html, but it also holds {string.Join(", ", others.Take(3))}."));
                continue;
            }
            if (html is not FileInfo file || file.LinkTarget is not null)
            {
                uploads.Add(new(folder.Name, Rejection: html is null
                    ? $"{folder.Name} was not saved: the folder has no index.html."
                    : $"{folder.Name} was not saved: index.html must be a regular file, not a link or folder."));
                continue;
            }
            if (file.Length > MaxHtmlBytes)
            {
                uploads.Add(new(folder.Name, Rejection: SizeError(folder.Name, file.Length)));
                continue;
            }
            if (total + file.Length > MaxTurnBytes)
            {
                uploads.Add(new(folder.Name, Rejection: TurnSizeError(folder.Name)));
                continue;
            }
            taken++;
            total += file.Length;
            var content = ReadBounded(file);
            uploads.Add(HtmlError(folder.Name, content, out _) is { } error
                ? new(folder.Name, Rejection: error)
                : new(folder.Name, Convert.ToBase64String(content)));
        }
        return uploads;
    }

    /// <summary>Creates a fresh, empty scratch folder for one turn and returns its full path.</summary>
    public static string CreateScratch(string parent, string turnId)
    {
        if (!IsScratchSegment(turnId)) throw new ArgumentException("The turn id is not a valid folder name.", nameof(turnId));
        var path = Path.GetFullPath(Path.Combine(parent, turnId));
        DeleteScratch(path);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Deletes a turn's scratch folder; a missing folder is fine.</summary>
    public static void DeleteScratch(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    private static bool IsScratchSegment(string value) =>
        value is { Length: > 0 and <= 128 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static byte[] ReadBounded(FileInfo file)
    {
        // The file may grow between the length check and the read; read one byte past the cap.
        using var stream = new FileStream(file.FullName, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            Options = FileOptions.SequentialScan,
        });
        var buffer = new byte[MaxHtmlBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = stream.Read(buffer, read, buffer.Length - read);
            if (count == 0) break;
            read += count;
        }
        return buffer[..read];
    }

    private static string Shorten(string value) => value.Length <= 80 ? value : value[..80] + "...";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"<html[\s>]|<!doctype\s+html", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlPattern();

    [GeneratedRegex("""<meta\s+name\s*=\s*["']studio-artifact-kind["']\s+content\s*=\s*(?:"(?<a>[a-z]+)"|'(?<b>[a-z]+)')""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KindPattern();

    [GeneratedRegex("""(?<![\w-])(?:src|href|srcset|xlink:href|action|formaction|poster|data|background|manifest)\s*=\s*(?:"(?<v1>[^"]*)"|'(?<v2>[^']*)'|(?<v3>[^\s>]+))""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributePattern();

    [GeneratedRegex(@"(?:^|[\s,])(?:https?:)?//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetworkValuePattern();

    [GeneratedRegex("""(?:url\(\s*["']?|@import\s+["'])\s*(?<url>(?:https?:)?//[^"')\s]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssPattern();
}

/// <summary>
/// The CLI posture of a chat turn that may write artifacts: the turn's scratch folder is the
/// only writable place. Claude keeps the project checkout as its working directory, loses the
/// plan or skip-permissions posture and may edit files only below the scratch folder; in print
/// mode every other write needs a permission nobody can grant. Codex runs with the scratch
/// folder as its working directory in the workspace-write sandbox, without network and
/// without the temporary folders, so the checkout and every other path stay read-only.
/// </summary>
public static class ChatArtifactSandbox
{
    /// <summary>True for the CLIs whose write posture Studio can narrow to one folder.</summary>
    public static bool Supports(string? cliType) => cliType is "claude" or "codex";

    /// <summary>The Claude permission arguments; they replace the plan or skip-permissions flag.</summary>
    public static IReadOnlyList<string> ClaudeArguments(string scratch) =>
    [
        "--permission-mode", "default",
        "--add-dir", scratch,
        "--allowedTools", $"Edit({ClaudePathRule(scratch)}/**)",
    ];

    /// <summary>The Codex sandbox arguments; they replace <c>--sandbox read-only</c>. The working directory must be the scratch folder.</summary>
    public static IReadOnlyList<string> CodexArguments() =>
    [
        "--sandbox", CodexWriteMode, .. CodexWriteSettings,
    ];

    public const string CodexWriteMode = "workspace-write";
    public static IReadOnlyList<string> CodexWriteSettings { get; } =
    [
        "-c", "sandbox_workspace_write.network_access=false",
        "-c", "sandbox_workspace_write.exclude_slash_tmp=true",
        "-c", "sandbox_workspace_write.exclude_tmpdir_env_var=true",
    ];

    /// <summary>
    /// Narrows a CLI argument list that carries the read-only posture to the scratch folder. The
    /// rewrite fails closed: it throws unless it finds exactly the expected read-only flags, so a
    /// changed CLI launcher can never widen the posture silently.
    /// </summary>
    public static void Narrow(string cliType, IList<string> arguments, string scratch, string? workingDirectory)
    {
        if (!Path.IsPathFullyQualified(scratch)) throw new InvalidOperationException("The artifact scratch folder must be an absolute path.");
        switch (cliType)
        {
            case "claude":
                // The runner's read-only launch carries plan mode; the workstation one-shot skips
                // permissions. Exactly one of them must be present, and the grant replaces it.
                var skip = arguments.Count(argument => argument == "--dangerously-skip-permissions");
                if (skip > 1 || skip == 1 && arguments.Contains("--permission-mode"))
                    throw new InvalidOperationException("The Claude launch carries more than one permission posture.");
                if (skip == 1)
                    arguments.Remove("--dangerously-skip-permissions");
                else
                {
                    var mode = Pair(arguments, "--permission-mode", "plan");
                    arguments.RemoveAt(mode);
                    arguments.RemoveAt(mode);
                }
                // Claude's list options take every value up to the next option, so the grant
                // goes directly after -p where an option always follows it.
                var print = arguments.IndexOf("-p");
                if (print < 0) throw new InvalidOperationException("The Claude launch has no -p flag.");
                Insert(arguments, print + 1, ClaudeArguments(scratch));
                break;
            case "codex":
                if (workingDirectory is null || !SamePath(workingDirectory, scratch))
                    throw new InvalidOperationException("A Codex artifact turn must run in its scratch folder.");
                var sandbox = Pair(arguments, "--sandbox", "read-only");
                arguments.RemoveAt(sandbox);
                arguments.RemoveAt(sandbox);
                Insert(arguments, sandbox, CodexArguments());
                var exec = arguments.IndexOf("exec");
                if (exec < 0) throw new InvalidOperationException("The Codex launch has no exec command.");
                if (!arguments.Contains("--skip-git-repo-check")) arguments.Insert(exec + 1, "--skip-git-repo-check");
                break;
            default:
                throw new InvalidOperationException($"{cliType} turns cannot write artifacts.");
        }
    }

    /// <summary>A Claude permission rule path: absolute paths start with //, Windows drives become /c/.</summary>
    public static string ClaudePathRule(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(path).Replace('\\', '/');
        if (full.Length >= 2 && full[1] == ':' && char.IsAsciiLetter(full[0]))
            full = "/" + char.ToLowerInvariant(full[0]) + full[2..];
        return "/" + full;
    }

    private static int Pair(IList<string> arguments, string flag, string value)
    {
        var index = -1;
        for (var i = 0; i + 1 < arguments.Count; i++)
        {
            if (arguments[i] != flag) continue;
            if (arguments[i + 1] != value || index >= 0)
                throw new InvalidOperationException($"The launch does not carry exactly one {flag} {value}.");
            index = i;
        }
        return index >= 0 ? index : throw new InvalidOperationException($"The launch does not carry {flag} {value}.");
    }

    private static void Insert(IList<string> arguments, int index, IReadOnlyList<string> values)
    {
        for (var i = 0; i < values.Count; i++) arguments.Insert(index + i, values[i]);
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
