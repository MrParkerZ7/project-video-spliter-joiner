using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace VideoSplitJoiner.App.Io;

/// <summary>
/// Whether Windows would destroy a file instead of keeping it, as far as can be told without asking the shell
/// (T-292): a file on the network, the bin turned off for the drive or by policy, or the file larger than the
/// whole bin, or no room left beside what this app already sent there (T-297). Reads only.
///
/// <para>The shell does not say so beforehand. Asked about a file bigger than the bin it answers that it will
/// recycle it, and then deletes it for good, so the size has to be weighed here.</para>
/// </summary>
internal static class RecycleBinLimits
{
    public const string NoBinThere = "no Recycle Bin there, as on a network share";
    public const string TurnedOff = "the drive's Recycle Bin is turned off";
    public const string TooBig = "larger than the drive's Recycle Bin";
    public const string Unreadable = "the drive's Recycle Bin settings cannot be read";
    public const string NoRoom = "no room in the drive's Recycle Bin beside the originals already sent there";

    private const string VolumeSettings = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";
    private const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    /// <summary>One number from the registry, or null when it is not set. The seam the tests read through.</summary>
    internal delegate int? ReadSetting(RegistryHive hive, string key, string name);

    /// <summary>The reason the file at <paramref name="path"/> would not be kept, or null when the settings allow it.</summary>
    public static string? WhyNot(string path) => WhyNot(path, FromRegistry);

    /// <param name="heldIn">The bytes of that volume's bin that must not be pushed out (<see cref="RecycleBinRoom"/>);
    /// null when nothing is to be kept for lack of room.</param>
    internal static string? WhyNot(
        string path, ReadSetting read, Func<string, string?>? volumeIdOf = null, Func<string, long>? heldIn = null)
    {
        try
        {
            if (IsOn(read(RegistryHive.CurrentUser, Policies, "NoRecycleFiles"))
                || IsOn(read(RegistryHive.LocalMachine, Policies, "NoRecycleFiles")))
            {
                return TurnedOff;
            }

            var fullPath = Path.GetFullPath(path);

            // Every network file stays. A folder redirected to a share can have a bin of its own, whose size is
            // recorded somewhere else, and the shell offers to recycle what is too big for a bin.
            if (IsOnTheNetwork(fullPath))
            {
                return NoBinThere;
            }

            var mount = MountPointOf(fullPath);
            var volume = mount is null ? null : (volumeIdOf ?? VolumeIdOf)(mount);
            if (mount is null || volume is null)
            {
                // A drive without a volume (a substituted letter, some virtual drives) cannot be checked, and not
                // knowing is not permission to delete.
                return Unreadable;
            }

            var key = VolumeSettings + volume;
            var turnedOff = IsOn(read(RegistryHive.CurrentUser, key, "NukeOnDelete"));
            return Judge(
                new FileInfo(fullPath).Length, turnedOff, CapacityOf(mount, key, read), heldIn?.Invoke(volume) ?? 0);
        }
        catch (Exception)
        {
            return Unreadable;
        }
    }

    internal static string? Judge(long fileBytes, bool turnedOff, long capacityBytes, long heldBytes = 0)
        => turnedOff ? TurnedOff
            : fileBytes >= capacityBytes ? TooBig
            : heldBytes > 0 && heldBytes >= capacityBytes - fileBytes ? NoRoom
            : null;

    /// <summary>What Windows gives a drive nobody has set: a tenth of the first 40 GB and a twentieth of the rest.</summary>
    internal static long DefaultCapacity(long volumeBytes)
    {
        const long First = 40L << 30;
        return (Math.Min(volumeBytes, First) / 10) + (Math.Max(0, volumeBytes - First) / 20);
    }

    /// <summary>A share, by its UNC path or by a drive letter mapped to one.</summary>
    internal static bool IsOnTheNetwork(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return false;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            || new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Network;
    }

    /// <summary>The bin's size for a drive: what is set for it, else Windows' default, and no more than a policy allows.</summary>
    private static long CapacityOf(string mount, string key, ReadSetting read)
    {
        // The size of the volume the file is really on: a mounted folder or a junction can lead off its drive letter.
        if (!GetDiskFreeSpaceEx(mount, out _, out var total, out _))
        {
            throw new IOException("the volume's size cannot be read");
        }

        var volumeBytes = (long)total;
        var capacity = read(RegistryHive.CurrentUser, key, "MaxCapacity") is { } megabytes
            ? megabytes * (1L << 20)
            : DefaultCapacity(volumeBytes);

        // Set for both the user and the machine, the smaller one counts.
        var percent = new[]
        {
            read(RegistryHive.CurrentUser, Policies, "RecycleBinSize"),
            read(RegistryHive.LocalMachine, Policies, "RecycleBinSize"),
        }.Min();

        return percent is { } share
            ? Math.Min(capacity, volumeBytes / 100 * Math.Clamp(share, 0, 100))
            : capacity;
    }

    private static bool IsOn(int? setting) => setting is { } value && value != 0;

    internal static int? FromRegistry(RegistryHive hive, string key, string name)
    {
        var root = hive == RegistryHive.LocalMachine ? Registry.LocalMachine : Registry.CurrentUser;
        using var opened = root.OpenSubKey(key);
        return opened?.GetValue(name) as int?;
    }

    /// <summary>The volume holding the path, which is what has a bin, or null when Windows cannot say.</summary>
    internal static string? VolumeOf(string fullPath)
        => MountPointOf(fullPath) is { } mount ? VolumeIdOf(mount) : null;

    /// <summary>Where the volume holding the path is mounted, or null when Windows cannot say.</summary>
    private static string? MountPointOf(string fullPath)
    {
        var mount = new StringBuilder(fullPath.Length + 2);
        return GetVolumePathName(fullPath, mount, mount.Capacity) ? mount.ToString() : null;
    }

    /// <summary>The <c>{guid}</c> of the local volume mounted there, or null when it is none.</summary>
    private static string? VolumeIdOf(string mount)
    {
        var name = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(mount, name, name.Capacity))
        {
            return null;
        }

        var text = name.ToString();   // \\?\Volume{guid}\
        var open = text.IndexOf('{');
        var close = text.IndexOf('}');
        return open >= 0 && close > open ? text[open..(close + 1)] : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePath, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string directory, out ulong freeToCaller, out ulong total, out ulong free);
}
