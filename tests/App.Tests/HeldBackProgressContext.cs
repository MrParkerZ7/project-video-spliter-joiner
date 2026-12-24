using System;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// Holds back what <c>Progress&lt;double&gt;</c> posts (its state is the boxed value); everything else runs at once. What a
/// loaded machine does to a progress callback, made to happen on every run (T-334, T-342).
/// </summary>
internal sealed class HeldBackProgressContext : SynchronizationContext
{
    private readonly TimeSpan _delay;

    public HeldBackProgressContext(TimeSpan delay) => _delay = delay;

    public override void Post(SendOrPostCallback d, object? state)
    {
        var wait = state is double ? _delay : TimeSpan.Zero;
        _ = Task.Delay(wait).ContinueWith(_ => d(state), TaskScheduler.Default);
    }
}
