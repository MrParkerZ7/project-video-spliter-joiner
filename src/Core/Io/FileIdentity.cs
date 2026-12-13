using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32.SafeHandles;

namespace VideoSplitJoiner.Core.Io;

/// <summary>
/// Which file a path names, so that one file spelled two ways (through a junction, as a <c>\\?\</c> or share path)
/// is still one file (T-296). A guard before a delete asks this, since comparing path text is not enough.
/// </summary>
internal static class FileIdentity
{
    private const uint ShareReadWriteDelete = 0x7;
    private const uint OpenExisting = 3;
    private const uint AttributeNormal = 0x80;
    private const int MaxPath = 260;

    /// <summary>
    /// What the file system says about the file at <paramref name="path"/>: its volume and file number, its length and
    /// its last write. Null when there is no such file or it cannot be asked; a caller still compares the paths.
    /// </summary>
    public static (uint Volume, ulong Number, long Length, long Written)? Of(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return null;
        }

        // No access is asked for, so a file another program holds still answers.
        using var handle = CreateFile(
            Long(path), 0, ShareReadWriteDelete, IntPtr.Zero, OpenExisting, AttributeNormal, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
        {
            return null;
        }

        var number = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        var volume = info.VolumeSerialNumber;

        // 0 and all ones mean "this file system numbers no file": length and time are then all that is known, which can
        // only judge two files the same too readily, never too rarely.
        if (number is 0 or ulong.MaxValue)
        {
            (volume, number) = (0, 0);
        }

        var length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        var written = ((long)info.LastWriteTime.dwHighDateTime << 32) | (uint)info.LastWriteTime.dwLowDateTime;
        return (volume, number, length, written);
    }

    /// <summary>True when both full paths are the same text, case ignored, or name the same file.</summary>
    public static bool SameFile(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || (Of(a) is { } id && id == Of(b));

    // CreateFileW stops at MAX_PATH unless the path is in its long form.
    private static string Long(string path)
    {
        if (path.Length < MaxPath || path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
