using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TaskServer.Contracts;

public static class ModelRouteAuthorityCredential
{
    private const string ManagedPrefix = "task-routing-v1.";

    public static string? Derive(string? serviceCredential)
    {
        if (string.IsNullOrWhiteSpace(serviceCredential)
            || serviceCredential.StartsWith("rnr.", StringComparison.Ordinal)
            || serviceCredential.StartsWith("svc.", StringComparison.Ordinal)
            || serviceCredential.Any(character => character is <= ' ' or >= '\u007f'))
            return null;

        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(serviceCredential),
            "Agent Studio Task Server model routing authority v1"u8));
    }

    // Local compatibility hosts share the per-service-user state root. Scope
    // the automatically provisioned credential to the Studio listener.
    public static string? Local(Uri studio, bool provision)
    {
        if (!studio.IsLoopback || studio.Scheme is not ("http" or "https")) return null;
        var path = LocalStateRoot.Combine("AgentStudio", "model-routing", $"studio-{studio.Port}.key");
        return ReadOrProvision(path, provision);
    }

    public static string? Managed(string dataDirectory, bool provision)
    {
        var key = ReadOrProvision(Path.Combine(dataDirectory, "secrets", "model-routing.key"), provision);
        return key is null ? null : ManagedPrefix + key;
    }

    public static bool IsManaged(string bearer) =>
        bearer.StartsWith(ManagedPrefix, StringComparison.Ordinal)
        && bearer.Length == ManagedPrefix.Length + 64 && bearer.Skip(ManagedPrefix.Length).All(Uri.IsHexDigit);

    public static string Digest(string bearer) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));

    private static string? ReadOrProvision(string path, bool provision)
    {
        if (File.Exists(path)) return ReadKey(path);
        if (!provision) return null;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(RandomNumberGenerator.GetBytes(32));
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
            return ReadKey(path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string ReadKey(string path)
    {
        if (!OperatingSystem.IsWindows()
            && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new InvalidOperationException("The model routing credential must be private to the service user.");
        var key = File.ReadAllBytes(path);
        if (key.Length != 32) throw new InvalidOperationException("The model routing credential is invalid.");
        return Convert.ToHexString(key);
    }
}
