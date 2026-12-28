using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;

namespace AgentStudio.Operator;

/// <summary>
/// The registered phones of the installation, <c>push-devices.json</c> beside the access state. Each
/// call reads the file, so nothing is remembered that is not on the disk. A damaged file fails the
/// call and is never replaced by an empty list.
/// </summary>
internal sealed class PushDeviceStore(AccessSecurityStore security, IAtomicJsonFileWriter writer)
{
    internal const string FileName = "push-devices.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();

    private string FilePath => Path.Combine(security.SecurityFolder, FileName);

    internal IReadOnlyList<PushDevice> List()
    {
        lock (_gate) return Load();
    }

    /// <summary>
    /// Replaces the whole list with the result of <paramref name="change"/>. The same list instance
    /// means no change and writes nothing.
    /// </summary>
    internal void Change(Func<IReadOnlyList<PushDevice>, IReadOnlyList<PushDevice>> change)
    {
        lock (_gate)
        {
            var current = Load();
            var next = change(current);
            if (!ReferenceEquals(current, next)) writer.WriteJson(FilePath, next, Json);
        }
    }

    /// <summary>
    /// Changes one phone if it still has the endpoint the caller used. A phone that was removed or
    /// that registered a new endpoint meanwhile stays as it is.
    /// </summary>
    internal bool Update(PushDevice used, Func<PushDevice, PushDevice> change)
    {
        var found = false;
        Change(devices =>
        {
            found = devices.Any(device => Same(device, used));
            return found ? devices.Select(device => Same(device, used) ? change(device) : device).ToArray() : devices;
        });
        return found;
    }

    /// <summary>Removes the phone unless it registered a new endpoint meanwhile.</summary>
    internal void Remove(PushDevice used) => Change(devices =>
        devices.Any(device => Same(device, used)) ? devices.Where(device => !Same(device, used)).ToArray() : devices);

    private static bool Same(PushDevice device, PushDevice used) => device.Id == used.Id && device.Endpoint == used.Endpoint;

    private IReadOnlyList<PushDevice> Load()
    {
        if (!File.Exists(FilePath)) return [];
        return JsonSerializer.Deserialize<PushDevice[]>(File.ReadAllText(FilePath), Json)
            ?? throw new JsonException($"{FileName} has no list.");
    }
}
