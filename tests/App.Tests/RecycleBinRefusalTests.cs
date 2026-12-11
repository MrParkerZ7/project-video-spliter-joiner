using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using FluentAssertions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using VideoSplitJoiner.App.Io;
using VideoSplitJoiner.Core.Io;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-292 (SPEC-010 / SPEC-011) — where Windows cannot put a file into the Recycle Bin, the file stays.
///
/// <para>The shell does not refuse such a delete: asked silently, it removes the file for good and reports
/// success, and the app then said the original was in the bin. These run the REAL disposer on real files.
/// Every file is this test's own scratch file.</para>
/// </summary>
public sealed class RecycleBinRefusalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t292-" + Guid.NewGuid().ToString("N"));

    public RecycleBinRefusalTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string Make(string stem)
    {
        var path = Path.Combine(_dir, $"{stem}-{Guid.NewGuid():N}.mp4");
        File.WriteAllText(path, "content");
        return path;
    }

    /// <summary>The same local file through this machine's admin share: a network path, which has no bin.</summary>
    private static string ThroughTheShare(string local) => $@"\\localhost\{local[0]}${local[2..]}";

    [Trait("serves-spec", "SPEC-011")]
    [SkippableFact]
    public void AFileOnANetworkPathIsLeftWhereItIs()
    {
        var local = Make("on-a-share");
        var shared = ThroughTheShare(local);
        Skip.IfNot(File.Exists(shared), "this machine does not serve its own admin share");

        new RecycleBinOriginalDisposer().DisposeOriginalBackup(shared);

        File.Exists(local).Should().BeTrue("a network file cannot be recycled, so deleting it would be for good");
        InTheBin(local).Should().BeFalse("nothing went into the bin either");
    }

    [Trait("serves-spec", "SPEC-011")]
    [SkippableFact]
    public void AFileOnALocalDriveGoesIntoTheBin()
    {
        var local = Make("local");

        new RecycleBinOriginalDisposer().DisposeOriginalBackup(local);

        File.Exists(local).Should().BeFalse("it can be recycled, so it leaves its folder");
        InTheBin(local).Should().BeTrue("and gone is not enough: it has to be recoverable");
    }

    [Trait("serves-spec", "SPEC-011")]
    [SkippableFact]
    public void AFileTooBigForTheBinIsLeftWhereItIs()
    {
        var largestBin = LargestBinCapacityBytes();
        Skip.If(largestBin is null, "no Recycle Bin size is recorded for any volume here");

        // Sparse: the length is what the shell weighs against the bin, and no cluster is allocated for it.
        var path = Make("too-big");
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            Skip.IfNot(
                DeviceIoControl(stream.SafeFileHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero),
                "this volume has no sparse files");
            stream.SetLength(largestBin!.Value + (1L << 30));
        }

        new RecycleBinOriginalDisposer().DisposeOriginalBackup(path);

        File.Exists(path).Should().BeTrue("a file larger than the bin would be deleted for good");
    }

    [Trait("serves-spec", "SPEC-011")]
    [SkippableFact]
    public void TheDisposerSaysWhyANetworkFileStays_AndAskingTouchesNothing()
    {
        var local = Make("asked");
        var shared = ThroughTheShare(local);
        Skip.IfNot(File.Exists(shared), "this machine does not serve its own admin share");

        new RecycleBinOriginalDisposer().WhyItStays(shared).Should().Be(RecycleBinLimits.NoBinThere);

        File.Exists(local).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AFileTheBinCanTakeHasNoReasonToStay_AndAskingDoesNotDeleteIt()
    {
        var local = Make("only-asked");

        new RecycleBinOriginalDisposer().WhyItStays(local).Should().BeNull();

        File.Exists(local).Should().BeTrue("the question is a question");
    }

    /// <summary>Replace originals, end to end on a share: the new file is in place and the old one beside it.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [SkippableFact]
    public void ReplacingAFileOnANetworkPathKeepsTheBackupBesideIt()
    {
        var local = Make("replaced");
        var produced = Make("produced");
        File.WriteAllText(produced, "the new cut");
        var shared = ThroughTheShare(local);
        Skip.IfNot(File.Exists(shared), "this machine does not serve its own admin share");

        new OriginalReplacer(new RecycleBinOriginalDisposer()).Replace(ThroughTheShare(produced), shared);

        File.ReadAllText(local).Should().Be("the new cut");
        File.ReadAllText(local + OriginalReplacer.BackupSuffix).Should().Be("content");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(99L, false, 100L, null)]
    [InlineData(100L, false, 100L, RecycleBinLimits.TooBig)]
    [InlineData(101L, false, 100L, RecycleBinLimits.TooBig)]
    [InlineData(1L, true, 100L, RecycleBinLimits.TurnedOff)]
    [InlineData(101L, true, 100L, RecycleBinLimits.TurnedOff)]
    public void TheDrivesBinSettingsDecide(long fileBytes, bool turnedOff, long capacity, string? reason)
        => RecycleBinLimits.Judge(fileBytes, turnedOff, capacity).Should().Be(reason);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(10L, 1L)]          // 10 GB drive: a tenth
    [InlineData(40L, 4L)]
    [InlineData(1040L, 54L)]       // 4 GB for the first 40, a twentieth of the other 1000
    public void ADriveNobodyHasSetGetsWindowsDefaultBin(long volumeGb, long binGb)
        => RecycleBinLimits.DefaultCapacity(volumeGb << 30).Should().Be(binGb << 30);

    // The drive's settings, read through the seam: this machine's registry is never changed for a test.

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(RegistryHive.CurrentUser)]
    [InlineData(RegistryHive.LocalMachine)]
    public void APolicyThatTurnsTheBinOffKeepsTheFile(RegistryHive hive)
        => RecycleBinLimits.WhyNot(Make("policy"), (h, _, name) => h == hive && name == "NoRecycleFiles" ? 1 : null)
            .Should().Be(RecycleBinLimits.TurnedOff);

    /// <summary>Answers only for the settings of the volume the file was found on.</summary>
    private static RecycleBinLimits.ReadSetting VolumeHas(string setting, int value)
        => (_, key, name) => name == setting && key.EndsWith(@"BitBucket\Volume\{this-one}", StringComparison.Ordinal)
            ? value
            : null;

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ABinTurnedOffForTheDriveKeepsTheFile()
        => RecycleBinLimits.WhyNot(Make("off"), VolumeHas("NukeOnDelete", 1), _ => "{this-one}")
            .Should().Be(RecycleBinLimits.TurnedOff);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(1, RecycleBinLimits.TooBig)]
    [InlineData(100, null)]
    public void TheFileIsWeighedAgainstTheSizeSetForItsDrive(int megabytes, string? reason)
    {
        var path = Make("weighed");
        File.WriteAllBytes(path, new byte[2 << 20]);

        RecycleBinLimits.WhyNot(path, VolumeHas("MaxCapacity", megabytes), _ => "{this-one}")
            .Should().Be(reason);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(100, 0)]
    [InlineData(0, 100)]
    public void OfTwoSizePoliciesTheSmallerCounts(int forTheUser, int forTheMachine)
        => RecycleBinLimits.WhyNot(
                Make("two-caps"),
                (hive, _, name) => name switch
                {
                    "MaxCapacity" => 100_000,
                    "RecycleBinSize" => hive == RegistryHive.CurrentUser ? forTheUser : forTheMachine,
                    _ => (int?)null,
                })
            .Should().Be(RecycleBinLimits.TooBig);

    /// <summary>Even with a bin recorded for it: a redirected folder's bin is not one this check can size.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AFileOnTheNetworkStaysWhateverIsRecorded()
        => RecycleBinLimits.WhyNot(@"\\server\share\a.mp4", (_, _, _) => null)
            .Should().Be(RecycleBinLimits.NoBinThere);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(RegistryHive.CurrentUser)]
    [InlineData(RegistryHive.LocalMachine)]
    public void ASizePolicyCapsTheBin(RegistryHive hive)
        => RecycleBinLimits.WhyNot(
                Make("capped"),
                (h, _, name) => name switch
                {
                    "MaxCapacity" => 100_000,
                    "RecycleBinSize" when h == hive => 0,
                    _ => (int?)null,
                })
            .Should().Be(RecycleBinLimits.TooBig);

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ADriveWithNothingSetStillTakesASmallFile()
        => RecycleBinLimits.WhyNot(Make("default"), (_, _, _) => null).Should().BeNull();

    /// <summary>A substituted letter has no volume to look up, and is no share the shell would speak for.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ALocalDriveThatCannotBeIdentifiedKeepsTheFile()
        => RecycleBinLimits.WhyNot(Make("no-volume"), (_, _, _) => null, _ => null)
            .Should().Be(RecycleBinLimits.Unreadable);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(@"\\server\share\a.mp4", true)]
    [InlineData(@"\\?\UNC\server\share\a.mp4", true)]
    [InlineData(@"\\?\C:\videos\a.mp4", false)]
    [InlineData(@"C:\videos\a.mp4", false)]
    public void OnlyASharePathCountsAsTheNetwork(string path, bool network)
        => RecycleBinLimits.IsOnTheNetwork(path).Should().Be(network);

    /// <summary>The veto itself, which the tests on real files reach only where the admin share is served.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(false, 0u, unchecked((int)0x80004004))]      // it would destroy the file: stopped
    [InlineData(false, 0x80u, 0)]                            // it would recycle it: let through
    [InlineData(true, 0x80u, unchecked((int)0x80004004))]    // only asking: nothing is let through
    public void TheShellIsLetThroughOnlyWhenItWillRecycle(bool askOnly, uint flags, int result)
        => new ShellFileOperation.RecycleOnlyGate(askOnly).PreDeleteItem(flags, null!).Should().Be(result);

    private const uint FsctlSetSparse = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, IntPtr inBuffer, int inSize, IntPtr outBuffer, int outSize,
        out int returned, IntPtr overlapped);

    private static long? LargestBinCapacityBytes()
    {
        using var volumes = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume");
        if (volumes is null)
        {
            return null;
        }

        var megabytes = volumes.GetSubKeyNames()
            .Select(name =>
            {
                using var volume = volumes.OpenSubKey(name);
                return volume?.GetValue("MaxCapacity") as int? ?? 0;
            })
            .DefaultIfEmpty(0)
            .Max();

        return megabytes > 0 ? megabytes * (1L << 20) : null;
    }

    /// <summary>Whether the user's bin on that drive holds an entry naming this file (its <c>$I</c> record).</summary>
    private static bool InTheBin(string originalPath)
    {
        var bin = Path.Combine(
            Path.GetPathRoot(originalPath)!, "$Recycle.Bin", WindowsIdentity.GetCurrent().User!.Value);
        if (!Directory.Exists(bin))
        {
            return false;
        }

        var name = Encoding.Unicode.GetBytes(Path.GetFileName(originalPath));
        return Directory.EnumerateFiles(bin, "$I*").Any(record =>
        {
            try { return File.ReadAllBytes(record).AsSpan().IndexOf(name) >= 0; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        });
    }
}
