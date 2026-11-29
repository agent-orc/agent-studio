using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TaskServer.Contracts;

public static class ModelRouteAuthorityCredential
{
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
        if (File.Exists(path)) return ReadLocal(path);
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
            return ReadLocal(path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string ReadLocal(string path)
    {
        if (!OperatingSystem.IsWindows()
            && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new InvalidOperationException("The local model routing credential must be private to the service user.");
        var key = File.ReadAllBytes(path);
        if (key.Length != 32) throw new InvalidOperationException("The local model routing credential is invalid.");
        return Convert.ToHexString(key);
    }
}
