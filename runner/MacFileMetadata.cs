using System.Runtime.InteropServices;

namespace AgentRunner;

// Darwin's getattrlist buffer starts with its length and packs attributes on four-byte boundaries.
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct MacFileMetadata
{
    private const int BufferSize = 20;
    private const uint DirectoryType = 2; // VDIR
    private uint _length;
    public uint Device;
    private uint _objectType;
    public ulong FileId;

    internal readonly bool IsDirectory => _length == BufferSize && _objectType == DirectoryType;

    internal static int Read(string path, out MacFileMetadata metadata)
    {
        const uint deviceTypeAndId = 0x0200000a; // ATTR_CMN_DEVID | ATTR_CMN_OBJTYPE | ATTR_CMN_FILEID
        var attributes = new AttributeList { BitmapCount = 5, CommonAttributes = deviceTypeAndId };
        return GetAttributes(path, ref attributes, out metadata, BufferSize, 0);
    }

    internal static bool HasCaseSensitiveNames(string path)
    {
        const int caseSensitive = 11; // Darwin _PC_CASE_SENSITIVE
        // An indeterminate result cannot establish that two case variants are distinct.
        return GetPathConfiguration(path, caseSensitive) == 1;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct AttributeList
    {
        [FieldOffset(0)] public ushort BitmapCount;
        [FieldOffset(4)] public uint CommonAttributes;
    }

    [DllImport("libc", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int GetAttributes(string path, ref AttributeList attributes,
        out MacFileMetadata metadata, nuint size, nuint options);

    [DllImport("libc", EntryPoint = "pathconf")]
    private static extern nint GetPathConfiguration(string path, int name);
}
