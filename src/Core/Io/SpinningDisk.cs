using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VideoSplitJoiner.Core.Io;

/// <summary>
/// T-205: which spinning disk a file is on. Two readers on one spinning disk take turns at its one head and lose most of its speed to the
/// way between them; on an SSD, and on a drive Windows cannot tell about, they do not, so only a spinning disk is named.
/// </summary>
public static class SpinningDisk
{
    /// <summary>
    /// The number of the physical disk <paramref name="path"/> is on when Windows says it has a seek penalty. Null for an SSD, a network
    /// share, and anything that cannot be asked. Asks the volume only, with no access to its content and no rights needed. Never throws.
    /// </summary>
    public static int? NumberOf(string path) => Ask(path) is { SeekPenalty: true } disk ? disk.Number : null;

    /// <summary>What the volume of <paramref name="path"/> says of its disk: its number and whether it has a seek penalty; null when it does not say.</summary>
    internal static (int Number, bool SeekPenalty)? Ask(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || VolumeOf(path) is not { } volume)
            {
                return null;
            }

            using var handle = CreateFile(volume, 0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                return null;
            }

            var query = new PropertyQuery { PropertyId = SeekPenaltyProperty };
            return DeviceIoControl(handle, QueryProperty, ref query, Marshal.SizeOf<PropertyQuery>(), out SeekPenalty penalty, Marshal.SizeOf<SeekPenalty>(), out _, IntPtr.Zero)
                && DeviceIoControl(handle, GetDeviceNumber, IntPtr.Zero, 0, out DeviceNumber device, Marshal.SizeOf<DeviceNumber>(), out _, IntPtr.Zero)
                ? (device.Number, penalty.Incurs != 0)
                : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The device name of the volume <paramref name="path"/> is on (a drive, or a folder a drive is mounted in); null when it has none.</summary>
    private static string? VolumeOf(string path)
    {
        var mount = new char[1024];
        var name = new char[64];
        return GetVolumePathName(Path.GetFullPath(path), mount, mount.Length)
            && GetVolumeNameForVolumeMountPoint(Text(mount), name, name.Length)
            ? Text(name).TrimEnd('\\') // with the backslash it would be the volume's root folder
            : null;
    }

    private static string Text(char[] buffer) => new(buffer, 0, Array.IndexOf(buffer, '\0'));

    private const uint QueryProperty = 0x002D1400; // IOCTL_STORAGE_QUERY_PROPERTY
    private const uint GetDeviceNumber = 0x002D1080; // IOCTL_STORAGE_GET_DEVICE_NUMBER
    private const int SeekPenaltyProperty = 7; // StorageDeviceSeekPenaltyProperty

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public int AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SeekPenalty
    {
        public uint Version;
        public uint Size;
        public byte Incurs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNumber
    {
        public int Type;
        public int Number;
        public int Partition;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, [Out] char[] mount, int length);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, [Out] char[] name, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, ref PropertyQuery input, int inputSize, out SeekPenalty output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, IntPtr input, int inputSize, out DeviceNumber output, int outputSize, out int returned, IntPtr overlapped);
}
