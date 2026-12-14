using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-305 — where the first keyframe interval ends (<see cref="MediaProbe.GetSecondKeyframeAsync"/>): a short read of the
/// start of the file, and a longer one only when the short one holds a single keyframe.
/// </summary>
public sealed class MediaProbeSecondKeyframeTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "vsj-t305-" + Guid.NewGuid().ToString("N") + ".ts");

    public MediaProbeSecondKeyframeTests() => File.WriteAllText(_file, "placeholder");

    public void Dispose() => File.Delete(_file);

    /// <summary>Answers each <c>-read_intervals %+N</c> with the packets the script gives for N seconds (null = ffprobe fails).</summary>
    private sealed class Windows : IFfprobeRunner
    {
        private readonly Func<string, string?> _json;

        public Windows(Func<string, string?> json) => _json = json;

        public List<string> Intervals { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            var interval = tokens[tokens.IndexOf("-read_intervals") + 1];
            Intervals.Add(interval);
            return _json(interval) is { } json
                ? Task.FromResult(json)
                : Task.FromException<string>(new FfprobeException(1, new[] { "boom" }));
        }
    }

    private static string Packets(params (double Pts, bool Key)[] packets) =>
        "{\"packets\":[" + string.Join(",", packets.Select(p =>
            FormattableString.Invariant($"{{\"pts_time\":\"{p.Pts:0.000000}\",\"flags\":\"{(p.Key ? "K__" : "___")}\"}}"))) + "]}";

    [Fact]
    public async Task The_second_keyframe_comes_from_the_short_read()
    {
        var runner = new Windows(_ => Packets((1.466667, true), (1.5, false), (2.466667, true), (3.466667, true)));

        var second = await new MediaProbe(runner).GetSecondKeyframeAsync(_file);

        second.Should().Be(TimeSpan.FromSeconds(2.466667));
        runner.Intervals.Should().Equal("%+5");
    }

    [Fact]
    public async Task A_longer_interval_is_read_further()
    {
        var runner = new Windows(interval => interval == "%+5"
            ? Packets((1.466667, true), (1.5, false))
            : Packets((1.466667, true), (9.8, true)));

        var second = await new MediaProbe(runner).GetSecondKeyframeAsync(_file);

        second.Should().Be(TimeSpan.FromSeconds(9.8));
        runner.Intervals.Should().Equal("%+5", "%+30");
    }

    [Fact]
    public async Task A_file_with_one_keyframe_in_reach_says_so()
    {
        var runner = new Windows(_ => Packets((1.466667, true), (1.5, false)));

        var second = await new MediaProbe(runner).GetSecondKeyframeAsync(_file);

        second.Should().Be(TimeSpan.MaxValue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"packets\":[]}")]
    public async Task What_cannot_be_read_is_no_answer(string? json)
    {
        var second = await new MediaProbe(new Windows(_ => json)).GetSecondKeyframeAsync(_file);

        second.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Z:\\nowhere\\missing.ts")]
    public async Task No_file_is_no_answer_and_runs_nothing(string path)
    {
        var runner = new Windows(_ => Packets((0, true)));

        var second = await new MediaProbe(runner).GetSecondKeyframeAsync(path);

        second.Should().BeNull();
        runner.Intervals.Should().BeEmpty();
    }
}
