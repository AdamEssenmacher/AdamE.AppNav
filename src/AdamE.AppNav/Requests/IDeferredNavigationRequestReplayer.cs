namespace AdamE.AppNav.Requests;

public interface IDeferredNavigationRequestReplayer
{
    /// <summary>
    /// Replays queued deferred requests in FIFO order.
    /// </summary>
    /// <remarks>
    /// Requests that fail to navigate remain queued for a later retry. Result counts describe only the current replay pass.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The caller cancels replay or navigator shutdown cancels an in-flight request.</exception>
    /// <exception cref="ObjectDisposedException">The navigator has shut down and rejects a replayed request.</exception>
    ValueTask<DeferredNavigationReplayResult> ReplayAsync(CancellationToken cancellationToken = default);
}
