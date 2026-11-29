using AdamE.AppNav.Leases;
using AdamE.AppNav.State;
using global::Oahu;

namespace AdamE.AppNav.Oahu.Hosting;

/// <summary>
/// Creates a new screen for an entry on the UI thread. The adapter opened its lease during this presentation
/// when <paramref name="opened"/> is true. The factory owns cleanup for anything it creates before returning.
/// </summary>
public delegate OahuMountedScreen OahuScreenFactory(RouteEntry entry, RouteEntryLease lease, bool opened);

/// <summary>An OAHU mount and optional cleanup for resources owned by this native attachment.
/// If cleanup throws, a later release can call it again. It must be safe to resume after a partial failure.</summary>
public sealed record OahuMountedScreen(OahuMount Mount, Action? AfterTeardown = null);

/// <summary>
/// Mounts the application's route entries for an attached native shell and holds their lease attachments
/// until verified removal or host teardown. Use one instance per native surface attachment.
/// </summary>
/// <param name="leases">The registry configured on the router.</param>
/// <param name="mount">Creates an application screen on the UI thread. Register entry-owned resources on the lease.</param>
/// <param name="dispatch">Posts to a later UI turn and returns a task that completes after the action.</param>
/// <param name="observe">Forwards a native observation to the presenter using this surface's attachment epoch.</param>
/// <param name="reportFailure">Receives asynchronous observation failures. It may be called off the UI thread.</param>
public sealed class NavigationShellViewModel(
    RouteEntryLeaseRegistry leases,
    OahuScreenFactory mount,
    Func<Action, Task> dispatch,
    Func<NativeObservation, Task> observe,
    Action<Exception> reportFailure) : INavigationShellViewModel, IOahuNavigationSurface, IDisposable, IAsyncDisposable
{
    private readonly MountedNavigationSurface surface = new(leases, mount, reportFailure);
    private readonly object teardownGate = new();
    private volatile bool disposed;
    private Task? teardown;
    private Action? detach;
    private readonly Action<NativePresentationFailure>? rejectPresentation;

    /// <summary>Whether the native shell presents a split at the window root. Set it before attaching; the presenter
    /// refuses splits for a shell that does not.</summary>
    public bool PresentsSplits { get; init; }

    /// <summary>The callback epoch assigned by Attach, or zero for manually wired instances.</summary>
    public long Epoch { get; private set; }

    private static OahuScreenFactory Adapt(Func<RouteEntry, RouteEntryLease, OahuMount> factory) =>
        (entry, lease, _) => new OahuMountedScreen(factory(entry, lease));

    public NavigationShellViewModel(RouteEntryLeaseRegistry leases,
        Func<RouteEntry, RouteEntryLease, OahuMount> mount, Func<Action, Task> dispatch,
        Func<NativeObservation, Task> observe, Action<Exception> reportFailure)
        : this(leases, Adapt(mount),
            dispatch, observe, reportFailure)
    {
    }

    /// <inheritdoc cref="NavigationShellViewModel(RouteEntryLeaseRegistry, OahuScreenFactory, Func{Action, Task}, Func{NativeObservation, Task}, Action{Exception})"/>
    /// <param name="rejectPresentation">Forwards renderer abandonment to the presenter using this surface's attachment epoch.</param>
    /// <param name="detach">Detaches this surface's epoch. Called at most once, explicitly or during disposal.</param>
    /// <remarks>For manual presenter attachment, capture the epoch in all three presenter callbacks before the
    /// presenter publishes the surface. Use the presenter's Attach overload that accepts an epoch initializer.</remarks>
    public NavigationShellViewModel(RouteEntryLeaseRegistry leases,
        OahuScreenFactory mount, Func<Action, Task> dispatch, Func<NativeObservation, Task> observe,
        Action<Exception> reportFailure, Action<NativePresentationFailure> rejectPresentation, Action detach)
        : this(leases, mount, dispatch, observe, reportFailure)
    {
        ArgumentNullException.ThrowIfNull(rejectPresentation);
        ArgumentNullException.ThrowIfNull(detach);
        this.rejectPresentation = rejectPresentation;
        this.detach = detach;
    }

    /// <inheritdoc cref="NavigationShellViewModel(RouteEntryLeaseRegistry, OahuScreenFactory, Func{Action, Task}, Func{NativeObservation, Task}, Action{Exception}, Action{NativePresentationFailure}, Action)"/>
    public NavigationShellViewModel(RouteEntryLeaseRegistry leases,
        Func<RouteEntry, RouteEntryLease, OahuMount> mount, Func<Action, Task> dispatch,
        Func<NativeObservation, Task> observe, Action<Exception> reportFailure,
        Action<NativePresentationFailure> rejectPresentation, Action detach)
        : this(leases, Adapt(mount), dispatch, observe, reportFailure, rejectPresentation, detach)
    {
    }

    public static NavigationShellViewModel Attach(
        OahuNavigationPresenter presenter, RouteEntryLeaseRegistry leases,
        Func<RouteEntry, RouteEntryLease, OahuMount> mount, Func<Action, Task> dispatch,
        Action<Exception> reportFailure, bool presentsSplits = false) =>
        Attach(presenter, leases, Adapt(mount),
            dispatch, reportFailure, presentsSplits);

    /// <summary>Creates a shell, attaches it to the presenter, and fences observations to its epoch.</summary>
    /// <param name="presentsSplits">Whether the native shell presents a split at the window root.</param>
    public static NavigationShellViewModel Attach(
        OahuNavigationPresenter presenter, RouteEntryLeaseRegistry leases,
        OahuScreenFactory mount, Func<Action, Task> dispatch, Action<Exception> reportFailure,
        bool presentsSplits = false) =>
        Attach(presenter, leases, mount, dispatch, reportFailure, presentsSplits, waitUntilReady: null);

    /// <summary>Attaches a shell that can wait for temporary native host unavailability before staging.</summary>
    public static NavigationShellViewModel Attach(
        OahuNavigationPresenter presenter, RouteEntryLeaseRegistry leases,
        OahuScreenFactory mount, Func<Action, Task> dispatch, Action<Exception> reportFailure,
        bool presentsSplits, Func<CancellationToken, Task>? waitUntilReady)
    {
        ArgumentNullException.ThrowIfNull(presenter);
        long epoch = 0;
        var shell = new NavigationShellViewModel(leases, mount, dispatch, reading =>
            presenter.ObserveAsync(epoch, reading.Revision, reading.Branch, reading.Entries,
                reading.ModalId.Length == 0 ? null : reading.ModalId, reading.ModalEntries,
                reading.SecondaryEntries, ParseCompactColumn(reading.CompactColumn)),
            reportFailure,
            failure => presenter.ReportPresentationFailure(epoch, failure.Revision, failure.Reason),
            () => presenter.Detach(epoch)) { PresentsSplits = presentsSplits };
        presenter.Attach(shell, waitUntilReady, assignedEpoch => shell.Epoch = epoch = assignedEpoch);
        return shell;
    }

    private static SplitColumn? ParseCompactColumn(string column) => column switch
    {
        "" => null,
        "primary" => SplitColumn.Primary,
        "secondary" => SplitColumn.Secondary,
        _ => throw new ArgumentException($"Unknown split column '{column}'.", nameof(column))
    };

    /// <summary>Stops presenter work for this host before the native UI is removed.</summary>
    public void Detach() => Interlocked.Exchange(ref detach, null)?.Invoke();

    public IOahuState<ShellTarget> Target => surface.Target;

    public Task ShowAsync(OahuNavigationTarget next, CancellationToken cancellationToken) => dispatch(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        surface.Stage(next, cancellationToken);
    });

    public Task AcceptAsync(OahuNavigationTarget accepted, Func<Action, bool> applyIfCurrent, CancellationToken cancellationToken) => dispatch(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Returning without applying would report a false acceptance: the presenter treats a completed
        // AcceptAsync as proof that the target was published.
        ObjectDisposedException.ThrowIf(disposed, this);
        surface.Accept(accepted, applyIfCurrent);
    });

    public Task SettleAsync(OahuNavigationTarget committed, CancellationToken cancellationToken) => dispatch(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!disposed)
            surface.Settle(committed);
    });

    public async Task Report(NativeObservation observation)
    {
        try
        {
            Task operation = Task.CompletedTask;
            await dispatch(() =>
            {
                if (disposed)
                    return;
                // A native screen that does not map the split wire would report a split without its columns,
                // which never matches, and the presentation would stall until it timed out.
                if (observation.CompactColumn.Length == 0 && surface.Target.Current is { Split.SplitId.Length: > 0 } staged &&
                    staged.Revision == observation.Revision)
                    throw new InvalidOperationException(
                        $"The native shell reported revision {observation.Revision} of split '{staged.Split.SplitId}' " +
                        "without its split columns. Map ShellTarget.Split into the native projection and report the " +
                        "reading's SecondaryEntries and CompactColumn.");
                operation = observe(observation);
            }).ConfigureAwait(false);
            await operation.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
    }

    public async Task ReportPresentationFailure(NativePresentationFailure failure)
    {
        try
        {
            await dispatch(() =>
            {
                if (!disposed)
                    rejectPresentation?.Invoke(failure);
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
    }

    /// <summary>Disconnects immediately and releases remaining mounts on a fresh UI turn.
    /// Retries failed cleanup once for mounts whose native close succeeded.</summary>
    public void Dispose()
    {
        if (StartTeardown(fromSynchronousDispose: true) is { } task)
            _ = ObserveTeardownAsync(task);
    }

    private async Task ObserveTeardownAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (MountedNavigationSurface.RetainedMountsException error)
        {
            if (error.CurrentFailure is { } failure)
                ReportFailure(failure);
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
    }

    private void ReportFailure(Exception error)
    {
        try { reportFailure(error); }
        catch (Exception reportingFailure) { System.Diagnostics.Trace.TraceError("{0}", reportingFailure); }
    }

    /// <summary>Waits for final screen cleanup after the native hosting view has been removed.</summary>
    /// <exception cref="AggregateException">Mount cleanup failed or a native close could not be certified.
    /// Affected lease attachments remain held.</exception>
    public ValueTask DisposeAsync() => new(StartTeardown(fromSynchronousDispose: false)!);

    private Task? StartTeardown(bool fromSynchronousDispose)
    {
        TaskCompletionSource<Task> scheduled;
        Task attempt;
        bool firstAttempt;
        lock (teardownGate)
        {
            firstAttempt = teardown is null;
            if (teardown is { } previous)
            {
                if (fromSynchronousDispose)
                    return null;
                if (!previous.IsFaulted ||
                    previous.Exception!.InnerException is MountedNavigationSurface.RetainedMountsException { CanRetry: false })
                    return previous;
            }

            scheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            teardown = attempt = scheduled.Task.Unwrap();
        }

        // Publish the shared task before calling detach or dispatch, which can reenter the shell.
        scheduled.SetResult(RunTeardownAsync(firstAttempt, retryOwnerCleanup: fromSynchronousDispose));
        return attempt;
    }

    private async Task RunTeardownAsync(bool firstAttempt, bool retryOwnerCleanup)
    {
        try
        {
            // Detach first so in-flight presentation can replay on the next host.
            if (firstAttempt)
                Detach();
        }
        finally
        {
            disposed = true;
            try
            {
                await dispatch(surface.ReleaseAll).ConfigureAwait(false);
            }
            catch (MountedNavigationSurface.RetainedMountsException error) when (retryOwnerCleanup && error.CanRetry)
            {
                if (error.CurrentFailure is { } failure)
                    ReportFailure(failure);

                await dispatch(surface.ReleaseAll).ConfigureAwait(false);
            }
        }
    }
}
