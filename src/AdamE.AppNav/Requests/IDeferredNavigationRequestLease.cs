namespace AdamE.AppNav.Requests;

/// <summary>
/// Represents exclusive ownership of a FIFO snapshot of deferred navigation requests.
/// </summary>
/// <remarks>
/// Requests remain stored until acknowledged. This provides at-least-once replay: process termination after
/// navigation but before acknowledgement may replay a request again, but does not lose it.
/// </remarks>
public interface IDeferredNavigationRequestLease : IAsyncDisposable
{
    /// <summary>
    /// Gets the immutable FIFO request snapshot captured when the lease was acquired.
    /// </summary>
    IReadOnlyList<RouterNavigationRequest> Requests { get; }

    /// <summary>
    /// Gets whether the store cleared this snapshot.
    /// </summary>
    /// <remarks>
    /// Check this immediately before starting each navigation. A false result admits that attempt.
    /// If the lease is later invalidated, it can still acknowledge that attempt. The snapshot and its indices
    /// remain stable. Stores that support clearing during replay should implement this property on their leases.
    /// </remarks>
    bool IsInvalidated => false;

    /// <summary>
    /// Durably removes a successfully replayed request from the store, if it is still present.
    /// </summary>
    /// <param name="requestIndex">The index of the request in <see cref="Requests"/>.</param>
    /// <param name="cancellationToken">A token that can cancel acknowledgement.</param>
    ValueTask AcknowledgeAsync(
        int requestIndex,
        CancellationToken cancellationToken = default);
}
