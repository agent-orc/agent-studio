namespace AgentStudio.Secrets;

/// <summary>Builds a complete replacement for an offline workspace's security directory.</summary>
internal static class SecretKeyRotation
{
    public const string Command = "stage-secret-key-rotation";

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is not [var workspace, var destination, var oldFile, var newFile])
        {
            error.WriteLine($"Usage: --studio-backup {Command} <offline-workspace> <new-security-directory> <old-key-file> <new-key-file>");
            return 2;
        }

        try
        {
            var (previous, next) = Stage(workspace, destination, oldFile, newFile);
            output.WriteLine($"Staged security state from KEK {previous} to {next}.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or FormatException or InvalidOperationException or System.Text.Json.JsonException
            or SecretIntegrityException or SecretKeyUnavailableException)
        {
            error.WriteLine($"Security state could not be staged ({ex.GetType().Name}). The source was left in place.");
            return 1;
        }
    }

    private static (string Previous, string Next) Stage(string workspace, string destination, string oldFile, string newFile)
    {
        workspace = Path.GetFullPath(workspace);
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var source = Path.Combine(workspace, ".security");
        var relative = Path.GetRelativePath(source, destination);
        if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Stage the replacement outside the current security directory.");
        if (Path.Exists(destination)) throw new IOException("The destination already exists.");

        ConfiguredKeyEncryptionKeySource Keys(string path) => new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = workspace,
                ["Secrets:KeyFile"] = Path.GetFullPath(path),
            }).Build(), _ => null, _ => { });

        var oldKeys = Keys(oldFile);
        var previous = oldKeys.Load(createIfMissing: false);
        var next = Keys(newFile).Load(createIfMissing: false);
        if (previous.Id == next.Id) throw new ArgumentException("Use a different key for rotation.");

        var working = destination + ".stage-" + Guid.NewGuid().ToString("N");
        try
        {
            CopyTree(new DirectoryInfo(source), working);
            var store = new BuiltInSecretStore(Path.Combine(working, "secrets"), oldKeys);
            store.RewrapStagedItems(next);
            foreach (var path in Directory.EnumerateFiles(working, "access-state*.json"))
                AccessSecurityStore.RewrapStagedTotp(path, previous, next);
            Directory.Move(working, destination);
        }
        finally
        {
            if (Directory.Exists(working)) Directory.Delete(working, recursive: true);
        }
        return (previous.Id, next.Id);
    }

    private static void CopyTree(DirectoryInfo source, string destination)
    {
        if (source.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The security directory cannot contain links.");
        OwnerOnlyAccess.CreateDirectory(destination);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The security directory cannot contain links.");
            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory) CopyTree(directory, target);
            else
            {
                using var input = File.OpenRead(entry.FullName);
                using var output = OwnerOnlyAccess.CreateNewFile(target);
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
        }
    }
}
