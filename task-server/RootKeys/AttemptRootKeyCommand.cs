using AgentStudio.TaskServer.AttemptCredentials;

namespace AgentStudio.TaskServer.RootKeys;

internal static class AttemptRootKeyCommand
{
    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            switch (args)
            {
                case ["fingerprint", var file]:
                    output.WriteLine(EncryptedAttemptRootSecretStore.FingerprintFile(file));
                    break;
                case ["prepare", var dataDirectory, var active, var candidate, var expected]:
                    using (RootKeyRotation.Lock(dataDirectory))
                        new EncryptedAttemptRootSecretStore(EncryptedAttemptRootSecretStore.DirectoryFor(dataDirectory), active)
                            .PrepareRotation(candidate, expected);
                    output.WriteLine("Replacement verified. Configure it as the active key, then finish the rotation.");
                    break;
                case ["finish", var dataDirectory, var active, var expected]:
                    using (RootKeyRotation.Lock(dataDirectory))
                        new EncryptedAttemptRootSecretStore(EncryptedAttemptRootSecretStore.DirectoryFor(dataDirectory), active)
                            .FinishRotation(expected, DateTimeOffset.UtcNow);
                    output.WriteLine("Attempt wrapping key rotation complete.");
                    break;
                default:
                    error.WriteLine("Usage: task-server root-key fingerprint <file> | prepare <data-dir> <active-key-file> <new-key-file> <fingerprint> | finish <data-dir> <active-key-file> <fingerprint>");
                    return 2;
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            error.WriteLine(ex is InvalidOperationException ? ex.Message
                : $"Root key operation refused ({ex.GetType().Name}). Check the protected files and stop all store writers before retrying.");
            return 1;
        }
    }
}
