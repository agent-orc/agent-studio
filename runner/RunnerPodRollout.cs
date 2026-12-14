using System.Text.Json;
using System.Text.RegularExpressions;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Settings of a runner role that runs as a pod on k3s (AGT-5033), read from
/// the Downward API of the pod. <c>RUNNER_POD_RELEASE_IMAGE</c> turns pod mode
/// on: it is the pod annotation <c>agent-studio/runner-image</c>, which the
/// image transformer of the DEV overlay rewrites together with the container
/// image, so it always names the digest the pod was created with.
/// </summary>
public sealed record RunnerPodSettings(
    string PodName,
    string ExpectedImage,
    string SlotsDirectory,
    IReadOnlyList<string> Slots)
{
    public const string ReleaseImageVariable = "RUNNER_POD_RELEASE_IMAGE";
    public const string PodNameVariable = "RUNNER_POD_NAME";
    public const string SlotsDirectoryVariable = "RUNNER_POD_SLOTS_DIR";
    public const string SlotsVariable = "RUNNER_POD_SLOTS";

    private static readonly Regex SlotName = new("^[a-z0-9][a-z0-9-]{0,30}$", RegexOptions.CultureInvariant);

    /// <summary>Null outside a pod; throws when pod mode is on but incomplete.</summary>
    public static RunnerPodSettings? FromEnvironment(Func<string, string?> environment)
    {
        var image = environment(ReleaseImageVariable)?.Trim();
        if (string.IsNullOrEmpty(image)) return null;
        var pod = environment(PodNameVariable)?.Trim();
        if (string.IsNullOrEmpty(pod))
            throw new ArgumentException($"{PodNameVariable} is required when {ReleaseImageVariable} is set.");
        var directory = environment(SlotsDirectoryVariable)?.Trim();
        if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException($"{SlotsDirectoryVariable} must be an absolute path when {ReleaseImageVariable} is set.");
        var slots = (environment(SlotsVariable) is { Length: > 0 } configured ? configured : "a,b")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // A rollout needs a second identity for the new pod while the old one settles.
        if (slots.Length < 2 || slots.Distinct(StringComparer.Ordinal).Count() != slots.Length
            || slots.Any(slot => !SlotName.IsMatch(slot)))
            throw new ArgumentException($"{SlotsVariable} must name at least two distinct slots, for example 'a,b'.");
        return new RunnerPodSettings(pod, image, Path.GetFullPath(directory), slots);
    }
}

/// <summary>The owner record of one slot: which pod holds it, renewed while the pod runs.</summary>
public sealed record RunnerPodSlotOwner(string Pod, string Image, DateTime RenewedAtUtc);

/// <summary>What a pod acknowledged before it opened claim admission.</summary>
public sealed record RunnerPodReleaseAcknowledgement(
    string Pod,
    string Slot,
    string Image,
    string Version,
    string Commit,
    string ServerVersion,
    DateTime AcknowledgedAtUtc);

public sealed record RunnerPodReleaseDecision(bool Acknowledged, bool Permanent, string Reason);

/// <summary>
/// One enrolled runner identity of a role. Each role has at least two slots, so
/// a new pod enrolls as the other identity while the old pod keeps its leases
/// under its own (a second registration of the same runner id would replace the
/// old instance and report its reviews as lost). A slot folder holds the
/// enrollment output (<c>installation.env</c>, <c>runner.token</c>) and the
/// role's state and work folders.
/// </summary>
public sealed class RunnerPodSlot : IDisposable
{
    internal const string OwnerFileName = "owner.json";
    internal const string AcknowledgementFileName = "release-acknowledged.json";
    internal const string InstallationFileName = "installation.env";
    internal const string TokenFileName = "runner.token";

    private readonly RunnerPodSettings _settings;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _renewal = new();
    private Task _renewalLoop = Task.CompletedTask;

    internal RunnerPodSlot(RunnerPodSettings settings, string name, TimeProvider clock)
    {
        _settings = settings;
        Name = name;
        Root = Path.Combine(settings.SlotsDirectory, name);
        _clock = clock;
    }

    public string Name { get; }
    public string Root { get; }
    public string StateDirectory => Path.Combine(Root, "state");
    public string WorkDirectory => Path.Combine(Root, "work");
    public string ReviewWorkDirectory => Path.Combine(Root, "review-work");
    public string TokenFile => Path.Combine(Root, TokenFileName);
    public string OwnerPath => Path.Combine(Root, OwnerFileName);
    public string AcknowledgementPath => Path.Combine(Root, AcknowledgementFileName);

    /// <summary>
    /// The runner settings of this slot: the <c>RUNNER_*</c> entries of its
    /// enrollment output, then the slot's own credential, state and work paths.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in File.ReadAllLines(Path.Combine(Root, InstallationFileName)))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            var key = line[..separator].Trim();
            if (key.StartsWith("RUNNER_", StringComparison.Ordinal))
                values[key] = line[(separator + 1)..].Trim().Trim('"');
        }
        if (!values.TryGetValue("RUNNER_ID", out var runnerId) || runnerId.Length == 0)
            throw new InvalidDataException($"{Path.Combine(Root, InstallationFileName)} names no RUNNER_ID.");
        // The pod decides where the Task Server is and where the slot keeps its files.
        values.Remove("RUNNER_SERVER_URL");
        values.Remove("RUNNER_AUTH_TOKEN");
        values["RUNNER_AUTH_TOKEN_FILE"] = TokenFile;
        values["RUNNER_STATE_DIR"] = StateDirectory;
        values["RUNNER_WORKDIR"] = WorkDirectory;
        values["RUNNER_REVIEW_WORKDIR"] = ReviewWorkDirectory;
        return values;
    }

    public RunnerPodSlotOwner? ReadOwner() => RunnerPodFiles.Read<RunnerPodSlotOwner>(OwnerPath);

    public RunnerPodReleaseAcknowledgement? ReadAcknowledgement()
        => RunnerPodFiles.Read<RunnerPodReleaseAcknowledgement>(AcknowledgementPath);

    internal bool OwnedBy(string pod) => string.Equals(ReadOwner()?.Pod, pod, StringComparison.Ordinal);

    internal void WriteOwner()
        => RunnerPodFiles.Write(OwnerPath,
            new RunnerPodSlotOwner(_settings.PodName, _settings.ExpectedImage, _clock.GetUtcNow().UtcDateTime));

    internal void StartRenewal(Action<string> log)
    {
        var interval = RunnerPodSlots.RenewInterval;
        _renewalLoop = Task.Run(async () =>
        {
            while (!_renewal.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(interval, _clock, _renewal.Token);
                    if (OwnedBy(_settings.PodName)) WriteOwner();
                    else log($"pod slot {Name} names another owner; this pod keeps its attempts and stops renewing the slot");
                }
                catch (OperationCanceledException) when (_renewal.IsCancellationRequested) { return; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    log($"pod slot {Name} renewal failed; retrying: {exception.Message}");
                }
            }
        });
    }

    /// <summary>
    /// Frees the slot for the next rollout once nothing of this pod remains in
    /// it. A slot with persisted attempts keeps its owner record: it goes stale,
    /// and the next pod takes the slot over and adopts those attempts under the
    /// same runner identity.
    /// </summary>
    public bool ReleaseIfSettled(string role, Action<string> log)
    {
        StopRenewal();
        int remaining;
        if (role == "review")
        {
            var reviews = ReviewDrainGuard.Inspect(StateDirectory);
            remaining = reviews.Total + reviews.Unreadable;
        }
        else remaining = new RunnerStateStore(StateDirectory).LoadAll().Count;
        if (remaining > 0)
        {
            log($"pod slot {Name} keeps {remaining} persisted attempt(s); the next pod adopts them");
            return false;
        }
        if (!OwnedBy(_settings.PodName)) return false;
        File.Delete(AcknowledgementPath);
        File.Delete(OwnerPath);
        log($"pod slot {Name} released: no persisted attempts remain");
        return true;
    }

    private void StopRenewal()
    {
        _renewal.Cancel();
        try { _renewalLoop.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { }
    }

    public void Dispose()
    {
        StopRenewal();
        _renewal.Dispose();
    }
}

/// <summary>Selection of the slot a new runner pod enrolls as.</summary>
public static class RunnerPodSlots
{
    /// <summary>An owner record older than this belongs to a pod that ended without settling.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Waits for a slot and claims it. Order: the slot this pod already owns
    /// (a container restart), then a stale slot (a pod that ended with work
    /// left; its attempts are adopted), then a free slot. While every slot is
    /// held, the pod waits with claim admission closed.
    /// </summary>
    public static async Task<RunnerPodSlot> AcquireAsync(
        RunnerPodSettings settings,
        Action<string> log,
        CancellationToken ct,
        TimeProvider? clock = null,
        TimeSpan? retry = null,
        TimeSpan? confirmation = null)
    {
        clock ??= TimeProvider.System;
        string? announced = null;
        while (true)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var candidates = new List<(int Rank, RunnerPodSlot Slot)>();
            var held = new List<string>();
            foreach (var name in settings.Slots)
            {
                var slot = new RunnerPodSlot(settings, name, clock);
                if (!File.Exists(Path.Combine(slot.Root, RunnerPodSlot.InstallationFileName))
                    || !File.Exists(slot.TokenFile))
                {
                    held.Add($"{name} (not enrolled)");
                    continue;
                }
                RunnerPodSlotOwner? owner;
                try { owner = slot.ReadOwner(); }
                catch (InvalidDataException)
                {
                    held.Add($"{name} (owner record unreadable)");
                    continue;
                }
                if (owner is null) candidates.Add((2, slot));
                else if (owner.Pod == settings.PodName) candidates.Add((0, slot));
                else if (now - owner.RenewedAtUtc > StaleAfter) candidates.Add((1, slot));
                else held.Add($"{name} (held by {owner.Pod})");
            }
            foreach (var (_, slot) in candidates.OrderBy(item => item.Rank))
            {
                slot.WriteOwner();
                // Two pods that read the same free slot both write; the later
                // write wins and the other pod moves on to the next slot.
                await Task.Delay(confirmation ?? TimeSpan.FromSeconds(2), clock, ct);
                if (!slot.OwnedBy(settings.PodName)) continue;
                // A drain marker or acknowledgement in the slot belongs to the
                // pod that held it before; the new owner starts with admission
                // closed and acknowledges its own release.
                System.IO.Directory.CreateDirectory(slot.StateDirectory);
                ReviewDrainGuard.ClearDrainState(slot.StateDirectory);
                CodingDrainGuard.Clear(slot.StateDirectory);
                File.Delete(slot.AcknowledgementPath);
                slot.StartRenewal(log);
                log($"pod slot acquired slot={slot.Name} pod={settings.PodName} image={settings.ExpectedImage}");
                return slot;
            }
            var detail = string.Join(", ", held);
            if (detail != announced)
            {
                announced = detail;
                log($"pod admission closed: no free runner slot ({detail}); waiting for one to settle");
            }
            await Task.Delay(retry ?? TimeSpan.FromSeconds(5), clock, ct);
        }
    }

    /// <summary>The slot whose owner record names this pod, for the probe and the preStop hook.</summary>
    public static RunnerPodSlot? FindOwned(RunnerPodSettings settings, TimeProvider? clock = null)
        => settings.Slots.Select(name => new RunnerPodSlot(settings, name, clock ?? TimeProvider.System))
            .FirstOrDefault(slot => slot.OwnedBy(settings.PodName));
}

/// <summary>
/// The release barrier of a runner pod (AGT-4893 S4 on k3s): a new pod keeps
/// claim admission closed until it acknowledges the exact release, and the old
/// pod stops claiming and keeps its leases until its attempts settle.
/// </summary>
public static class RunnerPodRelease
{
    private static readonly Regex PinnedImage = new(
        @"^[a-z0-9]+(?:[._-][a-z0-9]+)*(?:\.[a-z0-9-]+)*(?::[0-9]+)?(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)+@sha256:[0-9a-f]{64}$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Admission opens only for the exact release: the pod image is pinned by
    /// digest, the runner reports that image and the commit and version its
    /// binary was built from, and the control plane answers the same release
    /// version. A missing pin, a differing image or an unversioned binary is
    /// permanent; a control plane on another version is waited for, because
    /// the server and the runner pods of one release roll out together.
    /// </summary>
    public static RunnerPodReleaseDecision Decide(
        string expectedImage,
        Contract.RunnerReleaseIdentityDto identity,
        string? runnerVersion,
        string? serverVersion)
    {
        if (!PinnedImage.IsMatch(expectedImage))
            return new(false, true, $"the pod image {expectedImage} is not pinned by digest");
        if (!string.Equals(identity.ImageRef, expectedImage, StringComparison.Ordinal))
            return new(false, true,
                $"the runner reports image {identity.ImageRef ?? "none"} but the pod runs {expectedImage}; " +
                "set RUNNER_REVIEW_IMAGE_REF from the same pod annotation");
        if (identity.Commit is null)
            return new(false, true, "the runner binary carries no source commit");
        if (string.IsNullOrWhiteSpace(runnerVersion) || runnerVersion is "unknown" or "0.0.0")
            return new(false, true, "the runner binary carries no release version");
        if (string.IsNullOrWhiteSpace(serverVersion))
            return new(false, false, "the control plane did not answer its release version");
        if (!string.Equals(serverVersion, runnerVersion, StringComparison.Ordinal))
            return new(false, false,
                $"the control plane runs {serverVersion} and this pod runs {runnerVersion}; " +
                "admission stays closed until both run the same release");
        return new(true, false, $"release {runnerVersion} commit {identity.Commit} image {expectedImage}");
    }

    /// <summary>The version the runner sends in protocol negotiation, compared with the server's.</summary>
    public static string? RunnerVersion => typeof(TaskServerClient).Assembly.GetName().Version?.ToString(3);

    /// <summary>
    /// Holds the pod before its daemon starts, which keeps claim admission
    /// closed, until <see cref="Decide"/> acknowledges the release. Then writes
    /// the acknowledgement the readiness probe reads and returns 0, after which
    /// the caller starts the daemon. Returns 3 on a permanent refusal: the pod
    /// never becomes ready and the Deployment keeps the old pod serving.
    /// </summary>
    public static async Task<int> AcknowledgeAsync(
        RunnerPodSettings settings,
        RunnerPodSlot slot,
        TaskServerClient client,
        Contract.RunnerReleaseIdentityDto identity,
        string? runnerVersion,
        Action<string> log,
        CancellationToken ct,
        TimeProvider? clock = null,
        TimeSpan? retry = null)
    {
        clock ??= TimeProvider.System;
        File.Delete(slot.AcknowledgementPath);
        string? announced = null;
        while (true)
        {
            string? serverVersion = null;
            string? unreachable = null;
            try
            {
                await client.EnsureCompatibleAsync(ct);
                serverVersion = client.ServerVersion;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested
                && exception is TaskServerException or HttpRequestException or TaskCanceledException)
            {
                unreachable = $"the control plane did not answer protocol negotiation: {exception.Message}";
            }
            var decision = unreachable is null
                ? Decide(settings.ExpectedImage, identity, runnerVersion, serverVersion)
                : new RunnerPodReleaseDecision(false, false, unreachable);
            if (decision.Acknowledged)
            {
                RunnerPodFiles.Write(slot.AcknowledgementPath, new RunnerPodReleaseAcknowledgement(
                    settings.PodName, slot.Name, settings.ExpectedImage, runnerVersion!, identity.Commit!,
                    serverVersion!, clock.GetUtcNow().UtcDateTime));
                log($"pod release acknowledged: {decision.Reason} slot={slot.Name}; claim admission opens");
                return 0;
            }
            if (decision.Permanent)
            {
                log($"pod release refused: {decision.Reason}; claim admission stays closed");
                return 3;
            }
            if (decision.Reason != announced)
            {
                announced = decision.Reason;
                log($"pod admission closed: {decision.Reason}");
            }
            await Task.Delay(retry ?? TimeSpan.FromSeconds(10), clock, ct);
        }
    }

    /// <summary>
    /// Readiness of the pod: 0 once it holds a slot and acknowledged the
    /// release its annotation names, 1 otherwise. The Deployment stops the old
    /// pod only after the new one is ready.
    /// </summary>
    public static int ReadyExitCode(RunnerPodSettings settings, RunnerPodSlot? slot, Action<string> log)
    {
        if (slot is null)
        {
            log("pod not ready: this pod holds no runner slot");
            return 1;
        }
        if (!OpenedAdmission(settings, slot))
        {
            log($"pod not ready: slot {slot.Name} has no release acknowledgement for {settings.ExpectedImage}");
            return 1;
        }
        return 0;
    }

    /// <summary>
    /// True once this pod acknowledged the release its annotation names: only
    /// then has its daemon started and could hold attempts.
    /// </summary>
    public static bool OpenedAdmission(RunnerPodSettings settings, RunnerPodSlot slot)
        => slot.ReadAcknowledgement() is { } acknowledgement
           && acknowledgement.Pod == settings.PodName
           && acknowledgement.Image == settings.ExpectedImage;

    /// <summary>
    /// The preStop hook of an old pod: stop claiming, keep the running
    /// attempts and their leases, and return once they settled (0) or the
    /// drain bound ran out (3). The daemon stops itself when drained.
    /// </summary>
    public static Task<int> DrainAsync(RunnerOptions options, Action<string> log, CancellationToken ct)
        => options.Role == "review"
            ? ReviewDrainCommand.RunDrainAsync(options, log, ct)
            : DrainCodingAsync(options, log, ct);

    private static async Task<int> DrainCodingAsync(RunnerOptions options, Action<string> log, CancellationToken ct)
    {
        var request = CodingDrainGuard.RequestDrain(options.StateDir);
        log($"drain requested: id={request.Id}; the coding daemon stops claiming and exits once its attempts settle");
        var deadline = DateTime.UtcNow.AddSeconds(options.DrainTimeoutSeconds);
        var lastActive = -1;
        while (true)
        {
            var acknowledgement = CodingDrainGuard.ReadAcknowledgement(options.StateDir);
            var active = acknowledgement?.Id == request.Id ? acknowledgement.ActiveSlots : -1;
            if (active == 0)
            {
                log("drain complete: the coding daemon acknowledged stopped admission and no attempts remain");
                return 0;
            }
            if (active != lastActive)
            {
                lastActive = active;
                log(active < 0
                    ? "draining: waiting for the coding daemon to acknowledge"
                    : $"draining: {active} coding attempt(s) still running");
            }
            if (DateTime.UtcNow >= deadline)
            {
                log($"drain timed out after {options.DrainTimeoutSeconds}s with " +
                    (active < 0 ? "no daemon acknowledgement" : $"{active} attempt(s) running"));
                return 3;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollSeconds)), ct);
        }
    }
}

internal static class RunnerPodFiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static T? Read<T>(string path)
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        catch (JsonException exception) { throw new InvalidDataException($"Pod record is unreadable: {path}", exception); }
    }

    internal static void Write<T>(string path, T value)
    {
        var temporary = path + $".{System.Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                   FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, value, Json);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }
}
