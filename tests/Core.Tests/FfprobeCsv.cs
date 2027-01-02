using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-212: the whole-file packet scan reads ffprobe's CSV by lines, and a fake states its packets as JSON. This hands a
/// fake's answer over as the lines ffprobe would print for those packets; an answer that is no JSON goes over as it is.
/// </summary>
internal static class FfprobeCsv
{
    public static async Task LinesAsync(IFfprobeRunner fake, FfmpegArgs args, Action<string> onLine, CancellationToken ct)
    {
        foreach (var line in Of(await fake.RunJsonAsync(args, ct).ConfigureAwait(false)))
        {
            onLine(line);
        }
    }

    private static IReadOnlyList<string> Of(string answer)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return answer.Split('\n');
        }

        using (document)
        {
            return document.RootElement.TryGetProperty("packets", out var packets)
                ? packets.EnumerateArray().Select(p => $"packet,{Field(p, "pts_time", "N/A")},{Field(p, "dts_time", "N/A")},{Field(p, "flags", string.Empty)}").ToList()
                : Array.Empty<string>();
        }
    }

    private static string Field(JsonElement packet, string name, string absent) =>
        packet.TryGetProperty(name, out var value) ? value.GetString() ?? absent : absent;
}
