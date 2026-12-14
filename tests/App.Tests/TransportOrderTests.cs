using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-299/T-300 — <see cref="TransportOrder"/>: a command FFME would refuse (a seek, a step or a play while a pause or a stop
/// is pending) or would use to throw a queued seek away (a play) is held until what it must not overtake has run. Each
/// pending command is a <see cref="TaskCompletionSource{TResult}"/> the test completes.
/// </summary>
public sealed class TransportOrderTests
{
    private readonly List<string> _sent = new();
    private readonly TransportOrder _order = new();

    private Func<Task<bool>> Send(string name, TaskCompletionSource<bool>? runs = null) => () =>
    {
        _sent.Add(name);
        return runs?.Task ?? Task.FromResult(true);
    };

    [Theory]
    [InlineData("halt")]
    [InlineData("seek")]
    [InlineData("play")]
    public void With_nothing_pending_a_command_is_sent_on_the_callers_call(string kind)
    {
        _ = kind switch
        {
            "halt" => _order.Halt(Send(kind)),
            "seek" => _order.Seek(Send(kind)),
            _ => _order.Play(Send(kind)),
        };

        _sent.Should().Equal(kind);
        _order.IsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_seek_waits_for_the_pause_before_it()
    {
        var pause = new TaskCompletionSource<bool>();
        _ = _order.Halt(Send("pause", pause));

        var step = _order.Seek(Send("step"));

        _sent.Should().Equal("pause");
        _order.IsPending.Should().BeTrue();

        pause.SetResult(true);
        (await step).Should().BeTrue();
        _sent.Should().Equal("pause", "step");
        _order.IsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_play_waits_for_the_pause_and_the_seek_before_it()
    {
        var pause = new TaskCompletionSource<bool>();
        var seek = new TaskCompletionSource<bool>();
        _ = _order.Halt(Send("pause", pause));
        _ = _order.Seek(Send("seek", seek));

        var play = _order.Play(Send("play"));

        pause.SetResult(true);
        await Task.Yield();
        _sent.Should().Equal("pause", "seek");

        seek.SetResult(true);
        await play;
        _sent.Should().Equal("pause", "seek", "play");
    }

    [Fact]
    public async Task A_play_also_waits_for_a_seek_asked_for_while_it_waited()
    {
        var first = new TaskCompletionSource<bool>();
        var second = new TaskCompletionSource<bool>();
        _ = _order.Seek(Send("seek 1", first));
        var play = _order.Play(Send("play"));
        _ = _order.Seek(Send("seek 2", second));

        first.SetResult(true);
        await Task.Yield();
        _sent.Should().Equal("seek 1", "seek 2");

        second.SetResult(true);
        await play;
        _sent.Should().Equal("seek 1", "seek 2", "play");
    }

    [Fact]
    public async Task A_stop_waits_for_the_pause_before_it_and_holds_the_seek_after_it()
    {
        var pause = new TaskCompletionSource<bool>();
        var stop = new TaskCompletionSource<bool>();
        _ = _order.Halt(Send("pause", pause));
        _ = _order.Halt(Send("stop", stop));
        var seek = _order.Seek(Send("seek"));

        _sent.Should().Equal("pause");

        pause.SetResult(true);
        await Task.Yield();
        _sent.Should().Equal("pause", "stop");

        stop.SetResult(true);
        await seek;
        _sent.Should().Equal("pause", "stop", "seek");
    }

    [Fact]
    public async Task A_pause_waits_for_the_seek_before_it()
    {
        var seek = new TaskCompletionSource<bool>();
        _ = _order.Seek(Send("seek", seek));

        var pause = _order.Halt(Send("pause"));

        _sent.Should().Equal("seek");
        seek.SetResult(true);
        await pause;
        _sent.Should().Equal("seek", "pause");
    }

    [Fact]
    public async Task A_command_that_failed_holds_nothing_back()
    {
        var pause = new TaskCompletionSource<bool>();
        _ = _order.Halt(Send("pause", pause));
        var seek = _order.Seek(Send("seek"));
        var play = _order.Play(Send("play"));

        pause.SetException(new InvalidOperationException("refused"));

        await seek;
        await play;
        _sent.Should().Equal("pause", "seek", "play");
        _order.IsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_send_that_throws_faults_its_own_task()
    {
        var halt = _order.Halt(() => throw new InvalidOperationException("boom"));

        await halt.Invoking(t => t).Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        _order.IsPending.Should().BeFalse();
    }

    [Fact]
    public void Forget_leaves_nothing_pending_for_the_next_file()
    {
        _ = _order.Halt(Send("pause", new TaskCompletionSource<bool>()));
        _ = _order.Seek(Send("seek"));

        _order.Forget();
        _ = _order.Play(Send("play"));

        _order.IsPending.Should().BeFalse();
        _sent.Should().Equal("pause", "play");
    }
}
