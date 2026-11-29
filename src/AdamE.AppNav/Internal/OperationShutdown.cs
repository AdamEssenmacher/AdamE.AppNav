namespace AdamE.AppNav.Internal;

/// <summary>Closes operation admission and invokes cleanup once cancellation and admitted work have drained.</summary>
internal sealed class OperationShutdown(
    CancellationTokenSource cancellation,
    Action onDrained,
    string negativeCountMessage,
    Action? beforeCancellation = null)
{
    private volatile bool _started;
    private bool _signalIssued;
    private bool _cancellationCompleted;
    private bool _cleanupStarted;
    private int _activeOperations;

    // Owners can use the same gate for state that must be updated atomically with admission.
    public Lock Gate { get; } = new();

    public bool HasStarted => _started;

    public int ActiveOperations
    {
        get
        {
            lock (Gate)
                return _activeOperations;
        }
    }

    public bool TryBeginOperation()
    {
        lock (Gate)
        {
            if (_started)
                return false;

            _activeOperations++;
            return true;
        }
    }

    public void EndOperation()
    {
        bool startCleanup;
        lock (Gate)
        {
            _activeOperations--;
            if (_activeOperations < 0)
                throw new InvalidOperationException(negativeCountMessage);

            startCleanup = TryClaimCleanup();
        }

        if (startCleanup)
            onDrained();
    }

    public void Start()
    {
        lock (Gate)
        {
            if (_started)
                return;

            _started = true;
        }

        try
        {
            beforeCancellation?.Invoke();
            try
            {
                _ = ObserveCancellationAsync(cancellation.CancelAsync());
            }
            catch (Exception)
            {
                _ = ObserveCancellationAsync(Task.CompletedTask);
            }
        }
        finally
        {
            bool startCleanup;
            lock (Gate)
            {
                // The observer can finish inline. Keep cleanup gated until the caller finishes signaling.
                _signalIssued = true;
                startCleanup = TryClaimCleanup();
            }

            if (startCleanup)
                onDrained();
        }
    }

    private async Task ObserveCancellationAsync(Task callbacks)
    {
        try
        {
            await callbacks.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancellation callback ownership remains with the callback registrant.
        }

        bool startCleanup;
        lock (Gate)
        {
            _cancellationCompleted = true;
            startCleanup = TryClaimCleanup();
        }

        if (startCleanup)
            onDrained();
    }

    // Called with Gate held. Signaling can only finish after admission has closed.
    private bool TryClaimCleanup()
    {
        if (!_signalIssued || !_cancellationCompleted || _activeOperations != 0 || _cleanupStarted)
            return false;

        _cleanupStarted = true;
        return true;
    }
}
