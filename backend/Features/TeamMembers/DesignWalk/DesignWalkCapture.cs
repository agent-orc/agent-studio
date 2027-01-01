using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

internal sealed partial class DesignWalkCapture(IConfiguration configuration)
{
    internal const string Role = "design-lead";
    internal const string Dossier = "AGT-5042";
    internal static readonly string[] Themes = ["light", "dark"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string? Checkout => configuration["DesignWalk:DevelopCheckout"];
    private string? ArtifactRoot => configuration["DesignWalk:ArtifactRoot"];
    internal bool Enabled => Path.IsPathFullyQualified(Checkout ?? "") && Path.IsPathFullyQualified(ArtifactRoot ?? "");

    internal static string Id(DateTime localFriday) =>
        "design-walk-" + localFriday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string? Due(DateTime localNow) =>
        localNow.DayOfWeek == DayOfWeek.Friday && localNow.TimeOfDay >= TimeSpan.FromMinutes(390)
            ? Id(localNow) : null;

    internal bool Published(string id) => File.Exists(Path.Combine(ArtifactRoot!, id, "walk-id"));

    /// <summary>The published capture <c>&lt;view&gt;-&lt;theme&gt;.png</c> of a walk, or null when it is not kept.</summary>
    internal string? CaptureFile(string id, string view, string theme)
    {
        if (!Path.IsPathFullyQualified(ArtifactRoot ?? "") || !WalkId().IsMatch(id) || !ViewName().IsMatch(view)
            || !Themes.Contains(theme) || !Published(id))
            return null;
        var path = Path.Combine(ArtifactRoot!, id, view + "-" + theme + ".png");
        return File.Exists(path) ? path : null;
    }

    /// <summary>Statements of the soft rules the walk's bundle carried; empty when the bundle is not kept.</summary>
    internal IReadOnlyDictionary<string, string> SoftRuleStatements(string id)
    {
        if (!Path.IsPathFullyQualified(ArtifactRoot ?? "") || !WalkId().IsMatch(id))
            return new Dictionary<string, string>();
        var path = Path.Combine(ArtifactRoot!, id, "rules.md");
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, string>();
            var rules = File.ReadAllText(path).Split("```design-rules", StringSplitOptions.None);
            if (rules.Length != 2) return new Dictionary<string, string>();
            return (JsonSerializer.Deserialize<WalkRule[]>(rules[1].Split("```", 2)[0], Json) ?? [])
                .Where(rule => rule.Kind == "soft").DistinctBy(rule => rule.Id)
                .ToDictionary(rule => rule.Id, rule => rule.Statement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "Design walk rule statements could not be read.");
            return new Dictionary<string, string>();
        }
    }

    internal DesignWalkInput? Read(string id)
    {
        if (!Published(id)) return null;
        var folder = Path.Combine(ArtifactRoot!, id);
        if (File.ReadAllText(Path.Combine(folder, "walk-id")) != id)
            throw new InvalidDataException("Design walk id does not match the capture folder.");
        var routes = JsonSerializer.Deserialize<WalkRoutes>(File.ReadAllText(Path.Combine(folder, "routes.json")), Json);
        var views = routes?.Views.Select(view => view.View).ToArray();
        if (routes is not { Width: 1440, Height: 900 } || views is not { Length: 18 } ||
            views.Distinct(StringComparer.Ordinal).Count() != 18 || views.Any(view => !ViewName().IsMatch(view)))
            throw new InvalidDataException("Design walk view inventory is invalid.");
        var rules = File.ReadAllText(Path.Combine(folder, "rules.md")).Split("```design-rules", StringSplitOptions.None);
        if (rules.Length != 2) throw new InvalidDataException("Design walk rule inventory is missing.");
        var entries = JsonSerializer.Deserialize<WalkRule[]>(rules[1].Split("```", 2)[0], Json)
            ?? throw new InvalidDataException("Design walk rule inventory is invalid.");
        var softRules = entries.Where(rule => rule.Kind == "soft").ToDictionary(rule => rule.Id, rule => rule.Statement);
        if (softRules.Count == 0) throw new InvalidDataException("Design walk requires soft rules.");
        var images = new List<OneShotJobImage>();
        var bytes = 0L;
        foreach (var view in views)
        foreach (var theme in Themes)
        {
            var name = view + "-" + theme + ".png";
            foreach (var path in new[] { Path.Combine(folder, name), Path.Combine(folder, "reference", name) })
            {
                var length = new FileInfo(path).Length;
                bytes += length;
                if (length <= 0 || bytes > 16 * 1024 * 1024)
                    throw new InvalidDataException("Design walk image bundle exceeds its byte limit.");
                var png = File.ReadAllBytes(path);
                if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                    || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != routes.Width
                    || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != routes.Height)
                    throw new InvalidDataException("Design walk requires 1440 x 900 PNGs.");
                images.Add(new(Convert.ToBase64String(png), "image/png"));
            }
        }
        return new(views, softRules, File.ReadAllText(Path.Combine(folder, "skill.md")), images);
    }

    internal async Task RunAsync(string id, CancellationToken ct)
    {
        var exit = await RunInCheckoutAsync(Checkout!, "bash",
            ["frontend/scripts/run-prebuilt-e2e.sh", "e2e/visual-evidence/design-walk.spec.ts"],
            new Dictionary<string, string>
            {
                ["PW_E2E_PROFILE"] = "demo",
                ["DESIGN_WALK_ID"] = id,
                ["DESIGN_WALK_OUTPUT"] = Path.Combine(ArtifactRoot!, id),
            }, TimeSpan.FromMinutes(25), "Design walk capture", ct);
        if (exit != 0 || !Published(id))
            throw new IOException($"Design walk capture did not publish its bundle (exit {exit}).");
    }

    /// <summary>
    /// Runs a browser capture of the develop checkout and returns its exit code. The process tree
    /// ends with the timeout or the caller. AGT-5639: the page speed measurement runs the same way.
    /// </summary>
    internal static async Task<int> RunInCheckoutAsync(string checkout, string command, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment, TimeSpan limit, string subject, CancellationToken ct)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = checkout,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // The build and browser need host tools and caches. Keep installation
        // settings and credentials out of the browser processes.
        var inherited = start.Environment.ToArray();
        start.Environment.Clear();
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PATH", "HOME", "USERPROFILE", "SYSTEMROOT", "WINDIR", "COMSPEC", "TEMP", "TMP", "TMPDIR",
            "DOTNET_ROOT", "NUGET_PACKAGES", "PLAYWRIGHT_BROWSERS_PATH", "LANG", "TZ",
        };
        foreach (var pair in inherited.Where(pair => allowed.Contains(pair.Key)))
            start.Environment[pair.Key] = pair.Value;
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start) ?? throw new IOException($"{subject} could not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException ex) { SilentCatch.Note(ex, $"{subject} process already exited."); }
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{subject} timed out.");
        }
        return process.ExitCode;
    }

    private sealed record WalkRoutes(int Width, int Height, IReadOnlyList<WalkView> Views);
    private sealed record WalkView(string View);
    private sealed record WalkRule(string Id, string Kind, string Statement);

    [GeneratedRegex(@"\A[a-z-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ViewName();

    [GeneratedRegex(@"\Adesign-walk-[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex WalkId();
}

internal sealed record DesignWalkInput(IReadOnlyList<string> Views, IReadOnlyDictionary<string, string> SoftRules,
    string Skill, IReadOnlyList<OneShotJobImage> Images);

internal sealed class DesignWalkWorker(DesignWalkCapture capture, ILogger<DesignWalkWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!capture.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        var retryAt = DateTime.MinValue;
        do
        {
            var now = DateTime.Now;
            if (DesignWalkCapture.Due(now) is not { } id || now < retryAt || capture.Published(id)) continue;
            try
            {
                await capture.RunAsync(id, stoppingToken);
                logger.LogInformation("Published Design walk capture {WalkId}", id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException
                or System.ComponentModel.Win32Exception)
            {
                logger.LogWarning(ex, "Design walk capture {WalkId} failed", id);
                retryAt = DateTime.Now.AddMinutes(10);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
