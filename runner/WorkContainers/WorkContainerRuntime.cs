using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentRunner.WorkContainers;

public sealed record WorkRuntimeResult(bool Ok, string Output)
{
    public static readonly WorkRuntimeResult Success = new(true, "");
    internal bool ResultMissing { get; init; }
}

/// <summary>A managed container with the grant it reserves while not exited.</summary>
public sealed record ManagedWorkContainer(ManagedWorkResource Resource, int GrantHalfCores, string State, int Uid = 0)
{
    public bool HoldsGrant => State is "created" or "running" or "restarting" or "paused" or "configured" or "initialized";
}

public sealed record ManagedWorkInventory(
    IReadOnlyList<ManagedWorkContainer> Containers,
    IReadOnlyList<ManagedWorkResource> Volumes)
{
    public int ReservedHalfCores => Containers.Where(item => item.HoldsGrant).Sum(item => item.GrantHalfCores);
}

/// <summary>
/// The container runtime as the work executor uses it. The production
/// implementation shells out to the Docker or Podman CLI on the host; the
/// work container itself never receives a runtime socket.
/// </summary>
public interface IWorkContainerRuntime
{
    Task<bool> IsAvailableAsync(CancellationToken ct);
    Task<bool> ImagePresentAsync(string image, CancellationToken ct);
    Task<WorkRuntimeResult> PullAsync(string image, CancellationToken ct);
    Task<WorkRuntimeResult> CreateVolumeAsync(string name, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<WorkRuntimeResult> CreateContainerAsync(IReadOnlyList<string> createArguments, CancellationToken ct);

    /// <summary>Runs the one-shot ownership step of <see cref="WorkContainerLaunchPlan.PrepareArguments"/>.</summary>
    Task<WorkRuntimeResult> PrepareAsync(IReadOnlyList<string> prepareArguments, CancellationToken ct);
    Task<WorkRuntimeResult> StartAsync(string container, CancellationToken ct);
    Task<WorkRuntimeResult> InjectGitTokenAsync(string container, string token, CancellationToken ct)
        => throw new NotSupportedException("This work-container runtime cannot inject attempt credentials.");

    /// <summary>Blocks until the container exits and returns its exit code.</summary>
    Task<int?> WaitAsync(string container, CancellationToken ct);

    /// <summary>Complete log with runtime timestamps, read before removal.</summary>
    Task<WorkRuntimeResult> LogsAsync(string container, CancellationToken ct);
    Task<WorkRuntimeResult> ExportResultAsync(string container, CancellationToken ct)
        => throw new NotSupportedException("This work-container runtime cannot export a typed result.");

    Task<WorkRuntimeResult> RemoveContainerAsync(string container, CancellationToken ct);
    Task<WorkRuntimeResult> RemoveVolumeAsync(string volume, CancellationToken ct);
    Task<ManagedWorkInventory> ListManagedAsync(string hostId, string? attemptId, CancellationToken ct);
}

/// <summary>
/// Docker or Podman CLI implementation. Every process goes through
/// <see cref="ProcessRunner"/>. With a <paramref name="launcher"/> socket (SM-11)
/// every call goes to the root-owned, socket-activated work-container launcher
/// instead: the host service user has no runtime group membership, and the
/// root-side <see cref="WorkContainerLauncherPolicy"/> admits only these calls.
/// </summary>
public sealed class CliWorkContainerRuntime(string runtime, string? launcher = null) : IWorkContainerRuntime
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PullTimeout = TimeSpan.FromMinutes(30);
    private const int InventoryAttempts = 5;

    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        try { return (await Run(["version", "--format", "{{.Server.Version}}"], TimeSpan.FromSeconds(10), ct)).Ok; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException) { return false; }
    }

    public async Task<bool> ImagePresentAsync(string image, CancellationToken ct)
        => (await Run(["image", "inspect", "--format", "{{.Id}}", image], CommandTimeout, ct)).Ok;

    public Task<WorkRuntimeResult> PullAsync(string image, CancellationToken ct)
        => Run(["pull", "--quiet", image], launcher is null ? PullTimeout : PullTimeout + TimeSpan.FromMinutes(1), ct);

    public Task<WorkRuntimeResult> CreateVolumeAsync(string name, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
    {
        var arguments = new List<string> { "volume", "create" };
        foreach (var (key, value) in labels) arguments.AddRange(["--label", $"{key}={value}"]);
        arguments.Add(name);
        return Run(arguments, CommandTimeout, ct);
    }

    public Task<WorkRuntimeResult> CreateContainerAsync(IReadOnlyList<string> createArguments, CancellationToken ct)
        => Run(createArguments, CommandTimeout, ct);

    public Task<WorkRuntimeResult> PrepareAsync(IReadOnlyList<string> prepareArguments, CancellationToken ct)
        => Run(prepareArguments, CommandTimeout, ct);

    public Task<WorkRuntimeResult> StartAsync(string container, CancellationToken ct)
        => Run(["start", container], CommandTimeout, ct);

    private async Task<ProcessResult> ExecuteAsync(IReadOnlyList<string> arguments, string? stdin, CancellationToken ct,
        bool daemon = false)
    {
        if (launcher is null)
            return await ProcessRunner.RunAsync(runtime, arguments, stdin: stdin, clearEnvironment: stdin is not null, ct: ct);
        var capability = daemon ? null : WorkContainerLauncherSession.CurrentToken;
        capability ??= await WorkContainerLauncherCommand.ReadDaemonCapabilityAsync(ct);
        var result = await WorkContainerLauncherClient.RunAsync(launcher, arguments, stdin, ct, capability);
        if (result.ExitCode == WorkContainerLauncherClient.UnavailableExitCode)
            throw new IOException(result.StdErr);
        return result;
    }

    public async Task<WorkRuntimeResult> InjectGitTokenAsync(string container, string token, CancellationToken ct)
    {
        // The token exists only on stdin of the runtime and the file inside the
        // container's private tmpfs. It never becomes an argument or environment value.
        // exec runs as the container's own attempt UID, which owns the tmpfs.
        var result = await ExecuteAsync(
            ["exec", "--interactive", container, "/bin/sh", "-c", WorkContainerLaunchPlanner.InjectTokenScript],
            token, ct);
        return new WorkRuntimeResult(result.Success, result.Success ? "" : "Attempt secret injection failed.");
    }

    public async Task<int?> WaitAsync(string container, CancellationToken ct)
    {
        ProcessResult result;
        do
        {
            result = await ExecuteAsync(["wait", container], null, ct);
            if (launcher is not null && result.ExitCode == WorkContainerLauncherCommand.WaitPendingExitCode)
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        } while (launcher is not null && result.ExitCode == WorkContainerLauncherCommand.WaitPendingExitCode);
        return result.Success && int.TryParse(result.StdOut.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
            ? code : null;
    }

    public Task<WorkRuntimeResult> LogsAsync(string container, CancellationToken ct)
        => Run(["logs", "--timestamps", container], CommandTimeout, ct, mergeStdErr: true);

    public async Task<WorkRuntimeResult> ExportResultAsync(string container, CancellationToken ct)
    {
        if (launcher is null) throw new NotSupportedException("Typed container results require the restricted launcher.");
        var response = await Run(["export-result", container], CommandTimeout, ct);
        if (!response.Ok) return response;
        if (!WorkResultCapture.IsTransportText(response.Output))
            throw new InvalidDataException("Invalid container result encoding.");
        try
        {
            var bytes = Convert.FromBase64String(response.Output.Replace('-', '+').Replace('_', '/'));
            if (bytes.Length > WorkResultPayload.WireLimit)
                throw new InvalidDataException("Container result exceeds its export budget.");
            return new(true, new UTF8Encoding(false, true).GetString(bytes));
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("Invalid container result encoding.", ex);
        }
    }

    public Task<WorkRuntimeResult> RemoveContainerAsync(string container, CancellationToken ct)
        => Run(["rm", "--force", "--volumes", container], CommandTimeout, ct);

    public Task<WorkRuntimeResult> RemoveVolumeAsync(string volume, CancellationToken ct)
        => Run(["volume", "rm", "--force", volume], CommandTimeout, ct);

    public async Task<ManagedWorkInventory> ListManagedAsync(string hostId, string? attemptId, CancellationToken ct)
    {
        var filters = new List<string>
        {
            "--filter", $"label={WorkContainerLaunchPlanner.ManagedLabel}=1",
            "--filter", $"label={WorkContainerLaunchPlanner.HostLabel}={hostId}",
        };
        if (attemptId is not null) filters.AddRange(["--filter", $"label={WorkContainerLaunchPlanner.AttemptLabel}={attemptId}"]);
        // A listing can race a concurrent removal inside the runtime (observed on
        // Docker 29 with the containerd snapshotter: "rw layer snapshot not
        // found"). Retry a few times; an unreadable inventory must still never
        // look like an empty host, so the last failure is thrown.
        WorkRuntimeResult containers = WorkRuntimeResult.Success, volumes = WorkRuntimeResult.Success;
        for (var attempt = 1; attempt <= InventoryAttempts; attempt++)
        {
            containers = await Run(["ps", "--all", "--no-trunc", .. filters, "--format", "{{json .}}"], CommandTimeout, ct);
            volumes = containers.Ok
                ? await Run(["volume", "ls", .. filters, "--format", "{{json .}}"], CommandTimeout, ct)
                : containers;
            if (containers.Ok && volumes.Ok) return ParseInventory(containers.Output, volumes.Output);
            if (attempt < InventoryAttempts) await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
        }
        throw new InvalidOperationException($"{runtime} inventory unreadable after {InventoryAttempts} attempts: "
            + (containers.Ok ? volumes.Output : containers.Output));
    }

    /// <summary>Parses Docker (labels as a string) and Podman (labels as an object) JSON lines.</summary>
    internal static ManagedWorkInventory ParseInventory(string containerLines, string volumeLines)
    {
        var containers = new List<ManagedWorkContainer>();
        foreach (var line in Lines(containerLines))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var labels = Labels(root);
            var name = root.TryGetProperty("Names", out var names)
                ? names.ValueKind == JsonValueKind.Array ? names[0].GetString() ?? "" : names.GetString() ?? ""
                : "";
            var state = (root.TryGetProperty("State", out var stateElement) ? stateElement.GetString() : null)?.ToLowerInvariant() ?? "unknown";
            containers.Add(new ManagedWorkContainer(
                Resource("container", name, labels, state == "running"),
                int.TryParse(labels.GetValueOrDefault(WorkContainerLaunchPlanner.GrantLabel), out var grant) ? grant : 0,
                state,
                int.TryParse(labels.GetValueOrDefault(WorkContainerIdentity.UidLabel), out var uid) ? uid : 0));
        }
        var volumes = new List<ManagedWorkResource>();
        foreach (var line in Lines(volumeLines))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            volumes.Add(Resource("volume", root.GetProperty("Name").GetString() ?? "", Labels(root), false));
        }
        return new ManagedWorkInventory(containers, volumes);
    }

    private static ManagedWorkResource Resource(string kind, string name, IReadOnlyDictionary<string, string> labels, bool running)
        => new(kind, name,
            labels.GetValueOrDefault(WorkContainerLaunchPlanner.AttemptLabel) ?? "",
            labels.GetValueOrDefault(WorkContainerLaunchPlanner.LeaseLabel) ?? "",
            long.TryParse(labels.GetValueOrDefault(WorkContainerLaunchPlanner.FenceLabel), out var fence) ? fence : 0,
            running, long.TryParse(labels.GetValueOrDefault(WorkContainerLaunchPlanner.EpochLabel), out var epoch) ? epoch : 0);

    private static Dictionary<string, string> Labels(JsonElement root)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty("Labels", out var element)) return labels;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject()) labels[property.Name] = property.Value.GetString() ?? "";
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            foreach (var pair in (element.GetString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var equal = pair.IndexOf('=');
                if (equal > 0) labels[pair[..equal]] = pair[(equal + 1)..];
            }
        }
        return labels;
    }

    private static IEnumerable<string> Lines(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith('{'));

    private async Task<WorkRuntimeResult> Run(
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, bool mergeStdErr = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        // Inventory is a host-daemon operation. An attempt bearer cannot invoke
        // either listing protocol, regardless of its caller-chosen filters.
        ProcessResult result;
        while (true)
        {
            result = await ExecuteAsync(arguments, null, deadline.Token,
                daemon: arguments[0] == "ps" || arguments is ["volume", "ls", ..]);
            if (launcher is null || arguments[0] != "pull" || result.ExitCode != WorkContainerLauncherCommand.WaitPendingExitCode)
                break;
            await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
        }
        if (result.Success) return new(true, mergeStdErr ? result.StdOut + result.StdErr : result.StdOut);
        var detail = result.StdErr.Trim();
        return new(false, $"{runtime} {arguments[0]} exited {result.ExitCode}: {(detail.Length <= 400 ? detail : detail[^400..])}")
        {
            ResultMissing = arguments[0] == "export-result" && result.ExitCode == WorkContainerResultStaging.MissingExportExitCode,
        };
    }
}
