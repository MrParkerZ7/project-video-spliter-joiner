using System.Text.Json.Serialization;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Internal DTOs mapping the ffprobe <c>-print_format json</c> payload. Only the fields we
/// consume are declared; unknown fields are ignored by <c>System.Text.Json</c>.
/// </summary>
internal sealed class FfprobeShowRoot
{
    [JsonPropertyName("streams")]
    public List<FfprobeStream>? Streams { get; set; }

    [JsonPropertyName("format")]
    public FfprobeFormat? Format { get; set; }
}

internal sealed class FfprobeFormat
{
    [JsonPropertyName("format_name")]
    public string? FormatName { get; set; }

    [JsonPropertyName("duration")]
    public string? Duration { get; set; }

    // T-219: the earliest stream's first timestamp (seconds, as a string); about 1.4 on an MPEG-TS.
    [JsonPropertyName("start_time")]
    public string? StartTime { get; set; }
}

internal sealed class FfprobeStream
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("codec_name")]
    public string? CodecName { get; set; }

    // T-343: a data track tagged "text" is a chapter track.
    [JsonPropertyName("codec_tag_string")]
    public string? CodecTagString { get; set; }

    // T-352: an H.264 lossless stream reports the High 4:4:4 Predictive profile.
    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("codec_type")]
    public string? CodecType { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("pix_fmt")]
    public string? PixFmt { get; set; }

    // T-245: libavformat's video_delay, the number ffmpeg's own input seek decides by.
    [JsonPropertyName("has_b_frames")]
    public int? HasBFrames { get; set; }

    // ffprobe emits sample_rate / channels as strings inside JSON.
    [JsonPropertyName("sample_rate")]
    public string? SampleRate { get; set; }

    [JsonPropertyName("channels")]
    public int? Channels { get; set; }

    [JsonPropertyName("time_base")]
    public string? TimeBase { get; set; }

    [JsonPropertyName("duration")]
    public string? Duration { get; set; }

    // T-224: a video stream that is a cover picture carries disposition.attached_pic 1.
    [JsonPropertyName("disposition")]
    public FfprobeDisposition? Disposition { get; set; }

    // T-219: rationals as ffprobe prints them ("30000/1001", "0/0" for audio) and the stream's first timestamp.
    [JsonPropertyName("avg_frame_rate")]
    public string? AvgFrameRate { get; set; }

    [JsonPropertyName("r_frame_rate")]
    public string? RFrameRate { get; set; }

    [JsonPropertyName("start_time")]
    public string? StartTime { get; set; }

    // T-352: a VP9 .webm with transparency carries the tag alpha_mode 1.
    [JsonPropertyName("tags")]
    public Dictionary<string, string>? Tags { get; set; }

    // T-201: a Dolby Vision stream lists a "DOVI configuration record".
    [JsonPropertyName("side_data_list")]
    public List<FfprobeSideData>? SideData { get; set; }
}

internal sealed class FfprobeSideData
{
    [JsonPropertyName("side_data_type")]
    public string? Type { get; set; }
}

internal sealed class FfprobeDisposition
{
    [JsonPropertyName("attached_pic")]
    public int AttachedPic { get; set; }
}

/// <summary>DTO for the <c>-show_frames</c>/<c>-show_entries frame=pts_time</c> keyframe payload.</summary>
internal sealed class FfprobeFramesRoot
{
    [JsonPropertyName("frames")]
    public List<FfprobeFrame>? Frames { get; set; }
}

internal sealed class FfprobeFrame
{
    [JsonPropertyName("media_type")]
    public string? MediaType { get; set; }

    [JsonPropertyName("key_frame")]
    public int? KeyFrame { get; set; }

    [JsonPropertyName("pts_time")]
    public string? PtsTime { get; set; }

    [JsonPropertyName("pkt_pts_time")]
    public string? PktPtsTime { get; set; }

    [JsonPropertyName("best_effort_timestamp_time")]
    public string? BestEffortTimestampTime { get; set; }
}

/// <summary>
/// DTO for the demux-level <c>-show_packets</c> keyframe payload (T-031). Reading packet flags
/// avoids frame decoding entirely, so the keyframe scan is much faster on high-resolution clips.
/// </summary>
internal sealed class FfprobePacketsRoot
{
    [JsonPropertyName("packets")]
    public List<FfprobePacket>? Packets { get; set; }

    // Only the one-packet IDR read asks for it (T-223): the stream's NAL framing, which says how the packet bytes are laid out.
    [JsonPropertyName("streams")]
    public List<FfprobeNalFraming>? Streams { get; set; }
}

/// <summary>An H.264 stream's NAL framing as ffprobe prints it: <c>is_avc</c> "true" with a <c>nal_length_size</c> of 1-4 (ISO length-prefixed), or "false" with 0 (Annex B).</summary>
internal sealed class FfprobeNalFraming
{
    [JsonPropertyName("is_avc")]
    public string? IsAvc { get; set; }

    [JsonPropertyName("nal_length_size")]
    public string? NalLengthSize { get; set; }

    // The stream's codec; only the read of an HEVC keyframe asks for it (T-201).
    [JsonPropertyName("codec_name")]
    public string? CodecName { get; set; }

    // The stream's extradata as ffprobe's -show_data hex dump, for HEVC's framing (T-354).
    [JsonPropertyName("extradata")]
    public string? Extradata { get; set; }
}

internal sealed class FfprobePacket
{
    // Which stream the packet is of, and its kind; only the clip head read asks for them (T-347).
    [JsonPropertyName("codec_type")]
    public string? CodecType { get; set; }

    [JsonPropertyName("stream_index")]
    public int? StreamIndex { get; set; }

    [JsonPropertyName("pts_time")]
    public string? PtsTime { get; set; }

    [JsonPropertyName("dts_time")]
    public string? DtsTime { get; set; }

    // How long the packet lasts; only the length read of a never-finished AVI asks for it (T-380).
    [JsonPropertyName("duration_time")]
    public string? DurationTime { get; set; }

    // ffprobe prints packet flags as a fixed-width string, e.g. "K__" for a keyframe,
    // "___" for a non-keyframe. The 'K' marker (any position) means keyframe.
    [JsonPropertyName("flags")]
    public string? Flags { get; set; }

    // The packet's size in bytes (printed as a string); only the one-packet IDR read asks for it (T-223).
    [JsonPropertyName("size")]
    public string? Size { get; set; }

    // The packet's bytes as ffprobe's -show_data hex dump; only the one-packet read of IsIdrKeyframeAsync asks for it (T-223).
    [JsonPropertyName("data")]
    public string? Data { get; set; }

    // Where the file holds the packet, and a hash of its bytes (-show_data_hash); only the joint read asks for them (T-393).
    [JsonPropertyName("pos")]
    public string? Pos { get; set; }

    [JsonPropertyName("data_hash")]
    public string? DataHash { get; set; }
}
