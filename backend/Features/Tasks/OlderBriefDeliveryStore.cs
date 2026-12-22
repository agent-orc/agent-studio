using System.Text.Json;

namespace AgentStudio.Tasks;

public static class OlderBriefDeliveryStore
{
    private const string RelativePath = "results/older-brief-delivery.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static OlderBriefDeliveryOffer? Read(string folder)
    {
        var path = Path.Combine(folder, RelativePath);
        if (!TaskIndexWork.Exists(path)) return null;
        // Writes replace the file atomically, so a vanished or unparsable file
        // is absent rather than a reason to fail a board refresh (AGT-5341).
        try { return JsonSerializer.Deserialize<OlderBriefDeliveryOffer>(TaskIndexWork.ReadText(path), Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "OlderBriefDeliveryStore: unreadable offer");
            return null;
        }
    }

    public static void Write(string folder, OlderBriefDeliveryOffer offer)
    {
        var path = Path.Combine(folder, RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(offer, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
