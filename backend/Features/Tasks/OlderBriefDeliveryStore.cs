using System.Text.Json;

namespace AgentStudio.Tasks;

public static class OlderBriefDeliveryStore
{
    private const string RelativePath = "results/older-brief-delivery.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static OlderBriefDeliveryOffer? Read(string folder)
    {
        var path = Path.Combine(folder, RelativePath);
        return TaskIndexWork.Exists(path)
            ? JsonSerializer.Deserialize<OlderBriefDeliveryOffer>(TaskIndexWork.ReadText(path), Json)
            : null;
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
