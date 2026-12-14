namespace VideoSplitJoiner.Core.Bulk;

/// <summary>
/// Batch-level options for a Bulk Cut run. Kept a record so future knobs (parallelism, min-kept
/// span policy, …) can be added without breaking callers. v1 carries only the collision policy.
/// </summary>
/// <param name="Collision">How to resolve an output path that already exists (default <see cref="CollisionPolicy.AutoSuffix"/>).</param>
/// <param name="Output">
/// WHERE to write (T-121): a new <c>_trimmed</c> file (default, non-destructive) or over the original.
/// <see cref="OutputMode.ReplaceOriginal"/> takes precedence and <paramref name="Collision"/> is ignored,
/// because the destination is always occupied - by the source itself.
/// </param>
/// <param name="Precision">
/// How exactly the cut times are honoured (T-125): <see cref="CutPrecision.Lossless"/> snaps to
/// keyframes and copies every byte (default); <see cref="CutPrecision.Exact"/> re-encodes ~1 GOP so the
/// cut lands where it was set.
/// </param>
/// <param name="ListedInputs">
/// Videos the user has listed that this run may not be cutting (an unticked row). A new output never takes the
/// place of one, whatever <paramref name="Collision"/> says (T-296). The run's own inputs always count, so null
/// is enough when the run holds the whole list.
/// </param>
/// <param name="ListedNow">
/// For a list that can change while the run goes on (T-298): every video listed at the moment of asking. The run asks
/// just before it puts each new output under its name, and a video added since is never written over. It is called on
/// the run's own thread, so it must be safe to call from any thread. Null = the list cannot change during the run.
/// </param>
public sealed record BulkTrimOptions(
    CollisionPolicy Collision = CollisionPolicy.AutoSuffix,
    OutputMode Output = OutputMode.NewFile,
    CutPrecision Precision = CutPrecision.Lossless,
    IReadOnlyList<string>? ListedInputs = null,
    Func<IReadOnlyList<string>>? ListedNow = null);
