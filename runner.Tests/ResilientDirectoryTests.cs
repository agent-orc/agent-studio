using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ResilientDirectoryTests : IDisposable
{
    private const UnixFileMode Mode0555 =
        UnixFileMode.UserRead | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Path.GetTempPath(), "resilient-directory-" + Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void Delete_removes_nested_folders_without_write_permission()
    {
        if (OperatingSystem.IsWindows()) return;
        var tree = FolderWithFile(_root, "tree");
        var nested = FolderWithFile(tree, "nested");
        File.SetUnixFileMode(nested, Mode0555);
        File.SetUnixFileMode(tree, Mode0555);

        ResilientDirectory.Delete(tree);

        Assert.False(Directory.Exists(tree));
    }

    [Fact]
    public void Delete_removes_a_folder_without_any_permission()
    {
        if (OperatingSystem.IsWindows()) return;
        var tree = FolderWithFile(_root, "tree");
        File.SetUnixFileMode(tree, UnixFileMode.None);

        ResilientDirectory.Delete(tree);

        Assert.False(Directory.Exists(tree));
    }

    [Fact]
    public void Delete_removes_a_link_and_leaves_its_read_only_target_unchanged()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = FolderWithFile(_root, "outside");
        var tree = FolderWithFile(_root, "tree");
        var outsideFile = Path.Combine(outside, "file.txt");
        Directory.CreateSymbolicLink(Path.Combine(tree, "link"), outside);
        File.CreateSymbolicLink(Path.Combine(tree, "file-link"), outsideFile);
        File.SetUnixFileMode(outsideFile, UnixFileMode.UserRead);
        File.SetUnixFileMode(outside, Mode0555);

        ResilientDirectory.Delete(tree);

        Assert.False(Directory.Exists(tree));
        Assert.True(File.Exists(outsideFile));
        Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(outsideFile));
        Assert.Equal(Mode0555, File.GetUnixFileMode(outside));
    }

    [Fact]
    public void Delete_removes_a_read_only_file_in_a_read_only_folder_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tree = FolderWithFile(_root, "tree");
        File.SetAttributes(Path.Combine(tree, "file.txt"), FileAttributes.ReadOnly);
        File.SetAttributes(tree, File.GetAttributes(tree) | FileAttributes.ReadOnly);

        ResilientDirectory.Delete(tree);

        Assert.False(Directory.Exists(tree));
    }

    [Fact]
    public void Review_temp_removal_succeeds_with_a_folder_without_write_permission()
    {
        if (OperatingSystem.IsWindows()) return;
        var attemptRoot = Path.Combine(_root, "attempt");
        var tempRoot = ReviewAttemptTemp.Root(_root, attemptRoot);
        ReviewAttemptTemp.Ensure(tempRoot, attemptRoot, mustBeNew: true);
        File.SetUnixFileMode(FolderWithFile(tempRoot, "template"), Mode0555);

        Assert.True(ReviewAttemptTemp.Remove(tempRoot));
        Assert.False(Directory.Exists(tempRoot));
    }

    public void Dispose()
    {
        // Restore access without the code under test, so a failing case leaves nothing behind.
        if (!OperatingSystem.IsWindows()) MakeWritable(_root);
        else
            foreach (var entry in new DirectoryInfo(_root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
                entry.Attributes &= ~FileAttributes.ReadOnly;
        Directory.Delete(_root, recursive: true);
    }

    private static void MakeWritable(string directory)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(directory, Mode0555 | UnixFileMode.UserWrite);
        foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
            if (child.LinkTarget is null) MakeWritable(child.FullName);
    }

    private static string FolderWithFile(string parent, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "file.txt"), "x");
        return folder;
    }
}
