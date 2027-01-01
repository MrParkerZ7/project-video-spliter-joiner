using System.Globalization;
using System.Text.Json;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>Synthetic files cut off part way, for the tests of a Join (T-415) and of a cut (T-425).</summary>
internal static class CutOffFiles
{
    /// <summary>
    /// <paramref name="whole"/> up to where a packet 40 % of the way through it starts, written into
    /// <paramref name="directory"/>: what a download or a copy that stopped there leaves. It ends between two packets, so ffmpeg
    /// reads it to the end without a demuxing error.
    /// </summary>
    public static async Task<string> BetweenPacketsAsync(string whole, string directory)
    {
        var locator = new FfmpegBinaryLocator(
            ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);
        var json = await new FfprobeRunner(locator).RunJsonAsync(
            FfmpegArgs.ForFfprobe().Raw("-v", "error", "-show_entries", "packet=pos", "-of", "json").Input(whole));
        using var document = JsonDocument.Parse(json);
        var positions = document.RootElement.GetProperty("packets").EnumerateArray()
            .Where(p => p.TryGetProperty("pos", out _))
            .Select(p => long.Parse(p.GetProperty("pos").GetString()!, CultureInfo.InvariantCulture))
            .ToList();
        var path = Path.Combine(directory, "cut-" + Path.GetFileName(whole));
        var bytes = await File.ReadAllBytesAsync(whole);
        await File.WriteAllBytesAsync(path, bytes.AsSpan(0, (int)positions[(int)(positions.Count * 0.4)]).ToArray());
        return path;
    }
}
