namespace AdamE.AppNav.Requests;

public sealed class InMemoryDeferredNavigationRequestStore : IDeferredNavigationRequestStore
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _replayGate = new(1, 1);
    private readonly List<StoredDeferredNavigationRequest> _requests = [];
    private readonly HashSet<RouterNavigationRequest> _deduped = new(NavigationRequestEquivalenceComparer.Instance);
    private readonly HashSet<Guid> _activeReplayRequestIds = [];
    private long _clearVersion;

    public ValueTask<bool> HasDeferredRequestsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(_requests.Count > 0);
        }
    }

    public ValueTask EnqueueAsync(
        RouterNavigationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_deduped.Contains(request))
            {
                int existingIndex = _requests.FindIndex(entry =>
                    NavigationRequestEquivalenceComparer.Instance.Equals(entry.Request, request));
                System.Diagnostics.Debug.Assert(existingIndex >= 0);
                StoredDeferredNavigationRequest existing = _requests[existingIndex];
                if (_activeReplayRequestIds.Contains(existing.Id))
                {
                    _deduped.Remove(existing.Request);
                    _requests[existingIndex] = new StoredDeferredNavigationRequest(Guid.NewGuid(), request);
                    _deduped.Add(request);
                }

                return ValueTask.CompletedTask;
            }

            bool added = _deduped.Add(request);
            System.Diagnostics.Debug.Assert(added);
            _requests.Add(new StoredDeferredNavigationRequest(Guid.NewGuid(), request));
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<IDeferredNavigationRequestLease> AcquireReplayLeaseAsync(
        CancellationToken cancellationToken = default)
    {
        await _replayGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StoredDeferredNavigationRequest[] snapshot;
            lock (_gate)
            {
                snapshot = _requests.ToArray();
                var lease = new DeferredNavigationRequestReplayLease(
                    snapshot, AcknowledgeAsync, ReleaseReplayLeaseAsync, () => Volatile.Read(ref _clearVersion));
                _activeReplayRequestIds.UnionWith(snapshot.Select(static entry => entry.Id));
                return lease;
            }
        }
        catch
        {
            _replayGate.Release();
            throw;
        }
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled(cancellationToken);

            _requests.Clear();
            _deduped.Clear();
            Volatile.Write(ref _clearVersion, _clearVersion + 1);
        }

        return ValueTask.CompletedTask;
    }

    private ValueTask AcknowledgeAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            int index = _requests.FindIndex(entry => entry.Id == id);
            if (index < 0)
            {
                // Clearing or renewing a leased request removes its old ID.
                // An equivalent request may now be queued under a new ID.
                if (_activeReplayRequestIds.Contains(id))
                    return ValueTask.CompletedTask;

                throw new InvalidOperationException("The deferred request is no longer present in the store.");
            }

            RouterNavigationRequest request = _requests[index].Request;
            _requests.RemoveAt(index);
            _deduped.Remove(request);
        }

        return ValueTask.CompletedTask;
    }

    private ValueTask ReleaseReplayLeaseAsync()
    {
        lock (_gate)
        {
            _activeReplayRequestIds.Clear();
        }

        _replayGate.Release();
        return ValueTask.CompletedTask;
    }
}
