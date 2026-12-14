using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-300 — <see cref="TransportOrder"/>: a command FFME would refuse (anything while a play, a pause or a stop is pending)
/// or one that would throw a queued seek away (a play, a pause or a stop) is held until what was asked before it has run.
/// Each pending command is a <see cref="TaskCompletionSource{TResult}"/> the test completes.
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

    // What was waiting is sent on a continuation, which the test's scheduler runs when it gets to it: one yield is not
    // always enough.
    private async Task UntilSent(int count)
    {
        for (var tries = 0; tries < 1000 && _sent.Count < count; tries++)
        {
            await Task.Delay(1);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_nothing_pending_a_command_is_sent_on_the_callers_call(bool seek)
    {
        _ = seek ? _order.Seek(Send("sent")) : _order.Command(Send("sent"));

        _sent.Should().Equal("sent");
        _order.IsPending.Should().BeFalse();
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("play")]
    [InlineData("stop")]
    public async Task A_seek_or_a_step_waits_for_the_command_before_it(string command)
    {
        var runs = new TaskCompletionSource<bool>();
        _ = _order.Command(Send(command, runs));

        var step = _order.Seek(Send("step"));

        _sent.Should().Equal(command);
        _order.IsPending.Should().BeTrue();

        runs.SetResult(true);
        (await step).Should().BeTrue();
        _sent.Should().Equal(command, "step");
        _order.IsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_command_waits_for_the_seek_before_it()
    {
        var seek = new TaskCompletionSource<bool>();
        _ = _order.Seek(Send("seek", seek));

        var pause = _order.Command(Send("pause"));

        _sent.Should().Equal("seek");
        seek.SetResult(true);
        await pause;
        _sent.Should().Equal("seek", "pause");
    }

    [Fact]
    public async Task Commands_and_seeks_run_in_the_order_they_were_asked_for()
    {
        var play = new TaskCompletionSource<bool>();
        var pause = new TaskCompletionSource<bool>();
        var seek = new TaskCompletionSource<bool>();
        _ = _order.Command(Send("play", play));
        _ = _order.Command(Send("pause", pause));
        _ = _order.Seek(Send("seek", seek));
        var last = _order.Command(Send("play again"));

        _sent.Should().Equal("play");

        play.SetResult(true);
        await UntilSent(2);
        _sent.Should().Equal("play", "pause");

        pause.SetResult(true);
        await UntilSent(3);
        _sent.Should().Equal("play", "pause", "seek");

        seek.SetResult(true);
        await last;
        _sent.Should().Equal("play", "pause", "seek", "play again");
    }

    [Fact]
    public void Seeks_do_not_wait_for_each_other()
    {
        _ = _order.Seek(Send("seek 1", new TaskCompletionSource<bool>()));

        _ = _order.Seek(Send("seek 2"));

        _sent.Should().Equal("seek 1", "seek 2");
    }

    [Fact]
    public async Task A_command_that_failed_holds_nothing_back()
    {
        var pause = new TaskCompletionSource<bool>();
        _ = _order.Command(Send("pause", pause));
        var seek = _order.Seek(Send("seek"));
        var play = _order.Command(Send("play"));

        pause.SetException(new InvalidOperationException("refused"));

        await seek;
        await play;
        _sent.Should().Equal("pause", "seek", "play");
        _order.IsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_send_that_throws_faults_its_own_task()
    {
        var command = _order.Command(() => throw new InvalidOperationException("boom"));

        await command.Invoking(t => t).Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        _order.IsPending.Should().BeFalse();
    }

    [Fact]
    public void Forget_leaves_nothing_pending_for_the_next_file()
    {
        _ = _order.Command(Send("pause", new TaskCompletionSource<bool>()));
        _ = _order.Seek(Send("seek"));

        _order.Forget();
        _ = _order.Command(Send("play"));

        _order.IsPending.Should().BeFalse();
        _sent.Should().Equal("pause", "play");
    }

    [Fact]
    public async Task A_seek_that_runs_alone_waits_for_every_command_and_seek_before_it()
    {
        var seek = new TaskCompletionSource<bool>();
        _ = _order.Seek(Send("seek", seek));
        var landed = 0;

        var alone = _order.SeekAlone(Send("alone"), () => landed++);

        _sent.Should().Equal("seek");
        seek.SetResult(true);
        (await alone).Should().BeTrue();
        _sent.Should().Equal("seek", "alone");
        landed.Should().Be(1);
    }

    [Fact]
    public async Task Of_the_seeks_waiting_to_run_alone_only_the_newest_is_sent_and_reports_its_landing()
    {
        var first = new TaskCompletionSource<bool>();
        var landed = new List<string>();
        _ = _order.SeekAlone(Send("first", first), () => landed.Add("first"));
        var second = _order.SeekAlone(Send("second"), () => landed.Add("second"));
        var third = _order.SeekAlone(Send("third"), () => landed.Add("third"));

        first.SetResult(true);
        (await second).Should().BeFalse();
        (await third).Should().BeTrue();

        _sent.Should().Equal("first", "third");
        landed.Should().Equal("third");
    }

    [Fact]
    public async Task A_command_asked_after_a_seek_that_runs_alone_waits_for_it()
    {
        var alone = new TaskCompletionSource<bool>();
        _ = _order.SeekAlone(Send("alone", alone), () => { });

        var play = _order.Command(Send("play"));

        _sent.Should().Equal("alone");
        _order.IsPending.Should().BeTrue();
        alone.SetResult(true);
        await play;
        _sent.Should().Equal("alone", "play");
    }

    [Fact]
    public async Task A_seek_asked_from_the_landing_of_one_that_ran_at_once_is_pending_behind_it()
    {
        var next = new TaskCompletionSource<bool>();

        await _order.SeekAlone(Send("first"), () => _ = _order.SeekAlone(Send("next", next), () => { }));

        _order.IsPending.Should().BeTrue("the seek the landing asked for is still running");
        next.SetResult(true);
    }

    [Fact]
    public async Task A_seek_waiting_when_the_file_is_forgotten_is_dropped()
    {
        var first = new TaskCompletionSource<bool>();
        _ = _order.SeekAlone(Send("first", first), () => { });
        var waiting = _order.SeekAlone(Send("waiting"), () => { });

        _order.Forget();
        first.SetResult(true);

        (await waiting).Should().BeFalse();
        _sent.Should().Equal("first");
    }
}
