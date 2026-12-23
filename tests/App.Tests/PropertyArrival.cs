using System;
using System.ComponentModel;
using System.Threading.Tasks;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-334: wait for a value to arrive on a view model, by its property changes, never for a fixed time. A <c>Progress&lt;T&gt;</c>
/// callback is posted to the captured context, so on a loaded machine it can run later than any short delay.
/// </summary>
internal static class PropertyArrival
{
    /// <summary>The bound: far more than a loaded machine needs, so reaching it means the value never comes.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>Completes once <paramref name="arrived"/> is true: now, or after a property change of <paramref name="source"/>.</summary>
    public static async Task WaitAsync(INotifyPropertyChanged source, Func<bool> arrived)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, PropertyChangedEventArgs e)
        {
            if (arrived())
            {
                done.TrySetResult();
            }
        }

        source.PropertyChanged += Check;
        try
        {
            if (!arrived())
            {
                await done.Task.WaitAsync(Bound);
            }
        }
        finally
        {
            source.PropertyChanged -= Check;
        }
    }
}
