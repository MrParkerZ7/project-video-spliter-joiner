using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-198: an <see cref="IFfprobeRunner"/> whose every run waits until the test answers it or its token is cancelled, as a
/// real ffprobe reads on until it is done or killed. A test takes the runs one by one (<see cref="NextRunAsync"/>) and sees
/// which of them were told to stop.
/// </summary>
internal sealed class ParkedFfprobeRunner : IFfprobeRunner
{
    /// <summary>A deadlock guard, never a timing assertion.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly Channel<Run> _runs = Channel.CreateUnbounded<Run>();
    private int _count;
    private int _reading;

    public sealed class Run
    {
        internal Run(IReadOnlyList<string> args, CancellationToken token)
        {
            Args = args;
            Token = token;
        }

        public IReadOnlyList<string> Args { get; }

        public CancellationToken Token { get; }

        internal TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Answer(string json) => Result.TrySetResult(json);

        public void Fail(Exception ex) => Result.TrySetException(ex);

        /// <summary>Completes once this run was told to stop; a <see cref="TimeoutException"/> when it never is.</summary>
        public Task WasStoppedAsync() => Stopped.Task.WaitAsync(Deadline);
    }

    /// <summary>When set, a run that was told to stop goes on until this completes, as a process takes a moment to be gone.</summary>
    public TaskCompletionSource? SlowToStop { get; set; }

    /// <summary>When set, a run takes no notice of its token at all and ends only with the test's answer.</summary>
    public bool Deaf { get; set; }

    /// <summary>When set, a metadata query (<c>-show_format</c>) is answered with it at once and is not one of the runs.</summary>
    public string? Metadata { get; set; }

    /// <summary>How many runs were started.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>How many runs are reading now, the ones being stopped included.</summary>
    public int Reading => Volatile.Read(ref _reading);

    public Task<Run> NextRunAsync() => _runs.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

    public Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default) =>
        FfprobeCsv.LinesAsync(this, args, onLine, ct);

    public async Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
    {
        var list = args.ToList();
        if (Metadata is not null && list.Contains("-show_format"))
        {
            return Metadata;
        }

        var run = new Run(list, ct);
        Interlocked.Increment(ref _count);
        Interlocked.Increment(ref _reading);
        using var told = ct.Register(() => run.Stopped.TrySetResult());
        try
        {
            _runs.Writer.TryWrite(run);
            return Deaf ? await run.Result.Task.ConfigureAwait(false) : await run.Result.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Stopped.TrySetResult(); // a token's callbacks run newest first: the wait above can end before `told` is called
            if (SlowToStop is not null)
            {
                await SlowToStop.Task.ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _reading);
        }
    }
}
