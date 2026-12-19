using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace VideoSplitJoiner.App.Io;

/// <summary>
/// Re-encodes a user-supplied picture to the width the app stores thumbnails at (T-169).
///
/// <para><b>Why this exists.</b> A profile thumbnail has three sources and SPEC-007 I74 claimed all three
/// "store at <c>ProfileThumbnailWidth</c>, so the stored picture is the same size whichever produced it."
/// That was false: the auto and snapshot paths grab at that width through ffmpeg, but an <b>upload</b> was
/// copied into the store byte-for-byte (I42). Measured on a real machine, 6 of 11 stored pictures were
/// 64px wide uploads against 4 captures at 96 — so preview sharpness silently depended on how the picture
/// had been made, with nothing on screen explaining why one profile looked crisp and another did not.
/// Normalizing on save is what makes I74 true rather than aspirational.</para>
///
/// <para><b>Never upscales.</b> A picture already narrower than the target is stored as it is. Blowing a
/// 64px image up to 320 would add bytes and no detail, and would turn "small but sharp" into "large and
/// soft" — the outcome the hover preview exists to avoid.</para>
///
/// <para><b>Best-effort by contract.</b> Any failure returns null and the caller stores the original,
/// exactly as it does today. A picture that cannot be re-encoded is still a picture; refusing it here
/// would turn a cosmetic improvement into data loss. Files that are not images at all are already
/// refused upstream (<see cref="ImageSignature"/>, T-170).</para>
/// </summary>
internal static class ImageNormalizer
{
    /// <summary>
    /// T-181 — the pixel width of the picture at <paramref name="path"/>, read from its header only
    /// (<see cref="BitmapCreateOptions.DelayCreation"/>, no pixel decode), or null when it cannot be measured:
    /// a blank path, a missing file, or anything that is not a readable image. Pixels, never the DPI-derived
    /// size. The file is closed before this returns. Callers that must tell <i>missing</i> from
    /// <i>unreadable</i> check <see cref="File.Exists"/> themselves.
    /// </summary>
    internal static int? TryReadPixelWidth(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = OpenToRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return decoder.Frames.Count > 0 && decoder.Frames[0].PixelWidth > 0 ? decoder.Frames[0].PixelWidth : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The picture in the file at <paramref name="path"/>, decoded whole and frozen, the file closed before this returns.
    /// Throws what opening or decoding throws.
    ///
    /// <para><b>Read from the file, never from an address (T-324).</b> <c>new Uri(path)</c> reads a percent sign and two hex
    /// digits as the character they name, so <c>photo %41.png</c> loaded <c>photo A.png</c>. A stream also has no entry in
    /// WPF's image cache, so a path written again is read again.</para>
    /// </summary>
    internal static BitmapImage LoadFrozen(string path)
    {
        using var stream = OpenToRead(path);
        var picture = new BitmapImage();
        picture.BeginInit();
        picture.CacheOption = BitmapCacheOption.OnLoad;   // read now, so the stream can close
        picture.StreamSource = stream;
        picture.EndInit();
        picture.Freeze();
        return picture;
    }

    private static FileStream OpenToRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Re-encode <paramref name="sourcePath"/> to at most <paramref name="targetWidth"/> pixels wide,
    /// writing a JPEG beside it in the temp folder and returning that path. Returns null when the source
    /// is already narrow enough, or when anything at all goes wrong.
    /// </summary>
    internal static string? ShrinkToWidth(string? sourcePath, int targetWidth)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || targetWidth <= 0 || !File.Exists(sourcePath))
        {
            return null;
        }

        try
        {
            var source = LoadFrozen(sourcePath);

            if (source.PixelWidth <= targetWidth)
            {
                return null;   // already small enough — storing it verbatim loses nothing
            }

            var scale = targetWidth / (double)source.PixelWidth;
            var scaled = new TransformedBitmap(source, new System.Windows.Media.ScaleTransform(scale, scale));
            scaled.Freeze();

            var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
            encoder.Frames.Add(BitmapFrame.Create(scaled));

            var destination = Path.Combine(
                Path.GetTempPath(),
                "vsj-thumb-" + Guid.NewGuid().ToString("N") + ".jpg");

            using (var stream = File.Create(destination))
            {
                encoder.Save(stream);
            }

            return destination;
        }
        catch
        {
            // Best-effort: the caller falls back to storing the original untouched.
            return null;
        }
    }
}
