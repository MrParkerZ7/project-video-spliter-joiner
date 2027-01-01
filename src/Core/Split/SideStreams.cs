namespace VideoSplitJoiner.Core.Split;

/// <summary>
/// T-377: the side file a lossless part takes its sparse tracks from (<see cref="SplitArgsBuilder.SideStreamsFile"/>).
/// </summary>
/// <param name="Path">The side file.</param>
/// <param name="Start">The side file's format start time, which ffmpeg counts its input from.</param>
/// <param name="PictureAndSound">
/// The source's stream indices of its picture and sound, which the part takes from the source itself; a sound that is left out is not
/// among them (T-441).
/// </param>
/// <param name="Matroska">
/// True for a Matroska side file: it holds a sound track of its own that no part takes (a Matroska file with no packet at all is written
/// broken), and it is read from its start, holding no data track.
/// </param>
public sealed record SideStreams(string Path, TimeSpan Start, IReadOnlyList<int> PictureAndSound, bool Matroska);
