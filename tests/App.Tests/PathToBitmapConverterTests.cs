using System;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FluentAssertions;
using VideoSplitJoiner.App.Views;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// The loader behind every picture the views bind by path: the file it reads is the one named (T-324), it is read whole
/// (no lock left), and a path written again is read again.
/// </summary>
public sealed class PathToBitmapConverterTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "vsj-p2b-" + Guid.NewGuid().ToString("N"));

    public PathToBitmapConverterTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best-effort
        }
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("photo %41.png", "photo A.png")]
    [InlineData("100%25.png", "100%.png")]
    public void APathNamedWithAPercentEscape_LoadsThatFile(string name, string neighbour)
    {
        var path = WritePng(name, 80, 20);
        WritePng(neighbour, 60, 60);

        Load(path)!.PixelWidth.Should().Be(80);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void APathNamedWithAPercentEscapeAndNoNeighbour_StillLoads()
    {
        Load(WritePng("alone %41.png", 80, 20))!.PixelWidth.Should().Be(80);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ThePictureIsReadWholeAndTheFileLeftUnlocked()
    {
        var path = WritePng("held.png", 80, 20);

        var picture = Load(path)!;

        ((Action)(() => File.Delete(path))).Should().NotThrow();
        picture.IsFrozen.Should().BeTrue();
        picture.PixelWidth.Should().Be(80);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void APathWrittenAgain_IsReadAgain()
    {
        var path = WritePng("bucket.png", 80, 20);
        Load(path)!.PixelWidth.Should().Be(80);

        WritePng("bucket.png", 40, 20);

        Load(path)!.PixelWidth.Should().Be(40);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMissingOrUnreadableFileLoadsNothing()
    {
        var junk = Path.Combine(_dir, "junk.png");
        File.WriteAllText(junk, "x");

        Load(junk).Should().BeNull();
        Load(Path.Combine(_dir, "missing.png")).Should().BeNull();
        Load(string.Empty).Should().BeNull();
    }

    private static BitmapSource? Load(string path) =>
        (BitmapSource?)new PathToBitmapConverter().Convert(path, typeof(ImageSource), null, CultureInfo.InvariantCulture);

    private string WritePng(string name, int width, int height)
    {
        var path = Path.Combine(_dir, name);
        var stride = width * 4;
        var bitmap = BitmapSource.Create(
            width, height, 96, 96, PixelFormats.Bgra32, palette: null, new byte[stride * height], stride);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);

        return path;
    }
}
