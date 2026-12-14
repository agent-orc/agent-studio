using AgentStudio.CliHosting.Security;

namespace AgentStudio.Secrets;

internal static class OwnerOnlyAccess
{
    public static void CreateDirectory(string path) => ProtectedLocalFile.CreateDirectory(path);
    public static FileStream CreateNewFile(string path) => ProtectedLocalFile.CreateNewFile(path);
    public static void ApplyCreateMode(FileStreamOptions options) => ProtectedLocalFile.ApplyCreateMode(options);
    public static void RejectForeignAccess(string path)
        => ProtectedLocalFile.RejectForeignAccess(path, message => new SecretKeyUnavailableException(message));
}
