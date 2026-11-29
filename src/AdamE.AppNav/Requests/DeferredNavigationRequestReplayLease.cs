namespace AdamE.AppNav.Requests;

internal sealed record StoredDeferredNavigationRequest(Guid Id, RouterNavigationRequest Request);

internal sealed class DeferredNavigationRequestReplayLease : IDeferredNavigationRequestLease
{
    private readonly StoredDeferredNavigationRequest[] _entries;
    private readonly Func<Guid, CancellationToken, ValueTask> _acknowledgeAsync;
    private readonly Func<ValueTask> _releaseAsync;
    private readonly Func<long> _readClearVersion;
    private readonly long _clearVersion;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly bool[] _acknowledged;
    private int _disposeStarted;

    public DeferredNavigationRequestReplayLease(
        StoredDeferredNavigationRequest[] entries,
        Func<Guid, CancellationToken, ValueTask> acknowledgeAsync,
        Func<ValueTask> releaseAsync,
        Func<long> readClearVersion)
    {
        _entries = entries;
        _acknowledgeAsync = acknowledgeAsync;
        _releaseAsync = releaseAsync;
        _readClearVersion = readClearVersion;
        _clearVersion = readClearVersion();
        _acknowledged = new bool[entries.Length];
        Requests = Array.AsReadOnly(entries.Select(static entry => entry.Request).ToArray());
    }

    public IReadOnlyList<RouterNavigationRequest> Requests { get; }

    public bool IsInvalidated => _clearVersion != _readClearVersion();

    public async ValueTask AcknowledgeAsync(
        int requestIndex,
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
            if ((uint)requestIndex >= (uint)_entries.Length)
                throw new ArgumentOutOfRangeException(nameof(requestIndex));
            if (_acknowledged[requestIndex])
                throw new InvalidOperationException("The deferred request has already been acknowledged.");

            await _acknowledgeAsync(_entries[requestIndex].Id, cancellationToken).ConfigureAwait(false);
            _acknowledged[requestIndex] = true;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;

        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _releaseAsync().ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }
}
